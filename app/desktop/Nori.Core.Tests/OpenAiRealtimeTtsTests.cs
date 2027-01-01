using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nori.Core.Configuration;
using Nori.Core.Data;
using Nori.Core.Tests.TestSupport;
using Nori.Core.Voice;
using Nori.Core.Voice.Stt;

namespace Nori.Core.Tests;

/// <summary>OpenAI Realtime TTS 协议、连接复用与失败分类测试。</summary>
public sealed class OpenAiRealtimeTtsTests : IDisposable
{
	private readonly TempDatabase _tempDatabase = new("nori-rt-tts");
	private readonly NoriDatabase _database;
	private readonly ConfigStore _config;

	public OpenAiRealtimeTtsTests()
	{
		_database = NoriDatabase.Open(_tempDatabase.Path);
		_config = new ConfigStore(_database);
		_config.InitDefaults("0.1.0");
		_config.Set("tts_base_url", new ConfigValue.Text("https://api.openai.com/v1"));
		_config.Set("tts_api_key", new ConfigValue.Text("sk-tts-test"));
	}

	[Theory]
	[InlineData(null, "wss://api.openai.com/v1/realtime?model=gpt-realtime-2.1-mini")]
	[InlineData("", "wss://api.openai.com/v1/realtime?model=gpt-realtime-2.1-mini")]
	[InlineData("https://api.openai.com/v1", "wss://api.openai.com/v1/realtime?model=gpt-realtime-2.1-mini")]
	[InlineData("https://api.openai.com/v1/audio/speech", "wss://api.openai.com/v1/realtime?model=gpt-realtime-2.1-mini")]
	[InlineData("https://api.openai.com/v1/realtime?model=gpt-realtime-2.1-mini", "wss://api.openai.com/v1/realtime?model=gpt-realtime-2.1-mini")]
	[InlineData("https://proxy.example.com/openai/v1/v1/", "wss://proxy.example.com/openai/v1/realtime?model=gpt-realtime-2.1-mini")]
	[InlineData("http://127.0.0.1:8080/v1", "ws://127.0.0.1:8080/v1/realtime?model=gpt-realtime-2.1-mini")]
	[InlineData("ws://localhost:9000/v1/", "ws://localhost:9000/v1/realtime?model=gpt-realtime-2.1-mini")]
	public void RealtimeTtsUrl支持规范化与本地环回(string? input, string expected)
	{
		Uri uri = OpenAiRealtimeSttUriBuilder.BuildRealtimeModelUri(input, OpenAiTtsProvider.DefaultRealtimeModel);
		Assert.Equal(expected, uri.ToString());
	}

