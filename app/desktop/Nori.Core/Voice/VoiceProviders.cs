using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nori.Core.Chat;
using Nori.Core.Configuration;
using Nori.Core.Network;
using Nori.Core.Voice.Stt;

namespace Nori.Core.Voice;

/// <summary>
/// HttpClient 发送边界: 把传输层失败 (TCP/DNS/超时) 归一化为 VoiceProviderException。
///
/// 用户主动取消原样上抛; HTTP 状态码失败由各 Provider 在拿到响应后按 HttpRejected 分类。
/// </summary>
internal static class VoiceHttp
{
	public static async Task<HttpResponseMessage> SendAsync(
		HttpClient client,
		HttpRequestMessage request,
		string provider,
		CancellationToken cancellationToken,
		bool discardTransportMessage = false)
	{
		try
		{
			return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch (OperationCanceledException)
		{
			throw new VoiceProviderException(provider, VoiceFailureKind.Timeout, "语音服务请求超时");
		}
		catch (HttpRequestException exception)
		{
			string safeMessage = discardTransportMessage ? "" : SttSanitizer.RedactError(exception.Message);
			HttpRequestException sanitizedInner = new(
				exception.HttpRequestError,
				safeMessage.Length > 0 ? safeMessage : "语音服务网络请求失败",
				inner: null,
				exception.StatusCode);
			throw new VoiceProviderException(provider, VoiceFailureKind.Network, "语音服务网络请求失败", sanitizedInner);
		}
	}
}

/// <summary>
/// OpenAI TTS 适配器。
///
/// 新默认模型走 Realtime WebSocket 协议；显式配置的 tts-1/tts-1-hd/gpt-4o-mini-tts
/// 仍走旧 /v1/audio/speech，以兼容尚未迁移的自定义 OpenAI 兼容端点。
/// </summary>
public sealed class OpenAiTtsProvider : ITtsProvider, IAsyncDisposable
{
	/// <summary>OpenAI 当前推荐的实时 TTS 模型。</summary>
	public const string DefaultRealtimeModel = "gpt-realtime-2.1-mini";

	/// <summary>Realtime API 当前推荐的默认音色。</summary>
	public const string DefaultRealtimeVoice = "marin";

	private readonly HttpClient _httpClient;
	private readonly ConfigStore _config;
	private readonly Func<IRealtimeWebSocketTransport>? _transportFactory;
	private readonly object _realtimeGate = new();
	private OpenAiRealtimeTtsClient? _realtimeClient;
	private int _disposed;

	public OpenAiTtsProvider(HttpClient httpClient, ConfigStore config)
		: this(httpClient, config, null)
	{
	}

	internal OpenAiTtsProvider(HttpClient httpClient, ConfigStore config, Func<IRealtimeWebSocketTransport>? transportFactory)
	{
		_httpClient = httpClient;
		_config = config;
		_transportFactory = transportFactory;
	}

	public string Name => "openai";

	public async Task<EncodedAudio> SynthesizeAsync(string text, TtsSynthesizeOptions options, CancellationToken cancellationToken)
	{
		ThrowIfDisposed();
		string baseUrl = (_config.GetStringOr("tts_base_url", "") is {Length: > 0} saved ? saved : OpenAiRealtimeSttUriBuilder.DefaultBaseUrl).Trim().TrimEnd('/');
		string apiKey = NormalizeApiKey(_config.GetStringOr("tts_api_key", ""));
		string model = _config.GetStringOr("tts_model", DefaultRealtimeModel).Trim();
		if (model.Length == 0) model = DefaultRealtimeModel;

		if (UsesRealtimeApi(model))
		{
			Uri endpoint = OpenAiRealtimeSttUriBuilder.BuildRealtimeModelUri(baseUrl, model);
			string voice = NormalizeRealtimeVoice(options.Voice);
			OpenAiRealtimeTtsClient client = GetOrCreateRealtimeClient();
			return await client.SynthesizeAsync(
				new OpenAiRealtimeTtsClient.SynthesisRequest(endpoint, apiKey, model, voice, text, options),
				cancellationToken).ConfigureAwait(false);
		}

		return await SynthesizeSpeechApiAsync(baseUrl, apiKey, model, text, options, cancellationToken).ConfigureAwait(false);
	}

	/// <summary>判断模型是否必须使用 Realtime API；旧 Speech API 模型保持原 HTTP 协议。</summary>
	internal static bool UsesRealtimeApi(string model) =>
		model.Trim().StartsWith("gpt-realtime", StringComparison.OrdinalIgnoreCase);

