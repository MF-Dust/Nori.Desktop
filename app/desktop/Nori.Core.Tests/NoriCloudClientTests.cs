using System.Net;
using System.Text;
using System.Text.Json;
using Nori.Core.Cloud;
using Nori.Core.Network;
using Nori.Core.Tests.TestSupport;

namespace Nori.Core.Tests;

/// <summary>
/// 认证客户端。
///
/// 这一族测的是**协议契约与错误文案**，不是网络。服务端对每种失败回的是 <c>bad_code</c>
/// 这类机器码，把它原样显示等于什么都没说；而同意与停用两条分支是「登录压根走不完」的
/// 两个最常见原因 —— 它们如果被当成普通失败吞掉，用户看到的是一个反复失败、没有下一步
/// 的按钮。
/// </summary>
public sealed class NoriCloudClientTests
{
	/// <summary>按序回放预设响应，并留下收到的请求供断言。</summary>
	private sealed class FakeHandler(params (HttpStatusCode Status, string Body)[] replies) : HttpMessageHandler
	{
		private int _index;

		public List<string> Bodies { get; } = [];
		public List<HttpRequestMessage> Requests { get; } = [];

		protected override async Task<HttpResponseMessage> SendAsync(
			HttpRequestMessage request, CancellationToken cancellationToken)
		{
			Requests.Add(request);
			Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
			(HttpStatusCode status, string body) = replies[Math.Min(_index++, replies.Length - 1)];
			return new HttpResponseMessage(status)
			{
				Content = new StringContent(body, Encoding.UTF8, "application/json"),
			};
		}
	}

