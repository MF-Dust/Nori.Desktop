using System.Net;
using System.Text;
using System.Text.Json;
using Nori.Core.Cloud;
using Nori.Core.Configuration;
using Nori.Core.Data;
using Nori.Core.Memory;
using Nori.Core.Proactive;

namespace Nori.Core.Tests;

/// <summary>
/// 云存档的同步。
///
/// 这一族守的是**版本号那道闸**。它存在的理由是：一个账户可以在多台机器上登录，不带
/// 版本号上传就是无条件覆盖，另一台刚存的东西会没掉且两边都没有迹象。
///
/// 闸失效有两种方式，都不会报错：
///   · 版本号读不回来 → 每次都拿 0 去撞 → 用户看到「云端有更新的存档」，而那份正是他
///     自己刚存的；
///   · 冲突被当成普通失败 → 客户端重试或放弃，用户失去在两份之间选择的机会。
/// </summary>
public sealed class CloudSyncServiceTests : IDisposable
{
	private readonly string _path = Path.Combine(Path.GetTempPath(), $"nori-sync-{Guid.NewGuid():N}.db");
	private readonly NoriDatabase _database;
	private readonly ConfigStore _config;
	private readonly MemoryStore _memoryStore;
	private readonly MemoryTransferService _transfer;
	private readonly ReminderStore _reminders;
	private readonly CloudSaveService _saves;
	private readonly AccountSession _session;

	public CloudSyncServiceTests()
	{
		_database = NoriDatabase.Open(_path);
		_config = new ConfigStore(_database);
		_memoryStore = new MemoryStore(_database);
		_transfer = new MemoryTransferService(_memoryStore);
		_reminders = new ReminderStore(_database);
		_saves = new CloudSaveService(_config, _transfer, _reminders);
		_session = new AccountSession(_config);
	}

	public void Dispose()
	{
		_transfer.Dispose();
		_database.Dispose();
		try { File.Delete(_path); } catch (IOException) { /* 临时库删不掉不影响断言 */ }
	}

	private sealed class FakeHandler(params (HttpStatusCode Status, string Body)[] replies) : HttpMessageHandler
	{
		private int _index;

		public List<string> Bodies { get; } = [];
		public List<string> Targets { get; } = [];

		protected override async Task<HttpResponseMessage> SendAsync(
			HttpRequestMessage request, CancellationToken cancellationToken)
		{
			Targets.Add($"{request.Method} {request.RequestUri?.PathAndQuery}");
			Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
			(HttpStatusCode status, string body) = replies[Math.Min(_index++, replies.Length - 1)];
			return new HttpResponseMessage(status)
			{
				Content = new StringContent(body, Encoding.UTF8, "application/json"),
			};
		}
	}

	private CloudSyncService Build(FakeHandler handler)
	{
		NoriCloudClient cloud = new(new HttpClient(handler), "https://example.test");
		return new CloudSyncService(cloud, _session, _saves, _config);
	}

	private void SignIn() => _session.Save(new CloudAccount
	{
		Email = "a@b.com",
		Token = "TEST_ONLY_TOKEN",
		ExpiresAt = "2027-01-01T00:00:00.000Z",
	}, SignInMethod.Code);

	// ── 未登录 ──────────────────────────────────────────────────────────────

	/// <summary>未登录时三个动作都不该发出请求 —— 发了也只会拿到 401。</summary>
	[Fact]
	public async Task 未登录时不发请求()
	{
		FakeHandler handler = new((HttpStatusCode.OK, "{}"));
		CloudSyncService sync = Build(handler);

		Assert.False((await sync.BackupAsync()).Ok);
		Assert.False((await sync.RestoreAsync()).Ok);
		Assert.False((await sync.ForgetAsync()).Ok);
		Assert.False((await sync.StatusAsync()).SignedIn);
		Assert.Empty(handler.Targets);
	}

	// ── 上传 ────────────────────────────────────────────────────────────────

	[Fact]
	public async Task 首次上传带0号版本并记住新版本号()
	{
		SignIn();
		FakeHandler handler = new((HttpStatusCode.OK, """{"ok":true,"revision":1,"savedAt":"2026-09-15T07:00:00.000Z"}"""));
		CloudSyncService sync = Build(handler);

		CloudSyncResult result = await sync.BackupAsync();

		Assert.True(result.Ok);
		using JsonDocument sent = JsonDocument.Parse(handler.Bodies[0]);
		Assert.Equal(0, sent.RootElement.GetProperty("ifRevision").GetInt32());
		// 文档要原样嵌在信封里，而且带着格式标识 —— 服务端按它判收不收。
		Assert.Equal(CloudSaveDocument.FormatName,
			sent.RootElement.GetProperty("document").GetProperty("format").GetString());
	}

