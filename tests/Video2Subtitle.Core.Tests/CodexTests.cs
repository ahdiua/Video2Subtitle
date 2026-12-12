using System.Net;
using System.Text;
using System.Text.Json;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Localization;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Workspace;
using Xunit;
using FakeProcess = Video2Subtitle.Core.Tests.AntigravityTests.FakeProcess;

namespace Video2Subtitle.Core.Tests;

[Collection("Antigravity process proxy")]
public sealed class CodexTests : IDisposable
{
    private const string Success = """
        {"type":"thread.started","thread_id":"ephemeral"}
        {"type":"item.completed","item":{"type":"agent_message","text":"progress"}}
        {"type":"item.completed","item":{"type":"agent_message","text":"{\"items\":[{\"id\":1,\"zh\":\"来了\",\"src_fix\":null}]}"}}
        {"type":"turn.completed","usage":{"input_tokens":120,"cached_input_tokens":85,"output_tokens":39,"reasoning_output_tokens":12}}
        """;
    private static ProcessResult Login => new(0, "", "Logged in using ChatGPT\n");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("v2s-codex-test-");
    private readonly AppSettings settings;
    private ProjectPaths Paths => new(directory.FullName);

    public CodexTests()
    {
        string exe = Path.Combine(directory.FullName, "codex.exe");
        File.WriteAllBytes(exe, []);
        settings = new() { Codex = new() { CodexPath = exe }, Translate = LlmRoute.Parse("codex:gpt-test:low") };
    }

    public void Dispose() => directory.Delete(true);

    private Task<LlmResult<JsonElement>> Generate(IProcessRunner runner, bool search = false, AppSettings? config = null)
    {
        var router = new LlmRouter(config ?? settings, Paths, null, null, runner);
        var request = new LlmRequest(settings.Translate, "请翻译。", "1. 来た。", 8192,
            search ? LlmPurpose.Analyze : LlmPurpose.Translate, "run/translate/0")
            { Budget = LlmCostBudget.FromLimits(0, 0), WebSearch = search };
        return router.GenerateJsonAsync(request, LlmSchema.TranslationItems, LlmTestJson.Default.JsonElement, Ct);
    }

    [Fact]
    public async Task SubscriptionRoundTripKeepsPromptOffCommandLineAndLogsUsage()
    {
        string? path = null;
        var runner = new FakeProcess(r =>
        {
            if (r.ArgumentList[0] == "login") return Login;
            var args = r.ArgumentList.ToList();
            Assert.Contains("--ignore-user-config", args);
            Assert.Contains("--ephemeral", args);
            Assert.Contains("read-only", args);
            Assert.Contains("never", args);
            Assert.Contains("shell_tool", args);
            Assert.Contains("web_search=\"disabled\"", args);
            Assert.Contains("model_reasoning_effort=\"low\"", args);
            Assert.DoesNotContain(args, a => a.Contains("来た") || a.Contains("翻译") || a.Contains("forced_login_method"));
            Assert.Equal("-", args[^1]);
            Assert.Equal("1. 来た。\n", r.StandardInput);
            Assert.Empty(Directory.GetFileSystemEntries(r.WorkingDirectory!));
            string file = args[args.IndexOf("--output-schema") + 1];
            Assert.Equal(LlmSchema.TranslationItems.StrictJsonSchema().ToJsonString(), File.ReadAllText(file));
            path = Path.GetDirectoryName(file);
            Assert.StartsWith("请翻译。", File.ReadAllText(Path.Combine(path!, "system.md")));
            Assert.Contains(args, a => a.StartsWith("model_instructions_file=", StringComparison.Ordinal));
            return new(0, Success, "");
        });
        var answer = await Generate(runner);
        Assert.Equal(0m, answer.Cost);
        Assert.Equal(new LlmUsage(120, 27, 12, 85), answer.Usage);
        Assert.Equal("来了", answer.Value.GetProperty("items")[0].GetProperty("zh").GetString());
        Assert.False(Directory.Exists(path));
        Assert.False(Directory.Exists(runner.Calls.First().WorkingDirectory));
        string ledger = Assert.Single(File.ReadLines(Paths.Llm));
        Assert.Contains("\"billing\":\"subscription\"", ledger);
        Assert.Contains("\"provider\":\"codex\"", ledger);
        Assert.DoesNotContain("来た", ledger);
    }