	private sealed class ThrowingHandler : HttpMessageHandler
	{
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel) =>
			throw new HttpRequestException("网络不可用");
	}

	private static NoriCloudClient Client(HttpMessageHandler handler) =>
		new(new HttpClient(handler), "https://example.test");

	private const string LegalJson =
		"""[{"key":"tos","title":"服务条款","version":"1.1","sha256":"aaa"},{"key":"cloud-privacy","title":"隐私政策","version":"1.1","sha256":"bbb"}]""";

	[Fact]
	public async Task 禁用网络时所有云端请求均被拦截且退出不发HTTP()
	{
		FakeHandler handler = new((HttpStatusCode.OK, "{}"));
		using HttpClient http = new(handler);
		NoriCloudClient client = new(http, "https://example.test", networkEnabled: () => false);
		Func<Task>[] requests =
		[
			() => client.SendCodeAsync("a@b.com"),
			() => client.VerifyCodeAsync("a@b.com", "123456"),
			() => client.SignInWithPasswordAsync("a@b.com", "TEST_ONLY_PASSWORD"),
			() => client.FetchSaveAsync("TEST_ONLY_TOKEN"),
			() => client.FetchSaveAsync("TEST_ONLY_TOKEN", metaOnly: true),
			() => client.UploadSaveAsync("TEST_ONLY_TOKEN", "{}", 0),
			() => client.DeleteSaveAsync("TEST_ONLY_TOKEN"),
		];
		foreach (Func<Task> request in requests)
		{
			InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(request);
			Assert.Contains("安全模式", error.Message, StringComparison.Ordinal);
		}
		await client.SignOutAsync("TEST_ONLY_TOKEN");
		Assert.Empty(handler.Requests);
	}

	[Fact]
	public async Task 没有声明长度的超限元信息也会中断读取()
	{
		using StringContent body = new(JsonSerializer.Serialize(new { present = true, extra = new string('x', 80 * 1024) }));
		body.Headers.ContentLength = null;
		Assert.Null(body.Headers.ContentLength);
		using HttpTestHandler handler = new(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = body });
		CloudSaveSnapshot snapshot = await Client(handler).FetchSaveAsync("TEST_ONLY_TOKEN", metaOnly: true);
		Assert.False(snapshot.Ok);
		Assert.Contains("上限", snapshot.Error);
	}

	[Fact]
	public async Task 文档恰好四MiB时外层元信息不占用文档限额()
	{
		const string empty = """{"format":"nori-cloud-v1","extra":""}""";
		string document = empty.Insert(empty.Length - 2, new string('x', CloudSaveService.MaxBytes - empty.Length));
		FakeHandler handler = new((HttpStatusCode.OK, $$"""{"present":true,"revision":1,"document":{{document}}}"""));

		CloudSaveSnapshot snapshot = await Client(handler).FetchSaveAsync("TEST_ONLY_TOKEN");

		Assert.True(snapshot.Ok);
		Assert.Equal(CloudSaveDocument.FormatName, snapshot.Document?.Format);
	}

	[Fact]
	public async Task 云存档元信息请求不返回附带的存档正文()
	{
		FakeHandler handler = new((HttpStatusCode.OK,
			"""{"present":true,"revision":3,"document":{"format":"nori-cloud-v1","config":{"language":"zh-CN"}}}"""));
		CloudSaveSnapshot snapshot = await Client(handler).FetchSaveAsync("TEST_ONLY_TOKEN", metaOnly: true);

		Assert.True(snapshot.Ok);
		Assert.True(snapshot.Present);
		Assert.Equal(3, snapshot.Revision);
		Assert.Null(snapshot.Document);
	}

	[Theory]
	[InlineData("")]
	[InlineData("[]")]
	[InlineData("非 JSON")]
	[InlineData("""{"present":"yes"}""")]
	[InlineData("""{"present":true,"revision":1,"savedAt":"\uD800"}""")]
	[InlineData("""{"present":true,"revision":1,"revision":2}""")]
	public async Task 云存档格式异常时明确报告请求失败(string body)
	{
		FakeHandler handler = new((HttpStatusCode.OK, body));
		CloudSaveSnapshot snapshot = await Client(handler).FetchSaveAsync("TEST_ONLY_TOKEN");

		Assert.False(snapshot.Ok);
		Assert.Null(snapshot.Document);
	}

	// 记录底层实际消耗量，防止 HttpClient 在应用检查限额前已缓冲整个响应。
	private sealed class MeasuredStream(byte[] data) : MemoryStream(data)
	{
		public long Consumed { get; private set; }

		protected override void Dispose(bool disposing)
		{
			if (CanRead) Consumed = Position;
			base.Dispose(disposing);
		}
	}

	[Theory]
	[InlineData("verify", true)]
	[InlineData("verify", false)]
	[InlineData("code", false)]
	[InlineData("upload", false)]
	[InlineData("delete", false)]
	[InlineData("error", false)]
	[InlineData("sign-out", false)]
	public async Task 普通云响应按实际读取量限流且退出不读取正文(string operation, bool declared)
	{
		const int limit = (int)UrlAccessPolicy.MaxResponseBytes;
		using MeasuredStream stream = new(Encoding.UTF8.GetBytes("""{"ok":true,"revision":3}""".PadRight(limit + 4096)));
		using StreamContent content = new(stream);
		if (!declared) content.Headers.ContentLength = null;
		HttpStatusCode status = operation == "error" ? HttpStatusCode.BadGateway : HttpStatusCode.OK;
		using HttpClient http = new(new HttpTestHandler(_ => new HttpResponseMessage(status) { Content = content }));
		NoriCloudClient client = new(http, "https://example.test");
		if (operation == "sign-out")
		{
			await client.SignOutAsync("TEST_ONLY_TOKEN");
			Assert.Equal(0, stream.Consumed);
			return;
		}

		string error = operation switch
		{
			"code" => (await client.SendCodeAsync("test@example.test")).Error,
			"upload" => (await client.UploadSaveAsync("TEST_ONLY_TOKEN", "{}", 0)).Error,
			"delete" => (await client.DeleteSaveAsync("TEST_ONLY_TOKEN")).Error,
			"error" => (await client.FetchSaveAsync("TEST_ONLY_TOKEN")).Error,
			_ => (await client.VerifyCodeAsync("test@example.test", "123456")).Error,
		};
		Assert.Equal(declared ? 0 : limit + 1, stream.Consumed);
		Assert.Contains("上限", error);
	}

	[Fact]
	public async Task 普通云响应恰好达到上限仍可解析()
	{
		string body = """{"ok":true,"revision":3}""".PadRight((int)UrlAccessPolicy.MaxResponseBytes);
		CloudSaveUploadResult result = await Client(new FakeHandler((HttpStatusCode.OK, body)))
			.UploadSaveAsync("TEST_ONLY_TOKEN", "{}", 0);
		Assert.True(result.Ok);
		Assert.Equal(3, result.Revision);
	}

	[Theory]
	[InlineData("")]
	[InlineData("[]")]
	[InlineData("<html>错误</html>")]
	[InlineData("""{"ok":false,"error":"write_failed"}""")]
	[InlineData("""{"error":"write_failed"}""")]
	public async Task 发码和删除收到异常成功响应时明确报告失败(string body)
	{
		NoriCloudClient client = Client(new FakeHandler((HttpStatusCode.OK, body)));
		CloudAuthResult sent = await client.SendCodeAsync("test@example.test");
		Assert.False(sent.CodeSent);
		Assert.NotEmpty(sent.Error);
		CloudSaveUploadResult removed = await client.DeleteSaveAsync("TEST_ONLY_TOKEN");
		Assert.False(removed.Ok);
		Assert.NotEmpty(removed.Error);
	}

	[Fact]
	public async Task 认证响应超过上限时不会抛出或无界缓冲()
	{
		string body = "{\"ok\":true,\"padding\":\""
			+ new string('x', (int)UrlAccessPolicy.MaxResponseBytes) + "\"}";
		FakeHandler handler = new((HttpStatusCode.OK, body));

		CloudAuthResult result = await Client(handler).VerifyCodeAsync("a@b.com", "123456");

		Assert.False(result.Ok);
		Assert.NotEmpty(result.Error);
	}

	private sealed class WaitingStream : MemoryStream
	{
		public bool Started { get; private set; }

		public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
		{
			Started = true;
			await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
			return 0;
		}
	}

	[Fact]
	public async Task 收到响应头后读取正文仍受请求超时限制()
	{
		using WaitingStream stream = new();
		using HttpClient http = new(new HttpTestHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
		{
			Content = new StreamContent(stream),
		})) { Timeout = TimeSpan.FromMilliseconds(250) };
		NoriCloudClient client = new(http, "https://example.test");
		CloudSaveUploadResult result = await client.DeleteSaveAsync("TEST_ONLY_TOKEN").WaitAsync(TimeSpan.FromSeconds(5));
		Assert.True(stream.Started);
		Assert.False(result.Ok);
		Assert.Contains("无响应", result.Error);
	}

	[Fact]
	public async Task 网络开关在每次请求时检查()
	{
		FakeHandler handler = new((HttpStatusCode.OK, "{}"));
		using HttpClient http = new(handler);
		bool enabled = true;
		NoriCloudClient client = new(http, "https://example.test", networkEnabled: () => enabled);
		Assert.True((await client.SendCodeAsync("a@b.com")).CodeSent);
		enabled = false;
		await Assert.ThrowsAsync<InvalidOperationException>(() => client.SendCodeAsync("a@b.com"));
		Assert.Single(handler.Requests);
	}

	// ── 发码 ───────────────────────────────────────────────────────────────

	[Fact]
	public async Task 发码成功()
	{
		FakeHandler handler = new((HttpStatusCode.OK, $$"""{"ok":true,"legal":{{LegalJson}},"expiresIn":2700}"""));
		CloudAuthResult result = await Client(handler).SendCodeAsync("a@b.com");

		Assert.True(result.CodeSent);
		Assert.Empty(result.Error);
		Assert.Equal(2, result.Legal.Count);
		Assert.Equal("服务条款", result.Legal[0].Title);
		Assert.Equal("aaa", result.Legal[0].Sha256);
	}

	[Fact]
	public async Task 发码时邮箱不合法()
	{
		FakeHandler handler = new((HttpStatusCode.BadRequest, """{"error":"bad_email"}"""));
		CloudAuthResult result = await Client(handler).SendCodeAsync("nope");

		Assert.False(result.CodeSent);
		Assert.Equal("邮箱地址格式不正确", result.Error);
	}

	/// <summary>限流要说清楚多久之后能再试，否则用户只能反复点同一个按钮。</summary>
	[Fact]
	public async Task 限流带上可重试时间()
	{
		FakeHandler handler = new((HttpStatusCode.TooManyRequests, """{"error":"too_many_requests","retryAfter":600}"""));
		CloudAuthResult result = await Client(handler).SendCodeAsync("a@b.com");

		Assert.Contains("10 分钟", result.Error, StringComparison.Ordinal);
	}

	// ── 验码 ───────────────────────────────────────────────────────────────

	[Fact]
	public async Task 验码成功后带回账户与令牌()
	{
		FakeHandler handler = new((HttpStatusCode.OK, """{"ok":true,"user":{"email":"a@b.com","name":"甲"},"session":{"token":"TEST_ONLY_TOKEN","expiresAt":"2027-01-01T00:00:00.000Z"}}"""));
		CloudAuthResult result = await Client(handler).VerifyCodeAsync("a@b.com", "123456");

		Assert.True(result.Ok);
		Assert.NotNull(result.Account);
		Assert.Equal("a@b.com", result.Account.Email);
		Assert.Equal("甲", result.Account.Name);
		Assert.Equal("TEST_ONLY_TOKEN", result.Account.Token);
		Assert.Equal("2027-01-01T00:00:00.000Z", result.Account.ExpiresAt);
	}

	/// <summary>
	/// 200 但没有令牌，必须当失败。
	///
	/// 放过去的话会存下一份没有令牌的登录态：之后每个请求都 401，而界面显示「已登录」。
	/// </summary>
	[Fact]
	public async Task 成功响应缺令牌时判为失败()
	{
		FakeHandler handler = new((HttpStatusCode.OK, """{"ok":true,"user":{"email":"a@b.com"}}"""));
		CloudAuthResult result = await Client(handler).VerifyCodeAsync("a@b.com", "123456");

		Assert.False(result.Ok);
		Assert.NotEmpty(result.Error);
	}

	[Fact]
	public async Task 验证码错误()
	{
		FakeHandler handler = new((HttpStatusCode.BadRequest, """{"error":"bad_code"}"""));
		CloudAuthResult result = await Client(handler).VerifyCodeAsync("a@b.com", "000000");

		Assert.False(result.Ok);
		Assert.Contains("验证码", result.Error, StringComparison.Ordinal);
	}

	// ── 同意 ───────────────────────────────────────────────────────────────

	[Fact]
	public async Task 缺同意时带回文档清单()
	{
		FakeHandler handler = new((HttpStatusCode.Forbidden, $$"""{"error":"consent_required","legal":{{LegalJson}}}"""));
		CloudAuthResult result = await Client(handler).VerifyCodeAsync("a@b.com", "123456");

		Assert.True(result.ConsentRequired);
		Assert.False(result.Ok);
		Assert.Equal(2, result.Legal.Count);
		Assert.False(result.ConsentIsRenewal);
	}

	/// <summary>
	/// 「没同意过」与「同意的是旧版」要分得开。
	///
	/// 对一个早就注册、只因文档改版被拦下的人说「请先阅读并同意以下条款」，
	/// 他不知道自己为什么又被拦下来。
	/// </summary>
	[Fact]
	public async Task 版本落后标记为重新确认()
	{
		FakeHandler handler = new((HttpStatusCode.Forbidden, $$"""{"error":"consent_stale","renewal":true,"changed":["tos"],"legal":{{LegalJson}}}"""));
		CloudAuthResult result = await Client(handler).VerifyCodeAsync("a@b.com", "123456");

		Assert.True(result.ConsentRequired);
		Assert.True(result.ConsentIsRenewal);
	}

	[Fact]
	public async Task 同意会作为accept字段发出去()
	{
		FakeHandler handler = new((HttpStatusCode.OK, """{"ok":true,"session":{"token":"t"}}"""));
		Dictionary<string, string> accept = new(StringComparer.Ordinal) {["tos"] = "aaa"};
		await Client(handler).VerifyCodeAsync("a@b.com", "123456", accept);

		using JsonDocument sent = JsonDocument.Parse(handler.Bodies[0]);
		Assert.Equal("aaa", sent.RootElement.GetProperty("accept").GetProperty("tos").GetString());
		Assert.Equal("123456", sent.RootElement.GetProperty("code").GetString());
	}

	/// <summary>不带同意时不该凭空多出一个空的 accept —— 服务端对它的判定与「没传」不同。</summary>
	[Fact]
	public async Task 没有同意时不发accept字段()
	{
		FakeHandler handler = new((HttpStatusCode.OK, """{"ok":true,"session":{"token":"t"}}"""));
		await Client(handler).VerifyCodeAsync("a@b.com", "123456");

		using JsonDocument sent = JsonDocument.Parse(handler.Bodies[0]);
		Assert.False(sent.RootElement.TryGetProperty("accept", out _));
	}

	// ── 停用 ───────────────────────────────────────────────────────────────

	[Fact]
	public async Task 账户停用时带回理由与申诉链接()
	{
		FakeHandler handler = new((HttpStatusCode.Forbidden, """{"error":"account_banned","reason":"批量注册","at":"2026-09-14T03:11:02.118Z","appeal":"https://example.test/appeal?t=xyz"}"""));
		CloudAuthResult result = await Client(handler).VerifyCodeAsync("a@b.com", "123456");

		Assert.True(result.Banned);
		Assert.False(result.Ok);
		Assert.Contains("批量注册", result.Error, StringComparison.Ordinal);
		Assert.Equal("https://example.test/appeal?t=xyz", result.AppealUrl);
	}

	[Fact]
	public async Task 停用但未记录理由()
	{
		FakeHandler handler = new((HttpStatusCode.Forbidden, """{"error":"account_banned","reason":"","appeal":"https://example.test/appeal?t=xyz"}"""));
		CloudAuthResult result = await Client(handler).VerifyCodeAsync("a@b.com", "123456");

		Assert.True(result.Banned);
		Assert.NotEmpty(result.Error);
	}

	// ── 密码 ───────────────────────────────────────────────────────────────

	/// <summary>
	/// 服务端把「没这个账户」「没设过密码」「密码不对」合成同一个回应。
	///
	/// 客户端的文案不能把它们再拆开 —— 那等于把服务端为防账号枚举付的代价退回去。
	/// </summary>
	[Fact]
	public async Task 密码错误的文案不区分账户是否存在()
	{
		FakeHandler handler = new((HttpStatusCode.BadRequest, """{"error":"bad_credentials"}"""));
		CloudAuthResult result = await Client(handler).SignInWithPasswordAsync("a@b.com", "xxxxxxxxxxxx");

		Assert.Equal("邮箱或密码不正确", result.Error);
	}

	// ── 异常路径 ───────────────────────────────────────────────────────────

	/// <summary>服务端出错时 nginx 会回一张 HTML 错误页。解析不了不能变成崩溃。</summary>
	[Fact]
	public async Task 非JSON响应不会抛异常()
	{
		FakeHandler handler = new((HttpStatusCode.BadGateway, "<html><body>502 Bad Gateway</body></html>"));
		CloudAuthResult result = await Client(handler).VerifyCodeAsync("a@b.com", "123456");

		Assert.False(result.Ok);
		Assert.Contains("502", result.Error, StringComparison.Ordinal);
	}

	/// <summary>服务端新增了这里还没跟上的错误码。带上原始码 —— 「未知错误」没法报障。</summary>
	[Fact]
	public async Task 未知错误码保留原文()
	{
		FakeHandler handler = new((HttpStatusCode.BadRequest, """{"error":"some_new_code"}"""));
		CloudAuthResult result = await Client(handler).VerifyCodeAsync("a@b.com", "123456");

		Assert.Contains("some_new_code", result.Error, StringComparison.Ordinal);
	}

	// ── 退出 ───────────────────────────────────────────────────────────────

	[Fact]
	public async Task 退出登录带上Bearer头()
	{
		FakeHandler handler = new((HttpStatusCode.OK, "{}"));
		await Client(handler).SignOutAsync("TEST_ONLY_TOKEN");

		Assert.Equal("Bearer TEST_ONLY_TOKEN", handler.Requests[0].Headers.Authorization?.ToString());
	}

	/// <summary>网络不通也不能抛：本机那份记录无论如何都要清掉。</summary>
	[Fact]
	public async Task 退出登录在网络失败时不抛()
	{
		await Client(new ThrowingHandler()).SignOutAsync("TEST_ONLY_TOKEN");
	}

	// ── 地址 ───────────────────────────────────────────────────────────────

	[Fact]
	public void 法务文档地址按基址拼()
	{
		Assert.Equal("https://example.test/legal/cloud-tos",
			Client(new FakeHandler((HttpStatusCode.OK, "{}"))).LegalUrl("cloud-tos"));
	}

	/// <summary>基址带尾斜杠时不该拼出双斜杠 —— 服务端的路由是精确匹配的。</summary>
	[Fact]
	public void 基址尾斜杠被裁掉()
	{
		NoriCloudClient client = new(new HttpClient(new FakeHandler((HttpStatusCode.OK, "{}"))), "https://example.test/");
		Assert.Equal("https://example.test/legal/tos", client.LegalUrl("tos"));
	}

	// ── 基址只认 https ─────────────────────────────────────────────────────

	[Theory]
	[InlineData("https://example.test", "https://example.test")]
	[InlineData("https://example.test/", "https://example.test")]
	[InlineData("https://example.test/base/", "https://example.test/base")]
	[InlineData("http://localhost:8787", "http://localhost:8787")]
	[InlineData("http://127.0.0.1:8787/", "http://127.0.0.1:8787")]
	[InlineData("http://[::1]:8787", "http://[::1]:8787")]
	public void 基址接受https与本机回环的http(string input, string expected)
	{
		Assert.Equal(expected, NoriCloudClient.NormalizeBaseUrl(input));
	}

	/// <summary>令牌随每个请求发出，明文 http、别的协议与垃圾输入一律退回默认地址。</summary>
	[Theory]
	[InlineData("http://example.test")]
	[InlineData("http://192.168.1.5:8787")]
	[InlineData("ftp://example.test")]
	[InlineData("file:///C:/x")]
	[InlineData("javascript:alert(1)")]
	[InlineData("https://user:pass@example.test")]
	[InlineData("example.test")]
	[InlineData("")]
	[InlineData("   ")]
	[InlineData(null)]
	public void 基址不合格时退回默认地址(string? input)
	{
		Assert.Equal(NoriCloudClient.DefaultBaseUrl, NoriCloudClient.NormalizeBaseUrl(input));
	}

	[Fact]
	public void 构造时就套用基址限制()
	{
		NoriCloudClient client = new(new HttpClient(new FakeHandler((HttpStatusCode.OK, "{}"))), "http://example.test");
		Assert.Equal($"{NoriCloudClient.DefaultBaseUrl}/legal/tos", client.LegalUrl("tos"));
	}
}