	/// <summary>
	/// 第一次上传之后版本号是 1，而 1 正是配置类型推断的雷区。
	///
	/// 读不回来的话，第二次上传会带着 0 去撞，被判成冲突 —— 而那份「更新的存档」
	/// 正是他自己刚存的。
	/// </summary>
	[Fact]
	public async Task 第二次上传带上真实的版本号()
	{
		SignIn();
		FakeHandler handler = new(
			(HttpStatusCode.OK, """{"ok":true,"revision":1,"savedAt":"2026-09-15T07:00:00.000Z"}"""),
			(HttpStatusCode.OK, """{"ok":true,"revision":2,"savedAt":"2026-09-15T08:00:00.000Z"}"""));
		CloudSyncService sync = Build(handler);

		await sync.BackupAsync();
		await sync.BackupAsync();

		using JsonDocument second = JsonDocument.Parse(handler.Bodies[1]);
		Assert.Equal(1, second.RootElement.GetProperty("ifRevision").GetInt32());
	}

	[Fact]
	public async Task 冲突单独报告并带上云端时刻()
	{
		SignIn();
		FakeHandler handler = new((HttpStatusCode.Conflict,
			"""{"error":"revision_conflict","revision":7,"savedAt":"2026-09-15T06:00:00.000Z"}"""));
		CloudSyncService sync = Build(handler);

		CloudSyncResult result = await sync.BackupAsync();

		Assert.False(result.Ok);
		Assert.True(result.Conflict, "冲突要能被调用方分辨出来，否则它只能当成普通失败去重试");
		Assert.Equal("2026-09-15T06:00:00.000Z", result.RemoteSavedAt);
	}

	/// <summary>冲突之后本机记的版本号不能被改掉 —— 改了下次就会变成无条件覆盖。</summary>
	[Fact]
	public async Task 冲突不会改动本机记的版本号()
	{
		SignIn();
		FakeHandler handler = new(
			(HttpStatusCode.OK, """{"ok":true,"revision":1}"""),
			(HttpStatusCode.Conflict, """{"error":"revision_conflict","revision":9}"""),
			(HttpStatusCode.OK, """{"ok":true,"revision":2}"""));
		CloudSyncService sync = Build(handler);

		await sync.BackupAsync();
		await sync.BackupAsync();
		await sync.BackupAsync();

		using JsonDocument third = JsonDocument.Parse(handler.Bodies[2]);
		Assert.Equal(1, third.RootElement.GetProperty("ifRevision").GetInt32());
	}

	/// <summary>用户明确选了「以本机为准」时才不带版本号。这条路必须存在，也必须是显式的。</summary>
	[Fact]
	public async Task 覆盖模式不带版本号()
	{
		SignIn();
		FakeHandler handler = new((HttpStatusCode.OK, """{"ok":true,"revision":9}"""));
		CloudSyncService sync = Build(handler);

		await sync.BackupAsync(overwrite: true);

		using JsonDocument sent = JsonDocument.Parse(handler.Bodies[0]);
		Assert.False(sent.RootElement.TryGetProperty("ifRevision", out _));
	}

	// ── 恢复 ────────────────────────────────────────────────────────────────

