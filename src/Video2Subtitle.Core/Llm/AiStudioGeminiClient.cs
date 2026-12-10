using Video2Subtitle.Core.Pipeline;
using System.Globalization;
using System.Text.Json.Nodes;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Llm;

internal sealed class AiStudioGeminiClient(AppSettings settings, LlmCallLog log, HttpClient? http)
    : GeminiClient(settings, log, http)
{
    protected override Task<LlmEndpoint> EndpointAsync(LlmRoute route, string location, CancellationToken ct)
    {
        string? key = Settings.AiStudio.ApiKey?.ResolveStored(PipelineFailure.AiStudioKey);
        if (string.IsNullOrWhiteSpace(key) || key.Any(c => c <= ' ' || c > '~'))
            throw new InvalidOperationException(Messages.InvalidAiStudioKey).WithFailure(PipelineFailure.AiStudioKey);
        if (string.IsNullOrEmpty(route.Model) || !Identifier().IsMatch(route.Model))
            throw new ArgumentException(Messages.TheAIStudioModelIDIsMissingOr);
        return Task.FromResult(new LlmEndpoint(new($"https://generativelanguage.googleapis.com/v1beta/models/{route.Model}:generateContent"), key));
    }

    protected override LlmPayload Payload(LlmRequest request, LlmSchema schema)
    {
        var payload = base.Payload(request, schema);
        if (request.Route.ServiceTier != ServiceTier.Standard)
            payload.Body["service_tier"] = request.Route.ServiceTier.ToString().ToLowerInvariant();
        return payload;
    }

    protected override void SetHeaders(HttpRequestMessage message, LlmRoute route, LlmEndpoint endpoint)
    {
        message.Headers.Add("x-goog-api-key", endpoint.Token);
        if (route.ServiceTier == ServiceTier.Flex)
            message.Headers.Add("X-Server-Timeout", Settings.AiStudio.FlexTimeoutSeconds.ToString(CultureInfo.InvariantCulture));
    }

    internal override TimeSpan RequestTimeout(LlmRoute route)
    {
        if (route.ServiceTier != ServiceTier.Flex) return base.RequestTimeout(route);
        int seconds = Settings.AiStudio.FlexTimeoutSeconds;
        // 留 30 秒接收响应。CancelAfter 支持的最大毫秒数为 uint.MaxValue - 1。
        if (seconds <= 0 || seconds > (uint.MaxValue - 1) / 1000 - 30)
            throw new ArgumentException(Messages.AiStudioFlexTimeoutSecondsIsOutOfRange);
        return TimeSpan.FromSeconds(seconds + 30);
    }
}
