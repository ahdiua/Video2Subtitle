using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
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

internal sealed class AntigravityClient(AppSettings settings, LlmCallLog log, IProcessRunner process) : ILlmClient
{
    private const string TranslationAgent = "v2s-translator";
    private readonly SemaphoreSlim versionGate = new(1);
    private (string Path, DateTime LastWrite, bool Supported)? version;

    private async Task<bool> UseAgentAsync(string executable, LlmRequest request, CancellationToken ct)
    {
        if (!settings.Antigravity.UseTranslationAgent || request.WebSearch ||
            request.Purpose is not (LlmPurpose.Translate or LlmPurpose.Ping)) return false;
        await versionGate.WaitAsync(ct);
        try
        {
            var modified = File.GetLastWriteTimeUtc(executable);
            if (version is { } last && last.Path == executable && last.LastWrite == modified) return last.Supported;
            bool supported = await AntigravityCli.SupportsTranslationAgentAsync(executable, settings.Proxy, process, ct);
            version = (executable, modified, supported);
            return supported;
        }
        finally { versionGate.Release(); }
    }

    private const string ToolSettings = """
        {"toolPermission":"strict","permissions":{"deny":["command(*)","write_file(*)","read_file(*)","read_url(*)","execute_url(*)","download_url(*)","mcp(*)"]}}
        """;

    private const string WebSearchToolSettings = """
        {"toolPermission":"strict","permissions":{"allow":["read_url(*)"],"deny":["command(*)","write_file(*)","read_file(*)","execute_url(*)","download_url(*)","mcp(*)"]}}
        """;

