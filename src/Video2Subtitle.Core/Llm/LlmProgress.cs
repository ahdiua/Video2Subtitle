using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Workspace;

namespace Video2Subtitle.Core.Llm;

internal sealed class LlmProgress(AppSettings settings, IProgress<PipelineProgress> progress, string path,
    LlmPurpose purpose, string correlation) : IAsyncDisposable
{
    private readonly DateTimeOffset started = DateTimeOffset.UtcNow;
    private int requests;
    private StageName Stage => purpose switch
    {
        LlmPurpose.Split => StageName.Segment,
        LlmPurpose.Analyze => StageName.Analyze,
        LlmPurpose.Proofread => StageName.Proofread,
        LlmPurpose.Annotate => StageName.Annotate,
        _ => StageName.Translate
    };

    internal static LlmProgress? Start(AppSettings settings, IProgress<PipelineProgress>? progress, string path,
        LlmPurpose purpose, string correlation) => progress == null ? null : new(settings, progress, path, purpose, correlation);

    internal ILlmClient Observe(ILlmClient client) => new ObservedClient(client, ReportAttempt);

    private void ReportAttempt(LlmAttempt attempt, bool writeFailed, string? shortReason)
    {
        Interlocked.Increment(ref requests);
        Report(settings, progress, Stage, FormatAttempt(attempt, shortReason));
        if (writeFailed) Report(settings, progress, Stage, Messages.LlmLogWriteFailed);
    }

    public ValueTask DisposeAsync() => requests == 0 ? ValueTask.CompletedTask :
        new(ReportSummaryAsync(settings, progress, Stage, path, purpose, correlation, started, null, null));

    internal static Task ReportBatchAsync(AppSettings settings, IProgress<PipelineProgress>? progress, string path,
        string job, int round) => progress == null ? Task.CompletedTask :
        ReportSummaryAsync(settings, progress, StageName.Translate, path, LlmPurpose.Translate, null, null, job, round);

    private static async Task ReportSummaryAsync(AppSettings settings, IProgress<PipelineProgress> progress, StageName stage,
        string path, LlmPurpose purpose, string? correlation, DateTimeOffset? since, string? job, int? round)
    {
        try
        {
            var totals = await LlmCostBudget.ReadUsageAsync(path, purpose, correlation, since, job, CancellationToken.None);
            if (totals.Requests != 0) Report(settings, progress, stage, FormatSummary(totals, round));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException)
        {
            Report(settings, progress, stage, Messages.LlmLogSummaryReadFailed);
        }
    }

    private static void Report(AppSettings settings, IProgress<PipelineProgress> progress, StageName stage, string message)
    {
        try
        {
            string safe = SettingsChecks.Redact(message, settings).ReplaceLineEndings(" ");
            progress.Report(new(stage, PipelineEvent.Log, 0, 0, 0, safe));
        }
        catch (Exception) { /* 日志接收方的异常不影响运行。 */ }
    }

    internal static string FormatAttempt(LlmAttempt attempt, string? shortReason = null)
    {
        string model = attempt.Model;
        if (attempt.ThinkingLevel is { Length: > 0 } effort) model += " " + effort;
        if (LlmRoute.TryParseTier(attempt.RequestedServiceTier, out var tier) && tier != ServiceTier.Standard)
            model += " " + tier;
        if (LlmRoute.TryParseTier(attempt.ActualServiceTier, out var actual) && actual != tier)
            model += $" → {actual}";
        string reason = shortReason ?? Messages.LlmLogRequestError;
        string? status = null;
        if (attempt.Result == LlmCallLog.Retry)
        {
            status = attempt.RetryDelayMs == 0
                ? UiCulture.Format(Messages.LlmLogRetryImmediately, reason, attempt.Attempt + 1)
                : UiCulture.Format(Messages.LlmLogRetry, reason, attempt.RetryDelayMs / 1000d, attempt.Attempt + 1);
            if (attempt.NextLocation != null) status += UiCulture.Format(Messages.LlmLogRetryRegion, attempt.NextLocation);
        }
        else if (attempt.Result == LlmCallLog.Failed)
            status = UiCulture.Format(Messages.LlmLogFailure, reason);
        else if (attempt.Result == LlmCallLog.Canceled) status = Messages.RequestCanceled;

        double seconds = attempt.LatencyMs / 1000d;
        string number = attempt.Attempt > 1 ? UiCulture.Format(Messages.LlmLogAttempt, attempt.Attempt) : "";
        bool hasAccounting = attempt.HttpStatus is >= 200 and < 300 || attempt.Cost is > 0 ||
            attempt.Usage is { Input: not 0 } or { Output: not 0 } or { Thoughts: not 0 } or { Cached: not 0 };
        string searches = attempt.SearchQueries is int count and > 0 ? UiCulture.Format(Messages.LlmLogSearches, count) : "";
        if (attempt.Quota is { Length: > 0 } quota)
            searches += UiCulture.Format(Messages.LlmLogQuota, string.Join(Messages.ListSeparator, quota.Select(q =>
                UiCulture.Format(Messages.LlmLogQuotaWindow, ClaudeCodeClient.WindowName(q.Window, shortName: true), q.Utilization))));
        if (status != null && !hasAccounting)
            return UiCulture.Format(Messages.LlmLogAttemptStatusLine, model, status, seconds, number) + searches;

        string detail = attempt.Usage is { } usage
            ? UiCulture.Format(Messages.LlmLogUsage, usage.Input, usage.Cached, usage.Output + usage.Thoughts, usage.Thoughts)
            : Messages.LlmLogUsageUnknown;
        string cost = attempt.Billing == LlmCallLog.Subscription ? Messages.LlmLogSubscription :
            attempt.Cost is decimal amount ? WorkspaceProgress.Cost(amount) : Messages.LlmLogCostUnknown;
        if (status != null) detail = UiCulture.Format(Messages.LlmLogWithStatus, status, detail);
        return UiCulture.Format(Messages.LlmLogAttemptLine, model, detail, cost, seconds, number) + searches;
    }

    internal static string FormatSummary(TranslationUsageSummary totals, int? round = null)
    {
        double cacheRatio = totals.Input == 0 ? 0 : (double)totals.Cached / totals.Input;
        string usage = totals.MissingUsage == totals.Requests ? Messages.LlmLogUsageUnknown :
            UiCulture.Format(Messages.LlmLogSummaryUsage, totals.Input, totals.Cached, cacheRatio, totals.Output + totals.Thoughts, totals.Thoughts);
        string cost = totals.SubscriptionRequests == totals.Requests ? Messages.LlmLogSubscription :
            UiCulture.Format(Messages.LlmLogKnownCost, WorkspaceProgress.Cost(totals.KnownCost));
        string attempts = (totals.RetryRequests, totals.FailedRequests) switch
        {
            (> 0, > 0) => UiCulture.Format(Messages.LlmLogRetryAndFailureCount, totals.RetryRequests, totals.FailedRequests),
            (> 0, _) => UiCulture.Format(Messages.LlmLogRetryCount, totals.RetryRequests),
            (_, > 0) => UiCulture.Format(Messages.LlmLogFailureCount, totals.FailedRequests),
            _ => ""
        };
        string text = round is int number ? UiCulture.Format(Messages.LlmLogBatchSummary, number, totals.Requests, usage, cost, attempts) :
            UiCulture.Format(Messages.LlmLogSummary, totals.Requests, usage, cost, attempts);
        if (totals.MissingUsage > 0) text += UiCulture.Format(Messages.LlmLogMissingUsageRows, totals.MissingUsage);
        if (totals.UnknownCostRows > 0) text += UiCulture.Format(Messages.LlmLogUnknownCostRows, totals.UnknownCostRows);
        return text;
    }

    private sealed class ObservedClient(ILlmClient client, Action<LlmAttempt, bool, string?> observer) : ILlmClient
    {
        public Task<LlmResult<T>> GenerateJsonAsync<T>(LlmRequest request, LlmSchema schema, JsonTypeInfo<T> type, CancellationToken ct) =>
            client.GenerateJsonAsync(request with { CallObserver = observer }, schema, type, ct);
    }
}