	[Theory]
	[InlineData("atom", true)]
	[InlineData("reminder", true)]
	[InlineData("preference", true)]
	[InlineData("revision", true)]
	[InlineData("commit", true)]
	[InlineData("preference", false)]
	public async Task 恢复写入失败时整份回滚且重试只提交一次(string fault, bool includeMemory)
	{
		SignIn();
		CloudSyncService.WriteRevision(_config, _session.Current!.Email, 5);
		_config.Set("language", new ConfigValue.Text("zh-CN"));
		List<int> queuedAtRevision = [];
		using MemoryTransferService transfer = new(_memoryStore,
			queueEmbedding: _ => queuedAtRevision.Add(CloudSyncService.KnownRevisionOf(_config)));
		CloudSaveDocument document = new()
		{
			Format = CloudSaveDocument.FormatName,
			Config = new Dictionary<string, string> { ["language"] = "en-US", ["audio_volume"] = "0.6" },
			Memories = includeMemory ? new MemoryTransferDocument
			{
				Format = MemoryTransferService.Format,
				Memories = [new MemoryTransferItem { Content = "合成测试记忆" }],
			} : null,
			Reminders =
			[
				new CloudReminder { Id = "first", Content = "合成提醒一", TriggerAt = 4_000_000_000_000 },
				new CloudReminder { Id = "second", Content = "合成提醒二", TriggerAt = 4_000_000_000_001 },
			],
		};
		string response = JsonSerializer.Serialize(new { present = true, revision = 8, document });
		using HttpClient http = new(new FakeHandler((HttpStatusCode.OK, response)));
		CloudSyncService sync = new(new NoriCloudClient(http, "https://example.test"), _session,
			new CloudSaveService(_config, transfer, _reminders), _config);

		InstallRestoreFault(fault);

		CloudSyncResult failed = await sync.RestoreAsync();

		Assert.False(failed.Ok);
		Assert.Contains("写入失败", failed.Message);
		Assert.DoesNotContain("test_", failed.Message);
		Assert.Equal(0, _memoryStore.GetOverview().Total);
		Assert.Empty(_memoryStore.GetAtoms());
		Assert.Empty(_memoryStore.SearchKeyword("合成测试记忆"));
		Assert.Empty(_memoryStore.SearchAtomKeyword("合成测试记忆"));
		Assert.Empty(_reminders.List());
		Assert.Equal("zh-CN", _config.RawValue("language"));
		Assert.Null(_config.Get("audio_volume"));
		Assert.Equal(5, CloudSyncService.KnownRevisionOf(_config));
		Assert.Empty(queuedAtRevision);

		_database.Locked(connection =>
		{
			using var command = connection.CreateCommand();
			command.CommandText = "DROP TRIGGER fail_restore";
			command.ExecuteNonQuery();
		});
		CloudSyncResult retry = await sync.RestoreAsync();
		Assert.True(retry.Ok);
		Assert.Contains("偏好 2 项", retry.Message);
		Assert.True((await sync.RestoreAsync()).Ok);
		Assert.Equal(includeMemory ? 1 : 0, _memoryStore.GetOverview().Total);
		Assert.Equal(includeMemory ? 1 : 0, _memoryStore.GetOverview().Atoms);
		Assert.Equal(2, _reminders.List().Count);
		Assert.Equal("en-US", _config.RawValue("language"));
		Assert.Equal("0.6", _config.RawValue("audio_volume"));
		Assert.Equal(8, CloudSyncService.KnownRevisionOf(_config));
		if (includeMemory) Assert.Equal(8, Assert.Single(queuedAtRevision));
		else Assert.Empty(queuedAtRevision);
	}

	private void InstallRestoreFault(string fault)
	{
		_database.Locked(connection =>
		{
			using var command = connection.CreateCommand();
			command.CommandText = fault switch
			{
				"atom" => "CREATE TEMP TRIGGER fail_restore BEFORE INSERT ON memory_atoms BEGIN SELECT RAISE(ABORT, 'test_atom'); END",
				"reminder" => "CREATE TEMP TRIGGER fail_restore BEFORE INSERT ON reminders WHEN NEW.id = 'second' BEGIN SELECT RAISE(ABORT, 'test_reminder'); END",
				"preference" => "CREATE TEMP TRIGGER fail_restore BEFORE INSERT ON config WHEN NEW.key = 'audio_volume' BEGIN SELECT RAISE(ABORT, 'test_config'); END",
				"revision" => "CREATE TEMP TRIGGER fail_restore BEFORE INSERT ON config WHEN NEW.key = 'cloud_save_revision' BEGIN SELECT RAISE(ABORT, 'test_revision'); END",
				// 延迟外键使每条写入都成功，直到提交时才失败。
				"commit" => """
					CREATE TEMP TABLE test_parent (id INTEGER PRIMARY KEY);
					CREATE TEMP TABLE test_child (id INTEGER REFERENCES test_parent(id) DEFERRABLE INITIALLY DEFERRED);
					CREATE TEMP TRIGGER fail_restore AFTER UPDATE ON config WHEN NEW.key = 'cloud_save_revision'
					BEGIN INSERT INTO test_child VALUES (1); END
					""",
				_ => throw new ArgumentOutOfRangeException(nameof(fault)),
			};
			command.ExecuteNonQuery();
		});
	}