    internal string AgyDataDirectory { get; init; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity-cli");

    public async Task<LlmResult<T>> GenerateJsonAsync<T>(LlmRequest request, LlmSchema schema, JsonTypeInfo<T> type, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var route = request.Route.ValidateCliRoute();
        var options = settings.Antigravity;
        SettingsLimits.ValidateAntigravity(options);
        string? executable = new ToolLocator(settings).Find("agy");
        if (!File.Exists(executable)) throw new InvalidOperationException(Messages.AntigravityNotFound);

        var timer = Stopwatch.StartNew();
        var retry = new LlmRetryPlan(route.Provider, settings.Vertex, cli: (options.MaxAttempts, options.RetryWaitBudgetSeconds));
        bool useAgent = await UseAgentAsync(executable, request, ct);
        string payload = new JsonObject
        {
            ["event"] = "user", ["message"] = new JsonObject { ["content"] = useAgent ? request.User : Prompt(request.System, request.User, request.WebSearch) }
        }.ToJsonString(LogJson.Options);
        for (int attempt = 1; ; attempt++)
        {
            var (result, delay) = await RunAttemptAsync(executable, route, request, schema, type, payload, useAgent, attempt, retry, ct);
            ct.ThrowIfCancellationRequested();
            if (result != null) return result with { Latency = timer.Elapsed, RetryWait = retry.TotalWait };
            await Task.Delay(delay, ct);
        }
    }

    // 单条用户消息：先写输出约束，再用固定的 INSTRUCTIONS / INPUT 标签依次放入原始 System 和 User。
    // agy 的 --json-schema 靠内置的 finish 工具交结果；写「不要用工具」会让模型先输出文字，
    // agy 再追加一轮催它调用 finish，每次请求多调一次模型。
    internal const string Preamble =
        "Call the finish tool once with the final result matching the supplied JSON schema. Do not use any other tools.\n\n";

    internal const string WebSearchPreamble =
        "You may call search_web (and read_url_content if needed) to verify names. When done, call the finish tool once with the final result matching the supplied JSON schema. Do not use any other tools.\n\n";

    private static string Prompt(string system, string user, bool webSearch) =>
        (webSearch ? WebSearchPreamble : Preamble) +
        "[INSTRUCTIONS]\n" + system + "\n\n[INPUT]\n" + user;

    private async Task<(LlmResult<T>? Result, TimeSpan Delay)> RunAttemptAsync<T>(string executable, LlmRoute route,
        LlmRequest request, LlmSchema schema, JsonTypeInfo<T> type, string payload, bool useAgent, int attempt, LlmRetryPlan retry, CancellationToken ct)
    {
        using var lease = await LlmRouteLimiter.EnterAsync(route, "", settings.Antigravity.MaxConcurrency, ct);
        var started = DateTimeOffset.UtcNow;
        var timer = Stopwatch.StartNew();
        var output = new Events();
        LlmUsage? usage = null;
        TimeSpan? delay = null;
        string? status = null, error = null, shortReason = null;
        string outcome = LlmCallLog.Failed;
        ConversationCleanup cleanup;
        LlmResult<T> completion;
        var directory = Directory.CreateTempSubdirectory("v2s-agy-");
        string workspace = Path.Combine(directory.FullName, "workspace");
        try
        {
            Directory.CreateDirectory(workspace);
            string schemaFile = Path.Combine(directory.FullName, "schema.json");
            await File.WriteAllTextAsync(schemaFile, schema.StrictJsonSchema().ToJsonString(), ct);
            List<string> arguments = ["--input-format", "stream-json", "--output-format", "stream-json",
                "--settings", request.WebSearch ? WebSearchToolSettings : ToolSettings, "--json-schema", schemaFile, "--model", route.Model];
            if (route.ThinkingLevel is { } effort) arguments.AddRange(["--effort", effort.ToLowerInvariant()]);
            int seconds = settings.Antigravity.TimeoutSeconds;
            arguments.AddRange(["--disable-slash-commands", "--print-timeout", seconds.ToString(CultureInfo.InvariantCulture) + "s"]);
            if (useAgent)
            {
                // agent 只放本次系统提示，字幕数据仍经 stdin 发送。空工具列表会让 finish 失效。
                string agentDir = Path.Combine(workspace, ".agents", "agents", TranslationAgent);
                Directory.CreateDirectory(agentDir);
                string definition = $"---\nname: {TranslationAgent}\ndescription: Translate subtitle batches\n" +
                    "mainAgent: true\nsubagent: false\ntools: [finish]\n---\n\n" +
                    request.System.TrimEnd('\n') + "\n\n" + Preamble.TrimEnd() + "\n";
                await File.WriteAllTextAsync(Path.Combine(agentDir, "agent.md"), definition, ct);
                arguments.AddRange(["--agent", TranslationAgent]);
            }
            var command = AntigravityCli.Request(executable, workspace, arguments, TimeSpan.FromSeconds(seconds + 60), settings.Proxy) with
                { StandardInput = payload + "\n", OnOutput = output.ReadLine, CollectOutput = false, CancelDrain = TimeSpan.FromSeconds(1) };
            ProcessResult result;
            try { result = await process.RunAsync(command, ct); }
            catch (Win32Exception ex)
            {
                throw new InvalidOperationException(UiCulture.Format(Messages.AntigravityStartFailed, HttpRedactor.Empty.Summary(ex.Message)));
            }
            ct.ThrowIfCancellationRequested();
            status = output.Result.Text("status");
            if (output.HasResult && string.IsNullOrWhiteSpace(status))
                throw new InvalidOperationException(Messages.AntigravityMalformedResult);
            if (output.Result.Field("usage") is { ValueKind: JsonValueKind.Object } tokens) usage = ReadUsage(tokens);
            if (!output.HasResult || status != "SUCCESS")
            {
                var failure = output.HasResult ? ClassifyResult(status!, output.Result.Text("error") ?? "") :
                    result.ExitCode == 0 ? new InvalidOperationException(Messages.AntigravityMissingResult) :
                    ClassifyError(result.StandardError,
                        UiCulture.Format(Messages.AntigravityProcessFailed, result.ExitCode, AntigravityCli.ErrorTail(result.StandardError)));
                if (failure is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } &&
                    (delay = retry.Next(429)) is { } wait)
                {
                    outcome = LlmCallLog.Retry;
                    error = failure.Message;
                    if (request.CallObserver != null) shortReason = LlmCallLog.FailureReason(failure);
                    return (null, wait);
                }
                throw failure;
            }

            string response = output.Result.Text("response") ?? "";
            var structured = output.Result.Field("structured_output");
            bool hasStructuredOutput = structured.ValueKind != JsonValueKind.Undefined;
            if (useAgent && !hasStructuredOutput)
                throw new InvalidOperationException(Messages.AntigravityAgentNoResult);
            string json = hasStructuredOutput ? structured.GetRawText() : LlmJsonText.Extract(response, schema, last: true);
            T value;
            try { value = LlmHttpClient.Decode(json, type, schema, strict: true, HttpRedactor.Empty); }
            catch (LlmFormatException) when (!hasStructuredOutput)
            {
                throw new LlmFormatException(HttpRedactor.Empty.Redact(response));
            }
            string rawText = JsonNode.Parse(json)?.ToJsonString(LogJson.Options) ?? "null";
            completion = new(value, rawText, usage ?? new(0, 0, 0, 0), 0m, timer.Elapsed, output.Model ?? route.Model, null, status, attempt)
                { SearchQueries = request.WebSearch ? output.SearchQueries : null };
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
            cleanup = await CleanConversationAsync(executable, workspace, output.ConversationId);
            AntigravityCli.RemoveTemporaryDirectory(directory);
            await log.AppendAsync(new(started, request.Purpose.ToString().ToLowerInvariant(), "antigravity", route.Model, null,
                route.ThinkingLevel, request.CorrelationId, attempt, null, latencyMs, usage, 0m, status, outcome, error, null, null,
                (long)(delay?.TotalMilliseconds ?? 0), null, Billing: LlmCallLog.Subscription, ConversationId: output.ConversationId,
                ConversationCleanup: cleanup.ToString().ToLowerInvariant(),
                WebSearch: request.WebSearch ? LlmCallLog.WebSearchOn : null,
                SearchQueries: request.WebSearch ? output.SearchQueries : null),
                useAgent && settings.LogLlmBodies ? Prompt(request.System, request.User, false) : payload,
                output.Result.ValueKind == JsonValueKind.Undefined ? null : output.Result.GetRawText(),
                HttpRedactor.Empty, request.CallObserver, shortReason, bestEffort: true);
        }
        return (completion with { ConversationCleanup = cleanup }, TimeSpan.Zero);
    }

