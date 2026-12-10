using System.Text.Json;
using Video2Subtitle.Core.Pipeline;
using System.Text.Json.Nodes;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Llm;

internal sealed class OpenRouterChatClient(AppSettings settings, LlmCallLog log, HttpClient? http)
    : ChatCompletionsClient(settings, log, http)
{
    protected override Task<LlmEndpoint> EndpointAsync(LlmRoute route, string location, CancellationToken ct)
    {
        string? key = Settings.OpenRouterKeyRef.ResolveStored(PipelineFailure.OpenRouterKey);
        if (string.IsNullOrWhiteSpace(key) || key.Any(c => c <= ' ' || c > '~'))
            throw new InvalidOperationException(Messages.InvalidOpenRouterKey).WithFailure(PipelineFailure.OpenRouterKey);
        return Task.FromResult(new LlmEndpoint(new("https://openrouter.ai/api/v1/chat/completions"), key));
    }

    // 手改设置文件可能填进别的值；require_parameters 下非法强度只会让请求失败，发送前拦下
    protected override ChatParameters Parameters(LlmRoute route)
    {
        if (route.ThinkingLevel != null && !LlmRoute.IsCompatibleEffort(route.ThinkingLevel))
            throw new ArgumentException(Messages.ForOpenRouterReasoningEffortLeaveBlankOrSelect);
        return base.Parameters(route);
    }

    protected override bool SupportsWebSearch => true;

    protected override void AddProviderParameters(JsonObject body, string? effort, bool webSearch)
    {
        body["provider"] = new JsonObject { ["require_parameters"] = true };
        if (effort != null) body["reasoning"] = new JsonObject { ["effort"] = effort };
        if (webSearch)
        {
            body["tools"] = new JsonArray(new JsonObject
            {
                ["type"] = "openrouter:web_search",
                ["parameters"] = new JsonObject
                {
                    ["max_uses"] = LlmPricing.MaxWebSearchUses,
                    ["max_results"] = 5
                }
            });
        }
    }

    protected override decimal? ReportedCost(JsonNode? usage)
    {
        if (!TryGetDecimal(usage?["cost"], out decimal cost)) return null;
        // BYOK 时 usage.cost 只含 OpenRouter 自身费用与搜索费，上游模型费用另记在 cost_details.upstream_inference_cost。
        if (IsTrue(usage?["is_byok"]) && TryGetDecimal(usage?["cost_details"]?["upstream_inference_cost"], out decimal upstream))
            return cost + upstream;
        return cost;
    }

    protected override int? ReportedSearchQueries(JsonNode? usage)
    {
        var node = usage?["server_tool_use_details"]?["web_search_requests"];
        if (node is not JsonValue json) return 0;
        if (json.TryGetValue(out JsonElement el))
            return el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long count) ? (int)Math.Clamp(count, 0, int.MaxValue) : 0;
        if (json.TryGetValue(out int i)) return Math.Max(0, i);
        if (json.TryGetValue(out long l)) return (int)Math.Clamp(l, 0, int.MaxValue);
        return 0;
    }

    private static bool TryGetDecimal(JsonNode? node, out decimal value)
    {
        value = 0;
        if (node is not JsonValue json) return false;
        if (json.TryGetValue(out JsonElement el))
            return el.ValueKind == JsonValueKind.Number && el.TryGetDecimal(out value);
        if (json.TryGetValue(out decimal d)) { value = d; return true; }
        if (json.TryGetValue(out long l)) { value = l; return true; }
        if (json.TryGetValue(out int i)) { value = i; return true; }
        if (json.TryGetValue(out double f) && double.IsFinite(f)) { value = (decimal)f; return true; }
        return false;
    }

    private static bool IsTrue(JsonNode? node) =>
        node is JsonValue json && (json.TryGetValue(out JsonElement el) ? el.ValueKind == JsonValueKind.True :
            json.TryGetValue(out bool b) && b);
}
