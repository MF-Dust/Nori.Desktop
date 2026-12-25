using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nori.Core.Voice.Audio;
using Nori.Core.Voice.Stt;

namespace Nori.Core.Voice;

/// <summary>
/// OpenAI Realtime TTS WebSocket 客户端。
///
/// 按朗读轮次复用一条 Realtime 连接，使用 <c>conversation=none</c> 的带外响应，
/// 收集 <c>response.output_audio.delta</c> 中的 PCM16LE 24kHz 音频并封装为 WAV。
/// 服务端错误文本不回显，避免把密钥或用户正文写入异常与日志。
/// </summary>
internal sealed class OpenAiRealtimeTtsClient : IAsyncDisposable
{
	private const int ReceiveChunkBytes = 16 * 1024;
	private const int MaxIncomingMessageBytes = 4 * 1024 * 1024;
	private const int MaxPcmBytes = VoiceAudioLimits.MaxBytes - 44;
	private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(20);
	private static readonly TimeSpan SessionReadyTimeout = TimeSpan.FromSeconds(10);
	private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(10);
	private static readonly TimeSpan ReceiveIdleTimeout = TimeSpan.FromSeconds(30);
	private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(3);
	private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(15);
	private static readonly TimeSpan MaximumSessionAge = TimeSpan.FromMinutes(55);

	private readonly Func<IRealtimeWebSocketTransport> _transportFactory;
	private readonly SemaphoreSlim _synthesisGate = new(1, 1);
	private RealtimeConnection? _connection;
	private int _disposed;

	public OpenAiRealtimeTtsClient(Func<IRealtimeWebSocketTransport>? transportFactory = null)
	{
		_transportFactory = transportFactory ?? (() => new ClientWebSocketTransport());
	}

	private sealed record ConnectionKey(Uri Endpoint, string ApiKey, string Model, string Voice);

	internal sealed record SynthesisRequest(
		Uri Endpoint,
		string ApiKey,
		string Model,
		string Voice,
		string Text,
		TtsSynthesizeOptions Options);