	[Fact]
	public async Task 云端没有存档时明说()
	{
		SignIn();
		FakeHandler handler = new((HttpStatusCode.OK, """{"ok":true,"present":false}"""));
		CloudSyncService sync = Build(handler);

		CloudSyncResult result = await sync.RestoreAsync();

		Assert.False(result.Ok);
		Assert.Contains("还没有", result.Message, StringComparison.Ordinal);
	}

	[Fact]
	public async Task 无效的云端版本号不会覆盖已知版本或本机偏好()
	{
		SignIn();
		_config.Set("language", new ConfigValue.Text("zh-CN"));
		FakeHandler handler = new(
			(HttpStatusCode.OK, """{"revision":5}"""),
			(HttpStatusCode.OK, """{"ok":true}"""),
			(HttpStatusCode.OK, """{"present":true,"revision":"invalid","document":{"format":"nori-cloud-v1","config":{"language":"en-US"}}}"""));
		CloudSyncService sync = Build(handler);

		Assert.True((await sync.BackupAsync()).Ok);
		Assert.False((await sync.BackupAsync()).Ok);
		Assert.Equal(5, CloudSyncService.KnownRevisionOf(_config));
		Assert.False((await sync.RestoreAsync()).Ok);
		Assert.Equal(5, CloudSyncService.KnownRevisionOf(_config));
		Assert.Equal("zh-CN", _config.GetStringOr("language", ""));
	}

	[Fact]
	public async Task 下载按存档实际字节数拒绝超限且不改动偏好或版本号()
	{
		SignIn();
		_config.Set("language", new ConfigValue.Text("zh-CN"));
		string response = JsonSerializer.Serialize(new
		{
			present = true,
			revision = 2,
			bytes = 1,
			document = new
			{
				format = CloudSaveDocument.FormatName,
				config = new { language = "en-US" },
				extra = new string('a', CloudSaveService.MaxBytes),
			},
		});
		CloudSyncService sync = Build(new FakeHandler((HttpStatusCode.OK, response)));

		CloudSyncResult result = await sync.RestoreAsync();

		Assert.False(result.Ok);
		Assert.Contains("上限", result.Message);
		Assert.Equal("zh-CN", _config.GetStringOr("language", ""));
		Assert.Equal(0, CloudSyncService.KnownRevisionOf(_config));
	}

	[Theory]
	[InlineData("""{"format":"nori-memory-v1"}""")]
	[InlineData("""{"format":"unknown","memories":[]}""")]
	[InlineData("""{"format":"nori-memory-v1","memories":[{"content":"测试","importance":1e999}]}""")]
	[InlineData("""{"format":"nori-memory-v1","memories":[{"content":"测试","unknown":1}]}""")]
	[InlineData("""{"format":"nori-memory-v1","memories":[{"content":"第一份","content":"第二份"}]}""")]
	public async Task 异常嵌套记忆不会覆盖偏好或推进版本(string memories)
	{
		SignIn();
		CloudSyncService.WriteRevision(_config, _session.Current!.Email, 5);
		_config.Set("language", new ConfigValue.Text("zh-CN"));
		string body = $$$"""
			{"present":true,"revision":8,"document":{"format":"nori-cloud-v1",
			"config":{"language":"en-US"},"memories":{{{memories}}},"reminders":[]}}
			""";
		CloudSyncResult result = await Build(new FakeHandler((HttpStatusCode.OK, body))).RestoreAsync();

		Assert.False(result.Ok);
		Assert.NotEmpty(result.Message);
		Assert.Equal("zh-CN", _config.RawValue("language"));
		Assert.Equal(5, CloudSyncService.KnownRevisionOf(_config));
		Assert.Empty(_memoryStore.GetAll());
	}

	[Theory]
	[InlineData("""{"ok":false,"error":"write_failed"}""")]
	[InlineData("""{"error":"write_failed"}""")]
	[InlineData("{}")]
	[InlineData("[]")]
	[InlineData("")]
	public async Task 删除响应未确认成功时保留本机版本(string body)
	{
		SignIn();
		CloudSyncService.WriteRevision(_config, _session.Current!.Email, 5);
		CloudSyncResult result = await Build(new FakeHandler((HttpStatusCode.OK, body))).ForgetAsync();
		Assert.False(result.Ok);
		Assert.Equal(5, CloudSyncService.KnownRevisionOf(_config));
	}

