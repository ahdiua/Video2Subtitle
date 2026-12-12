using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Video2Subtitle.Core.Diagnostics;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Workspace;

namespace Video2Subtitle.Core.Llm;

internal sealed class CodexClient(AppSettings settings, LlmCallLog log, IProcessRunner process) : ILlmClient
{
    public async Task<LlmResult<T>> GenerateJsonAsync<T>(LlmRequest request, LlmSchema schema, JsonTypeInfo<T> type, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var route = request.Route.ValidateCliRoute();
        var options = settings.Codex;
        SettingsLimits.ValidateCodex(options);
        var retry = new LlmRetryPlan(route.Provider, settings.Vertex, cli: (options.MaxAttempts, options.RetryWaitBudgetSeconds));
        var timer = Stopwatch.StartNew();
        for (int attempt = 1; ; attempt++)
        {
            var (result, wait) = await AttemptAsync(request, route, schema, type, retry, attempt, ct);
            ct.ThrowIfCancellationRequested();
            if (result != null) return result with { Latency = timer.Elapsed, RetryWait = retry.TotalWait };
            await Task.Delay(wait, ct);
        }
    }

    private async Task<(LlmResult<T>? Result, TimeSpan Wait)> AttemptAsync<T>(LlmRequest request, LlmRoute route,
        LlmSchema schema, JsonTypeInfo<T> type, LlmRetryPlan retry, int attempt, CancellationToken ct)
    {
        using var lease = await LlmRouteLimiter.EnterAsync(route, "", settings.Codex.MaxConcurrency, ct);
        string executable = await CodexCli.CheckLoginAsync(settings, process, ct);
        bool search = request.Purpose == LlmPurpose.Analyze && request.WebSearch;
        var events = new Events(search);
        var dir = Directory.CreateTempSubdirectory("v2s-codex-");
        var started = DateTimeOffset.UtcNow;
        var timer = Stopwatch.StartNew();
        string outcome = LlmCallLog.Failed;
        string? error = null, shortReason = null;
        TimeSpan delay = TimeSpan.Zero;
        try
        {
            string workspace = Directory.CreateDirectory(Path.Combine(dir.FullName, "workspace")).FullName;
            string system = Path.Combine(dir.FullName, "system.md"), format = Path.Combine(dir.FullName, "schema.json");
            string instruction = search
                ? "Only use web search to verify names when needed. Return only the requested JSON."
                : "Return only the requested JSON. Do not use tools.";
            await File.WriteAllTextAsync(system, request.System.TrimEnd('\n') + "\n\n" + instruction, ct);
            await File.WriteAllTextAsync(format, schema.StrictJsonSchema().ToJsonString(), ct);
            var args = CodexCli.Arguments(route, system, format, search);
            var command = CodexCli.Request(executable, workspace, args, settings.Proxy, settings.Codex.TimeoutSeconds) with
            {
                StandardInput = request.User + "\n", OnOutput = events.ReadLine, CollectOutput = false
            };
            ProcessResult result;
            try { result = await process.RunAsync(command, ct); }
            catch (Win32Exception) { throw new InvalidOperationException(Messages.CodexStartFailed); }
            ct.ThrowIfCancellationRequested();
            if (result.ExitCode != 0 || events.Failed || !events.Completed)
            {
                var failure = Classify(events.Error ?? result.StandardError);
                // 限流可短暂退避。额度耗尽、认证失败和可能已产生用量的中断都不自动重复发送。
                if (failure is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } &&
                    events.Usage == null && events.Answer == null && retry.Next(429) is { } wait)
                {
                    outcome = LlmCallLog.Retry;
                    error = failure.Message;
                    shortReason = LlmCallLog.FailureReason(failure);
                    delay = wait;
                    return (null, wait);
                }
                throw failure;
            }
            if (string.IsNullOrWhiteSpace(events.Answer)) throw new LlmFormatException("");
            var value = LlmHttpClient.Decode(events.Answer, type, schema, strict: true, HttpRedactor.Empty);
            outcome = LlmCallLog.Completed;
            return (new LlmResult<T>(value, events.Answer, events.Usage ?? new(0, 0, 0, 0), 0m, timer.Elapsed,
                route.Model, null, "completed", attempt) { SearchQueries = events.Searches }, TimeSpan.Zero);
        }
        catch (Exception ex)
        {
            outcome = ct.IsCancellationRequested ? LlmCallLog.Canceled : LlmCallLog.Failed;
            error = ex.Message;
            shortReason = LlmCallLog.FailureReason(ex);
            throw;
        }
        finally
        {
            AntigravityCli.RemoveTemporaryDirectory(dir);
            string body = settings.LogLlmBodies
                ? new JsonObject { ["system"] = request.System, ["user"] = request.User }.ToJsonString(LogJson.Options) : "";
            await log.AppendAsync(new(started, request.Purpose.ToString().ToLowerInvariant(), "codex", route.Model, null,
                route.ThinkingLevel, request.CorrelationId, attempt, null, timer.ElapsedMilliseconds, events.Usage, 0m,
                events.Completed ? "completed" : null, outcome, error, null, null, (long)delay.TotalMilliseconds, null,
                Billing: LlmCallLog.Subscription, WebSearch: search ? LlmCallLog.WebSearchOn : null,
                SearchQueries: events.Searches), body, events.Answer, HttpRedactor.Empty, request.CallObserver, shortReason, bestEffort: true);
        }
    }

    // 不记录 CLI 原始诊断，里面可能包含账户信息、字幕、命令行和本机路径。
    internal static Exception Classify(string detail)
    {
        bool Has(params string[] patterns) => patterns.Any(p => detail.Contains(p, StringComparison.OrdinalIgnoreCase));
        if (Has("not logged in", "login required", "authentication", "unauthorized", "401", "sign in", "token expired"))
            return CodexCli.LoginRequired();
        if (Has("usage limit", "usage_limit", "insufficient_quota", "quota exhausted", "out of credits", "buy more credits"))
            return new InvalidOperationException(Messages.CodexQuotaExhausted);
        if (Has("rate limit", "rate_limit", "too many requests", "429"))
            return new HttpRequestException(Messages.CodexRateLimit, null, HttpStatusCode.TooManyRequests);
        if (Has("model_not_found", "unknown model", "model is not supported", "reasoning effort", "reasoning_effort",
            "unsupported model") || Has("model") && Has("not supported", "not available", "not found", "does not exist"))
            return new ArgumentException(Messages.CodexModelSelection).WithFailure(PipelineFailure.CodexModelSelection);
        if (Has("context_length_exceeded", "context window", "max_output_tokens")) return new LlmTruncatedException();
        if (Has("unexpected argument", "unknown option", "unknown feature", "unrecognized option"))
            return new InvalidOperationException(Messages.CodexUpdateRequired);
        if (Has("stream disconnected", "connection", "timed out", "network", "error sending request"))
            return new IOException(Messages.ModelNetworkError);
        return new InvalidOperationException(Messages.CodexRequestFailed);
    }

    internal sealed class Events(bool search)
    {
        public string? Answer { get; private set; }
        public string? Error { get; private set; }
        public bool Completed { get; private set; }
        public bool Failed { get; private set; }
        public LlmUsage? Usage { get; private set; }
        public int? Searches { get; private set; } = search ? 0 : null;

        internal void ReadLine(string line)
        {
            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                switch (root.Text("type"))
                {
                    case "item.started":
                    case "item.completed":
                        var item = root.Field("item");
                        string? kind = item.Text("type");
                        if (kind is "command_execution" or "file_change" or "mcp_tool_call" or "collab_tool_call" or "image_generation"
                            || kind == "web_search" && !search)
                            throw new InvalidOperationException(Messages.CodexToolUnexpected);
                        if (Completed || Failed || root.Text("type") != "item.completed") break;
                        if (kind == "agent_message") Answer = item.Text("text");
                        if (kind == "web_search") Searches++;
                        break;
                    case "error":
                        // 流式重连也会发 error，最终状态以 turn 事件和退出码为准。
                        Error = root.Text("message") ?? Error;
                        break;
                    case "turn.failed":
                        Failed = true;
                        Error = root.Field("error").Text("message") ?? root.Text("message") ?? Error;
                        break;
                    case "turn.completed":
                        Completed = true;
                        var usage = root.Field("usage");
                        if (usage.ValueKind == JsonValueKind.Object) Usage = ParseUsage(usage);
                        break;
                }
            }
            catch (JsonException) { /* 忽略非 JSON 的提示行。 */ }
        }

        private static LlmUsage ParseUsage(JsonElement usage)
        {
            long Count(string name) => usage.Field(name) is { ValueKind: JsonValueKind.Number } value &&
                value.TryGetInt64(out long count) ? Math.Max(0, count) : 0;
            long input = Count("input_tokens"), output = Count("output_tokens");
            long reasoning = Math.Min(output, Count("reasoning_output_tokens"));
            return new(input, output - reasoning, reasoning, Math.Min(input, Count("cached_input_tokens")));
        }
    }
}
