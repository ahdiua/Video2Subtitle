using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Llm;

internal sealed class VertexGeminiClient(AppSettings settings, LlmCallLog log, HttpClient? http,
    Func<LlmRoute, string, CancellationToken, Task<LlmEndpoint>>? endpoint = null) : GeminiClient(settings, log, http)
{
    private readonly Func<LlmRoute, string, CancellationToken, Task<LlmEndpoint>> resolveEndpoint =
        endpoint ?? new VertexCredentials(settings.Vertex).EndpointAsync;

    protected override Task<LlmEndpoint> EndpointAsync(LlmRoute route, string location, CancellationToken ct) =>
        resolveEndpoint(route, location, ct);
}