	/// <summary>判断 OpenAI 已弃用的 Speech API 模型，用于服务商切换时迁移默认值。</summary>
	internal static bool IsDeprecatedSpeechModel(string model)
	{
		string normalized = model.Trim();
		return normalized.Equals("tts-1", StringComparison.OrdinalIgnoreCase)
			|| normalized.Equals("tts-1-hd", StringComparison.OrdinalIgnoreCase)
			|| normalized.StartsWith("gpt-4o-mini-tts", StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>判断声音名是否为 OpenAI 内建音色；自定义 voice_ 标识不在此列。</summary>
	internal static bool IsKnownOpenAiVoice(string voice) =>
		voice.Trim().ToLowerInvariant() is "alloy" or "ash" or "ballad" or "coral" or "echo"
			or "sage" or "shimmer" or "verse" or "marin" or "cedar" or "fable" or "nova" or "onyx";

	/// <summary>把旧 Speech API 专有音色映射到 Realtime 可用音色，不修改用户保存的配置。</summary>
	internal static string NormalizeRealtimeVoice(string? voice)
	{
		string normalized = (voice ?? "").Trim();
		if (normalized.Length == 0) return DefaultRealtimeVoice;
		string lower = normalized.ToLowerInvariant();
		return lower switch
		{
			"nova" => "marin",
			"fable" => "ballad",
			"onyx" => "cedar",
			"alloy" or "ash" or "ballad" or "coral" or "echo" or "sage" or "shimmer" or "verse" or "marin" or "cedar" => lower,
			_ => normalized,
		};
	}

	private async Task<EncodedAudio> SynthesizeSpeechApiAsync(
		string baseUrl,
		string apiKey,
		string model,
		string text,
		TtsSynthesizeOptions options,
		CancellationToken cancellationToken)
	{
		if (!baseUrl.EndsWith("/audio/speech", StringComparison.OrdinalIgnoreCase)) baseUrl += "/audio/speech";
		string voice = options.Voice is {Length: > 0} configuredVoice ? configuredVoice.Trim() : "nova";
		JsonObject payload = new()
		{
			["model"] = model,
			["input"] = text,
			["voice"] = CreateVoiceNode(voice),
			["speed"] = options.Speed,
			["response_format"] = "wav",
		};

		using HttpRequestMessage request = new(HttpMethod.Post, baseUrl)
		{
			Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
		};
		if (apiKey.Length > 0)
		{
			request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
		}

		using HttpResponseMessage response = await VoiceHttp.SendAsync(_httpClient, request, Name, cancellationToken);
		if (!response.IsSuccessStatusCode)
		{
			string error = await ReadErrorAsync(response, cancellationToken);
			if (apiKey.Length > 0) error = error.Replace(apiKey, "[redacted]", StringComparison.Ordinal);
			error = SttSanitizer.RedactError(error);
			throw new VoiceProviderException(
				Name, VoiceFailureKind.HttpRejected,
				$"OpenAI TTS 请求失败: HTTP {(int)response.StatusCode} {error}",
				httpStatusCode: (int)response.StatusCode);
		}
		return await VoiceHttpContent.ReadAudioAsync(response.Content, cancellationToken);
	}

	private static JsonNode CreateVoiceNode(string voice)
	{
		if (voice.StartsWith("voice_", StringComparison.Ordinal))
		{
			return new JsonObject { ["id"] = voice };
		}
		return JsonValue.Create(voice)!;
	}

	private OpenAiRealtimeTtsClient GetOrCreateRealtimeClient()
	{
		lock (_realtimeGate)
		{
			ThrowIfDisposed();
			return _realtimeClient ??= new OpenAiRealtimeTtsClient(_transportFactory);
		}
	}

	private static string NormalizeApiKey(string? apiKey)
	{
		if (string.IsNullOrWhiteSpace(apiKey)) return string.Empty;
		string trimmed = apiKey.Trim();
		if (trimmed.Any(char.IsControl))
		{
			throw new InvalidOperationException("OpenAI TTS API Key 包含无效控制字符");
		}
		return trimmed;
	}

	private void ThrowIfDisposed()
	{
		if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(OpenAiTtsProvider));
	}

	public async ValueTask DisposeAsync()
	{
		if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
		OpenAiRealtimeTtsClient? client;
		lock (_realtimeGate)
		{
			client = _realtimeClient;
			_realtimeClient = null;
		}
		if (client is not null)
		{
			await client.DisposeAsync().ConfigureAwait(false);
		}
	}

	private static async Task<string> ReadErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
	{
		try
		{
			byte[] bytes = await VoiceHttpContent.ReadBytesAsync(response.Content, cancellationToken, allowEmpty: true);
			return Encoding.UTF8.GetString(bytes);
		}
		catch (Exception exception) when (exception is InvalidOperationException or IOException)
		{
			return response.ReasonPhrase ?? "";
		}
	}
}

/// <summary>
/// 自定义 HTTP TTS 适配器。
///
/// POST tts_base_url, 请求体 {text, voice, speed}, 响应为带 Content-Type 的音频字节。
/// 原生后端仅支持 WAV，自定义服务须在服务端配置为输出 PCM WAV。
/// 响应仍保留真实编码与 MIME，播放端据此拒绝非 WAV。
/// </summary>
public sealed class CustomHttpTtsProvider(HttpClient httpClient, ConfigStore config) : ITtsProvider
{
	public string Name => "custom";

