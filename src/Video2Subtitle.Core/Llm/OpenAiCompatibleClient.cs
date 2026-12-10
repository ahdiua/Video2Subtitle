using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Llm;

internal sealed class OpenAiCompatibleClient(AppSettings settings, LlmCallLog log, HttpClient? http)
    : ChatCompletionsClient(settings, log, http)
{
    private static readonly ConcurrentDictionary<(string Endpoint, string Model), ChatParameters> Learned = new();
    private OpenAiEndpointSettings Endpoint => Settings.OpenAiCompatible;

    protected override Task<LlmEndpoint> EndpointAsync(LlmRoute route, string location, CancellationToken ct) =>
        Task.FromResult(new LlmEndpoint(Endpoint.Resource("chat/completions"), Endpoint.Token()));

    internal override TimeSpan RequestTimeout(LlmRoute route) => TimeSpan.FromSeconds(Endpoint.TimeoutSeconds);

    protected override ChatParameters Parameters(LlmRoute route)
    {
        Endpoint.Validate(true);
        if (route.ThinkingLevel != null && !LlmRoute.IsCompatibleEffort(route.ThinkingLevel))
            throw new ArgumentException(Messages.ForOpenAICompatibleReasoningEffortLeaveBlankOr);
        var saved = Learned.GetValueOrDefault((route.Endpoint!, route.Model)) ?? new();
        return Endpoint.StructuredOutput == StructuredOutputMode.Auto ? saved : saved with { Format = Endpoint.StructuredOutput };
    }

    protected override void AddProviderParameters(JsonObject body, string? effort, bool webSearch)
    {
        if (effort != null) body["reasoning_effort"] = effort;
    }

    protected override bool Adjust(LlmRoute route, LlmPayload sent, int status, string rejection)
    {
        var (param, message, code) = ErrorFields(rejection);
        bool Rejected(string name)
        {
            if (code == "invalid_json_schema" || message.Contains("invalid schema") || message.Contains("schema keyword")) return false;
            if (param.Length > 0 && param != name && !(name == "response_format" && param == "response_format.type")) return false;
            if (param.Length > 0 && (code is "unsupported_parameter" or "unsupported_value" or "unknown_parameter" ||
                Regex.IsMatch(message, @"not support|unsupported|not allowed|not permitted|unrecognized|only (?:the )?default|only support")))
                return true;
            // 无 param 的服务只接受直接点名参数的拒绝。忽略列举的请求正文与不合法 schema 内部的关键字。
            string field = @"['""`]?\b" + name + @"\b['""`]?";
            return Regex.IsMatch(message,
                @"(?:unsupported|unknown|unrecognized|unexpected)\s+(?:(?:request )?(?:parameter|argument|field|type|value)\s*)?[:=]?\s*" + field +
                @"|(?:does not support|doesn't support|not support(?:ed)?)\s+(?:the\s+)?" + field +
                "|" + field + @"(?:\s+(?:parameter|type|value))?\s*:?\s*(?:is |was )?(?:not (?:supported|allowed|permitted)|unsupported|only supports?|does not support|must be (?:the default|1\b))");
        }

        Func<ChatParameters, ChatParameters> update;
        const string completionField = @"['""`]?(?:max_completion_tokens)\b['""`]?";
        bool needsCompletionTokens = Regex.IsMatch(message,
            @"\b(?:use|requires?|switch to|replaced by|required parameter:)\s+" + completionField +
            "|" + completionField + @"\s+(?:is required|must be provided)") ||
            param == "max_completion_tokens" && code == "missing_required_parameter";
        if (sent.Body.ContainsKey("max_tokens") && param is "" or "max_tokens" or "max_completion_tokens" && needsCompletionTokens)
            update = p => p with { CompletionTokens = true };
        else if (sent.Body.ContainsKey("temperature") && Rejected("temperature"))
            update = p => p with { OmitTemperature = true };
        else if (sent.Body.ContainsKey("reasoning_effort") && Rejected("reasoning_effort"))
            update = p => p with { OmitEffort = true };
        else if (Endpoint.StructuredOutput == StructuredOutputMode.Auto && sent.Format is StructuredOutputMode.JsonSchema or StructuredOutputMode.JsonObject &&
            (Rejected("response_format") || Rejected(sent.Format == StructuredOutputMode.JsonSchema ? "json_schema" : "json_object")))
        {
            var next = sent.Format == StructuredOutputMode.JsonSchema ? StructuredOutputMode.JsonObject : StructuredOutputMode.PromptOnly;
            update = p => p with { Format = p.Format > next ? p.Format : next };
        }
        else return false;
        // 合并同时在途的不同拒绝。每次重发都比被拒的请求少一个参数或低一级格式。
        Learned.AddOrUpdate((route.Endpoint!, route.Model), _ => update(new()), (_, current) => update(current));
        return true;
    }

    private static (string Param, string Message, string Code) ErrorFields(string raw)
    {
        try
        {
            var body = JsonNode.Parse(raw) as JsonObject;
            var error = body?["error"] ?? body;
            if (error is JsonObject obj)
                return (obj["param"]?.ToString().ToLowerInvariant() ?? "", obj["message"]?.ToString().ToLowerInvariant() ?? "",
                    obj["code"]?.ToString().ToLowerInvariant() ?? "");
            return ("", (error as JsonValue)?.ToString().ToLowerInvariant() ?? "", "");
        }
        catch (JsonException) { return ("", raw.ToLowerInvariant(), ""); }
    }
}