	/// <summary>在一次连接会话内合成一段文本；失败或取消后丢弃连接，成功则复用。</summary>
	public async Task<EncodedAudio> SynthesizeAsync(SynthesisRequest request, CancellationToken cancellationToken)
	{
		await _synthesisGate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			ThrowIfDisposed();
			RealtimeConnection connection = await GetOrConnectAsync(request, cancellationToken).ConfigureAwait(false);
			bool keepConnection = false;
			try
			{
				EncodedAudio audio = await connection.SynthesizeAsync(request.Text, request.Options, cancellationToken).ConfigureAwait(false);
				keepConnection = true;
				return audio;
			}
			finally
			{
				if (!keepConnection)
				{
					await DiscardConnectionAsync(connection, graceful: false).ConfigureAwait(false);
				}
			}
		}
		finally
		{
			_synthesisGate.Release();
		}
	}

	/// <summary>构造 Realtime 会话输出语速更新事件；response.create 本身没有 speed 字段。</summary>
	internal static byte[] BuildSessionUpdatePayload(double speed)
	{
		JsonObject payload = new()
		{
			["type"] = "session.update",
			["session"] = new JsonObject
			{
				["type"] = "realtime",
				["audio"] = new JsonObject
				{
					["output"] = new JsonObject
					{
						["speed"] = speed,
					},
				},
			},
		};
		return Encoding.UTF8.GetBytes(payload.ToJsonString());
	}

	/// <summary>Realtime 语速是后处理参数，API 只允许 0.25 到 1.5。</summary>
	internal static double NormalizeRealtimeSpeed(double speed)
	{
		if (!double.IsFinite(speed) || speed <= 0) return 1.0;
		return Math.Clamp(speed, 0.25, 1.5);
	}

	/// <summary>构造符合 Realtime GA 协议的 response.create 事件。</summary>
	internal static byte[] BuildResponseCreatePayload(string text, string voice, TtsSynthesizeOptions options)
	{
		JsonObject payload = new()
		{
			["type"] = "response.create",
			["response"] = new JsonObject
			{
				["conversation"] = "none",
				// OpenAI 对“无上下文精确朗读”的推荐写法：input 为空，正文放在 instructions 末尾。
				["input"] = new JsonArray(),
				["instructions"] = BuildInstructions(text, options),
				["output_modalities"] = new JsonArray("audio"),
				["audio"] = new JsonObject
				{
					["output"] = new JsonObject
					{
						["format"] = new JsonObject
						{
							["type"] = "audio/pcm",
							["rate"] = 24000,
						},
						["voice"] = CreateVoiceNode(voice),
					},
				},
			},
		};
		return Encoding.UTF8.GetBytes(payload.ToJsonString());
	}

	private static JsonNode CreateVoiceNode(string voice)
	{
		if (voice.StartsWith("voice_", StringComparison.Ordinal))
		{
			return new JsonObject { ["id"] = voice };
		}
		return JsonValue.Create(voice)!;
	}

	private static string BuildInstructions(string text, TtsSynthesizeOptions options)
	{
		StringBuilder instructions = new(
			"You are a text-to-speech reader. Read the text after the final marker aloud exactly as written, word for word, in the original language. " +
			"Do not answer, translate, summarize, add, omit, reorder, or comment on it. Output only the spoken text.");
		string? emotion = NormalizeEmotion(options.EmotionText);
		if (emotion is not null && !emotion.Equals("neutral", StringComparison.OrdinalIgnoreCase))
		{
			instructions.Append(CultureInfo.InvariantCulture, $" Use a {emotion} emotional tone only when it does not change any words.");
		}
		instructions.Append("\nSay exactly the following:\n").Append(text);
		return instructions.ToString();
	}

	private static string? NormalizeEmotion(string? emotion)
	{
		if (string.IsNullOrWhiteSpace(emotion)) return null;
		string cleaned = new(emotion.Trim().Where(character => !char.IsControl(character)).ToArray());
		if (cleaned.Length == 0) return null;
		return cleaned.Length <= 80 ? cleaned : cleaned[..80];
	}

	private async Task<RealtimeConnection> GetOrConnectAsync(SynthesisRequest request, CancellationToken cancellationToken)
	{
		ConnectionKey key = new(request.Endpoint, request.ApiKey, request.Model, request.Voice);
		RealtimeConnection? existing = _connection;
		if (existing is not null)
		{
			if (existing.Matches(key) && existing.IsOpen && existing.Age < MaximumSessionAge)
			{
				return existing;
			}

			_connection = null;
			await existing.DisposeAsync().ConfigureAwait(false);
		}

		RealtimeConnection created = new(_transportFactory(), key);
		try
		{
			await created.ConnectAsync(cancellationToken).ConfigureAwait(false);
			ThrowIfDisposed();
			_connection = created;
			return created;
		}
		catch
		{
			await created.DisposeAsync().ConfigureAwait(false);
			throw;
		}
	}

	private async Task DiscardConnectionAsync(RealtimeConnection connection, bool graceful)
	{
		if (ReferenceEquals(_connection, connection)) _connection = null;
		if (graceful) await connection.DisposeAsync().ConfigureAwait(false);
		else await connection.AbortAndDisposeAsync().ConfigureAwait(false);
	}

	private void ThrowIfDisposed()
	{
		if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(OpenAiRealtimeTtsClient));
	}

	public async ValueTask DisposeAsync()
	{
		if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
		bool idle = await _synthesisGate.WaitAsync(0).ConfigureAwait(false);
		try
		{
			RealtimeConnection? connection = _connection;
			_connection = null;
			if (connection is not null)
			{
				if (idle) await connection.DisposeAsync().ConfigureAwait(false);
				else await connection.AbortAndDisposeAsync().ConfigureAwait(false);
			}
		}
		finally
		{
			if (idle) _synthesisGate.Release();
		}
	}

	private sealed class RealtimeConnection : IAsyncDisposable
	{
		private readonly IRealtimeWebSocketTransport _transport;
		private readonly ConnectionKey _key;
		private readonly DateTimeOffset _createdAtUtc = DateTimeOffset.UtcNow;
		private double _configuredSpeed = 1.0;
		private int _disposed;

		public RealtimeConnection(IRealtimeWebSocketTransport transport, ConnectionKey key)
		{
			_transport = transport;
			_key = key;
		}

		public bool IsOpen => Volatile.Read(ref _disposed) == 0 && _transport.State == WebSocketState.Open;
		public TimeSpan Age => DateTimeOffset.UtcNow - _createdAtUtc;
		public bool Matches(ConnectionKey key) => _key.Equals(key);

		public async Task ConnectAsync(CancellationToken cancellationToken)
		{
			if (_key.ApiKey.Length > 0)
			{
				_transport.SetRequestHeader("Authorization", $"Bearer {_key.ApiKey}");
			}
			_transport.ConfigureKeepAlive(KeepAliveInterval);

			await ExecuteTransportOperationAsync(
				token => _transport.ConnectAsync(_key.Endpoint, token),
				ConnectTimeout,
				cancellationToken,
				"连接 OpenAI Realtime TTS 服务超时",
				"连接 OpenAI Realtime TTS 服务失败").ConfigureAwait(false);

			using JsonDocument? readyEvent = await ReceiveEventAsync(SessionReadyTimeout, cancellationToken).ConfigureAwait(false);
			if (readyEvent is null)
			{
				throw new VoiceProviderException("openai", VoiceFailureKind.Network, "OpenAI Realtime TTS 连接在会话就绪前已关闭");
			}

			string? type = GetOptionalString(readyEvent.RootElement, "type");
			if (type == "error")
			{
				throw new VoiceProviderException("openai", VoiceFailureKind.ProviderRejected, "OpenAI Realtime TTS 服务拒绝了会话");
			}
			if (type != "session.created")
			{
				throw new VoiceProviderException("openai", VoiceFailureKind.InvalidResponse, "OpenAI Realtime TTS 会话就绪事件无效");
			}
		}

		public async Task<EncodedAudio> SynthesizeAsync(string text, TtsSynthesizeOptions options, CancellationToken cancellationToken)
		{
			double speed = NormalizeRealtimeSpeed(options.Speed);
			if (Math.Abs(speed - _configuredSpeed) > 0.001)
			{
				await ConfigureSpeedAsync(speed, cancellationToken).ConfigureAwait(false);
			}

			byte[] payload = BuildResponseCreatePayload(text, _key.Voice, options);
			await SendTextAsync(payload, cancellationToken).ConfigureAwait(false);

			using MemoryStream pcm = new();
			string? responseId = null;
			while (true)
			{
				using JsonDocument? serverEvent = await ReceiveEventAsync(ReceiveIdleTimeout, cancellationToken).ConfigureAwait(false);
				if (serverEvent is null)
				{
					throw new VoiceProviderException("openai", VoiceFailureKind.Network, "OpenAI Realtime TTS 连接在音频完成前已关闭");
				}

				JsonElement root = serverEvent.RootElement;
				string? type = GetOptionalString(root, "type");
				switch (type)
				{
					case "response.created":
						responseId = ReadResponseId(root);
						break;

					case "response.output_audio.delta":
					// 兼容少数仍使用 beta 事件名的 OpenAI 兼容 Realtime 代理。
					case "response.audio.delta":
						if (!MatchesCurrentResponse(root, responseId)) continue;
						responseId ??= GetOptionalString(root, "response_id");
						AppendAudioDelta(root, pcm);
						break;

					case "response.done":
						if (!MatchesCurrentResponse(root, responseId)) continue;
						return CompleteResponse(root, pcm);

					case "error":
						throw new VoiceProviderException("openai", VoiceFailureKind.ProviderRejected, "OpenAI Realtime TTS 服务返回错误");

					default:
						// 会话状态、转写、限流等事件与当前音频收束无关，按 Realtime 协议忽略。
						break;
				}
			}
		}

		private async Task ConfigureSpeedAsync(double speed, CancellationToken cancellationToken)
		{
			byte[] payload = BuildSessionUpdatePayload(speed);
			await SendTextAsync(payload, cancellationToken).ConfigureAwait(false);
			while (true)
			{
				using JsonDocument? serverEvent = await ReceiveEventAsync(SessionReadyTimeout, cancellationToken).ConfigureAwait(false);
				if (serverEvent is null)
				{
					throw new VoiceProviderException("openai", VoiceFailureKind.Network, "OpenAI Realtime TTS 连接在会话更新前已关闭");
				}

				string? type = GetOptionalString(serverEvent.RootElement, "type");
				if (type == "error")
				{
					throw new VoiceProviderException("openai", VoiceFailureKind.ProviderRejected, "OpenAI Realtime TTS 服务拒绝了语速配置");
				}
				if (type == "session.updated")
				{
					_configuredSpeed = speed;
					return;
				}
			}
		}

		private async Task SendTextAsync(byte[] payload, CancellationToken cancellationToken)
		{
			await ExecuteTransportOperationAsync(
				token => _transport.SendTextAsync(payload, token).AsTask(),
				SendTimeout,
				cancellationToken,
				"发送 OpenAI Realtime TTS 请求超时",
				"发送 OpenAI Realtime TTS 请求失败").ConfigureAwait(false);
		}

		private static void AppendAudioDelta(JsonElement root, MemoryStream pcm)
		{
			string? delta = GetOptionalString(root, "delta");
			if (delta is null)
			{
				throw new VoiceProviderException("openai", VoiceFailureKind.InvalidResponse, "OpenAI Realtime TTS 音频增量缺少 delta 字段");
			}

			byte[] bytes;
			try
			{
				bytes = Convert.FromBase64String(delta);
			}
			catch (FormatException)
			{
				throw new VoiceProviderException("openai", VoiceFailureKind.InvalidResponse, "OpenAI Realtime TTS 音频增量不是有效的 Base64");
			}

			if (pcm.Length + bytes.Length > MaxPcmBytes)
			{
				throw new VoiceProviderException("openai", VoiceFailureKind.InvalidResponse, "OpenAI Realtime TTS 音频超过大小上限");
			}
			pcm.Write(bytes, 0, bytes.Length);
		}

		private static EncodedAudio CompleteResponse(JsonElement root, MemoryStream pcm)
		{
			if (!root.TryGetProperty("response", out JsonElement response) || response.ValueKind != JsonValueKind.Object)
			{
				throw new VoiceProviderException("openai", VoiceFailureKind.InvalidResponse, "OpenAI Realtime TTS 完成事件缺少 response 对象");
			}

			string? status = GetOptionalString(response, "status");
			if (!string.Equals(status, "completed", StringComparison.Ordinal))
			{
				throw new VoiceProviderException("openai", VoiceFailureKind.ProviderRejected, "OpenAI Realtime TTS 响应未完成");
			}
			if (pcm.Length == 0)
			{
				throw new VoiceProviderException("openai", VoiceFailureKind.EmptyResponse, "OpenAI Realtime TTS 响应没有音频");
			}
			if ((pcm.Length & 1) != 0)
			{
				throw new VoiceProviderException("openai", VoiceFailureKind.InvalidResponse, "OpenAI Realtime TTS PCM 音频长度无效");
			}

			byte[] wav = WaveDecoder.WrapPcm16Le(pcm.GetBuffer().AsSpan(0, (int)pcm.Length), 24000, channels: 1);
			return new EncodedAudio(wav, "audio/wav");
		}

		private static string? ReadResponseId(JsonElement root)
		{
			if (!root.TryGetProperty("response", out JsonElement response) || response.ValueKind != JsonValueKind.Object) return null;
			return GetOptionalString(response, "id");
		}

		private static bool MatchesCurrentResponse(JsonElement root, string? responseId)
		{
			if (responseId is null) return true;
			string? eventResponseId = GetOptionalString(root, "response_id");
			if (eventResponseId is null && root.TryGetProperty("response", out JsonElement response) && response.ValueKind == JsonValueKind.Object)
			{
				eventResponseId = GetOptionalString(response, "id");
			}
			return eventResponseId is null || string.Equals(eventResponseId, responseId, StringComparison.Ordinal);
		}

		private async Task<JsonDocument?> ReceiveEventAsync(TimeSpan timeout, CancellationToken cancellationToken)
		{
			using CancellationTokenSource timeoutCts = new(timeout);
			using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
			try
			{
				return await ReceiveEventCoreAsync(linkedCts.Token).ConfigureAwait(false);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (OperationCanceledException)
			{
				throw new VoiceProviderException("openai", VoiceFailureKind.Timeout, "等待 OpenAI Realtime TTS 服务响应超时");
			}
		}

		private async Task<JsonDocument?> ReceiveEventCoreAsync(CancellationToken cancellationToken)
		{
			byte[] chunkBuffer = new byte[ReceiveChunkBytes];
			using MemoryStream messageBuffer = new();
			while (true)
			{
				ValueWebSocketReceiveResult result;
				try
				{
					result = await _transport.ReceiveAsync(chunkBuffer.AsMemory(), cancellationToken).ConfigureAwait(false);
				}
				catch (OperationCanceledException)
				{
					throw;
				}
				catch (Exception exception) when (exception is WebSocketException or IOException or ObjectDisposedException or InvalidOperationException)
				{
					if (cancellationToken.IsCancellationRequested) throw new OperationCanceledException(cancellationToken);
					throw new VoiceProviderException("openai", VoiceFailureKind.Network, "读取 OpenAI Realtime TTS 服务响应失败");
				}

				if (result.MessageType == WebSocketMessageType.Close) return null;
				if (result.Count > 0)
				{
					if (messageBuffer.Length + result.Count > MaxIncomingMessageBytes)
					{
						throw new VoiceProviderException("openai", VoiceFailureKind.InvalidResponse, "OpenAI Realtime TTS 服务端消息超过大小上限");
					}
					messageBuffer.Write(chunkBuffer, 0, result.Count);
				}
				if (!result.EndOfMessage) continue;
				if (result.MessageType != WebSocketMessageType.Text || messageBuffer.Length == 0)
				{
					throw new VoiceProviderException("openai", VoiceFailureKind.InvalidResponse, "OpenAI Realtime TTS 服务端事件不是有效的文本 JSON");
				}

				try
				{
					return JsonDocument.Parse(messageBuffer.GetBuffer().AsMemory(0, (int)messageBuffer.Length));
				}
				catch (JsonException)
				{
					throw new VoiceProviderException("openai", VoiceFailureKind.InvalidResponse, "OpenAI Realtime TTS 服务端事件不是有效的 JSON");
				}
			}
		}

		private static async Task ExecuteTransportOperationAsync(
			Func<CancellationToken, Task> operation,
			TimeSpan timeout,
			CancellationToken cancellationToken,
			string timeoutMessage,
			string networkMessage)
		{
			using CancellationTokenSource timeoutCts = new(timeout);
			using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
			try
			{
				await operation(linkedCts.Token).ConfigureAwait(false);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (OperationCanceledException)
			{
				throw new VoiceProviderException("openai", VoiceFailureKind.Timeout, timeoutMessage);
			}
			catch (Exception exception) when (exception is WebSocketException or IOException or ObjectDisposedException or InvalidOperationException)
			{
				throw new VoiceProviderException("openai", VoiceFailureKind.Network, networkMessage);
			}
		}

		private static string? GetOptionalString(JsonElement element, string name) =>
			element.ValueKind == JsonValueKind.Object
			&& element.TryGetProperty(name, out JsonElement value)
			&& value.ValueKind == JsonValueKind.String
				? value.GetString()
				: null;

		public async Task AbortAndDisposeAsync()
		{
			if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
			try { _transport.Abort(); }
			catch (ObjectDisposedException) { }
			await _transport.DisposeAsync().ConfigureAwait(false);
		}

		public async ValueTask DisposeAsync()
		{
			if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
			try
			{
				if (_transport.State is WebSocketState.Open or WebSocketState.CloseReceived)
				{
					using CancellationTokenSource closeTimeoutCts = new(CloseTimeout);
					await _transport.CloseAsync(
						WebSocketCloseStatus.NormalClosure,
						"client_closing",
						closeTimeoutCts.Token).ConfigureAwait(false);
				}
			}
			catch (Exception exception) when (exception is WebSocketException or IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
			{
				try { _transport.Abort(); }
				catch (ObjectDisposedException) { }
			}
			finally
			{
				await _transport.DisposeAsync().ConfigureAwait(false);
			}
		}
	}
}