    [Fact]
    public async Task SearchOnlyForAnalysisCountsCompletedSearches()
    {
        var runner = new FakeProcess(r =>
        {
            if (r.ArgumentList[0] == "login") return Login;
            Assert.Contains("web_search=\"live\"", r.ArgumentList);
            return new(0, "{\"type\":\"item.completed\",\"item\":{\"type\":\"web_search\"}}\n" + Success, "");
        });
        Assert.Equal(1, (await Generate(runner, search: true)).SearchQueries);
    }

    [Theory]
    [InlineData("Logged in using an API key")]
    [InlineData("Not logged in")]
    [InlineData("unrecognized")]
    public async Task OnlyChatGptMayStartExec(string status)
    {
        var runner = new FakeProcess(_ => new(0, status, ""));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Generate(runner));
        Assert.Equal(PipelineFailure.CodexLogin, PipelineErrors.Classify(error));
        Assert.Equal(["login", "status"], Assert.Single(runner.Calls).ArgumentList);
        Assert.False(File.Exists(Paths.Llm));
    }

    [Fact]
    public void ProxyAndAuthAreIsolated()
    {
        var env = CodexCli.EnvironmentOverrides((ProxyMode.Http, new Uri("http://localhost:7890")),
            ["CODEX_API_KEY", "OPENAI_API_KEY", "OPENAI_BASE_URL", "CODEX_HOME", "CODEX_THREAD_ID", "PATH"]);
        foreach (string key in new[] { "CODEX_API_KEY", "OPENAI_API_KEY", "OPENAI_BASE_URL", "CODEX_THREAD_ID" })
            Assert.Null(env[key]);
        Assert.False(env.ContainsKey("CODEX_HOME"));
        Assert.False(env.ContainsKey("PATH"));
        Assert.Equal("http://localhost:7890", env["HTTPS_PROXY"]);
        Assert.Null(env["no_proxy"]);
    }

    [Theory]
    [InlineData("unknown model", typeof(ArgumentException), PipelineFailure.CodexModelSelection)]
    [InlineData("authentication failed", typeof(InvalidOperationException), PipelineFailure.CodexLogin)]
    [InlineData("usage limit reached", typeof(InvalidOperationException), PipelineFailure.None)]
    [InlineData("stream disconnected", typeof(IOException), PipelineFailure.None)]
    [InlineData("context_length_exceeded", typeof(LlmTruncatedException), PipelineFailure.None)]
    public async Task FailedTurnNeverAcceptsPartialMessagesOrLeaksRawDiagnostics(string reason, Type type, PipelineFailure failure)
    {
        var runner = new FakeProcess(r => r.ArgumentList[0] == "login" ? Login :
            new(1, Success + "\n" + $$$"""{"type":"turn.failed","error":{"message":"{{{reason}}} private-diagnostic"}}""", ""));
        var ex = await Record.ExceptionAsync(() => Generate(runner));
        Assert.IsType(type, ex);
        Assert.Equal(failure, PipelineErrors.Classify(ex!));
        Assert.DoesNotContain("private-diagnostic", Assert.Single(File.ReadLines(Paths.Llm)));
        Assert.Equal(2, runner.Calls.Count);
    }

    [Fact]
    public async Task RetriesShortRateLimitAndChecksLoginAgain()
    {
        int tries = 0;
        var runner = new FakeProcess(r => r.ArgumentList[0] == "login" ? Login :
            ++tries == 1 ? new(1, """{"type":"turn.failed","error":{"message":"rate limit reached"}}""", "") : new(0, Success, ""));
        var result = await Generate(runner);
        Assert.Equal(2, result.Attempts);
        Assert.Equal(4, runner.Calls.Count);
        Assert.Equal(2, File.ReadAllLines(Paths.Llm).Length);
    }

    [Fact]
    public async Task RejectsBadSchemaAndUnexpectedTools()
    {
        var invalid = new FakeProcess(r => r.ArgumentList[0] == "login" ? Login : new(0, Success.Replace("src_fix", "other"), ""));
        await Assert.ThrowsAsync<LlmFormatException>(() => Generate(invalid));
        var tool = new FakeProcess(r => r.ArgumentList[0] == "login" ? Login :
            new(0, """{"type":"item.started","item":{"type":"command_execution"}}""", ""));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Generate(tool));
        Assert.False(Directory.Exists(tool.Calls.Last().WorkingDirectory));
    }

    [Fact]
    public async Task TimeoutDoesNotRepeatAndCleansTemporaryDirectory()
    {
        var runner = new FakeProcess(r => r.ArgumentList[0] == "login" ? Login : throw new TimeoutException());
        await Assert.ThrowsAsync<TimeoutException>(() => Generate(runner));
        Assert.Equal(2, runner.Calls.Count);
        Assert.False(Directory.Exists(runner.Calls.Last().WorkingDirectory));
    }

    [Fact]
    public async Task ModelsFollowCursorsAndQuotaWindowsUseDuration()
    {
        const string data = """
            {"id":1,"result":{}}
            {"method":"account/updated","params":{}}
            {"id":2,"result":{"data":[{"model":"gpt-x","supportedReasoningEfforts":[{"reasoningEffort":"high"}]},{"id":"hidden","hidden":true}],"nextCursor":"more"}}
            {"id":3,"result":{"data":[{"id":"gpt-y"},{"id":"gpt-x"}]}}
            {"id":4,"result":{"rateLimits":{"primary":{"windowDurationMins":10080,"usedPercent":27,"resetsAt":1800000000}}}}
            """;
        using var input = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(data)));
        using var stream = new MemoryStream();
        using var output = new StreamWriter(stream) { AutoFlush = true };
        var runner = new FakeProcess(async (r, ct) =>
        {
            if (r.ArgumentList[0] == "login") return Login;
            Assert.Equal("app-server", r.ArgumentList[0]);
            await r.Dialog!(input, output, ct);
            return new(0, "", "");
        });
        var status = await SettingsChecks.CodexStatusAsync(settings, runner, Ct);
        Assert.True(status.LoggedIn);
        Assert.Equal(["gpt-x", "gpt-y"], status.Models.Select(m => m.Id));
        Assert.Equal(["HIGH"], status.Models[0].Efforts);
        Assert.Equal("seven_day", Assert.Single(status.Quotas).Window);
        Assert.Equal(.27, status.Quotas[0].Utilization);
        string calls = Encoding.UTF8.GetString(stream.ToArray());
        Assert.Contains("\"cursor\":\"more\"", calls);
        Assert.DoesNotContain("turn/start", calls);
        Assert.DoesNotContain("thread/start", calls);
    }

    [Fact]
    public async Task ValidatesAndPersistsSettingsWithDefaultConcurrencyOne()
    {
        var store = new SettingsStore(Path.Combine(directory.FullName, "settings.json"));
        await File.WriteAllTextAsync(store.FilePath, """{"codex":{"timeoutSeconds":55}}""", Ct);
        var original = await store.LoadAsync(Ct);
        Assert.Equal(1, original.Codex.MaxConcurrency);
        Assert.Equal(55, original.Codex.TimeoutSeconds);
        Assert.Equal(LlmProvider.Vertex, original.Translate.Provider);
        Assert.True(original.Antigravity.UseTranslationAgent);
        var config = settings with { Translate = new(LlmProvider.Codex, "gpt-x", "low") };
        await store.SaveAsync(config, Ct);
        var restored = await store.LoadAsync(Ct);
        Assert.Equal("codex:gpt-x:LOW", restored.Translate.ToString());
        Assert.Equal("LOW", restored.Translate.ThinkingLevel);
        Assert.True(restored.Translate.Provider.UsesSubscription());
        Assert.Equal(TranslationMode.FullContext, restored.ResolveTranslationMode(false, false, fullContext: true));
        Assert.Throws<ArgumentException>(() => restored.ResolveTranslationMode(true, false));
        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveAsync(config with { Codex = new() { MaxConcurrency = 0 } }, Ct));
        foreach (string invalid in new[] { "codex:", "codex:-m", "codex:test:extreme", "codex:test:low:flex", "codex:my model" })
            Assert.Throws<ArgumentException>(() => LlmRoute.Parse(invalid));
    }

    [Fact]
    public void OnlyPlannedStagesRequireExecutable()
    {
        var missing = settings with { Codex = new() { CodexPath = Path.Combine(directory.FullName, "missing.exe") } };
        var options = new ProjectOptions { Translate = settings.Translate };
        Assert.Equal(Messages.CodexNotFound, WorkspaceSettings.KeyErrorFor(missing, options, new([StageName.Translate], false)).Message);
        Assert.Equal("", WorkspaceSettings.KeyErrorFor(missing, options, new([StageName.Export], false)).Message);
        string shim = Path.Combine(directory.FullName, "codex.cmd");
        File.WriteAllBytes(shim, []);
        Assert.False(CodexCli.Usable(shim, out string error));
        Assert.Equal(Messages.CodexScriptUnsupported, error);
    }
}
