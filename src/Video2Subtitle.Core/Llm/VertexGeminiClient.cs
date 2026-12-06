using System.Text.Json.Nodes;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Llm;

internal sealed class VertexGeminiClient(AppSettings settings, LlmCallLog log, HttpClient? http,
    Func<LlmRoute, string, CancellationToken, Task<LlmEndpoint>>? endpoint = null) : LlmHttpClient(settings, log, http)
{
    private readonly Func<LlmRoute, string, CancellationToken, Task<LlmEndpoint>> resolveEndpoint =
        endpoint ?? new VertexCredentials(settings.Vertex).EndpointAsync;

    protected override Task<LlmEndpoint> EndpointAsync(LlmRoute route, string location, CancellationToken ct) => resolveEndpoint(route, location, ct);

    protected override JsonObject Payload(LlmRequest request, LlmSchema schema) => RenderRequest(request, schema);

    internal static JsonObject RenderRequest(LlmRequest request, LlmSchema schema)
    {
        string? level = request.Route.ThinkingLevel?.ToUpperInvariant();
        string model = request.Route.Model;
        if (level != null && !(level is "LOW" or "MEDIUM" or "HIGH"
            || level == "XHIGH" && model.StartsWith("gemini-4-hydrogen", StringComparison.Ordinal)
            || level == "MINIMAL" && model.StartsWith("gemini-3.5-", StringComparison.Ordinal)))
            throw new ArgumentException($"模型 {model} 不支持思考档位 {level}，可使用 LOW、MEDIUM 或 HIGH");

        var config = new JsonObject { ["responseMimeType"] = "application/json", ["responseSchema"] = schema.ToVertex(),
            ["maxOutputTokens"] = request.MaxOutputTokens };
        if (level != null) config["thinkingConfig"] = new JsonObject { ["thinkingLevel"] = level };
        return new()
        {
            ["systemInstruction"] = new JsonObject { ["parts"] = Parts(request.System) },
            ["contents"] = new JsonArray(new JsonObject { ["role"] = "user", ["parts"] = Parts(request.User) }),
            ["generationConfig"] = config
        };
    }

    private static JsonArray Parts(string text) => new(new JsonObject { ["text"] = text });

    protected override LlmCompletion Parse(JsonObject body) => ParseResponse(body);

    internal static LlmCompletion ParseResponse(JsonObject body)
    {
        var candidate = (body["candidates"] as JsonArray)?.FirstOrDefault();
        var block = (string?)body["promptFeedback"]?["blockReason"];
        var finish = (string?)candidate?["finishReason"] ?? block;
        var parts = candidate?["content"]?["parts"] as JsonArray;
        var text = parts == null ? "" : string.Concat(parts.Where(p => (bool?)p?["thought"] != true).Select(p => (string?)p?["text"]));
        var usage = body["usageMetadata"];
        return new(text, (string?)body["modelVersion"], finish, usage == null ? null :
            new((long?)usage["promptTokenCount"] ?? 0, (long?)usage["candidatesTokenCount"] ?? 0,
                (long?)usage["thoughtsTokenCount"] ?? 0, (long?)usage["cachedContentTokenCount"] ?? 0), PromptBlocked: block != null);
    }
}
