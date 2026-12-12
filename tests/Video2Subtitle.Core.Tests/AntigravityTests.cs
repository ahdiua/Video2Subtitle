using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Workspace;
using Xunit;

namespace Video2Subtitle.Core.Tests;

[CollectionDefinition("Antigravity process proxy", DisableParallelization = true)]
public sealed class AntigravityProcessProxyCollection;

[Collection("Antigravity process proxy")]
public sealed class AntigravityTests : IDisposable
{
    private const string Structured = """{"items":[{"id":1,"zh":"月亮出来了","src_fix":null}]}""";
    private const string Init = """{"event":"init","conversation_id":"init-id","init":{"model":"model-actual","cwd":"mock/workspace"}}""";
    private const string ProxyError = """
        Error: … Post "https://…googleapis.com/…": proxyconnect tcp: dial tcp 127.0.0.1:1: connectex: No connection could be made …
        """;
    private static LlmRoute Route => LlmRoute.Parse("antigravity:gemini-4-hydrogen:LOW");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("v2s-agy-test-");
    private readonly AppSettings settings;
    private ProjectPaths Paths => new(directory.FullName);

    public AntigravityTests()
    {
        string executable = Path.Combine(directory.FullName, "agy.exe");
        File.WriteAllBytes(executable, []);
        settings = new() { Antigravity = new() { AgyPath = executable, UseTranslationAgent = false } };
    }

    public void Dispose() => directory.Delete(recursive: true);

    internal sealed class FakeProcess(Func<ProcessRequest, CancellationToken, Task<ProcessResult>> run) : IProcessRunner
    {
        internal FakeProcess(Func<ProcessRequest, ProcessResult> run) : this((request, _) => Task.FromResult(run(request))) { }
        internal ConcurrentQueue<ProcessRequest> Calls { get; } = new();

