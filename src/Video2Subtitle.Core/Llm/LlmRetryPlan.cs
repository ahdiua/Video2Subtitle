using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using Video2Subtitle.Core.Diagnostics;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Llm;

// 每次逻辑调用独立计数。换区重置该区的失败次数，保留整次调用的退避预算。
internal sealed class LlmRetryPlan
{
    private readonly bool vertex;
    private readonly bool bounded;
    private readonly string[] locations;
    private readonly int quotaAttempts;
    private readonly TimeSpan budget;
    private int index, regionFailures, quotaFailures, transientFailures;
    internal string Location => locations[index];
    internal string? PreferredLocation { get; }
    internal bool SwitchedAfterQuota { get; private set; }
    internal TimeSpan TotalWait { get; private set; }

    // cli：agy、claude 这类订阅 CLI 自己的重试次数和等待预算。
    internal LlmRetryPlan(LlmProvider provider, VertexSettings settings, string? preferredLocation = null,
        AiStudioSettings? studio = null, (int MaxAttempts, int RetryWaitBudgetSeconds)? cli = null)
    {
        vertex = provider == LlmProvider.Vertex;
        bounded = provider == LlmProvider.AiStudio || provider.UsesSubscription();
        if (bounded)
        {
            studio ??= new();
            quotaAttempts = cli?.MaxAttempts ?? studio.MaxAttempts;
            int seconds = cli?.RetryWaitBudgetSeconds ?? studio.RetryWaitBudgetSeconds;
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(quotaAttempts);
            ArgumentOutOfRangeException.ThrowIfNegative(seconds);
            budget = TimeSpan.FromSeconds(seconds);
            locations = [""];
            return;
        }
        if (vertex)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(settings.RateLimitMaxAttempts);
            ArgumentOutOfRangeException.ThrowIfNegative(settings.RetryWaitBudgetSeconds);
        }
        quotaAttempts = settings.RateLimitMaxAttempts;
        budget = vertex ? TimeSpan.FromSeconds(settings.RetryWaitBudgetSeconds) : TimeSpan.MaxValue;
        locations = vertex ? (settings.FallbackLocations ?? []).Prepend(settings.Location)
            .Select(s => !string.IsNullOrWhiteSpace(s) ? s.Trim().ToLowerInvariant() : throw new ArgumentException(Messages.AVertexRegionIsRequired))
            .Distinct(StringComparer.Ordinal).ToArray() : [""];
        if (vertex && locations.Length > 1 && preferredLocation != null && locations.Contains(preferredLocation))
        {
            PreferredLocation = preferredLocation;
            locations = [preferredLocation, .. locations.Where(s => s != preferredLocation)];
        }
    }

    internal TimeSpan? Next(int? status, string? body = null, RetryConditionHeaderValue? retryAfter = null)
    {
        regionFailures++;
        if (bounded)
        {
            if (regionFailures >= quotaAttempts || status is not (null or 408 or 429 or >= 500)) return null;
            var wait = RetryInfo(body) ?? retryAfter?.Delta ?? (retryAfter?.Date - DateTimeOffset.UtcNow)
                ?? FullJitter(regionFailures, Random.Shared.NextDouble());
            return Reserve(wait < TimeSpan.Zero ? TimeSpan.Zero : wait);
        }
        if (vertex && (status == 429 || status.HasValue && ResourceExhausted(body)))
        {
            quotaFailures++;
            bool tryingPreference = index == 0 && PreferredLocation != null;
            if (!tryingPreference && regionFailures < quotaAttempts && TotalWait < budget)
            {
                var wait = retryAfter?.Delta ?? (retryAfter?.Date - DateTimeOffset.UtcNow)
                    ?? FullJitter(quotaFailures, Random.Shared.NextDouble());
                var allowed = Reserve(wait < TimeSpan.Zero ? TimeSpan.Zero : wait);
                if (allowed.HasValue) return allowed;
            }
            var next = NextLocation();
            SwitchedAfterQuota |= next.HasValue;
            return next;
        }
        // 后备区域不提供该模型时仍可尝试后续区域。鉴权、参数等错误立即交还调用者。
        if (vertex && (index > 0 || PreferredLocation != null) && status == 404) return NextLocation();
        bool transient = status is null or 500 or 503 or 504 || !vertex && (status is 408 or 429 || status >= 500);
        if (!transient || ++transientFailures >= 3 || quotaFailures > 0 && regionFailures >= quotaAttempts) return null;
        return Reserve(HttpDiagnostics.RetryDelay(transientFailures - 1, status == 429 ? retryAfter : null));
    }

    internal static TimeSpan FullJitter(int failure, double sample) =>
        TimeSpan.FromMilliseconds(Math.Floor(sample * Math.Min(60_000, 2000 << Math.Min(failure - 1, 5))));

    private TimeSpan? Reserve(TimeSpan delay)
    {
        if (delay > budget - TotalWait) return null;
        TotalWait += delay;
        return delay;
    }

    private TimeSpan? NextLocation()
    {
        if (index + 1 == locations.Length) return null;
        index++;
        regionFailures = quotaFailures = transientFailures = 0;
        return TimeSpan.Zero;
    }

    private static bool ResourceExhausted(string? body)
    {
        if (body == null || !body.Contains("RESOURCE_EXHAUSTED", StringComparison.Ordinal)) return false;
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.Object && error.TryGetProperty("status", out var status)
                && status.ValueKind == JsonValueKind.String && status.GetString() == "RESOURCE_EXHAUSTED";
        }
        catch (JsonException) { return false; }
    }

    private static TimeSpan? RetryInfo(string? body)
    {
        if (body == null || !body.Contains("google.rpc.RetryInfo", StringComparison.Ordinal)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("error", out var error) ||
                error.ValueKind != JsonValueKind.Object || !error.TryGetProperty("details", out var details) ||
                details.ValueKind != JsonValueKind.Array) return null;
            foreach (var detail in details.EnumerateArray())
            {
                if (detail.ValueKind != JsonValueKind.Object || !detail.TryGetProperty("@type", out var type) ||
                    type.ValueKind != JsonValueKind.String || !type.ValueEquals("type.googleapis.com/google.rpc.RetryInfo") ||
                    !detail.TryGetProperty("retryDelay", out var delay) ||
                    delay.ValueKind != JsonValueKind.String || delay.GetString() is not { } value || !value.EndsWith('s') ||
                    !decimal.TryParse(value.AsSpan(0, value.Length - 1), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds))
                    continue;
                return seconds >= (decimal)long.MaxValue / TimeSpan.TicksPerSecond ? TimeSpan.MaxValue :
                    TimeSpan.FromTicks((long)(seconds * TimeSpan.TicksPerSecond));
            }
        }
        catch (JsonException) { }
        return null;
    }
}