	[Fact]
	public async Task 恢复把范围内的配置写回本机()
	{
		SignIn();
		string document = """{"format":"nori-cloud-v1","saved_at":"2026-09-15T07:00:00.000Z","config":{"language":"en-US"},"reminders":[]}""";
		FakeHandler handler = new((HttpStatusCode.OK,
			$$"""{"ok":true,"present":true,"revision":4,"savedAt":"2026-09-15T07:00:00.000Z","document":{{document}}}"""));
		CloudSyncService sync = Build(handler);

		CloudSyncResult result = await sync.RestoreAsync();

		Assert.True(result.Ok);
		Assert.Equal("en-US", _config.GetStringOr("language", ""));
	}

	/// <summary>
	/// 恢复之后本机这份就等同于云端那一版，版本号要跟上。
	///
	/// 不跟的话，恢复完紧接着上传会拿旧号去撞，得到一个假的冲突。
	/// </summary>
	[Fact]
	public async Task 恢复之后版本号跟上云端()
	{
		SignIn();
		string document = """{"format":"nori-cloud-v1","config":{},"reminders":[]}""";
		FakeHandler handler = new(
			(HttpStatusCode.OK, $$"""{"ok":true,"present":true,"revision":4,"document":{{document}}}"""),
			(HttpStatusCode.OK, """{"ok":true,"revision":5}"""));
		CloudSyncService sync = Build(handler);

		await sync.RestoreAsync();
		await sync.BackupAsync();

		using JsonDocument sent = JsonDocument.Parse(handler.Bodies[1]);
		Assert.Equal(4, sent.RootElement.GetProperty("ifRevision").GetInt32());
	}

	/// <summary>服务端说有、拿回来却解析不了时，要说清楚唯一的出路是覆盖。</summary>
	[Fact]
	public async Task 云端存档解析不了时给出出路()
	{
		SignIn();
		FakeHandler handler = new((HttpStatusCode.OK,
			"""{"ok":true,"present":true,"revision":4,"document":"这不是一个对象"}"""));
		CloudSyncService sync = Build(handler);

		CloudSyncResult result = await sync.RestoreAsync();

		Assert.False(result.Ok);
		Assert.Contains("覆盖", result.Message, StringComparison.Ordinal);
	}

	// ── 状态 ────────────────────────────────────────────────────────────────

	[Fact]
	public async Task 查状态只要元信息()
	{
		SignIn();
		FakeHandler handler = new((HttpStatusCode.OK,
			"""{"ok":true,"present":true,"revision":3,"savedAt":"2026-09-15T07:00:00.000Z","appVersion":"1.2.3","bytes":2048}"""));
		CloudSyncService sync = Build(handler);

		CloudSyncStatus status = await sync.StatusAsync();

		Assert.True(status.Ok);
		Assert.True(status.Present);
		Assert.Equal(3, status.Revision);
		Assert.Equal("1.2.3", status.AppVersion);
		Assert.Equal(2048, status.Bytes);
		// 为一行界面文字拉一份 4MB 的文档在移动网络下会很慢。
		Assert.Contains("meta=1", handler.Targets[0], StringComparison.Ordinal);
	}

	// ── 删除 ────────────────────────────────────────────────────────────────

	[Fact]
	public async Task 删除云端后版本号清零()
	{
		SignIn();
		FakeHandler handler = new(
			(HttpStatusCode.OK, """{"ok":true,"revision":1}"""),
			(HttpStatusCode.OK, """{"ok":true,"removed":true}"""),
			(HttpStatusCode.OK, """{"ok":true,"revision":1}"""));
		CloudSyncService sync = Build(handler);

		await sync.BackupAsync();
		CloudSyncResult gone = await sync.ForgetAsync();
		await sync.BackupAsync();

		Assert.True(gone.Ok);
		// 不清零的话，下一次上传会带着一个云端已经不存在的版本号，被判成冲突。
		using JsonDocument again = JsonDocument.Parse(handler.Bodies[2]);
		Assert.Equal(0, again.RootElement.GetProperty("ifRevision").GetInt32());
	}