        public async Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken ct)
        {
            Calls.Enqueue(request);
            var result = await run(request, ct);
            if (request.OnOutput != null)
                foreach (string line in result.StandardOutput.Split('\n')) request.OnOutput(line);
            return result;
        }
    }

    internal static ProcessResult Output(string result, int code = 0, string init = Init, string stderr = "") =>
        new(code, $"{init}\nplain log line\n{{\"event\":\"step_update\"}}\n{{\"event\":\"result\",\"result\":{result}}}\n", stderr);

    private static ProcessResult Success(string id = "result-id") => Output($$$"""
        {"conversation_id":"{{{id}}}","status":"SUCCESS","structured_output":{{{Structured}}},
         "usage":{"input_tokens":14269,"output_tokens":32,"thinking_tokens":8,"cache_read_tokens":16784,"total_tokens":31093}}
        """.ReplaceLineEndings(""));

    private Task<LlmResult<JsonElement>> Generate(IProcessRunner fake, AppSettings? config = null, LlmRoute? route = null,
        LlmCostBudget? budget = null, CancellationToken? ct = null, Action<LlmAttempt, bool, string?>? observer = null)
    {
        var client = new LlmRouter(config ?? settings, Paths, http: null, budget, fake, Path.Combine(directory.FullName, "agy-data"));
        var request = new LlmRequest(route ?? Route, "请翻译字幕。", "1. 月が出た。\n次の行。", 24, LlmPurpose.Translate, "run/translate/0")
            { Budget = budget, CallObserver = observer };
        return client.GenerateJsonAsync(request, LlmSchema.TranslationItems, LlmTestJson.Default.JsonElement, ct ?? Ct);
    }

    [Theory]
    [InlineData("1.5.29", true)]
    [InlineData("1.6.0", true)]
    [InlineData("1.5.28", false)]
    [InlineData("unknown", false)]
    public async Task TranslationAgentUsesOnlyFinishAndKeepsLegacyModeForOlderVersions(string version, bool optimized)
    {
        string? workspace = null;
        var fake = new FakeProcess(request =>
        {
            if (request.ArgumentList[0] == "--version") return new(0, version + "\n", "");
            if (request.ArgumentList[0] == "--help") return new(0, "--settings --agent", "");
            if (request.ArgumentList[0] == "conversations") return new(0, "Deleted 1 conversation(s).", "");
            workspace = request.WorkingDirectory!;
            var args = request.ArgumentList;
            Assert.Contains("--settings", args);
            Assert.Contains("--json-schema", args);
            Assert.Equal(optimized, args.Contains("--agent"));
            using var message = JsonDocument.Parse(request.StandardInput!);
            var content = message.RootElement.GetProperty("message").GetProperty("content").GetString();
            if (optimized)
            {
                Assert.Equal("v2s-translator", args[^1]);
                string file = Path.Combine(workspace, ".agents", "agents", args[^1], "agent.md");
                string agent = File.ReadAllText(file);
                Assert.Contains("tools: [finish]", agent);
                Assert.Contains("subagent: false", agent);
                Assert.Contains("请翻译字幕。", agent);
                Assert.DoesNotContain("月が出た", agent);
                Assert.Equal("1. 月が出た。\n次の行。", content);
            }
            else Assert.StartsWith(AntigravityClient.Preamble, content);
            return Success();
        });
        var config = settings with { Antigravity = settings.Antigravity with { UseTranslationAgent = true } };
        var result = await Generate(fake, config);
        Assert.Equal(ConversationCleanup.Deleted, result.ConversationCleanup);
        Assert.False(Directory.Exists(workspace));
        Assert.Single(fake.Calls, r => r.ArgumentList[0] == "--input-format");
    }

    [Fact]
    public async Task MissingSettingsStopsBeforeTranslationAndMissingFinishDoesNotResend()
    {
        var config = settings with { Antigravity = settings.Antigravity with { UseTranslationAgent = true } };
        var old = new FakeProcess(r => new(0, r.ArgumentList[0] == "--version" ? "1.2.10" : "--agent", ""));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Generate(old, config));
        Assert.DoesNotContain(old.Calls, r => r.ArgumentList.Contains("--input-format"));
        var noFinish = new FakeProcess(r => r.ArgumentList[0] switch
        {
            "--version" => new(0, "1.5.29", ""),
            "conversations" => new(0, "Deleted 1 conversation(s).", ""),
            _ => Output("""{"status":"SUCCESS","response":"{\"items\":[]}"}""")
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => Generate(noFinish, config));
        Assert.Single(noFinish.Calls, r => r.ArgumentList.Contains("--input-format"));
        Assert.Single(noFinish.Calls, r => r.ArgumentList[0] == "conversations");
    }

    [Fact]
    public async Task OutputTokensThatAlreadyIncludeThinkingAreNotCountedTwice()
    {
        // agy 1.5.26 的 usage：total = input + output，output 已含思考。
        var fake = new FakeProcess(request => request.ArgumentList[0] == "conversations"
            ? new(0, "Deleted 1 conversation(s).", "")
            : Output($$$"""
                {"conversation_id":"result-id","status":"SUCCESS","structured_output":{{{Structured}}},
                 "usage":{"input_tokens":20717,"output_tokens":3062,"thinking_tokens":2999,"cache_read_tokens":0,"total_tokens":23779}}
                """.ReplaceLineEndings("")));
        var result = await Generate(fake);
        Assert.Equal(new LlmUsage(20717, 63, 2999, 0), result.Usage);
    }

    [Fact]
    public async Task SendsNdjsonAndStrictSchemaReportsZeroCostAndCleansLastConversation()
    {
        string? schemaFile = null;
        var fake = new FakeProcess(request =>
        {
            if (request.ArgumentList[0] == "conversations") return new(0, "Deleted 1 conversation(s).", "");
            schemaFile = request.ArgumentList[7];
            Assert.Equal(["--input-format", "stream-json", "--output-format", "stream-json", "--settings", request.ArgumentList[5],
                "--json-schema", schemaFile, "--model", "gemini-4-hydrogen", "--effort", "low",
                "--disable-slash-commands", "--print-timeout", "42s"], request.ArgumentList);
            Assert.DoesNotContain("-p", request.ArgumentList);
            using var toolOptions = JsonDocument.Parse(request.ArgumentList[5]);
            var root = toolOptions.RootElement;
            Assert.Equal("strict", root.GetProperty("toolPermission").GetString());
            Assert.Equal(["command(*)", "write_file(*)", "read_file(*)", "read_url(*)", "execute_url(*)", "download_url(*)", "mcp(*)"],
                root.GetProperty("permissions").GetProperty("deny").EnumerateArray().Select(e => e.GetString()));
            Assert.Equal(LlmSchema.TranslationItems.StrictJsonSchema().ToJsonString(), File.ReadAllText(schemaFile));
            Assert.Empty(Directory.EnumerateFileSystemEntries(request.WorkingDirectory!));
            Assert.Equal(Path.GetDirectoryName(schemaFile), Path.GetDirectoryName(request.WorkingDirectory));
            Assert.Equal(TimeSpan.FromSeconds(102), request.Timeout);
            Assert.Equal("true", request.EnvironmentOverrides!["AGY_CLI_DISABLE_AUTO_UPDATE"]);
            string input = Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(request.StandardInput!));
            Assert.EndsWith("\n", input);
            string line = Assert.Single(input[..^1].Split('\n'));
            Assert.Contains("月が出た。", line);
            using var json = JsonDocument.Parse(line);
            Assert.Equal("user", json.RootElement.GetProperty("event").GetString());
            Assert.Equal("Call the finish tool once with the final result matching the supplied JSON schema. Do not use any other tools.\n\n" +
                "[INSTRUCTIONS]\n请翻译字幕。\n\n[INPUT]\n1. 月が出た。\n次の行。",
                json.RootElement.GetProperty("message").GetProperty("content").GetString());

            var success = Success();
            return success with { StandardOutput = Output("""{"status":"ERROR","error":"ignored result"}""").StandardOutput + success.StandardOutput };
        });
        var budget = LlmCostBudget.FromLimits(0m, 0m);
        var config = settings with { Antigravity = settings.Antigravity with { TimeoutSeconds = 42 } };
        var result = await Generate(fake, config, budget: budget);
        Assert.Equal(ConversationCleanup.Deleted, result.ConversationCleanup);
        Assert.Null(result.Location);
        Assert.Equal("model-actual", result.Model);
        Assert.Equal("SUCCESS", result.FinishReason);
        Assert.Equal(new LlmUsage(31053, 32, 8, 16784), result.Usage);
        Assert.Equal(Structured, result.RawText);
        Assert.Equal(JsonValueKind.Null, result.Value.GetProperty("items")[0].GetProperty("src_fix").ValueKind);
        Assert.Equal(0m, result.Cost);
        Assert.Equal(0, budget.UnknownRows);
        Assert.Equal((0m, 0), await LlmCostBudget.ReadCostsAsync(Paths.Llm, "run", Ct));
        var usage = await LlmCostBudget.ReadTranslationUsageAsync(Paths.Llm, "run", Ct);
        Assert.Equal(1, usage.Requests);
        Assert.Equal(16784, usage.Cached);
        var cleanup = Assert.Single(fake.Calls.Skip(1));
        Assert.Equal(["conversations", "clean", "--yes", "result-id"], cleanup.ArgumentList);
        Assert.Equal(TimeSpan.FromSeconds(10), cleanup.Timeout);
        Assert.False(Directory.Exists(Path.GetDirectoryName(schemaFile)));
        using var log = JsonDocument.Parse(Assert.Single(File.ReadLines(Paths.Llm)));
        Assert.Equal("antigravity", log.RootElement.GetProperty("provider").GetString());
        Assert.Equal("subscription", log.RootElement.GetProperty("billing").GetString());
        Assert.Equal("result-id", log.RootElement.GetProperty("conversationId").GetString());
        Assert.Equal("deleted", log.RootElement.GetProperty("conversationCleanup").GetString());
        using var body = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(Paths.DirectoryPath,
            log.RootElement.GetProperty("bodyFile").GetString()!), Ct));
        Assert.Equal("user", body.RootElement.GetProperty("request").GetProperty("event").GetString());
        Assert.Equal("SUCCESS", body.RootElement.GetProperty("response").GetProperty("status").GetString());
    }

    [Fact]
    public async Task KeepsModelSuffixAndUsesLastCompleteJsonWhenStructuredOutputIsMissing()
    {
        const string response = "説明\n{\"items\":[]}\n```json\n" + Structured + "\n```\n{\"items\":[{\"id\":2}";
        var fake = new FakeProcess(request =>
        {
            Assert.DoesNotContain("--effort", request.ArgumentList);
            Assert.Equal("gemini-4-hydrogen-xhigh", request.ArgumentList[9]);
            string result = new JsonObject { ["status"] = "SUCCESS", ["response"] = response }.ToJsonString();
            return Output(result, init: "");
        });
        var result = await Generate(fake, route: LlmRoute.Parse("antigravity:gemini-4-hydrogen-xhigh"));
        Assert.Equal(Structured, result.RawText);
        Assert.Equal("gemini-4-hydrogen-xhigh", result.Model);
        Assert.Equal(ConversationCleanup.NoId, result.ConversationCleanup);
        Assert.Single(fake.Calls);
    }

    [Theory]
    [InlineData(null, "no JSON at all")]
    [InlineData(null, Structured + "\n{\"items\":[{\"id\":1,\"zh\":\"bad\"}]}")]
    [InlineData("""{"items":[{"id":1,"zh":"bad"}]}""", Structured)]
    [InlineData("null", Structured)]
    public async Task RequiresStrictSchemaEvenWithResponseFallback(string? structured, string response)
    {
        var body = new JsonObject { ["status"] = "SUCCESS", ["response"] = response };
        if (structured != null) body["structured_output"] = JsonNode.Parse(structured);
        var fake = new FakeProcess(_ => Output(body.ToJsonString(), init: ""));
        var error = await Assert.ThrowsAsync<LlmFormatException>(() => Generate(fake));
        Assert.Equal(structured ?? response, error.RawText);
        Assert.Single(fake.Calls);
    }

    [Theory]
    [InlineData("ERROR", "invalid model selection: unknown. Available models: sample-low, sample-high", typeof(ArgumentException), PipelineFailure.AntigravityModelSelection)]
    [InlineData("INVALID", "Authentication required", typeof(InvalidOperationException), PipelineFailure.AntigravityLogin)]
    [InlineData("ERROR", "failed to retrieve token: secret KEYRING is locked", typeof(InvalidOperationException), PipelineFailure.AntigravityLogin)]
    [InlineData("ERROR", "please sign in to continue", typeof(InvalidOperationException), PipelineFailure.AntigravityLogin)]
    [InlineData("ERROR", "Sign in to view details on the login page.", typeof(InvalidOperationException), PipelineFailure.None)]
    [InlineData("ERROR", "Unexpected EOF", typeof(IOException), PipelineFailure.None)]
    [InlineData("ERROR", "model was named testEOF", typeof(InvalidOperationException), PipelineFailure.None)]
    [InlineData("ERROR", "Other unexpected error", typeof(InvalidOperationException), PipelineFailure.None)]
    [InlineData("INTERRUPTED", "", typeof(IOException), PipelineFailure.None)]
    [InlineData("CANCELED", "", typeof(IOException), PipelineFailure.None)]
    public async Task ClassifiesFailuresAndCleansInitId(string status, string message, Type exception, PipelineFailure failure)
    {
        var fake = new FakeProcess(request => request.ArgumentList[0] == "conversations" ? new(1, "", "clean failed") :
            Output(new JsonObject { ["status"] = status, ["error"] = message, ["conversation_id"] = "" }.ToJsonString(), code: 1));
        var error = await Record.ExceptionAsync(() => Generate(fake));
        Assert.IsType(exception, error);
        Assert.Equal(failure, PipelineErrors.Classify(error!));
        if (failure == PipelineFailure.AntigravityLogin) Assert.Contains("在终端运行一次 agy", error!.Message);
        else if (message.Length > 0) Assert.Contains(message, error!.Message);
        Assert.Equal(["conversations", "clean", "--yes", "init-id"], Assert.Single(fake.Calls.Skip(1)).ArgumentList);
        Assert.Contains("\"conversationCleanup\":\"failed\"", Assert.Single(File.ReadLines(Paths.Llm)));
        Assert.False(Directory.Exists(fake.Calls.First().WorkingDirectory));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProxyErrorsAreTransientInResultOrStderr(bool stderrOnly)
    {
        string raw = new JsonObject { ["status"] = "ERROR", ["error"] = ProxyError }.ToJsonString();
        var fake = new FakeProcess(_ => stderrOnly ? new(1, "", ProxyError) : Output(raw, code: 1, init: ""));
        var error = await Assert.ThrowsAsync<IOException>(() => Generate(fake));
        Assert.Contains("proxyconnect tcp: dial tcp 127.0.0.1:1: connectex", error.Message);
        Assert.Equal(PipelineFailure.None, PipelineErrors.Classify(error));
        Assert.Single(fake.Calls);

        var usage = await SettingsChecks.AntigravityUsageAsync(settings, new FakeProcess(_ => new(1, "", ProxyError)), Ct);
        Assert.Null(usage.LoggedIn);
        Assert.Contains("proxyconnect tcp", usage.Message);
    }

    [Fact]
    public async Task InvalidModelPreservesCompleteModelListInExceptionAndLedger()
    {
        string models = string.Join(", ", Enumerable.Range(1, 90).Select(n => $"sample-model-{n}"));
        string reason = $"invalid model selection: unknown. Available models: {models}";
        string raw = new JsonObject { ["status"] = "ERROR", ["error"] = reason }.ToJsonString();
        var fake = new FakeProcess(request => request.ArgumentList[0] == "conversations"
            ? new(0, "Deleted 1 conversation(s).", "") : Output(raw, code: 1));
        var lines = new List<string>();

        var error = await Assert.ThrowsAsync<ArgumentException>(() => Generate(fake,
            observer: (row, _, shortReason) => lines.Add(LlmProgress.FormatAttempt(row, shortReason))));
        Assert.Equal(reason, error.Message);
        Assert.Equal(PipelineFailure.AntigravityModelSelection, PipelineErrors.Classify(error));
        var entry = JsonSerializer.Deserialize(Assert.Single(File.ReadLines(Paths.Llm)), LlmLogJson.Default.LlmAttempt)!;
        Assert.Equal(reason, entry.Error);
        Assert.Null(entry.Usage);
        string line = Assert.Single(lines);
        Assert.Contains("模型或思考强度不可用", line);
        Assert.DoesNotContain("sample-model", line);
        Assert.DoesNotContain("订阅额度", line);
    }

    [Theory]
    [InlineData("""{"event":"result","result":null}""")]
    [InlineData("""{"event":"result","result":{}}""")]
    [InlineData("""{"event":"result"}""")]
    public async Task AFinalMalformedEventOverridesAnEarlierSuccessfulResult(string last)
    {
        var success = Success();
        var fake = new FakeProcess(request => request.ArgumentList[0] == "conversations" ? new(0, "Deleted 1 conversation(s).", "") :
            success with { StandardOutput = success.StandardOutput + last + "\n" });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Generate(fake));
        Assert.Contains("无效的 result 事件", error.Message);
        Assert.Equal(["conversations", "clean", "--yes", "result-id"], Assert.Single(fake.Calls.Skip(1)).ArgumentList);
    }

    [Fact]
    public async Task IncludesOnlyTheStderrTailWhenNoResultIsReturned()
    {
        var fake = new FakeProcess(_ => new(2, "non JSON output", "drop me\na\nb\nc\nuseful stderr"));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Generate(fake));
        Assert.Contains("2", error.Message);
        Assert.Contains("a\nb\nc\nuseful stderr", error.Message);
        Assert.DoesNotContain("drop me", error.Message);
        Assert.Single(fake.Calls);
        using var log = JsonDocument.Parse(Assert.Single(File.ReadLines(Paths.Llm)));
        Assert.Equal(JsonValueKind.Null, log.RootElement.GetProperty("usage").ValueKind);
        Assert.Equal("失败", log.RootElement.GetProperty("result").GetString());
        Assert.Equal(1, (await LlmCostBudget.ReadTranslationUsageAsync(Paths.Llm, "run", Ct)).MissingUsage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CleanupFailureDoesNotAffectSuccessAndCanBeDisabled(bool disabled)
    {
        var fake = new FakeProcess(request => request.ArgumentList[0] == "conversations"
            ? throw new TimeoutException("cleanup timeout") : Success());
        var config = settings with { Antigravity = settings.Antigravity with { DeleteConversations = !disabled } };
        var result = await Generate(fake, config);
        Assert.Equal(disabled ? ConversationCleanup.Disabled : ConversationCleanup.Failed, result.ConversationCleanup);
        Assert.Equal(disabled ? 1 : 2, fake.Calls.Count);
        Assert.Equal(0m, result.Cost);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CleansConversationAfterCallerCancellationOrHardTimeout(bool timeout)
    {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var fake = new FakeProcess((request, ct) =>
        {
            if (request.ArgumentList[0] == "conversations")
            {
                Assert.False(ct.CanBeCanceled);
                return Task.FromResult(new ProcessResult(0, "Deleted 1 conversation(s).", ""));
            }
            request.OnOutput!(Init);
            if (timeout) throw new TimeoutException("hard timeout");
            source.Cancel();
            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException();
        });
        var error = await Record.ExceptionAsync(() => Generate(fake, ct: source.Token));
        if (timeout) Assert.IsType<TimeoutException>(error);
        else Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.Equal(["conversations", "clean", "--yes", "init-id"], Assert.Single(fake.Calls.Skip(1)).ArgumentList);
        Assert.False(Directory.Exists(fake.Calls.First().WorkingDirectory));
    }

    [Theory, Trait("Category", "Local")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationBeforeBufferedInitIsReadCleansOnlyWithDrainEnabled(bool drain)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        string ready = Path.Combine(directory.FullName, "init-written");
        const string script = """
            [Console]::WriteLine('gate')
            [Console]::WriteLine($env:V2S_TEST_INIT)
            [IO.File]::WriteAllText($env:V2S_TEST_READY, '')
            Start-Sleep -Seconds 30
            """;
        var fake = new FakeProcess(async (request, ct) =>
        {
            if (request.ArgumentList[0] == "conversations") return new(0, "Deleted 1 conversation(s).", "");
            Assert.NotNull(request.CancelDrain);
            return await new ProcessRunner().RunAsync(request with
            {
                FileName = "pwsh",
                ArgumentList = ["-NoProfile", "-NonInteractive", "-Command", script],
                Timeout = TimeSpan.FromSeconds(20),
                EnvironmentOverrides = new Dictionary<string, string?> { ["V2S_TEST_INIT"] = Init, ["V2S_TEST_READY"] = ready },
                CancelDrain = drain ? request.CancelDrain : null,
                OnOutput = line =>
                {
                    if (line != "gate") { request.OnOutput!(line); return; }
                    Assert.True(SpinWait.SpinUntil(() => File.Exists(ready), TimeSpan.FromSeconds(10)));
                    stop.Cancel();
                }
            }, ct);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Generate(fake, ct: stop.Token));
        var log = JsonNode.Parse(Assert.Single(File.ReadLines(Paths.Llm)))!;
        Assert.Equal(drain ? "init-id" : null, (string?)log["conversationId"]);
        Assert.Equal(drain ? "deleted" : "noid", (string?)log["conversationCleanup"]);
        if (drain)
            Assert.Equal(["conversations", "clean", "--yes", "init-id"], Assert.Single(fake.Calls.Skip(1)).ArgumentList);
        else Assert.Single(fake.Calls);
    }

    [Fact]
    public async Task ReportsRetryAndCompletionWithSubscriptionUsage()
    {
        var rows = new List<LlmAttempt>();
        var reasons = new List<string?>();
        int attempt = 0;
        var fake = new FakeProcess(request => request.ArgumentList[0] == "conversations" ? new(0, "Deleted 1 conversation(s).", "") :
            ++attempt == 1 ? Output("""{"status":"ERROR","error":"rate limit reached: response-body"}""", code: 1) : Success());
        await Generate(fake, observer: (row, failed, shortReason) =>
        {
            Assert.False(failed);
            rows.Add(row);
            reasons.Add(shortReason);
        });
        Assert.Equal([LlmCallLog.Retry, LlmCallLog.Completed], rows.Select(row => row.Result));
        Assert.Contains("response-body", rows[0].Error);
        Assert.Equal(["HTTP 429", null], reasons);
        Assert.Null(rows[0].Usage);
        Assert.Equal(31053, rows[1].Usage!.Input);
        Assert.All(rows, row => Assert.Equal(LlmCallLog.Subscription, row.Billing));
        Assert.Equal(rows, File.ReadLines(Paths.Llm).Select(line => JsonSerializer.Deserialize(line, LlmLogJson.Default.LlmAttempt)!));
    }

    [Theory]
    [InlineData(LlmCallLog.Completed)]
    [InlineData(LlmCallLog.Failed)]
    [InlineData(LlmCallLog.Canceled)]
    public async Task UnwritableLedgerPreservesAntigravityOutcome(string outcome)
    {
        Directory.CreateDirectory(Paths.Llm);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var fake = new FakeProcess((request, token) =>
        {
            if (request.ArgumentList[0] == "conversations") return Task.FromResult(new ProcessResult(0, "Deleted 1 conversation(s).", ""));
            return outcome switch
            {
                LlmCallLog.Completed => Task.FromResult(Success()),
                LlmCallLog.Failed => Task.FromResult(Output("""{"status":"ERROR","error":"rate limit reached"}""", code: 1)),
                _ => Cancel()
            };
            Task<ProcessResult> Cancel()
            {
                stop.Cancel();
                return Task.FromCanceled<ProcessResult>(token);
            }
        });
        var config = settings with { Antigravity = settings.Antigravity with { MaxAttempts = 1 } };
        var rows = new List<(LlmAttempt Row, bool Warning)>();
        Task<LlmResult<JsonElement>> Run() => Generate(fake, config, ct: stop.Token,
            observer: (row, failed, _) => rows.Add((row, failed)));
        if (outcome == LlmCallLog.Completed) Assert.Equal(ConversationCleanup.Deleted, (await Run()).ConversationCleanup);
        else if (outcome == LlmCallLog.Failed)
            Assert.Equal(HttpStatusCode.TooManyRequests, (await Assert.ThrowsAsync<HttpRequestException>(Run)).StatusCode);
        else await Assert.ThrowsAnyAsync<OperationCanceledException>(Run);
        var row = Assert.Single(rows);
        Assert.Equal(outcome, row.Row.Result);
        Assert.True(row.Warning);
    }

    [Fact]
    public async Task SharesAccountConcurrencyLimitAcrossModelsEffortsAndRouterInstances()
    {
        int entered = 0, active = 0, peak = 0;
        var two = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeProcess(async (_, ct) =>
        {
            int current = Interlocked.Increment(ref active);
            if (current >= 2) Interlocked.Exchange(ref peak, current);
            if (Interlocked.Increment(ref entered) == 2) two.SetResult();
            await release.Task.WaitAsync(ct);
            Interlocked.Decrement(ref active);
            return Success();
        });
        var config = settings with { Antigravity = settings.Antigravity with { MaxConcurrency = 2, DeleteConversations = false } };
        LlmRoute[] routes = [Route, Route with { ThinkingLevel = "HIGH" }, Route with { Model = "different-model" },
            Route with { Model = "different-model", ThinkingLevel = null }, Route];
        var calls = routes.Select(route => Generate(fake, config, route)).ToArray();
        try
        {
            await two.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            await Task.Delay(100, Ct);
            Assert.Equal(2, fake.Calls.Count);
        }
        finally { release.TrySetResult(); }
        await Task.WhenAll(calls);
        Assert.Equal(5, entered);
        Assert.Equal(2, peak);
    }

    [Theory]
    [InlineData(ProxyMode.System, "", null, null, null, null)]
    [InlineData(ProxyMode.None, "", null, null, null, "*")]
    [InlineData(ProxyMode.Http, "http://example.invalid:80", "http://example.invalid:80", "http://example.invalid:80", null, null)]
    [InlineData(ProxyMode.Socks5, "127.0.0.1:7890", "socks5://127.0.0.1:7890", "socks5://127.0.0.1:7890",
        "socks5://127.0.0.1:7890", null)]
    public async Task PassesProxySettingsToEveryAgyCommand(ProxyMode mode, string address, string? http, string? https, string? all, string? bypass)
    {
        var config = settings with { Proxy = new(mode, address) };
        var fake = new FakeProcess(request => request.ArgumentList[0] switch
        {
            "conversations" => new(0, "Deleted 1 conversation(s).", ""),
            "models" => new(0, "test-model\tTest Model", ""),
            "usage" => new(0, """{"status":"SUCCESS","command":{"data":{"groups":[]}}}""", ""),
            _ => Success()
        });
        await Generate(fake, config);
        Assert.True((await SettingsChecks.AntigravityUsageAsync(config, fake, Ct)).LoggedIn);
        Assert.True((await SettingsChecks.AntigravityModelsAsync(config, fake, Ct)).Success);
        Assert.Equal(4, fake.Calls.Count);
        foreach (var request in fake.Calls)
        {
            var environment = request.EnvironmentOverrides!;
            Assert.Equal("true", environment["AGY_CLI_DISABLE_AUTO_UPDATE"]);
            if (mode == ProxyMode.System) Assert.Single(environment);
            else
            {
                Assert.Equal(http, environment["HTTP_PROXY"]);
                Assert.Equal(https, environment["HTTPS_PROXY"]);
                Assert.Equal(all, environment["ALL_PROXY"]);
                Assert.Equal(bypass, environment.GetValueOrDefault("NO_PROXY"));
            }
        }
    }

    [Fact]
    public async Task UsesTheCurrentInstalledProxyAndBlocksInvalidRoutes()
    {
        var original = HttpClient.DefaultProxy;
        var proxy = new NetworkProxy(new(ProxyMode.Http, "127.0.0.1:8080"), original);
        var fake = new FakeProcess(request =>
        {
            if (request.ArgumentList[0] == "conversations") return new(0, "Deleted 1 conversation(s).", "");
            proxy.Update(new(ProxyMode.Socks5, "127.0.0.1:7890"));
            return Success();
        });
        HttpClient.DefaultProxy = proxy;
        try
        {
            await Generate(fake);
            Assert.Equal("http://127.0.0.1:8080", fake.Calls.First().EnvironmentOverrides!["HTTPS_PROXY"]);
            Assert.Equal("socks5://127.0.0.1:7890", fake.Calls.Last().EnvironmentOverrides!["ALL_PROXY"]);
            proxy.Update(ProxySettings.Invalid);
            var error = await Assert.ThrowsAsync<ArgumentException>(() => Generate(fake));
            Assert.Equal(proxy.Describe(NetworkProxy.AiStudioAddress), error.Message);
            var usage = await SettingsChecks.AntigravityUsageAsync(settings, fake, Ct);
            var models = await SettingsChecks.AntigravityModelsAsync(settings, fake, Ct);
            Assert.Contains(error.Message, usage.Message);
            Assert.Contains(error.Message, models.Message);
            Assert.False(models.Success);
            Assert.Equal(2, fake.Calls.Count);
        }
        finally { HttpClient.DefaultProxy = original; }
    }

    [Fact]
    public async Task ModelCandidatesPreferValidCliIdsAndFallBackWithoutACatalog()
    {
        var fake = new FakeProcess(_ => new(0,
            "Fetching available models...\ninvalid:id\tInvalid\nmodel-a\tFirst\nmodel-a\tDuplicate\nmodel-b\tSecond\n", ""));
        var result = await SettingsChecks.AntigravityModelsAsync(settings, fake, Ct);
        Assert.Equal(["model-a", "model-b"], SettingsChecks.AntigravityModelCandidates(result));

        var empty = await SettingsChecks.AntigravityModelsAsync(settings,
            new FakeProcess(_ => new(0, "No entries\n\tMissing ID\nid\t\n", "")), Ct);
        Assert.Empty(empty.Models);
        string[] fallback = ["gemini-4-hydrogen", "gemini-4-neon", "gemini-4-carbon"];
        Assert.Equal(fallback, SettingsChecks.AntigravityModelCandidates(null));
        Assert.Equal(fallback, SettingsChecks.AntigravityModelCandidates(empty));
        Assert.Equal(fallback, SettingsChecks.AntigravityModelCandidates(new(false, "", [])));
    }

    [Fact]
    public void MenuStripsOnlyTheLastEffortAndPreservesFirstAppearance()
    {
        var catalog = new ModelListStatus(true, "", [
            "gemini-4-neon-high", "gemini-4-neon-xhigh", "gemini-4-neon-medium", "gemini-4-neon-low",
            "gemini-4-carbon-medium", "gemini-pro-orchestrator-neon", "gemini-pro-orchestrator",
            "claude-opus-5-5-low", "claude-sonnet-5-5-high", "gemini-4-neon", "gemini-4-carbon-MAX",
            "custom-None", "custom-XHiGh", "custom-low-high", "custom-high-v2", "custom-highest", "low"
        ]);
        Assert.Equal(["gemini-4-neon", "gemini-4-carbon", "gemini-pro-orchestrator-neon", "gemini-pro-orchestrator",
            "claude-opus-5-5", "claude-sonnet-5-5", "custom", "custom-low", "custom-high-v2", "custom-highest", "low"],
            SettingsChecks.AntigravityModelCandidates(catalog));
    }

    [Fact]
    public async Task ReportsQuotaWindowsResetTimesLoginAndModelIds()
    {
        const string payload = """
            {"status":"SUCCESS","command":{"name":"usage","data":{"groups":[{"name":"Gemini Models","buckets":[
              {"id":"gemini-weekly","window":"weekly","remaining_fraction":0.98766,"reset_time":"2026-12-14T16:50:02Z"},
              {"id":"gemini-5h","window":"5h","remaining_fraction":0.98064,"reset_time":"2026-12-08T02:50:02Z"}]}]}}}
            """;
        var fake = new FakeProcess(request => request.ArgumentList[0] == "models"
            ? new(0, "Fetching available models...\r\ngemini-4-hydrogen-low\tHydrogen Low\r\ngemini-4-hydrogen-xhigh\tHydrogen XHigh\r\n", "")
            : new(0, payload, ""));
        var usage = await SettingsChecks.AntigravityUsageAsync(settings, fake, Ct);
        Assert.True(usage.LoggedIn);
        Assert.True(usage.Found);
        Assert.Contains("每周额度", usage.Message);
        Assert.Contains("5 小时额度", usage.Message);
        Assert.Equal(new AntigravityQuota("Gemini Models", "weekly", 0.98766, new(2026, 12, 14, 16, 50, 2, TimeSpan.Zero)), usage.Quotas[0]);
        Assert.Equal(0.98064, usage.Quotas[1].RemainingFraction);
        Assert.Equal("5h", usage.Quotas[1].Window);
        var models = await SettingsChecks.AntigravityModelsAsync(settings, fake, Ct);
        Assert.True(models.Success);
        Assert.Equal(["gemini-4-hydrogen"], SettingsChecks.AntigravityModelCandidates(models));
        Assert.Equal(["gemini-4-hydrogen-low", "gemini-4-hydrogen-xhigh"], models.Models);
        Assert.Equal(["usage", "--json"], fake.Calls.First().ArgumentList);
        Assert.Equal(["models"], fake.Calls.Last().ArgumentList);
        var loggedOut = await SettingsChecks.AntigravityUsageAsync(settings,
            new FakeProcess(_ => new(1, "", "secret keyring is locked")), Ct);
        var failed = await SettingsChecks.AntigravityUsageAsync(settings, new FakeProcess(_ => new(0, "{}", "")), Ct);
        var missing = await SettingsChecks.AntigravityUsageAsync(settings with
            { Antigravity = new() { AgyPath = Path.Combine(directory.FullName, "missing.exe") } }, fake, Ct);
        Assert.False(loggedOut.LoggedIn);
        Assert.True(loggedOut.Found);
        Assert.Null(failed.LoggedIn);
        Assert.True(failed.Found);
        Assert.False(missing.Found);
        Assert.Equal(2, fake.Calls.Count);
    }

    [Theory]
    [InlineData("LOW")]
    [InlineData("MeDiuM")]
    [InlineData("HIGH")]
    [InlineData("XHIGH")]
    [InlineData("max")]
    [InlineData(null)]
    public void AntigravityRouteRoundTrips(string? effort)
    {
        string suffix = effort == null ? "" : ":" + effort;
        var route = LlmRoute.Parse("antigravity:gemini-4-hydrogen-low" + suffix);
        Assert.Equal(LlmProvider.Antigravity, route.Provider);
        Assert.Equal("gemini-4-hydrogen-low", route.Model);
        Assert.Equal(effort?.ToUpperInvariant(), route.ThinkingLevel);
        Assert.Equal(route, LlmRoute.Parse(route.ToString()));
        Assert.Equal("antigravity:gemini-4-hydrogen-low" + suffix.ToUpperInvariant(), route.ToString());
    }

    [Fact]
    public void RejectsMinimalTierAndBatchMode()
    {
        Assert.Contains("LOW、MEDIUM、HIGH、XHIGH、MAX", Assert.Throws<ArgumentException>(() => LlmRoute.Parse("antigravity:gemini:MINIMAL")).Message);
        Assert.Contains("不支持服务档位", Assert.Throws<ArgumentException>(() => LlmRoute.Parse("antigravity:gemini:LOW:standard")).Message);
        Assert.Contains("Vertex", Assert.Throws<ArgumentException>(() => (settings with { Translate = Route }).ResolveTranslationMode(true, false)).Message);
        Assert.Equal(TranslationMode.FullContext, settings.ResolveTranslationMode(false, false, Route, fullContext: true));
        Assert.Contains("模型名不能包含冒号", Assert.Throws<ArgumentException>(() =>
            (Route with { Model = "test:low" }).ValidateCliRoute()).Message);
    }

    [Fact]
    public async Task LoadsDefaultsAndPartiallySpecifiedSettings()
    {
        string path = Path.Combine(directory.FullName, "settings.json");
        var store = new SettingsStore(path);
        var defaults = await store.LoadAsync(Ct);
        Assert.Equal(new AntigravitySettings
            { AgyPath = null, TimeoutSeconds = 900, MaxConcurrency = 2, MaxAttempts = 3, RetryWaitBudgetSeconds = 300, DeleteConversations = true },
            defaults.Antigravity);
        Assert.Equal(LlmProvider.OpenRouter, defaults.Translate.Provider);
        await File.WriteAllTextAsync(path, "{}", Ct);
        Assert.Equal(defaults.Antigravity, (await store.LoadAsync(Ct)).Antigravity);
        await File.WriteAllTextAsync(path, """{"antigravity":{"deleteConversations":false}}""", Ct);
        Assert.Equal(defaults.Antigravity with { DeleteConversations = false }, (await store.LoadAsync(Ct)).Antigravity);
        await store.SaveAsync(settings with { Translate = Route with { ThinkingLevel = "low" } }, Ct);
        Assert.Equal(Route, (await store.LoadAsync(Ct)).Translate);
        foreach (var invalid in new[] { new AntigravitySettings { TimeoutSeconds = 0 }, new() { MaxConcurrency = 65 },
            new() { MaxAttempts = 0 }, new() { RetryWaitBudgetSeconds = -1 } })
            await Assert.ThrowsAsync<ArgumentException>(async () =>
                await store.SaveAsync(settings with { Translate = Route, Antigravity = invalid }, Ct));
    }

    [Fact]
    public async Task LoadsInvalidNumbersAndOnlyValidatesOnUse()
    {
        string path = Path.Combine(directory.FullName, "settings.json");
        await File.WriteAllTextAsync(path, """{"themeIndex":2,"antigravity":{"timeoutSeconds":0}}""", Ct);
        var store = new SettingsStore(path);
        var loaded = await store.LoadAsync(Ct);
        Assert.Equal(2, loaded.ThemeIndex);
        Assert.Equal(0, loaded.Antigravity.TimeoutSeconds);
        await store.SaveAsync(loaded with { ThemeIndex = 1 }, Ct);
        Assert.Equal(0, (await store.LoadAsync(Ct)).Antigravity.TimeoutSeconds);
        await File.WriteAllTextAsync(path,
            """{"themeIndex":2,"analyze":{"provider":"Antigravity","model":"example-model"},"antigravity":{"timeoutSeconds":0}}""", Ct);
        var selected = await store.LoadAsync(Ct);
        Assert.Equal(LlmProvider.Antigravity, selected.Analyze.Provider);
        Assert.Equal(2, selected.ThemeIndex);
        var fake = new FakeProcess(_ => throw new InvalidOperationException("配置无效时不能启动进程"));
        var error = await Assert.ThrowsAsync<ArgumentException>(() => Generate(fake, selected, selected.Analyze));
        Assert.Contains("timeoutSeconds", error.Message);
        Assert.Empty(fake.Calls);
        await Assert.ThrowsAsync<ArgumentException>(async () => await store.SaveAsync(selected, Ct));
    }

    [Fact]
    public void FindsConfiguredPathBeforePathAndLocalAppData()
    {
        string pathDir = directory.CreateSubdirectory("path").FullName;
        string localDir = directory.CreateSubdirectory("local").CreateSubdirectory("agy").CreateSubdirectory("bin").FullName;
        string onPath = Path.Combine(pathDir, OperatingSystem.IsWindows() ? "agy.exe" : "agy");
        string local = Path.Combine(localDir, "agy.exe");
        File.WriteAllBytes(onPath, []);
        File.WriteAllBytes(local, []);
        var env = new TestPlayerEnvironment();
        env.Variables["PATH"] = pathDir;
        env.Variables["LOCALAPPDATA"] = Path.Combine(directory.FullName, "local");
        var locations = new PlayerLocations(env);
        Assert.Equal(settings.Antigravity.AgyPath, new ToolLocator(settings, locations).Find("agy"));
        var auto = new ToolLocator(new(), locations);
        Assert.Equal(onPath, auto.Find("agy"));
        File.Delete(onPath);
        Assert.Equal(local, auto.Find("agy"));
    }

    [Fact(Timeout = 1_200_000), Trait("Category", "Live")]
    public async Task TranslatesThreeLinesAndDeletesLiveConversation()
    {
        if (Environment.GetEnvironmentVariable("V2S_LIVE") != "1") Assert.Skip("需要 V2S_LIVE=1 才会消耗订阅额度");
        var live = new AppSettings { Antigravity = new() { MaxAttempts = 1 } };
        if (!File.Exists(new ToolLocator(live).Find("agy"))) Assert.Skip("本机未安装 Antigravity CLI");
        var client = new LlmRouter(live, Paths);
        var request = new LlmRequest(Route, "把三句自编日语译为简洁的中文字幕。保留编号，无需修正的 src_fix 为 null。",
            "1. 月が出た。\n2. 木の下で待とう。\n3. 明日は風が止むかな。", 2048, LlmPurpose.Translate);
        var result = await client.GenerateJsonAsync(request, LlmSchema.TranslationItems, LlmTestJson.Default.JsonElement,
            TestContext.Current.CancellationToken);
        var items = result.Value.GetProperty("items").EnumerateArray().OrderBy(i => i.GetProperty("id").GetInt32()).ToArray();
        Assert.Equal([1, 2, 3], items.Select(i => i.GetProperty("id").GetInt32()));
        Assert.All(items, i => Assert.False(string.IsNullOrWhiteSpace(i.GetProperty("zh").GetString())));
        Assert.Equal(ConversationCleanup.Deleted, result.ConversationCleanup);
    }
}
