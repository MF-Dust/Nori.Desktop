namespace Nori.Core.Chat.Adapters;

/// <summary>Responses 与 Chat Completions 共用 OpenAI 模型目录协议。</summary>
public sealed class OpenAiResponsesAdapter(HttpClient httpClient) : IModelCatalogAdapter
{
	private readonly OpenAiChatAdapter _catalog = new(httpClient);

	public Task<IReadOnlyList<string>> FetchModelsAsync(
		string baseUrl,
		string apiKey,
		CancellationToken cancellationToken = default) =>
		_catalog.FetchModelsAsync(baseUrl, apiKey, cancellationToken);
}
