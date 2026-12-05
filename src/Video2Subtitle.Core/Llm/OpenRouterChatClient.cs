using System.Text.Json.Nodes;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Llm;

internal sealed class OpenRouterChatClient(AppSettings settings, LlmCallLog log, HttpClient? http)
    : LlmHttpClient(settings, log, http)
{
    protected override Task<LlmEndpoint> EndpointAsync(LlmRoute route, string location, CancellationToken ct)
    {
        string? key = Settings.OpenRouterKeyRef.ResolveEnvironment();
        if (string.IsNullOrWhiteSpace(key) || key.Any(c => c <= ' ' || c > '~'))
            throw new InvalidOperationException("OpenRouter 密钥未设置或格式无效");
        return Task.FromResult(new LlmEndpoint(new("https://openrouter.ai/api/v1/chat/completions"), key));
    }

    protected override JsonObject Payload(LlmRequest request, LlmSchema schema) => new()
    {
        ["model"] = request.Route.Model,
        ["max_tokens"] = request.MaxOutputTokens,
        ["temperature"] = request.Route.Temperature ?? 0.3,
        ["messages"] = new JsonArray(new JsonObject { ["role"] = "system", ["content"] = request.System },
            new JsonObject { ["role"] = "user", ["content"] = request.User }),
        ["response_format"] = schema.ToOpenRouter(request.Purpose.ToString().ToLowerInvariant()),
        ["provider"] = new JsonObject { ["require_parameters"] = true }
    };

    protected override LlmCompletion Parse(JsonObject body)
    {
        var choice = (body["choices"] as JsonArray)?.FirstOrDefault();
        var finish = (string?)choice?["finish_reason"];
        var usage = body["usage"];
        long thoughts = (long?)usage?["completion_tokens_details"]?["reasoning_tokens"] ?? 0;
        long completion = (long?)usage?["completion_tokens"] ?? 0;
        return new((string?)choice?["message"]?["content"] ?? "", (string?)body["model"], finish,
            usage == null ? null : new((long?)usage["prompt_tokens"] ?? 0, Math.Max(0, completion - thoughts),
                thoughts, (long?)usage["prompt_tokens_details"]?["cached_tokens"] ?? 0), (decimal?)usage?["cost"],
            PromptBlocked: choice?["message"]?["refusal"] != null);
    }
}
