using System.Text.Json;
using Nori.Core.Configuration;

namespace Nori.Core.Mcp;

/// <summary>请求头和环境变量各自校验名称，共用敏感配置的序列化与错误处理。</summary>
internal static class McpSecretMap
{
	internal static string KeyFor(string prefix, string serverId)
	{
		if (!ConfigValidation.IsValidMcpServerId(serverId)) throw new ArgumentException("MCP 服务器 ID 无效", nameof(serverId));
		return prefix + serverId;
	}

	internal static IReadOnlyDictionary<string, string> Read(ConfigStore config, string key, Func<string, bool> validName)
	{
		SecretReadResult result = config.ReadSecret(key);
		if (!result.IsConfigured || string.IsNullOrWhiteSpace(result.Value)) return new Dictionary<string, string>();
		try
		{
			return Normalize(JsonSerializer.Deserialize<Dictionary<string, string>>(result.Value), validName);
		}
		catch (JsonException)
		{
			config.RecordSecretIssue(key, SecretIssueCategory.CorruptCiphertext);
			return new Dictionary<string, string>();
		}
	}

	internal static void Save(ConfigStore config, string key, IReadOnlyDictionary<string, string>? values, Func<string, bool> validName)
	{
		Dictionary<string, string> normalized = Normalize(values, validName);
		if (normalized.Count == 0)
		{
			config.Delete(key);
			return;
		}
		config.Set(key, new ConfigValue.Json(JsonSerializer.SerializeToNode(normalized)!));
	}

	private static Dictionary<string, string> Normalize(IReadOnlyDictionary<string, string>? values, Func<string, bool> validName)
	{
		Dictionary<string, string> normalized = new(StringComparer.Ordinal);
		if (values is null) return normalized;
		foreach ((string name, string value) in values)
		{
			if (validName(name)) normalized[name] = value;
		}
		return normalized;
	}
}
