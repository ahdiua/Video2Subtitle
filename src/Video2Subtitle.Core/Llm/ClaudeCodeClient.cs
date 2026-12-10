using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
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

/// <summary>
/// 每次尝试在空临时目录里启动一次本机的 claude（无头模式），用户消息经 stdin 以一行 stream-json 发送。
/// 系统提示整段替换成请求的 System，结果由内置的 StructuredOutput 工具交回。只用 Claude 订阅额度。
/// </summary>
internal sealed class ClaudeCodeClient(AppSettings settings, LlmCallLog log, IProcessRunner process) : ILlmClient
{
    // 不写明的话模型可能先输出文字，claude 再追一轮要它调用工具，每次请求多调一次模型
    internal const string OutputInstruction =
        "Return the final result by calling the StructuredOutput tool exactly once with data that matches its schema. Do not write the result as plain text.";

    internal const string WebSearchInstruction =
        "You may call WebSearch to verify names before answering. When done, return the final result by calling the StructuredOutput tool exactly once with data that matches its schema. Do not write the result as plain text.";

    // 一次正常的结构化输出占 2 轮（调用工具、收到结果），校验不过会再来；联网查证另需若干轮
    private const int MaxTurns = 8, WebSearchMaxTurns = 24;
    private static readonly TimeSpan LoginCheckInterval = TimeSpan.FromMinutes(10);
    // 每个程序一份登录检查：并发请求共享同一次检查，成功后 10 分钟内不再查
    private static readonly ConcurrentDictionary<string, Lazy<Task<DateTimeOffset>>> LoginChecks = new(StringComparer.Ordinal);

    /// <summary>本进程最近一次调用报告的订阅额度占用，供设置页显示。</summary>
    internal static SubscriptionQuota[]? LastQuota { get; private set; }

    internal static string SystemPrompt(string system, bool webSearch) =>
        system.TrimEnd('\n') + "\n\n" + (webSearch ? WebSearchInstruction : OutputInstruction);

    public async Task<LlmResult<T>> GenerateJsonAsync<T>(LlmRequest request, LlmSchema schema, JsonTypeInfo<T> type, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var route = request.Route.ValidateCliRoute();
        var options = settings.ClaudeCode;
        SettingsLimits.ValidateClaudeCode(options);
        string? executable = new ToolLocator(settings).Find("claude");
        if (!ClaudeCodeCli.Usable(executable, out string problem)) throw new InvalidOperationException(problem);
        await EnsureSubscriptionAsync(executable, ct);

        var timer = Stopwatch.StartNew();
        var retry = new LlmRetryPlan(route.Provider, settings.Vertex, cli: (options.MaxAttempts, options.RetryWaitBudgetSeconds));
        string payload = new JsonObject
        {
            ["type"] = "user", ["message"] = new JsonObject { ["role"] = "user", ["content"] = request.User }
        }.ToJsonString(LogJson.Options);
        for (int attempt = 1; ; attempt++)
        {
            var (result, delay) = await RunAttemptAsync(executable, route, request, schema, type, payload, attempt, retry, ct);
            ct.ThrowIfCancellationRequested();
            if (result != null) return result with { Latency = timer.Elapsed, RetryWait = retry.TotalWait };
            await Task.Delay(delay, ct);
        }
    }

    // 只用订阅额度：API key、Console 账号或第三方云的登录会按量计费，又不受费用上限约束，直接拒绝。
    private async Task EnsureSubscriptionAsync(string executable, CancellationToken ct)
    {
        while (true)
        {
            var check = LoginChecks.GetOrAdd(executable, path => new(() => CheckSubscriptionAsync(path)));
            DateTimeOffset verifiedAt;
            // 检查自带 30 秒超时，不随单个请求取消；失败时移除，下一个请求重新检查
            try { verifiedAt = await check.Value.WaitAsync(ct); }
            catch when (!ct.IsCancellationRequested)
            {
                LoginChecks.TryRemove(new(executable, check));
                throw;
            }
            if (DateTimeOffset.UtcNow - verifiedAt < LoginCheckInterval) return;
            LoginChecks.TryRemove(new(executable, check));
        }
    }