	[Fact]
	public async Task 删除要带明确的确认字段()
	{
		SignIn();
		FakeHandler handler = new((HttpStatusCode.OK, """{"ok":true}"""));
		CloudSyncService sync = Build(handler);

		await sync.ForgetAsync();

		using JsonDocument sent = JsonDocument.Parse(handler.Bodies[0]);
		Assert.Equal("delete", sent.RootElement.GetProperty("action").GetString());
		Assert.Equal("DELETE", sent.RootElement.GetProperty("confirm").GetString());
	}

	// ── 服务端错误 ──────────────────────────────────────────────────────────

	[Fact]
	public async Task 会话过期时给出可操作的说明()
	{
		SignIn();
		FakeHandler handler = new((HttpStatusCode.Unauthorized, """{"error":"not_signed_in"}"""));
		CloudSyncService sync = Build(handler);

		CloudSyncResult result = await sync.BackupAsync();

		Assert.False(result.Ok);
		Assert.Contains("重新登录", result.Message, StringComparison.Ordinal);
	}

	[Fact]
	public async Task 服务端未启用同步时明说()
	{
		SignIn();
		FakeHandler handler = new((HttpStatusCode.ServiceUnavailable, """{"error":"not_configured"}"""));
		CloudSyncService sync = Build(handler);

		Assert.Contains("未启用", (await sync.StatusAsync()).Error, StringComparison.Ordinal);
	}

	/// <summary>超限要说清楚超了多少，否则用户不知道该删掉多少东西。</summary>
	[Fact]
	public async Task 服务端超限提示带上数值()
	{
		SignIn();
		FakeHandler handler = new((HttpStatusCode.RequestEntityTooLarge,
			"""{"error":"too_large","bytes":5242880,"limit":4194304}"""));
		CloudSyncService sync = Build(handler);

		CloudSyncResult result = await sync.BackupAsync();

		Assert.Contains("5120 KB", result.Message, StringComparison.Ordinal);
		Assert.Contains("4096 KB", result.Message, StringComparison.Ordinal);
	}

	// ── 会话过期 ────────────────────────────────────────────────────────────

	/// <summary>
	/// 服务端说令牌不作数了，本机那份登录记录要跟着清掉。
	///
	/// 守的是一处实际存在过的缺陷：错误码在 <c>Describe()</c> 那一层就被翻成人话，调用方
	/// 只拿到一句「登录已过期，请重新登录」，本机会话原样留着。症状是托盘与设置页一直
	/// 显示已登录、同步按钮一直可点，而每一次都失败在同一句话上。
	/// </summary>
	[Theory]
	[InlineData("status")]
	[InlineData("backup")]
	[InlineData("restore")]
	[InlineData("forget")]
	public async Task 令牌失效时清掉本机登录态(string action)
	{
		SignIn();
		CloudSyncService sync = Build(new FakeHandler((HttpStatusCode.Unauthorized, """{"error":"not_signed_in"}""")));

		string message = action switch
		{
			"status" => (await sync.StatusAsync()).Error,
			"backup" => (await sync.BackupAsync()).Message,
			"restore" => (await sync.RestoreAsync()).Message,
			_ => (await sync.ForgetAsync()).Message,
		};

		Assert.Contains("登录已过期", message, StringComparison.Ordinal);
		Assert.False(_session.IsSignedIn);
	}

	/// <summary>
	/// 别的失败不能把人登出。
	///
	/// 维护中、写入失败都是暂时的。把它们也当成过期的话，服务端抖一下用户就得重新登录，
	/// 而他的令牌其实一直有效。
	/// </summary>
	[Theory]
	[InlineData(HttpStatusCode.ServiceUnavailable, """{"error":"maintenance"}""")]
	[InlineData(HttpStatusCode.InternalServerError, """{"error":"write_failed"}""")]
	public async Task 其它失败不清登录态(HttpStatusCode status, string body)
	{
		SignIn();
		CloudSyncService sync = Build(new FakeHandler((status, body)));

		await sync.BackupAsync();

		Assert.True(_session.IsSignedIn);
	}

