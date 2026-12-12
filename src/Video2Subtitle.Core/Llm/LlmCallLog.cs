using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Video2Subtitle.Core.Diagnostics;
using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Llm;

internal sealed record LlmAttempt(DateTimeOffset Time, string Purpose, string Provider, string Model, string? ModelVersion,
    string? ThinkingLevel, string? CorrelationId, int Attempt, int? HttpStatus, long LatencyMs, LlmUsage? Usage,
    decimal? Cost, string? FinishReason, string Result, string? Error, string? BodyFile,
    string? Location, long RetryDelayMs, string? NextLocation, string? PreferredLocation = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Mode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? JobName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BatchEntry = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RequestedServiceTier = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ActualServiceTier = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? StructuredOutput = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? AdjustedParameters = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Endpoint = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Warning = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Billing = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ConversationId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ConversationCleanup = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WebSearch = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? SearchQueries = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SubscriptionQuota[]? Quota = null);

/// <summary>订阅额度窗口的占用比例（0～1）和重置时间，来自 Claude Code 每次调用附带的 rate_limit_event。</summary>
public sealed record SubscriptionQuota(string Window, double Utilization, DateTimeOffset ResetsAt);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(LlmAttempt))]
internal partial class LlmLogJson : JsonSerializerContext;

internal sealed class LlmCallLog(bool saveBodies, ProjectPaths? project)
{
    internal const string Completed = "完成", Failed = "失败", Canceled = "取消", Retry = "重试";
    internal const string Subscription = "subscription";
    internal const string WebSearchOn = "on", WebSearchUnsupported = "unsupported";

    private readonly string index = project?.Llm ?? Path.Combine(SettingsStore.AppDirectory, "logs", ProjectPaths.LlmFile);

    // 实时调用可保留已完成的请求结果，批量收据仍需在成功记账后才能推进。
    internal async Task AppendAsync(LlmAttempt attempt, string request, string? response, HttpRedactor redactor,
        Action<LlmAttempt, bool, string?>? observer = null, string? shortReason = null, bool bestEffort = false)
    {
        bool writeFailed = false;
        if (saveBodies)
        {
            string id = Guid.NewGuid().ToString("N")[..12];
            string relative = $"llm/{attempt.Purpose}/{attempt.Time:yyyyMMdd-HHmmss-fff}-{id}.json";
            var body = new JsonObject { ["request"] = SafeBody(request, redactor), ["response"] = SafeBody(response, redactor) };
            string bodyRoot = project?.DirectoryPath ?? SettingsStore.AppDirectory;
            try
            {
                await AtomicJson.WriteRawAsync(Path.Combine(bodyRoot, relative), Encoding.UTF8.GetBytes(body.ToJsonString(LogJson.Options)), CancellationToken.None);
                attempt = attempt with { BodyFile = relative };
            }
            catch (Exception ex) when (bestEffort && ex is (IOException or UnauthorizedAccessException)) { writeFailed = true; }
        }

        var entry = JsonSerializer.SerializeToNode(attempt, LlmLogJson.Default.LlmAttempt)!;
        Sanitize(entry, redactor);
        byte[] line = Encoding.UTF8.GetBytes(entry.ToJsonString(LogJson.Options) + "\n");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(index)!);
            // 写入者互斥，多个写入者（含多个 CLI 进程）共享同一日志时也能保留完整的一行。
            // Windows 靠写句柄的共享模式互斥。Unix 上 FileShare.Read 不互斥，FileMode.Append 也只在打开时定位到末尾，
            // 并发写会互相覆盖，所以另用锁文件互斥（不影响读取者）。
            await using var guard = OperatingSystem.IsWindows() ? null : await FileLock.WaitAsync(() => FileLock.Open(index + ".lock"), 200);
            await using var stream = await FileLock.WaitAsync(
                () => new FileStream(index, FileMode.Append, FileAccess.Write, FileShare.Read, 4096, useAsync: true), 200);
            await stream.WriteAsync(line);
        }
        catch (Exception ex) when (bestEffort && ex is (IOException or UnauthorizedAccessException)) { writeFailed = true; }

        if (observer != null)
        {
            try { observer(entry.Deserialize(LlmLogJson.Default.LlmAttempt)!, writeFailed, shortReason); }
            catch (Exception) { /* 通知失败不影响记账和调用结果。 */ }
        }
    }

    internal static string HttpStatusReason(int status) => UiCulture.Format(Messages.LlmLogHttpStatus, status);

    internal static string FailureReason(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: { } status } => HttpStatusReason((int)status),
        OperationCanceledException => Messages.RequestCanceled,
        TimeoutException => Messages.ModelRequestTimedOut,
        IOException or HttpRequestException => Messages.ModelNetworkError,
        LlmFormatException => Messages.TheModelOutputDoesNotMatchTheRequested,
        LlmTruncatedException => Messages.TheModelReachedTheOutputTokenLimit,
        LlmBlockedException => Messages.GenerationBlocked,
        _ => PipelineErrors.Classify(ex) switch
        {
            PipelineFailure.AntigravityModelSelection or PipelineFailure.ClaudeCodeModelSelection or PipelineFailure.CodexModelSelection => Messages.LlmLogModelSelection,
            PipelineFailure.AntigravityLogin => Messages.AntigravityLoginRequired,
            PipelineFailure.ClaudeCodeLogin => Messages.ClaudeCodeLoginRequired,
            PipelineFailure.CodexLogin => Messages.CodexLoginRequired,
            _ => Messages.LlmLogRequestError
        }
    };

    internal static JsonNode? SafeBody(string? raw, HttpRedactor redactor)
    {
        if (raw == null) return null;
        try
        {
            var node = JsonNode.Parse(raw);
            return Sanitize(node, redactor);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException) { return JsonValue.Create(redactor.Redact(raw)); }
    }

    private static JsonNode? Sanitize(JsonNode? node, HttpRedactor redactor)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<string>(out var text)) return JsonValue.Create(redactor.Redact(text));
            string original = value.ToJsonString();
            string safe = redactor.Redact(original);
            return safe == original ? node : JsonValue.Create(safe);
        }
        if (node is JsonObject obj)
        {
            foreach (var name in obj.Select(p => p.Key).ToArray())
            {
                if (name.ToLowerInvariant() is "authorization" or "access_token" or "refresh_token" or "private_key" or "api_key" or "x-goog-api-key")
                {
                    obj.Remove(name);
                    continue;
                }
                var old = obj[name];
                var clean = Sanitize(old, redactor);
                string safeName = redactor.Redact(name);
                if (name != safeName) obj.Remove(name);
                if (name != safeName || !ReferenceEquals(old, clean)) obj[safeName] = clean;
            }
        }
        if (node is JsonArray array)
            for (int i = 0; i < array.Count; i++)
            {
                var clean = Sanitize(array[i], redactor);
                if (!ReferenceEquals(array[i], clean)) array[i] = clean;
            }
        return node;
    }
}
