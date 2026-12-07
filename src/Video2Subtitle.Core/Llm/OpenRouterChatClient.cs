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

    protected override void AddProviderParameters(JsonObject body, string? effort)
    {
        body["provider"] = new JsonObject { ["require_parameters"] = true };
        if (effort != null) body["reasoning"] = new JsonObject { ["effort"] = effort };
    }

    protected override decimal? ReportedCost(JsonNode? usage) => (decimal?)usage?["cost"];
}