    private async Task<DateTimeOffset> CheckSubscriptionAsync(string executable)
    {
        ClaudeCodeAuth auth;
        try { auth = await ClaudeCodeCli.ReadAuthAsync(executable, settings.Proxy, process, CancellationToken.None); }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException(UiCulture.Format(Messages.ClaudeCodeStartFailed, HttpRedactor.Empty.Summary(ex.Message)));
        }
        catch (Exception ex) when (ex is JsonException or IOException or TimeoutException)
        {
            throw new InvalidOperationException(UiCulture.Format(Messages.ClaudeCodeAuthCheckFailed, HttpRedactor.Empty.Summary(ex.Message)));
        }
        if (!auth.LoggedIn) throw LoginRequired();
        if (!auth.IsSubscription) throw NotSubscription(auth.Method);
        return DateTimeOffset.UtcNow;
    }

    private static Exception LoginRequired() =>
        new InvalidOperationException(Messages.ClaudeCodeLoginRequired).WithFailure(PipelineFailure.ClaudeCodeLogin);

    private static Exception NotSubscription(string method) =>
        new InvalidOperationException(UiCulture.Format(Messages.ClaudeCodeNotSubscription, method)).WithFailure(PipelineFailure.ClaudeCodeLogin);

    // 返回结果表示成功；结果为空时按返回的时长等待后重试（额度未用完的 429）；其余情况抛出。
    private async Task<(LlmResult<T>? Result, TimeSpan Delay)> RunAttemptAsync<T>(string executable, LlmRoute route,
        LlmRequest request, LlmSchema schema, JsonTypeInfo<T> type, string payload, int attempt, LlmRetryPlan retry, CancellationToken ct)
    {
        var options = settings.ClaudeCode;
        using var lease = await LlmRouteLimiter.EnterAsync(route, "", options.MaxConcurrency, ct);
        var started = DateTimeOffset.UtcNow;
        var timer = Stopwatch.StartNew();
        var output = new Events();
        LlmUsage? usage = null;
        decimal cost = 0m;
        bool paid = false;
        TimeSpan? delay = null;
        string? finish = null, error = null, shortReason = null;
        string outcome = LlmCallLog.Failed;
        LlmResult<T> completion;
        var directory = Directory.CreateTempSubdirectory("v2s-claude-");
        string workspace = Path.Combine(directory.FullName, "workspace");
        try
        {
            Directory.CreateDirectory(workspace);
            string systemFile = Path.Combine(directory.FullName, "system.md");
            await File.WriteAllTextAsync(systemFile, SystemPrompt(request.System, request.WebSearch), new UTF8Encoding(false), ct);
            List<string> arguments = [.. ClaudeCodeCli.BaseArguments, "--tools", request.WebSearch ? "WebSearch" : ""];
            if (request.WebSearch) arguments.AddRange(["--allowedTools", "WebSearch"]);
            arguments.AddRange(["--max-turns", (request.WebSearch ? WebSearchMaxTurns : MaxTurns).ToString(CultureInfo.InvariantCulture),
                "--system-prompt-file", systemFile, "--json-schema", schema.StrictJsonSchema().ToJsonString(), "--model", route.Model]);
            if (route.ThinkingLevel is { } effort) arguments.AddRange(["--effort", effort.ToLowerInvariant()]);
            // init 事件在调用模型之前输出：发现按 API key 计费就立即结束进程，不让这次请求产生费用
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var command = ClaudeCodeCli.Request(executable, workspace, arguments, TimeSpan.FromSeconds(options.TimeoutSeconds), settings.Proxy,
                maxOutputTokens: request.MaxOutputTokens) with
            {
                StandardInput = payload + "\n", CollectOutput = false,
                OnOutput = line =>
                {
                    output.ReadLine(line);
                    if (output.PaidLogin && !stop.IsCancellationRequested) _ = stop.CancelAsync();
                }
            };
            ProcessResult? result = null;
            try { result = await process.RunAsync(command, stop.Token); }
            catch (Win32Exception ex)
            {
                throw new InvalidOperationException(UiCulture.Format(Messages.ClaudeCodeStartFailed, HttpRedactor.Empty.Summary(ex.Message)));
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && output.PaidLogin) { }
            ct.ThrowIfCancellationRequested();
            if (output.Quota != null) LastQuota = output.Quota;
            var final = output.Result;
            paid = output.PaidLogin;
            if (output.HasResult)
            {
                if (final.Field("usage") is { ValueKind: JsonValueKind.Object } tokens) usage = ReadUsage(tokens);
                if (paid && final.Field("total_cost_usd") is { ValueKind: JsonValueKind.Number } total && total.TryGetDecimal(out var amount))
                    cost = amount;
                finish = final.Text("terminal_reason") ?? final.Text("stop_reason");
            }
            // 登录检查之后 claude 实际仍按 API key 计费（例如中途换了登录）：已产生的费用照记，停止运行并重新检查登录
            if (paid)
            {
                LoginChecks.TryRemove(executable, out _);
                throw NotSubscription(output.ApiKeySource!);
            }
            if (Failure(output, result!) is { } failure)
            {
                // 额度用完要等到窗口重置（可能几小时），不在这里等
                if (failure is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } && output.Rejected == null &&
                    (delay = retry.Next(429)) is { } wait)
                {
                    outcome = LlmCallLog.Retry;
                    error = failure.Message;
                    if (request.CallObserver != null) shortReason = LlmCallLog.FailureReason(failure);
                    return (null, wait);
                }
                throw failure;
            }

            string json = final.Field("structured_output").GetRawText();
            T value = LlmHttpClient.Decode(json, type, schema, strict: true, HttpRedactor.Empty);
            string rawText = JsonNode.Parse(json)?.ToJsonString(LogJson.Options) ?? "null";
            completion = new(value, rawText, usage ?? new(0, 0, 0, 0), cost, timer.Elapsed, output.Model ?? route.Model, output.Model, finish, attempt)
                { SearchQueries = request.WebSearch ? output.SearchQueries : null, Quota = output.Quota };
            outcome = LlmCallLog.Completed;
        }
        catch (Exception ex)
        {
            outcome = ct.IsCancellationRequested ? LlmCallLog.Canceled : LlmCallLog.Failed;
            error = ex.Message;
            if (request.CallObserver != null) shortReason = LlmCallLog.FailureReason(ex);
            throw;
        }
        finally
        {
            long latencyMs = timer.ElapsedMilliseconds;
            AntigravityCli.RemoveTemporaryDirectory(directory);
            await log.AppendAsync(new(started, request.Purpose.ToString().ToLowerInvariant(), "claudecode", route.Model, output.Model,
                route.ThinkingLevel, request.CorrelationId, attempt, null, latencyMs, usage, cost, finish, outcome, error, null, null,
                (long)(delay?.TotalMilliseconds ?? 0), null, Billing: paid ? null : LlmCallLog.Subscription,
                WebSearch: request.WebSearch ? LlmCallLog.WebSearchOn : null,
                SearchQueries: request.WebSearch ? output.SearchQueries : null, Quota: output.Quota), payload,
                output.HasResult ? output.Result.GetRawText() : null, HttpRedactor.Empty, request.CallObserver, shortReason, bestEffort: true);
        }
        return (completion, TimeSpan.Zero);
    }

    private static Exception? Failure(Events output, ProcessResult process)
    {
        if (!output.HasResult)
        {
            if (process.ExitCode == 0) return new InvalidOperationException(Messages.ClaudeCodeMissingResult);
            string tail = AntigravityCli.ErrorTail(process.StandardError);
            string failed = UiCulture.Format(Messages.ClaudeCodeProcessFailed, process.ExitCode, tail);
            if (ClaudeCodeCli.IsLoginError(process.StandardError)) return LoginRequired();
            return ClaudeCodeCli.IsNetworkError(process.StandardError) ? new IOException(failed) : new InvalidOperationException(failed);
        }
        var result = output.Result;
        bool isError = result.Field("is_error").ValueKind == JsonValueKind.True;
        string subtype = result.Text("subtype") ?? "";
        string text = result.Text("result") ?? "";
        bool structured = result.Field("structured_output").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);
        if (!isError && subtype == "success" && structured) return null;
        if (output.Refused || result.Text("stop_reason") == "refusal")
            return new LlmBlockedException(HttpRedactor.Empty.Summary(text.Length > 0 ? text : "refusal"));
        // 校验一直不过、轮数用完，或者模型只回了文字：都按输出格式不符处理，交给上层的格式重试
        if (subtype is "error_max_structured_output_retries" or "error_max_turns" || !isError && subtype == "success")
            return new LlmFormatException(HttpRedactor.Empty.Redact(text));
        if (output.Rejected is { } rejected)
            return new HttpRequestException(UiCulture.Format(Messages.ClaudeCodeQuotaExhausted, WindowName(rejected.Window, shortName: false),
                rejected.ResetsAt.ToLocalTime()), null, HttpStatusCode.TooManyRequests);

        string message = UiCulture.Format(Messages.ClaudeCodeRequestFailed, HttpRedactor.Empty.Summary(text.Length > 0 ? text : subtype));
        int? status = result.Field("api_error_status") is { ValueKind: JsonValueKind.Number } code && code.TryGetInt32(out int value)
            ? value : output.ApiStatus;
        switch (output.ApiError)
        {
            case "authentication_failed" or "oauth_org_not_allowed": return LoginRequired();
            case "model_not_found":
                return new ArgumentException(HttpRedactor.Empty.Redact(text)).WithFailure(PipelineFailure.ClaudeCodeModelSelection);
            case "rate_limit": return new HttpRequestException(message, null, HttpStatusCode.TooManyRequests);
            case "overloaded": return new HttpRequestException(message, null, (HttpStatusCode)529);
            case "server_error": return new HttpRequestException(message, null, (HttpStatusCode)(status is >= 500 ? status.Value : 500));
            case "max_output_tokens": return new LlmTruncatedException();
        }
        if (result.Text("api_error") == "no_credential" || ClaudeCodeCli.IsLoginError(text)) return LoginRequired();
        if (status == 429) return new HttpRequestException(message, null, HttpStatusCode.TooManyRequests);
        return ClaudeCodeCli.IsNetworkError(text) ? new IOException(message) : new InvalidOperationException(message);
    }

    internal static string WindowName(string window, bool shortName) => window switch
    {
        "five_hour" => shortName ? Messages.QuotaFiveHourShort : Messages.AntigravityFiveHourWindow,
        "seven_day" => shortName ? Messages.QuotaSevenDayShort : Messages.QuotaSevenDayWindow,
        _ => HttpRedactor.Empty.Redact(window)
    };

    internal static LlmUsage ReadUsage(JsonElement usage)
    {
        long Count(JsonElement element, string field) => element.Field(field) is { ValueKind: JsonValueKind.Number } value &&
            value.TryGetInt64(out long count) ? Math.Max(0, count) : 0;
        long input = Count(usage, "input_tokens"), created = Count(usage, "cache_creation_input_tokens");
        long cached = Count(usage, "cache_read_input_tokens"), output = Count(usage, "output_tokens");
        // Anthropic 的 output_tokens 含思考
        long thinking = Math.Min(output, Count(usage.Field("output_tokens_details"), "thinking_tokens"));
        return new(input + created + cached, output - thinking, thinking, cached);
    }

    private sealed class Events
    {
        public string? Model { get; private set; }
        public string? ApiKeySource { get; private set; }
        // 订阅登录时 init 的 apiKeySource 为 none，其他值表示按 API key 计费
        public bool PaidLogin => ApiKeySource is { Length: > 0 } source && source != "none";
        public bool HasResult { get; private set; }
        public JsonElement Result { get; private set; }
        public int SearchQueries { get; private set; }
        public bool Refused { get; private set; }
        public string? ApiError { get; private set; }
        public int? ApiStatus { get; private set; }
        public SubscriptionQuota[]? Quota { get; private set; }
        public (string Window, DateTimeOffset ResetsAt)? Rejected { get; private set; }

        internal void ReadLine(string line)
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                switch (root.Text("type"))
                {
                    case "system" when root.Text("subtype") == "init":
                        Model ??= Nonempty(root.Text("model"));
                        ApiKeySource = root.Text("apiKeySource");
                        break;
                    case "assistant":
                        ReadAssistant(root);
                        break;
                    case "rate_limit_event":
                        ReadQuota(root.Field("rate_limit_info"));
                        break;
                    case "result":
                        HasResult = true;
                        Result = root.Clone();
                        break;
                }
            }
            catch (JsonException) { /* stdout 偶尔也有普通文本。 */ }
        }

        private void ReadAssistant(JsonElement root)
        {
            var message = root.Field("message");
            // 出错时的 model 是 <synthetic>
            if (Nonempty(message.Text("model")) is { } model && !model.StartsWith('<')) Model = model;
            if (message.Text("stop_reason") == "refusal") Refused = true;
            if (root.Text("error") is { Length: > 0 } category)
            {
                ApiError = category;
                ApiStatus = root.Field("api_error_status") is { ValueKind: JsonValueKind.Number } status && status.TryGetInt32(out int code) ? code : null;
            }
            if (message.Field("content") is { ValueKind: JsonValueKind.Array } content)
                foreach (var block in content.EnumerateArray())
                    if (block.Text("type") == "tool_use" && block.Text("name") == "WebSearch") SearchQueries++;
        }

        private void ReadQuota(JsonElement info)
        {
            if (info.ValueKind != JsonValueKind.Object) return;
            List<SubscriptionQuota> windows = [];
            if (info.Field("unifiedWindows") is { ValueKind: JsonValueKind.Object } unified)
                foreach (var window in unified.EnumerateObject())
                {
                    if (window.Value.Field("utilization") is not { ValueKind: JsonValueKind.Number } used || !used.TryGetDouble(out double fraction) ||
                        Seconds(window.Value.Field("resetsAt")) is not { } reset) continue;
                    windows.Add(new(window.Name, Math.Clamp(fraction, 0, 1), reset));
                    if (window.Value.Text("status") == "rejected") Rejected ??= (window.Name, reset);
                }
            if (windows.Count > 0) Quota = windows.ToArray();
            if (info.Text("status") == "rejected" && Seconds(info.Field("resetsAt")) is { } resets)
                Rejected ??= (info.Text("rateLimitType") ?? "", resets);
        }

        private static DateTimeOffset? Seconds(JsonElement value) =>
            value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long seconds) && seconds is > 0 and < 253402300799
                ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;

        private static string? Nonempty(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;
    }
}
