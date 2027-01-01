using Nori.Core.Configuration;

namespace Nori.Core.Cloud;

/// <summary>已登录账户的一份快照。纯数据。</summary>
public sealed record CloudAccount
{
	/// <summary>账户邮箱。界面上显示的就是它 —— 显示名可空，邮箱不会。</summary>
	public required string Email { get; init; }

	/// <summary>显示名。服务端允许为空。</summary>
	public string Name { get; init; } = "";

	/// <summary>会话令牌。请求时放进 <c>Authorization: Bearer</c>。</summary>
	public required string Token { get; init; }

	/// <summary>会话到期时刻（ISO 8601 UTC）。服务端给什么就存什么，不自己解析。</summary>
	public string ExpiresAt { get; init; } = "";
}

/// <summary>
/// 登录状态的落盘。
///
/// ── 为什么键名都以 <c>_token</c> 结尾的那个必须叫这个名字 ──────────────────
/// <see cref="ConfigStore.IsSensitiveKey"/> 按后缀判断要不要加密，<c>_token</c> 是其中
/// 一条。所以 <c>cloud_session_token</c> 这个名字不是随便起的：改成 <c>cloud_session</c>
/// 之类，令牌就会以明文落进 SQLite，而且**不会有任何报错**。
///
/// ── 为什么这些键一个都不进云存档 ──────────────────────────────────────────
/// <see cref="CloudSaveScope"/> 是白名单，不加就不同步，所以这里本来就是安全的。
/// 但理由仍然写进了 <c>ExcludedWithReason</c>：会话是「这台机器登录过」，把它同步到
/// 另一台等于把登录态一起搬过去，而用户只是想同步偏好。
/// </summary>
public sealed class AccountSession(ConfigStore config)
{
	internal const string TokenKey = "cloud_session_token";
	internal const string EmailKey = "cloud_account_email";
	internal const string NameKey = "cloud_account_name";
	internal const string ExpiresKey = "cloud_session_expires_at";
	internal const string MethodKey = "cloud_sign_in_method";

	/// <summary>
	/// 存取时加在值前面的一个字符，取出时去掉。
	///
	/// <see cref="ConfigValue.FromStorage"/> **读取时重新推断类型**：<c>"0001"</c> 会被读成
	/// 整数 1，再格式化回来就成了 <c>"1"</c>；<c>"true"</c> 会读成布尔。会话令牌少一个前导零
	/// 不会报任何错 —— 它只会让之后每一次请求都 401，而本机界面显示的是「已登录」。
	///
	/// 加一个非数字前缀，推断就永远落到字符串那一档。代价是库里的值多两个字节。
	/// </summary>
	private const string Guard = "s:";
	private readonly Lock _changes = new();

	/// <summary>当前账户；未登录时为 null。</summary>
	public CloudAccount? Current
	{
		get
		{
			// 从同一个查询快照读取，避免切换账户时混用两次登录的字段。
			var values = config.GetMany([TokenKey, EmailKey, NameKey, ExpiresKey]);
			string Read(string key) => Unwrap(ConfigValue.AsStringOr(values.GetValueOrDefault(key), ""));
			string token = Read(TokenKey);
			string email = Read(EmailKey);
			// 两者缺一都视为未登录：只有邮箱没有令牌发不出请求，只有令牌没有邮箱
			// 界面上显示不出登录的是谁。半份记录比没有记录更难排查。
			if (token.Length == 0 || email.Length == 0) return null;
			return new CloudAccount
			{
				Email = email,
				Name = Read(NameKey),
				Token = token,
				ExpiresAt = Read(ExpiresKey),
			};
		}
	}

	/// <summary>是否已登录。</summary>
	public bool IsSignedIn => Current is not null;

	/// <summary>
	/// 本机上次使用的登录方式。
	///
	/// 记的是**本机历史**，不是服务端状态 —— 因此不构成账号枚举（见
	/// <see cref="SignInForm"/> 的类型注释）。默认验证码方式：当前线上账户多数未设置
	/// 密码，默认展示密码输入会让他们先经历一次失败提交。
	/// </summary>
	public SignInMethod LastMethod =>
		Unwrap(config.GetStringOr(MethodKey, "")) == "password" ? SignInMethod.Password : SignInMethod.Code;

	/// <summary>仅在发起请求的会话仍有效时处理响应。锁只覆盖本机操作，不跨网络等待。</summary>
	internal T? IfCurrent<T>(CloudAccount expected, Func<T> apply) where T : class
	{
		lock (_changes) return Current == expected ? apply() : null;
	}

	/// <summary>注销响应只能清除发起请求的会话，即使中途重新登录的是同一账户。</summary>
	internal bool ClearIfCurrent(CloudAccount? expected)
	{
		lock (_changes)
		{
			if (Current != expected) return false;
			Clear();
			return true;
		}
	}

	/// <summary>
	/// 登录成功后落盘。
	///
	/// 这里**不**处理云端版本号：它自带所属账户，换账户登录后
	/// <see cref="CloudSyncService.KnownRevisionOf"/> 自然读出 0。不能在这里比对上一个邮箱
	/// 来清零 —— 退出登录和会话过期都会清掉邮箱，A 退出再 B 登录时上一个邮箱是空的。
	/// </summary>
	public void Save(CloudAccount account, SignInMethod method)
	{
		lock (_changes)
		{
			config.SetBatch(new()
			{
				[TokenKey] = Wrap(account.Token),
				[EmailKey] = Wrap(account.Email),
				[NameKey] = Wrap(account.Name),
				[ExpiresKey] = Wrap(account.ExpiresAt),
				[MethodKey] = Wrap(method == SignInMethod.Password ? "password" : "code"),
			});
		}
	}

	/// <summary>
	/// 退出登录。
	///
	/// 令牌、邮箱、显示名、到期时刻全部清掉；**登录方式保留** —— 它是本机偏好，
	/// 下次打开登录窗仍应停在上次用的那一档，退出登录不是要把这个偏好也忘掉。
	/// </summary>
	public void Clear()
	{
		lock (_changes)
		{
			config.SetBatch(new()
			{
				[TokenKey] = Wrap(""),
				[EmailKey] = Wrap(""),
				[NameKey] = Wrap(""),
				[ExpiresKey] = Wrap(""),
			});
		}
	}

	private static ConfigValue.Text Wrap(string value) => new(Guard + value);

	private static string Unwrap(string raw)
	{
		// 前缀缺失说明这个键不是本类写的（或来自更早的版本）。原样返回而不是当成错误：
		// 这条路径上唯一的后果是可能被类型推断改写过，而那比读不出来要好。
		return raw.StartsWith(Guard, StringComparison.Ordinal) ? raw[Guard.Length..] : raw;
	}
}