	public async Task<EncodedAudio> SynthesizeAsync(string text, TtsSynthesizeOptions options, CancellationToken cancellationToken)
	{
		string endpoint = config.GetStringOr("tts_base_url", "").Trim();
		if (endpoint.Length == 0) throw new InvalidOperationException("未配置自定义 TTS 请求端点 URL");
		if (!ChatEndpoint.TryCreateHttpUri(endpoint, out Uri? endpointUri) || endpointUri is null)
			throw new InvalidOperationException("自定义 TTS 请求端点 URL 格式无效");

		UrlAccessPolicy.EnsureAllowed(endpointUri, allowPrivate: true);
		JsonObject payload = new()
		{
			["text"] = text,
			["voice"] = options.Voice,
			["speed"] = options.Speed,
		};

		using HttpRequestMessage request = new(HttpMethod.Post, endpointUri)
		{
			Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
		};
		using HttpResponseMessage response = await VoiceHttp.SendAsync(httpClient, request, Name, cancellationToken);
		if (!response.IsSuccessStatusCode)
		{
			throw new VoiceProviderException(
				Name, VoiceFailureKind.HttpRejected,
				$"自定义 TTS 请求失败: HTTP {(int)response.StatusCode}",
				httpStatusCode: (int)response.StatusCode);
		}
		return await VoiceHttpContent.ReadAudioAsync(response.Content, cancellationToken);
	}
}

/// <summary>
/// GPT-SoVITS API 适配器 (官方 FastAPI /tts 端点; 本地端点显式允许私网)。
/// </summary>
public sealed class GptSoVitsTtsProvider(HttpClient httpClient, ConfigStore config) : ITtsProvider
{
	public string Name => "gpt_sovits";

	public async Task<EncodedAudio> SynthesizeAsync(string text, TtsSynthesizeOptions options, CancellationToken cancellationToken)
	{
		string baseUrl = (config.GetStringOr("gptsovits_base_url", "") is {Length: > 0} saved ? saved : "http://127.0.0.1:9880").Trim().TrimEnd('/');
		string refAudio = config.GetStringOr("gptsovits_ref_audio", "");
		string promptText = config.GetStringOr("gptsovits_prompt_text", "");
		string promptLang = config.GetStringOr("gptsovits_prompt_lang", "zh");
		string url = baseUrl.EndsWith("/tts", StringComparison.OrdinalIgnoreCase) ? baseUrl : $"{baseUrl}/tts";

		if (!ChatEndpoint.TryCreateHttpUri(baseUrl, out Uri? baseUri) || baseUri is null)
			throw new InvalidOperationException("GPT-SoVITS Base URL 格式无效");
		UrlAccessPolicy.EnsureAllowed(baseUri, allowPrivate: true);
		JsonObject payload = new()
		{
			["text"] = text,
			["text_lang"] = "zh",
			["ref_audio_path"] = refAudio,
			["prompt_text"] = promptText,
			["prompt_lang"] = promptLang,
			["speed_factor"] = options.Speed,
			["media_type"] = "wav",
			["streaming_mode"] = false,
		};

		// 有些 GPT-SoVITS 版本只实现 GET；POST 非成功或返回空内容时必须继续降级。
		EncodedAudio? post = null;
		try
		{
			post = await PostAsync(url, payload, cancellationToken);
		}
		catch (VoiceProviderException exception) when (exception.FailureKind == VoiceFailureKind.Network)
		{
			// 网络错误也尝试旧版 GET 路径；取消/超时仍由上层直接处理。
		}
		if (post is not null) return post;

		return await GetAsync(url, text, refAudio, promptText, promptLang, options.Speed, cancellationToken);
	}

	private async Task<EncodedAudio?> PostAsync(string url, JsonObject payload, CancellationToken cancellationToken)
	{
		using HttpRequestMessage request = new(HttpMethod.Post, url)
		{
			Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
		};
		using HttpResponseMessage response = await VoiceHttp.SendAsync(httpClient, request, Name, cancellationToken);
		if (!response.IsSuccessStatusCode) return null;

		string mime = AudioMime.Validate(response.Content.Headers.ContentType?.ToString());
		byte[] bytes = await VoiceHttpContent.ReadBytesAsync(response.Content, cancellationToken, allowEmpty: true);
		return bytes.Length == 0 ? null : AudioMime.ValidateEncoded(bytes, mime);
	}

