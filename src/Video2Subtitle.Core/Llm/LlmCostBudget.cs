using System.Text.Json;

namespace Video2Subtitle.Core.Llm;

public sealed class LlmBudgetException(string reason) : Exception(reason);

public sealed record TranslationUsageSummary(int Requests, long Input, long Cached, long Output, long Thoughts,
    int MissingUsage, decimal KnownCost, int UnknownCostRows)
{
    internal int SubscriptionRequests { get; init; }
    internal int RetryRequests { get; init; }
    internal int FailedRequests { get; init; }
}

public sealed class LlmCostBudget
{
    public decimal Limit { get; }
    internal string RunId { get; } = Guid.NewGuid().ToString("N");
    public bool IsLimited { get; } = true;
    internal decimal KnownCost { get { lock (sync) return knownCost; } }
    internal int UnknownRows { get { lock (sync) return unknownRows; } }
    internal decimal UpstreamSpent { get { lock (sync) return spent - collectedBatchCost; } }
    private decimal spent, reserved, knownCost, collectedBatchCost;
    private int unknownRows;
    private readonly object sync = new();
    private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public LlmCostBudget(decimal limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        Limit = limit;
    }

    public static LlmCostBudget FromLimits(decimal? explicitLimit, decimal settingsLimit) =>
        explicitLimit == null && settingsLimit == 0 ? new() : new(explicitLimit ?? settingsLimit);

    // 无上限运行也共用账本；无需供应商提供预估单价。
    internal LlmCostBudget() : this(decimal.MaxValue) => IsLimited = false;

    // 每个 HTTP 尝试各自预留。并行批占用额度时，等它们结算后再判断。
    internal async Task ReserveAsync(decimal amount, CancellationToken ct)
    {
        while (true)
        {
            Task wait;
            lock (sync)
            {
                if (spent >= Limit || spent + amount > Limit)
                    throw new LlmBudgetException(Messages.InsufficientBudget);
                if (spent + reserved + amount <= Limit)
                {
                    reserved += amount;
                    return;
                }
                wait = changed.Task;
            }
            await wait.WaitAsync(ct);
        }
    }

    internal void Settle(decimal reservation, decimal? charged)
    {
        lock (sync)
        {
            reserved -= reservation;
            spent += charged ?? reservation;
            if (charged.HasValue) knownCost += charged.Value;
            else unknownRows++;
            changed.SetResult();
            changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    // batch 的预留与去重由云任务收据维护；收集结束后只并入本次新增日志的费用。
    internal void RecordBatchCosts(decimal known, int unknown)
    {
        lock (sync)
        {
            spent += known;
            collectedBatchCost += known;
            knownCost += known;
            unknownRows += unknown;
        }
    }

    // 按本次组合的关联 ID 前缀归集，含失败组合中已产生的费用和格式重试。
    public static async Task<decimal?> ReadCostAsync(string path, string correlationPrefix, CancellationToken ct)
    {
        var (known, unknown) = await ReadCostsAsync(path, correlationPrefix, ct);
        return unknown == 0 ? known : null;
    }

    public static Task<(decimal Known, int UnknownRows)> ReadCostsAsync(string path, string correlationPrefix, CancellationToken ct) =>
        ReadCostsAsync(path, correlationPrefix, false, ct);

    internal static async Task<(decimal Known, int UnknownRows)> ReadCostsAsync(string path, string? correlationPrefix, bool batchOnly, CancellationToken ct)
    {
        decimal sum = 0;
        int unknown = 0;
        await foreach (var row in ReadRowsAsync(path, correlationPrefix, ct))
        {
            if (batchOnly && (!row.TryGetProperty("mode", out var mode) || mode.GetString() != "batch")) continue;
            AddCost(row, ref sum, ref unknown);
        }
        return (sum, unknown);
    }

    // 同一次命令触发的分析和断句不计入翻译或校对。
    public static Task<TranslationUsageSummary> ReadUsageAsync(string path, LlmPurpose purpose, string correlationPrefix, CancellationToken ct) =>
        ReadUsageAsync(path, purpose, correlationPrefix, null, null, ct);

    public static Task<TranslationUsageSummary> ReadTranslationUsageAsync(string path, string correlationPrefix, CancellationToken ct) =>
        ReadUsageAsync(path, LlmPurpose.Translate, correlationPrefix, ct);

    internal static async Task<TranslationUsageSummary> ReadUsageAsync(string path, LlmPurpose purpose, string? correlationPrefix,
        DateTimeOffset? since, string? batchJob, CancellationToken ct)
    {
        string purposeName = purpose.ToString().ToLowerInvariant();
        int requests = 0, missingUsage = 0, unknown = 0, subscription = 0;
        int retries = 0, failed = 0;
        long input = 0, cached = 0, output = 0, thoughts = 0;
        decimal cost = 0;
        await foreach (var row in ReadRowsAsync(path, correlationPrefix, ct))
        {
            if (!row.TryGetProperty("purpose", out var kind) || kind.GetString() != purposeName) continue;
            if (since.HasValue && (!row.TryGetProperty("time", out var time) || time.GetDateTimeOffset() < since)) continue;
            if (batchJob != null && (!row.TryGetProperty("jobName", out var job) || job.GetString() != batchJob)) continue;
            requests++;
            if (row.TryGetProperty("billing", out var billing) && billing.GetString() == LlmCallLog.Subscription) subscription++;
            if (row.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.String)
            {
                if (result.ValueEquals(LlmCallLog.Retry)) retries++;
                else if (result.ValueEquals(LlmCallLog.Failed) ||
                    row.TryGetProperty("mode", out var mode) && mode.GetString() == "batch" && !result.ValueEquals(LlmCallLog.Completed))
                    failed++;
            }
            AddCost(row, ref cost, ref unknown);
            if (row.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                input += Tokens(usage, "input");
                cached += Tokens(usage, "cached");
                output += Tokens(usage, "output");
                thoughts += Tokens(usage, "thoughts");
            }
            else missingUsage++;
        }
        return new(requests, input, cached, output, thoughts, missingUsage, cost, unknown)
            { SubscriptionRequests = subscription, RetryRequests = retries, FailedRequests = failed };

        static long Tokens(JsonElement usage, string name) => usage.TryGetProperty(name, out var n) ? n.GetInt64() : 0;
    }

    private static void AddCost(JsonElement row, ref decimal sum, ref int unknown)
    {
        if (row.TryGetProperty("cost", out var cost) && cost.ValueKind == JsonValueKind.Number) sum += cost.GetDecimal();
        else if (!row.TryGetProperty("httpStatus", out var status) || status.ValueKind != JsonValueKind.Number ||
            status.GetInt32() is >= 200 and < 300) unknown++;
    }

    private static async IAsyncEnumerable<JsonElement> ReadRowsAsync(string path, string? correlationPrefix,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        if (!File.Exists(path)) yield break;
        // 工作台可能在阶段进行中读取账本。允许记账线程继续追加或替换文件。
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            JsonDocument parsed;
            try { parsed = JsonDocument.Parse(line); }
            catch (JsonException) when (correlationPrefix == null)
            {
                if (await reader.ReadLineAsync(ct) == null) break;
                throw;
            }
            using var doc = parsed;
            var row = doc.RootElement;
            if (correlationPrefix != null && (!row.TryGetProperty("correlationId", out var id) ||
                id.GetString()?.StartsWith(correlationPrefix + "/", StringComparison.Ordinal) != true)) continue;
            yield return row;
        }
    }
}
