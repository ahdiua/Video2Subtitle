using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Llm;

internal abstract partial class GeminiClient(AppSettings settings, LlmCallLog log, HttpClient? http) : LlmHttpClient(settings, log, http)
{
    private static readonly ConcurrentDictionary<(LlmProvider Provider, string Model), byte> UnsupportedWebSearch = new();

    [GeneratedRegex(@"\A[a-zA-Z0-9][a-zA-Z0-9.-]*\z")]
    internal static partial Regex Identifier();

    [GeneratedRegex(@"\b(?:tools?|google_search|googlesearch|google\s+search|grounding)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WebSearchRejection();

    protected override LlmPayload Payload(LlmRequest request, LlmSchema schema)
    {
        bool requested = request.WebSearch;
        bool unsupported = requested && UnsupportedWebSearch.ContainsKey((request.Route.Provider, request.Route.Model));
        bool enableSearch = requested && !unsupported;
        return new(RenderRequest(request, schema, enableSearch),
            WebSearch: requested ? (enableSearch ? LlmCallLog.WebSearchOn : LlmCallLog.WebSearchUnsupported) : null);
    }

    protected override bool Adjust(LlmRoute route, LlmPayload sent, int status, string rejection)
    {
        if (status != 400 || sent.WebSearch != LlmCallLog.WebSearchOn || !sent.Body.ContainsKey("tools"))
            return false;
        if (!WebSearchRejection().IsMatch(ErrorMessage(rejection))) return false;
        UnsupportedWebSearch[(route.Provider, route.Model)] = 0;
        return true;
    }

    private static string ErrorMessage(string raw)
    {
        try
        {
            var node = JsonNode.Parse(raw);
            var body = node as JsonObject ?? (node as JsonArray)?.FirstOrDefault() as JsonObject;
            if (body?["error"] is JsonObject obj && obj["message"]?.ToString() is { Length: > 0 } msg) return msg;
            if (body?["error"] is JsonValue val && val.ToString() is { Length: > 0 } err) return err;
        }
        catch (JsonException) { }
        return raw;
    }

    internal static JsonObject RenderRequest(LlmRequest request, LlmSchema schema) =>
        RenderRequest(request, schema, request.WebSearch);

    internal static JsonObject RenderRequest(LlmRequest request, LlmSchema schema, bool webSearch)
    {
        string? level = request.Route.ThinkingLevel?.ToUpperInvariant();
        string model = request.Route.Model;
        if (level != null && !(level is "LOW" or "MEDIUM" or "HIGH"
            || level == "XHIGH" && model.StartsWith("gemini-4-hydrogen", StringComparison.Ordinal)
            || level == "MINIMAL" && model.StartsWith("gemini-3.5-", StringComparison.Ordinal)))
            throw new ArgumentException(UiCulture.Format(Messages.ModelDoesNotSupportReasoningEffortUseLOW, model, level));

        var config = new JsonObject { ["responseMimeType"] = "application/json", ["responseSchema"] = schema.ToVertex(),
            ["maxOutputTokens"] = request.MaxOutputTokens };
        if (level != null) config["thinkingConfig"] = new JsonObject { ["thinkingLevel"] = level };
        var body = new JsonObject
        {
            ["systemInstruction"] = new JsonObject { ["parts"] = Parts(request.System) },
            ["contents"] = new JsonArray(new JsonObject { ["role"] = "user", ["parts"] = Parts(request.User) }),
            ["generationConfig"] = config
        };
        if (webSearch)
            body["tools"] = new JsonArray(new JsonObject { ["googleSearch"] = new JsonObject() });
        return body;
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
        int searchQueries = CountSearchQueries(candidate?["groundingMetadata"]?["webSearchQueries"] as JsonArray);
        return new(text, (string?)body["modelVersion"], finish, usage == null ? null :
            new((long?)usage["promptTokenCount"] ?? 0, (long?)usage["candidatesTokenCount"] ?? 0,
                (long?)usage["thoughtsTokenCount"] ?? 0, (long?)usage["cachedContentTokenCount"] ?? 0),
            PromptBlocked: block != null, SearchQueries: searchQueries);
    }

    private static int CountSearchQueries(JsonArray? queries)
    {
        if (queries == null || queries.Count == 0) return 0;
        HashSet<string> unique = new(StringComparer.OrdinalIgnoreCase);
        foreach (var item in queries)
        {
            if (item is JsonValue value && value.TryGetValue(out string? query) && !string.IsNullOrWhiteSpace(query))
                unique.Add(query.Trim());
        }
        return unique.Count;
    }
}