	private async Task<EncodedAudio> GetAsync(
		string url, string text, string refAudio, string promptText, string promptLang, double speed, CancellationToken cancellationToken)
	{
		List<string> query =
		[
			$"text={Uri.EscapeDataString(text)}",
			"text_lang=zh",
			$"ref_audio_path={Uri.EscapeDataString(refAudio)}",
			$"prompt_text={Uri.EscapeDataString(promptText)}",
			$"prompt_lang={Uri.EscapeDataString(promptLang)}",
			$"speed_factor={speed.ToString(System.Globalization.CultureInfo.InvariantCulture)}",
			"media_type=wav",
			"streaming_mode=false",
		];
		using HttpRequestMessage request = new(HttpMethod.Get, $"{url}?{string.Join("&", query)}");
		using HttpResponseMessage response = await VoiceHttp.SendAsync(httpClient, request, Name, cancellationToken);
		if (!response.IsSuccessStatusCode)
		{
			throw new VoiceProviderException(
				Name, VoiceFailureKind.HttpRejected,
				$"GPT-SoVITS API 合成失败: HTTP {(int)response.StatusCode}",
				httpStatusCode: (int)response.StatusCode);
		}
		return await VoiceHttpContent.ReadAudioAsync(response.Content, cancellationToken);
	}
}

/// <summary>OpenAI Whisper 录音识别 (/v1/audio/transcriptions)。</summary>
public sealed class WhisperSttProvider(HttpClient httpClient, ConfigStore config) : ISttProvider
{
	/// <inheritdoc />
	public string ProviderId => "whisper";

	/// <inheritdoc />
	public SttMode Mode => SttMode.BatchCloud;

	/// <inheritdoc />
	public SttProviderCapabilities Capabilities { get; } = new()
	{
		SupportsBatch = true,
		SupportsRealtimePcm = false,
		SupportsIncrementalDelta = false,
		SupportsLanguageHint = true,
		SupportsLocalOffline = false,
		SupportsHardwareAcceleration = false,
		RequiredSampleRate = 16000,
		RequiredChannels = 1,
	};

	/// <summary>识别一段录音，保留 MediaRecorder 的 MIME 与文件名。</summary>
	public Task<string> TranscribeAsync(RecordedAudio audio, CancellationToken cancellationToken) =>
		TranscribeAsync(audio, new SttRequestOptions { Language = "zh" }, cancellationToken);

	/// <inheritdoc />
	public async Task<string> TranscribeAsync(RecordedAudio audio, SttRequestOptions options, CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(options);
		RecordedAudio validated = AudioMime.ValidateRecorded(audio.Bytes, audio.Mime, audio.FileName);
		string rawBaseUrl = !string.IsNullOrWhiteSpace(options.BaseUrl)
			? options.BaseUrl
			: config.GetStringOr("stt_base_url", "") is {Length: > 0} saved ? saved : OpenAiRealtimeSttUriBuilder.DefaultBaseUrl;
		Uri endpoint = OpenAiRealtimeSttUriBuilder.BuildBatchUri(rawBaseUrl);
		string apiKey = SttSanitizer.NormalizeApiKey(
			!string.IsNullOrWhiteSpace(options.ApiKey) ? options.ApiKey : config.GetStringOr("stt_api_key", ""));
		string model = !string.IsNullOrWhiteSpace(options.Model) ? options.Model.Trim() : "whisper-1";
		string? language = options.Language is null ? "zh" : options.Language.Trim();

		using MultipartFormDataContent form = new();
		ByteArrayContent file = new(validated.Bytes);
		file.Headers.TryAddWithoutValidation("Content-Type", validated.Mime);
		form.Add(file, "file", validated.FileName);
		form.Add(new StringContent(model), "model");
		if (!string.IsNullOrWhiteSpace(language)) form.Add(new StringContent(language), "language");

		using HttpRequestMessage request = new(HttpMethod.Post, endpoint) {Content = form};
		request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
		using HttpResponseMessage response = await VoiceHttp.SendAsync(httpClient, request, "whisper", cancellationToken, discardTransportMessage: true);
		if (!response.IsSuccessStatusCode)
		{
			throw new VoiceProviderException(
				"whisper", VoiceFailureKind.HttpRejected,
				$"Whisper 识别失败: HTTP {(int)response.StatusCode}",
				httpStatusCode: (int)response.StatusCode);
		}

		return await SttSanitizer.ReadTranscriptAsync(response.Content, ProviderId, cancellationToken);
	}

	/// <inheritdoc />
	public Task<IStreamingSttSession> OpenStreamingSessionAsync(SttRequestOptions options, CancellationToken cancellationToken = default) =>
		throw new NotSupportedException("Whisper 仅支持整段音频转写，不支持实时流式识别");
}