	[Theory]
	[InlineData("https://sk-leak-secret-123@api.openai.com/v1", "sk-leak-secret-123")]
	[InlineData("https://api.openai.com/v1?api_key=sk-query-secret-456", "sk-query-secret-456")]
	[InlineData("https://api.openai.com/v1?token=tok-secret-789", "tok-secret-789")]
	[InlineData("https://api.openai.com/v1?foo=arbitrary-secret-000", "arbitrary-secret-000")]
	public void RealtimeTtsUrl拒绝凭据与非Model查询且异常不含密钥(string badUrl, string secret)
	{
		InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() =>
			OpenAiRealtimeSttUriBuilder.BuildRealtimeModelUri(badUrl, OpenAiTtsProvider.DefaultRealtimeModel));
		Assert.DoesNotContain(secret, exception.ToString(), StringComparison.Ordinal);
	}

	[Theory]
	[InlineData("http://example.com/v1")]
	[InlineData("ws://192.168.1.20:8080/v1")]
	[InlineData("ftp://api.openai.com/v1")]
	[InlineData("not-a-uri")]
	public void RealtimeTtsUrl拒绝非环回明文与非法协议地址(string badUrl)
	{
		Assert.Throws<InvalidOperationException>(() =>
			OpenAiRealtimeSttUriBuilder.BuildRealtimeModelUri(badUrl, OpenAiTtsProvider.DefaultRealtimeModel));
	}

	[Theory]
	[InlineData("")]
	[InlineData("   ")]
	[InlineData("model with spaces")]
	public void RealtimeTts拒绝无效模型名(string model)
	{
		Assert.Throws<InvalidOperationException>(() =>
			OpenAiRealtimeSttUriBuilder.BuildRealtimeModelUri("https://api.openai.com/v1", model));
	}

	[Fact]
	public void ResponseCreate事件符合GA协议并携带朗读约束语速情绪()
	{
		byte[] payload = OpenAiRealtimeTtsClient.BuildResponseCreatePayload(
			"你好，世界。",
			"marin",
			new TtsSynthesizeOptions { Speed = 1.25, EmotionText = "happy" });
		JsonObject root = JsonNode.Parse(payload)!.AsObject();

		Assert.Equal("response.create", root["type"]?.GetValue<string>());
		JsonObject response = root["response"]!.AsObject();
		Assert.Equal("none", response["conversation"]?.GetValue<string>());
		Assert.Equal("audio", response["output_modalities"]!.AsArray()[0]!.GetValue<string>());

		Assert.Empty(response["input"]!.AsArray());

		JsonObject output = response["audio"]!["output"]!.AsObject();
		Assert.Equal("audio/pcm", output["format"]!["type"]?.GetValue<string>());
		Assert.Equal(24000, output["format"]!["rate"]?.GetValue<int>());
		Assert.Equal("marin", output["voice"]?.GetValue<string>());

		string instructions = response["instructions"]!.GetValue<string>();
		Assert.Contains("exactly as written", instructions, StringComparison.Ordinal);
		Assert.Contains("Do not answer", instructions, StringComparison.Ordinal);
		Assert.DoesNotContain("1.25x", instructions, StringComparison.Ordinal);
		Assert.Contains("happy", instructions, StringComparison.Ordinal);
		Assert.EndsWith("Say exactly the following:\n你好，世界。", instructions, StringComparison.Ordinal);

		JsonObject sessionUpdate = JsonNode.Parse(OpenAiRealtimeTtsClient.BuildSessionUpdatePayload(1.25))!.AsObject();
		Assert.Equal("session.update", sessionUpdate["type"]?.GetValue<string>());
		Assert.Equal(1.25, sessionUpdate["session"]!["audio"]!["output"]!["speed"]?.GetValue<double>());
		Assert.Equal(1.5, OpenAiRealtimeTtsClient.NormalizeRealtimeSpeed(2.0));
		Assert.Equal(0.25, OpenAiRealtimeTtsClient.NormalizeRealtimeSpeed(0.1));
		Assert.Equal(1.0, OpenAiRealtimeTtsClient.NormalizeRealtimeSpeed(double.NaN));
	}

	[Fact]
	public void Realtime内建音色规范化且旧专有音色映射()
	{
		Assert.Equal("marin", OpenAiTtsProvider.NormalizeRealtimeVoice(null));
		Assert.Equal("marin", OpenAiTtsProvider.NormalizeRealtimeVoice(" NOVA "));
		Assert.Equal("ballad", OpenAiTtsProvider.NormalizeRealtimeVoice("fable"));
		Assert.Equal("cedar", OpenAiTtsProvider.NormalizeRealtimeVoice("onyx"));
		Assert.Equal("alloy", OpenAiTtsProvider.NormalizeRealtimeVoice("ALLOY"));
		Assert.Equal("voice_AbC", OpenAiTtsProvider.NormalizeRealtimeVoice("voice_AbC"));
	}

	[Fact]
	public void ResponseCreate自定义声音使用ID对象()
	{
		byte[] payload = OpenAiRealtimeTtsClient.BuildResponseCreatePayload(
			"你好", "voice_1234", new TtsSynthesizeOptions());
		JsonObject output = JsonNode.Parse(payload)!["response"]!["audio"]!["output"]!.AsObject();
		Assert.Equal("voice_1234", output["voice"]!["id"]?.GetValue<string>());
	}

	[Fact]
	public async Task 默认模型走Realtime并聚合PCM分片为WAV()
	{
		FakeRealtimeTransport transport = new();
		QueueSessionCreated(transport);
		QueueSessionUpdated(transport);
		QueueResponseCreated(transport, "resp_1");
		QueueAudioDelta(transport, "resp_1", [1, 2]);
		QueueFragmentedAudioDelta(transport, "resp_1", [3, 4]);
		transport.QueueIncomingText("{\"type\":\"response.output_audio.done\",\"response_id\":\"resp_1\"}");
		QueueResponseDone(transport, "resp_1");

		using HttpClient http = new();
		await using OpenAiTtsProvider provider = new(http, _config, () => transport);

		EncodedAudio audio = await provider.SynthesizeAsync(
			"你好，世界。",
			new TtsSynthesizeOptions { Voice = "nova", Speed = 1.25, EmotionText = "happy" },
			CancellationToken.None);

		Assert.Equal("audio/wav", audio.Mime);
		Assert.Equal((byte)'R', audio.Bytes[0]);
		Assert.Equal((byte)'I', audio.Bytes[1]);
		Assert.Equal(1, BitConverter.ToInt16(audio.Bytes, 22));
		Assert.Equal(24000, BitConverter.ToInt32(audio.Bytes, 24));
		Assert.Equal(new byte[] { 1, 2, 3, 4 }, audio.Bytes[^4..]);
		Assert.Equal(new Uri($"wss://api.openai.com/v1/realtime?model={OpenAiTtsProvider.DefaultRealtimeModel}"), transport.ConnectedUri);
		Assert.Equal(TimeSpan.FromSeconds(15), transport.KeepAliveInterval);
		Assert.True(transport.Headers.TryGetValue("Authorization", out string? authorization));
		Assert.Equal("Bearer sk-tts-test", authorization);
		Assert.DoesNotContain("sk-tts-test", transport.ConnectedUri!.ToString(), StringComparison.Ordinal);

		Assert.Equal(2, transport.SentTextMessages.Count);
		JsonObject update = JsonNode.Parse(transport.SentTextMessages[0])!.AsObject();
		Assert.Equal("session.update", update["type"]?.GetValue<string>());
		Assert.Equal(1.25, update["session"]!["audio"]!["output"]!["speed"]?.GetValue<double>());
		JsonObject root = JsonNode.Parse(transport.SentTextMessages[1])!.AsObject();
		JsonObject response = root["response"]!.AsObject();
		Assert.Equal("marin", response["audio"]!["output"]!["voice"]?.GetValue<string>());
		Assert.EndsWith("Say exactly the following:\n你好，世界。", response["instructions"]!.GetValue<string>(), StringComparison.Ordinal);
		Assert.Empty(response["input"]!.AsArray());
		Assert.Equal("none", response["conversation"]?.GetValue<string>());
	}

	[Fact]
	public async Task Beta音频增量事件名仍可聚合()
	{
		FakeRealtimeTransport transport = new();
		QueueSessionCreated(transport);
		QueueResponseCreated(transport, "resp_beta");
		transport.QueueIncomingText(JsonSerializer.Serialize(new
		{
			type = "response.audio.delta",
			response_id = "resp_beta",
			delta = Convert.ToBase64String(new byte[] { 5, 6 }),
		}));
		QueueResponseDone(transport, "resp_beta");

		using HttpClient http = new();
		await using OpenAiTtsProvider provider = new(http, _config, () => transport);
		EncodedAudio audio = await provider.SynthesizeAsync("兼容测试", new TtsSynthesizeOptions(), CancellationToken.None);

		Assert.Equal("audio/wav", audio.Mime);
		Assert.Equal(new byte[] { 5, 6 }, audio.Bytes[^2..]);
	}

	[Fact]
	public async Task 同一朗读连接成功后会复用且正常关闭()
	{
		FakeRealtimeTransport transport = new();
		QueueSessionCreated(transport);
		QueueSuccessfulResponse(transport, "resp_1", [1, 2]);
		QueueSuccessfulResponse(transport, "resp_2", [3, 4]);
		int factoryCalls = 0;

		using HttpClient http = new();
		OpenAiTtsProvider provider = new(http, _config, () =>
		{
			factoryCalls++;
			return transport;
		});

		await provider.SynthesizeAsync("第一段。", new TtsSynthesizeOptions { Voice = "marin" }, CancellationToken.None);
		await provider.SynthesizeAsync("第二段。", new TtsSynthesizeOptions { Voice = "marin" }, CancellationToken.None);

		Assert.Equal(1, factoryCalls);
		Assert.Equal(2, transport.SentTextMessages.Count);

		await provider.DisposeAsync();
		Assert.True(transport.CloseCalled);
		Assert.False(transport.Aborted);
		Assert.True(transport.Disposed);
	}

	[Fact]
	public async Task 语速变化会在响应之间更新Realtime会话()
	{
		FakeRealtimeTransport transport = new();
		QueueSessionCreated(transport);
		QueueSessionUpdated(transport);
		QueueSuccessfulResponse(transport, "resp_fast", [1, 2]);
		QueueSessionUpdated(transport);
		QueueSuccessfulResponse(transport, "resp_normal", [3, 4]);

		using HttpClient http = new();
		await using OpenAiTtsProvider provider = new(http, _config, () => transport);
		await provider.SynthesizeAsync("快速。", new TtsSynthesizeOptions { Speed = 1.25 }, CancellationToken.None);
		await provider.SynthesizeAsync("常速。", new TtsSynthesizeOptions { Speed = 1.0 }, CancellationToken.None);

		Assert.Equal(4, transport.SentTextMessages.Count);
		string[] types = transport.SentTextMessages
			.Select(message => JsonNode.Parse(message)!["type"]!.GetValue<string>())
			.ToArray();
		Assert.Equal(["session.update", "response.create", "session.update", "response.create"], types);
		Assert.Equal(1.25, JsonNode.Parse(transport.SentTextMessages[0])!["session"]!["audio"]!["output"]!["speed"]!.GetValue<double>());
		Assert.Equal(1.0, JsonNode.Parse(transport.SentTextMessages[2])!["session"]!["audio"]!["output"]!["speed"]!.GetValue<double>());
	}

	[Fact]
	public async Task 音色变化会按Realtime限制重建连接()
	{
		List<FakeRealtimeTransport> transports = [];
		FakeRealtimeTransport CreateTransport()
		{
			FakeRealtimeTransport transport = new();
			QueueSessionCreated(transport);
			QueueSuccessfulResponse(transport, $"resp_{transports.Count + 1}", [1, 2]);
			transports.Add(transport);
			return transport;
		}

		using HttpClient http = new();
		OpenAiTtsProvider provider = new(http, _config, CreateTransport);
		await provider.SynthesizeAsync("第一段。", new TtsSynthesizeOptions { Voice = "marin" }, CancellationToken.None);
		await provider.SynthesizeAsync("第二段。", new TtsSynthesizeOptions { Voice = "cedar" }, CancellationToken.None);

		Assert.Equal(2, transports.Count);
		Assert.True(transports[0].CloseCalled);
		Assert.False(transports[0].Aborted);

		await provider.DisposeAsync();
		Assert.True(transports[1].CloseCalled);
	}

	[Fact]
	public async Task 响应失败空音频与连接中断按类别失败并丢弃连接()
	{
		async Task<VoiceProviderException> RunAsync(Action<FakeRealtimeTransport> configure)
		{
			FakeRealtimeTransport transport = new();
			QueueSessionCreated(transport);
			configure(transport);
			using HttpClient http = new();
			await using OpenAiTtsProvider provider = new(http, _config, () => transport);
			VoiceProviderException exception = await Assert.ThrowsAsync<VoiceProviderException>(() =>
				provider.SynthesizeAsync("失败测试", new TtsSynthesizeOptions(), CancellationToken.None));
			Assert.True(transport.Aborted);
			Assert.True(transport.Disposed);
			return exception;
		}

		VoiceProviderException rejected = await RunAsync(transport =>
		{
			QueueResponseCreated(transport, "resp_failed");
			transport.QueueIncomingText("{\"type\":\"response.done\",\"response\":{\"id\":\"resp_failed\",\"status\":\"incomplete\"}}");
		});
		Assert.Equal(VoiceFailureKind.ProviderRejected, rejected.FailureKind);

		VoiceProviderException empty = await RunAsync(transport =>
		{
			QueueResponseCreated(transport, "resp_empty");
			QueueResponseDone(transport, "resp_empty");
		});
		Assert.Equal(VoiceFailureKind.EmptyResponse, empty.FailureKind);

		VoiceProviderException closed = await RunAsync(transport =>
		{
			QueueResponseCreated(transport, "resp_closed");
			transport.QueueClose();
		});
		Assert.Equal(VoiceFailureKind.Network, closed.FailureKind);

		VoiceProviderException invalid = await RunAsync(transport =>
		{
			QueueResponseCreated(transport, "resp_invalid");
			transport.QueueIncomingText("{\"type\":\"response.output_audio.delta\",\"response_id\":\"resp_invalid\",\"delta\":\"not-base64\"}");
		});
		Assert.Equal(VoiceFailureKind.InvalidResponse, invalid.FailureKind);
	}

	[Fact]
	public async Task 合成取消会中止并丢弃Realtime连接()
	{
		FakeRealtimeTransport transport = new()
		{
			BlockAllSends = true,
			FirstAudioSendStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
		};
		QueueSessionCreated(transport);
		using HttpClient http = new();
		await using OpenAiTtsProvider provider = new(http, _config, () => transport);
		using CancellationTokenSource cancellation = new();

		Task<EncodedAudio> synthesis = provider.SynthesizeAsync("取消测试", new TtsSynthesizeOptions(), cancellation.Token);
		await transport.FirstAudioSendStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
		cancellation.Cancel();

		await Assert.ThrowsAnyAsync<OperationCanceledException>(() => synthesis);
		Assert.True(transport.Aborted);
		Assert.True(transport.Disposed);
	}

	[Fact]
	public async Task 服务端Error不回显上游错误且连接错误不泄露ApiKey()
	{
		const string secret = "sk-realtime-tts-secret"; // nosemgrep
		_config.Set("tts_api_key", new ConfigValue.Text(secret));

		FakeRealtimeTransport serverErrorTransport = new();
		serverErrorTransport.QueueIncomingText(JsonSerializer.Serialize(new
		{
			type = "error",
			error = new
			{
				type = "invalid_request_error",
				code = "invalid_api_key",
				message = $"Incorrect API key provided: {secret}",
			},
		}));
		using HttpClient http = new();
		await using OpenAiTtsProvider serverErrorProvider = new(http, _config, () => serverErrorTransport);
		VoiceProviderException serverError = await Assert.ThrowsAsync<VoiceProviderException>(() =>
			serverErrorProvider.SynthesizeAsync("你好", new TtsSynthesizeOptions(), CancellationToken.None));
		Assert.Equal(VoiceFailureKind.ProviderRejected, serverError.FailureKind);
		Assert.DoesNotContain(secret, serverError.ToString(), StringComparison.Ordinal);

		FakeRealtimeTransport connectErrorTransport = new()
		{
			ConnectException = new WebSocketException($"handshake failed for Bearer {secret}", new InvalidOperationException(secret)),
		};
		await using OpenAiTtsProvider connectErrorProvider = new(http, _config, () => connectErrorTransport);
		VoiceProviderException connectError = await Assert.ThrowsAsync<VoiceProviderException>(() =>
			connectErrorProvider.SynthesizeAsync("你好", new TtsSynthesizeOptions(), CancellationToken.None));
		Assert.Equal(VoiceFailureKind.Network, connectError.FailureKind);
		Assert.Null(connectError.InnerException);
		Assert.DoesNotContain(secret, connectError.ToString(), StringComparison.Ordinal);
	}

	private static void QueueSessionCreated(FakeRealtimeTransport transport) =>
		transport.QueueIncomingText("{\"type\":\"session.created\",\"session\":{\"id\":\"sess_test\"}}");

	private static void QueueSessionUpdated(FakeRealtimeTransport transport) =>
		transport.QueueIncomingText("{\"type\":\"session.updated\",\"session\":{\"id\":\"sess_test\"}}");

	private static void QueueResponseCreated(FakeRealtimeTransport transport, string responseId) =>
		transport.QueueIncomingText(JsonSerializer.Serialize(new
		{
			type = "response.created",
			response = new { id = responseId },
		}));

	private static void QueueResponseDone(FakeRealtimeTransport transport, string responseId) =>
		transport.QueueIncomingText(JsonSerializer.Serialize(new
		{
			type = "response.done",
			response = new { id = responseId, status = "completed" },
		}));

	private static void QueueAudioDelta(FakeRealtimeTransport transport, string responseId, byte[] pcm)
	{
		transport.QueueIncomingText(JsonSerializer.Serialize(new
		{
			type = "response.output_audio.delta",
			response_id = responseId,
			delta = Convert.ToBase64String(pcm),
		}));
	}

	private static void QueueFragmentedAudioDelta(FakeRealtimeTransport transport, string responseId, byte[] pcm)
	{
		string json = JsonSerializer.Serialize(new
		{
			type = "response.output_audio.delta",
			response_id = responseId,
			delta = Convert.ToBase64String(pcm),
		});
		byte[] bytes = Encoding.UTF8.GetBytes(json);
		int first = bytes.Length / 3;
		int second = bytes.Length * 2 / 3;
		transport.QueueIncomingFragment(bytes[..first], endOfMessage: false);
		transport.QueueIncomingFragment(bytes[first..second], endOfMessage: false);
		transport.QueueIncomingFragment(bytes[second..], endOfMessage: true);
	}

	private static void QueueSuccessfulResponse(FakeRealtimeTransport transport, string responseId, byte[] pcm)
	{
		QueueResponseCreated(transport, responseId);
		QueueAudioDelta(transport, responseId, pcm);
		transport.QueueIncomingText(JsonSerializer.Serialize(new
		{
			type = "response.output_audio.done",
			response_id = responseId,
		}));
		QueueResponseDone(transport, responseId);
	}

	public void Dispose()
	{
		_database.Dispose();
		_tempDatabase.Dispose();
	}
}