    private async Task<ConversationCleanup> CleanConversationAsync(string executable, string workspace, string? id)
    {
        if (!settings.Antigravity.DeleteConversations) return ConversationCleanup.Disabled;
        if (id == null) return ConversationCleanup.NoId;
        try
        {
            var command = AntigravityCli.Request(executable, workspace, ["conversations", "clean", "--yes", id], TimeSpan.FromSeconds(10), settings.Proxy);
            var result = await process.RunAsync(command, CancellationToken.None);
            if (result.ExitCode == 0 && result.StandardOutput.Contains("Deleted 1 conversation", StringComparison.OrdinalIgnoreCase))
            {
                DeleteBrainDirectory(id);
                return ConversationCleanup.Deleted;
            }
        }
        catch (Exception) { /* 清理只记结果，保留本次调用原有的返回值或异常。 */ }
        return ConversationCleanup.Failed;
    }

    private void DeleteBrainDirectory(string id)
    {
        if (string.IsNullOrWhiteSpace(AgyDataDirectory) || !IsGuidId(id)) return;
        string brain = Path.Combine(AgyDataDirectory, "brain", id);
        if (!Directory.Exists(brain)) return;
        try { Directory.Delete(brain, recursive: true); }
        catch (Exception) { /* 删除残留目录失败不影响清理结果和调用返回值。 */ }
    }

    private static bool IsGuidId(string id) =>
        id.Length > 0 && id.All(c => char.IsAsciiHexDigit(c) || c == '-') && Guid.TryParse(id, out _);

    private static Exception ClassifyResult(string status, string error)
    {
        string message = UiCulture.Format(Messages.AntigravityRequestFailed, status, HttpRedactor.Empty.Summary(error));
        if (status is "CANCELED" or "INTERRUPTED")
            return new IOException(UiCulture.Format(Messages.AntigravityInterrupted, status));
        return status is "ERROR" or "INVALID" ? ClassifyError(error, message) : new InvalidOperationException(message);
    }

    private static Exception ClassifyError(string error, string message)
    {
        if (error.Contains("invalid model selection", StringComparison.OrdinalIgnoreCase))
            return new ArgumentException(HttpRedactor.Empty.Redact(error)).WithFailure(PipelineFailure.AntigravityModelSelection);
        if (AntigravityCli.IsQuotaError(error))
            return new HttpRequestException(message, null, HttpStatusCode.TooManyRequests);
        if (AntigravityCli.IsNetworkError(error)) return new IOException(message);
        if (AntigravityCli.IsLoginError(error))
            return new InvalidOperationException(Messages.AntigravityLoginRequired).WithFailure(PipelineFailure.AntigravityLogin);
        return new InvalidOperationException(message);
    }

    private static LlmUsage ReadUsage(JsonElement usage)
    {
        long Count(string field) => usage.Field(field) is { ValueKind: JsonValueKind.Number } value &&
            value.TryGetInt64(out long count) ? Math.Max(0, count) : 0;
        long input = Count("input_tokens"), cached = Count("cache_read_tokens");
        long output = Count("output_tokens"), thinking = Count("thinking_tokens"), total = Count("total_tokens");
        // 新版 agy 的 output_tokens 已含思考（total = input + output）；旧版分开计（total 另加 thinking）。用 total 区分，避免思考算两遍。
        if (thinking > 0 && output >= thinking && (total == input + output || total == input + cached + output))
            output -= thinking;
        return new(input + Math.Min(cached, long.MaxValue - input), output, thinking, cached);
    }

    private sealed class Events
    {
        private string? initId;
        public string? Model { get; private set; }
        public bool HasResult { get; private set; }
        public JsonElement Result { get; private set; }
        public string? ConversationId { get; private set; }
        public int SearchQueries { get; private set; }

        internal void ReadLine(string line)
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                string? id = root.Text("conversation_id");
                switch (root.Text("event"))
                {
                    case "init":
                        var init = root.Field("init");
                        Model = Nonempty(init.Text("model")) ?? Model;
                        initId = Nonempty(id) ?? Nonempty(init.Text("conversation_id")) ?? initId;
                        ConversationId ??= initId;
                        break;
                    case "step_update":
                        var update = root.Field("step_update");
                        if (update.Text("step_type") == "tool" && update.Text("tool_name") == "search_web" && update.Text("state") == "DONE")
                            SearchQueries++;
                        break;
                    case "result":
                        HasResult = true;
                        var result = root.Field("result");
                        Result = result.ValueKind == JsonValueKind.Undefined ? default : result.Clone();
                        ConversationId = Nonempty(result.Text("conversation_id")) ?? Nonempty(id) ?? ConversationId;
                        break;
                }
            }
            catch (JsonException) { /* agy 也可能把普通文本写到 stdout。 */ }
        }

        private static string? Nonempty(string? id) => string.IsNullOrWhiteSpace(id) ? null : id;
    }
}