	/// <summary>过期清掉会话之后，这一轮返回的状态里也要说未登录 —— 否则界面刷完还是已登录。</summary>
	[Fact]
	public async Task 过期时返回的状态也是未登录()
	{
		SignIn();
		CloudSyncService sync = Build(new FakeHandler((HttpStatusCode.Unauthorized, """{"error":"not_signed_in"}""")));

		CloudSyncStatus status = await sync.StatusAsync();

		Assert.False(status.SignedIn);
		Assert.False(_session.IsSignedIn);
	}

	private void SignInAs(string email) => _session.Save(new CloudAccount
	{
		Email = email,
		Token = "TEST_ONLY_TOKEN_" + email,
		ExpiresAt = "2027-01-01T00:00:00.000Z",
	}, SignInMethod.Code);

	/// <summary>A 退出、B 登录：B 的备份必须带 0 号版本，不能沿用 A 的 7。</summary>
	[Fact]
	public async Task 退出后换账户备份不沿用旧版本号()
	{
		SignInAs("a@b.com");
		CloudSyncService.WriteRevision(_config, "a@b.com", 7);
		_session.Clear();
		SignInAs("c@d.com");
		FakeHandler handler = new((HttpStatusCode.OK, """{"ok":true,"revision":1}"""));
		CloudSyncService sync = Build(handler);

		Assert.Equal(0, CloudSyncService.KnownRevisionOf(_config));
		await sync.BackupAsync();

		using JsonDocument sent = JsonDocument.Parse(handler.Bodies[0]);
		Assert.Equal(0, sent.RootElement.GetProperty("ifRevision").GetInt32());
	}

	/// <summary>会话过期（服务端 401）清掉登录态之后换账户登录，同样读不到旧版本号。</summary>
	[Fact]
	public async Task 会话过期后换账户读不到旧版本号()
	{
		SignInAs("a@b.com");
		CloudSyncService.WriteRevision(_config, "a@b.com", 7);
		await Build(new FakeHandler((HttpStatusCode.Unauthorized, """{"error":"not_signed_in"}"""))).BackupAsync();
		Assert.False(_session.IsSignedIn);

		SignInAs("c@d.com");

		Assert.Equal(0, CloudSyncService.KnownRevisionOf(_config));
	}

	[Theory]
	[InlineData("backup")]
	[InlineData("restore")]
	[InlineData("forget")]
	[InlineData("expired")]
	public async Task 请求返回前切换账户时旧响应不能修改新会话和本机存档(string action)
	{
		SignInAs("first@example.test");
		CloudSyncService.WriteRevision(_config, "first@example.test", 5);
		_config.Set("language", new ConfigValue.Text("zh-CN"));
		using HttpClient http = new(new TestSupport.HttpTestHandler(_ =>
		{
			SignInAs("second@example.test");
			CloudSyncService.WriteRevision(_config, "second@example.test", 17);
			return action == "expired"
				? new HttpResponseMessage(HttpStatusCode.Unauthorized)
				{
					Content = new StringContent("""{"error":"not_signed_in"}"""),
				}
				: new HttpResponseMessage(HttpStatusCode.OK)
				{
					Content = new StringContent("""
						{"ok":true,"present":true,"revision":6,"removed":true,
						"document":{"format":"nori-cloud-v1","config":{"language":"en-US"},"reminders":[]}}
						"""),
				};
		}));
		CloudSyncService sync = new(new NoriCloudClient(http, "https://example.test"), _session, _saves, _config);
		bool ok = action switch
		{
			"backup" => (await sync.BackupAsync()).Ok,
			"restore" => (await sync.RestoreAsync()).Ok,
			"forget" => (await sync.ForgetAsync()).Ok,
			_ => (await sync.StatusAsync()).Ok,
		};

		Assert.Equal("second@example.test", _session.Current?.Email);
		Assert.Equal(17, CloudSyncService.KnownRevisionOf(_config));
		Assert.Equal("zh-CN", _config.RawValue("language"));
		Assert.False(ok);
	}

	// ── 客户端遵循的协议值 ──────────────────────────────────────────────────

	/// <summary>固定客户端存档大小上限；此处不执行服务端代码。</summary>
	[Fact]
	public void 客户端存档上限为四MiB()
	{
		Assert.Equal(4 * 1024 * 1024, CloudSaveService.MaxBytes);
	}

	/// <summary>保留线上存档使用的格式标识。</summary>
	[Fact]
	public void 客户端沿用云存档v1格式标识()
	{
		Assert.Equal("nori-cloud-v1", CloudSaveDocument.FormatName);
	}
}
