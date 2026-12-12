using System.Net;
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

// 代理路由读取全局 HttpClient.DefaultProxy，和改动它的 agy 测试串行执行
[Collection("Antigravity process proxy")]
public sealed class ClaudeCodeTests : IDisposable
{
    private const string Structured = """{"items":[{"id":1,"zh":"月亮出来了","src_fix":null}]}""";
    private const string Init = """{"type":"system","subtype":"init","model":"sonnet","apiKeySource":"none","tools":["StructuredOutput"]}""";
    private const string LoggedIn = """{"loggedIn":true,"authMethod":"claude.ai","apiProvider":"firstParty","subscriptionType":"pro"}""";
    private const string RateLimit = """
        {"type":"rate_limit_event","rate_limit_info":{"status":"allowed","resetsAt":1796923200,"rateLimitType":"five_hour",
         "unifiedWindows":{"five_hour":{"utilization":0.27,"resetsAt":1796923200,"status":"allowed"},
         "seven_day":{"utilization":0.42,"resetsAt":1797404400,"status":"allowed"}}}}
        """;
    private static LlmRoute Route => LlmRoute.Parse("claudecode:sonnet:LOW");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("v2s-claude-test-");
    private readonly AppSettings settings;
    private ProjectPaths Paths => new(directory.FullName);

    public ClaudeCodeTests()
    {
        string executable = Path.Combine(directory.FullName, "claude.exe");
        File.WriteAllBytes(executable, []);
        settings = new() { ClaudeCode = new() { ClaudePath = executable } };
    }

    public void Dispose() => directory.Delete(recursive: true);

    private static string Assistant(string content, string model = "claude-sonnet-5-5", string extra = "") =>
        $$$"""{"type":"assistant","message":{"model":"{{{model}}}","role":"assistant","content":[{{{content}}}]}{{{extra}}}}""";

    private static string StructuredCall => Assistant($$$"""{"type":"tool_use","id":"t1","name":"StructuredOutput","input":{{{Structured}}}}""");

    private static string Result(string fields) =>
        $$$"""{"type":"result","total_cost_usd":0.0123,"usage":{"input_tokens":2,"cache_creation_input_tokens":300,"cache_read_input_tokens":1000,"output_tokens":120,"output_tokens_details":{"thinking_tokens":20}},{{{fields}}}}""";

    private static string Success => Result($$"""
        "subtype":"success","is_error":false,"terminal_reason":"completed","stop_reason":"tool_use","result":"","structured_output":{{Structured}}
        """);

    private static ProcessResult Output(params string[] lines) =>
        new(0, string.Join("\n", lines.Select(line => line.ReplaceLineEndings(""))) + "\n", "");

    private static bool IsAuth(ProcessRequest request) => request.ArgumentList is ["auth", "status", "--json"];

    // 登录检查一律返回已用订阅登录，其余调用交给 run
    private static FakeProcess Fake(Func<ProcessRequest, ProcessResult> run, string auth = LoggedIn) =>
        new(request => IsAuth(request) ? new(auth.Contains("\"loggedIn\":true") ? 0 : 1, auth, "") : run(request));

    private Task<LlmResult<JsonElement>> Generate(IProcessRunner fake, AppSettings? config = null, LlmRoute? route = null,
        LlmCostBudget? budget = null, bool webSearch = false)
    {
        var client = new LlmRouter(config ?? settings, Paths, http: null, budget, fake);
        var request = new LlmRequest(route ?? Route, "请翻译字幕。", "1. 月が出た。", 24, LlmPurpose.Translate, "run/translate/0")
            { Budget = budget, WebSearch = webSearch };
        return client.GenerateJsonAsync(request, LlmSchema.TranslationItems, LlmTestJson.Default.JsonElement, Ct);
    }

    [Fact]
    public async Task SendsOneStreamJsonLineWithReplacedSystemPromptAndRecordsSubscriptionUsage()
    {
        string? systemText = null;
        var fake = Fake(request =>
        {
            int fileIndex = request.ArgumentList.ToList().IndexOf("--system-prompt-file") + 1;
            string systemFile = request.ArgumentList[fileIndex];
            systemText = File.ReadAllText(systemFile);
            string schema = request.ArgumentList[request.ArgumentList.ToList().IndexOf("--json-schema") + 1];
            Assert.Equal([.. ClaudeCodeCli.BaseArguments, "--tools", "", "--max-turns", "8", "--system-prompt-file", systemFile,
                "--json-schema", schema, "--model", "sonnet", "--effort", "low"], request.ArgumentList);
            Assert.Contains("--setting-sources", request.ArgumentList);
            Assert.DoesNotContain("--bare", request.ArgumentList);
            Assert.Equal(LlmSchema.TranslationItems.StrictJsonSchema().ToJsonString(), schema);
            Assert.Empty(Directory.EnumerateFileSystemEntries(request.WorkingDirectory!));
            Assert.Equal(TimeSpan.FromSeconds(900), request.Timeout);
            Assert.Equal("1", request.EnvironmentOverrides!["DISABLE_AUTOUPDATER"]);
            Assert.Equal("24", request.EnvironmentOverrides["CLAUDE_CODE_MAX_OUTPUT_TOKENS"]);
            Assert.EndsWith("\n", request.StandardInput);
            string line = Assert.Single(request.StandardInput![..^1].Split('\n'));
            using var json = JsonDocument.Parse(line);
            Assert.Equal("user", json.RootElement.GetProperty("type").GetString());
            Assert.Equal("user", json.RootElement.GetProperty("message").GetProperty("role").GetString());
            Assert.Equal("1. 月が出た。", json.RootElement.GetProperty("message").GetProperty("content").GetString());
            return Output(Init, "not json", StructuredCall, RateLimit, Success);
        });
        // 订阅额度不受费用上限约束，0 也照常发送
        var budget = LlmCostBudget.FromLimits(0m, 0m);
        var result = await Generate(fake, budget: budget);

        Assert.Equal("请翻译字幕。\n\n" + ClaudeCodeClient.OutputInstruction, systemText);
        Assert.Equal(new LlmUsage(1302, 100, 20, 1000), result.Usage);
        Assert.Equal(0m, result.Cost);
        Assert.Equal("claude-sonnet-5-5", result.Model);
        Assert.Equal("completed", result.FinishReason);
        Assert.Equal(Structured, result.RawText);
        Assert.Null(result.SearchQueries);
        Assert.Equal([new SubscriptionQuota("five_hour", .27, DateTimeOffset.FromUnixTimeSeconds(1796923200)),
            new SubscriptionQuota("seven_day", .42, DateTimeOffset.FromUnixTimeSeconds(1797404400))], Assert.IsType<SubscriptionQuota[]>(result.Quota));
        Assert.Equal(2, fake.Calls.Count);
        Assert.Empty(directory.EnumerateDirectories("v2s-claude-*"));

        string row = Assert.Single(await File.ReadAllLinesAsync(Paths.Llm, Ct));
        using var entry = JsonDocument.Parse(row);
        Assert.Equal("claudecode", entry.RootElement.GetProperty("provider").GetString());
        Assert.Equal("sonnet", entry.RootElement.GetProperty("model").GetString());
        Assert.Equal("claude-sonnet-5-5", entry.RootElement.GetProperty("modelVersion").GetString());
        Assert.Equal(LlmCallLog.Subscription, entry.RootElement.GetProperty("billing").GetString());
        Assert.Equal(0.27, entry.RootElement.GetProperty("quota")[0].GetProperty("utilization").GetDouble());
        Assert.Equal((0m, 0), await LlmCostBudget.ReadCostsAsync(Paths.Llm, "run", Ct));
    }

    [Fact]
    public async Task WebSearchAllowsOnlyTheSearchToolAndCountsSearches()
    {
        string? systemText = null;
        var fake = Fake(request =>
        {
            systemText = File.ReadAllText(request.ArgumentList[request.ArgumentList.ToList().IndexOf("--system-prompt-file") + 1]);
            Assert.Equal(["--tools", "WebSearch", "--allowedTools", "WebSearch", "--max-turns", "24"],
                request.ArgumentList.Skip(BaseCount).Take(6));
            string search = Assistant("""{"type":"tool_use","id":"s1","name":"WebSearch","input":{"query":"q"}}""");
            return Output(Init, search, search, StructuredCall, Success);
        });
        var result = await Generate(fake, webSearch: true);
        Assert.Equal("请翻译字幕。\n\n" + ClaudeCodeClient.WebSearchInstruction, systemText);
        Assert.Equal(2, result.SearchQueries);
    }

    private static int BaseCount => ClaudeCodeCli.BaseArguments.Length;

    [Theory]
    [InlineData("""{"loggedIn":false,"authMethod":"none","apiProvider":"firstParty"}""", "/login")]
    [InlineData("""{"loggedIn":true,"authMethod":"console","apiProvider":"firstParty"}""", "console")]
    [InlineData("""{"loggedIn":true,"authMethod":"claude.ai","apiProvider":"bedrock"}""", "claude.ai")]
    public async Task RefusesToRunWithoutASubscriptionLogin(string auth, string expected)
    {
        var fake = Fake(_ => throw new InvalidOperationException("登录检查没过时不能发请求"), auth);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Generate(fake));
        Assert.Contains(expected, error.Message);
        Assert.Equal(PipelineFailure.ClaudeCodeLogin, PipelineErrors.Classify(error));
        Assert.Single(fake.Calls);
    }

    [Fact]
    public async Task SetupTokenLoginCountsAsSubscription()
    {
        Assert.True(new ClaudeCodeAuth(true, "oauth_token", "max", null).IsSubscription);
        Assert.False(new ClaudeCodeAuth(true, "api_key", null, "firstParty").IsSubscription);
        var fake = Fake(_ => Output(Init, StructuredCall, Success),
            """{"loggedIn":true,"authMethod":"oauth_token","apiProvider":"firstParty"}""");
        await Generate(fake);
        Assert.Equal(2, fake.Calls.Count);
    }

    [Fact]
    public async Task ChecksLoginOncePerExecutableWithinTheInterval()
    {
        var fake = Fake(_ => Output(Init, StructuredCall, Success));
        await Generate(fake);
        await Generate(fake);
        Assert.Equal(1, fake.Calls.Count(IsAuth));
    }

    [Fact]
    public async Task ModelNotFoundKeepsTheFullMessage()
    {
        const string text = "There's an issue with the selected model (no-such-model). It may not exist or you may not have access to it.";
        var fake = Fake(_ => Output(Init,
            Assistant($$"""{"type":"text","text":"{{text}}"}""", "<synthetic>", ""","error":"model_not_found","api_error_status":404"""),
            Result($$"""
                "subtype":"success","is_error":true,"terminal_reason":"api_error","api_error_status":404,"result":"{{text}}"
                """)));
        var error = await Assert.ThrowsAsync<ArgumentException>(() => Generate(fake));
        Assert.Equal(text, error.Message);
        Assert.Equal(PipelineFailure.ClaudeCodeModelSelection, PipelineErrors.Classify(error));
        Assert.True(PipelineErrors.ShowsFullMessage(PipelineErrors.Classify(error)));
    }

    [Fact]
    public async Task ExhaustedQuotaFailsAtOnceWithTheResetTime()
    {
        const string rejected = """
            {"type":"rate_limit_event","rate_limit_info":{"status":"rejected","resetsAt":1796923200,"rateLimitType":"five_hour",
             "unifiedWindows":{"five_hour":{"utilization":1,"resetsAt":1796923200,"status":"rejected"}}}}
            """;
        var fake = Fake(_ => Output(Init, rejected,
            Assistant("""{"type":"text","text":"Claude usage limit reached"}""", "<synthetic>", ""","error":"rate_limit","api_error_status":429"""),
            Result("""
                "subtype":"success","is_error":true,"terminal_reason":"api_error","api_error_status":429,"result":"Claude usage limit reached"
                """)));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => Generate(fake));
        Assert.Equal(HttpStatusCode.TooManyRequests, error.StatusCode);
        Assert.Contains(Messages.AntigravityFiveHourWindow, error.Message);
        Assert.Contains(DateTimeOffset.FromUnixTimeSeconds(1796923200).ToLocalTime().ToString("yyyy-MM-dd HH:mm"), error.Message);
        Assert.Equal(1, fake.Calls.Count(call => !IsAuth(call)));
    }

    [Fact]
    public async Task RetriesRateLimitsThatLeaveQuota()
    {
        int calls = 0;
        var fake = Fake(_ => ++calls == 1
            ? Output(Init, Assistant("""{"type":"text","text":"rate limited"}""", "<synthetic>", ""","error":"rate_limit","api_error_status":429"""),
                Result("""
                    "subtype":"success","is_error":true,"terminal_reason":"api_error","api_error_status":429,"result":"rate limited"
                    """))
            : Output(Init, StructuredCall, Success));
        var result = await Generate(fake);
        Assert.Equal(2, result.Attempts);
        var rows = await File.ReadAllLinesAsync(Paths.Llm, Ct);
        Assert.Equal([LlmCallLog.Retry, LlmCallLog.Completed], rows.Select(row => JsonDocument.Parse(row).RootElement.GetProperty("result").GetString()));
    }

    [Theory]
    [InlineData("""
        "subtype":"error_max_structured_output_retries","is_error":true,"result":"bad output"
        """, typeof(LlmFormatException))]
    [InlineData("""
        "subtype":"error_max_turns","is_error":true,"result":""
        """, typeof(LlmFormatException))]
    [InlineData("""
        "subtype":"success","is_error":false,"result":"{\"items\":[]}"
        """, typeof(LlmFormatException))]
    [InlineData("""
        "subtype":"success","is_error":true,"stop_reason":"refusal","result":"I can't help with that."
        """, typeof(LlmBlockedException))]
    [InlineData("""
        "subtype":"success","is_error":true,"api_error":"no_credential","result":"Not logged in · Please run /login"
        """, typeof(InvalidOperationException))]
    [InlineData("""
        "subtype":"success","is_error":true,"result":"API Error: Connection error."
        """, typeof(IOException))]
    public async Task ClassifiesFailedResults(string fields, Type expected)
    {
        var fake = Fake(_ => Output(Init, Result(fields)));
        var error = await Assert.ThrowsAnyAsync<Exception>(() => Generate(fake));
        Assert.IsType(expected, error);
        if (fields.Contains("no_credential")) Assert.Equal(PipelineFailure.ClaudeCodeLogin, PipelineErrors.Classify(error));
    }

    [Fact]
    public async Task ClassifiesErrorCategoriesFromAssistantMessages()
    {
        static ProcessResult With(string category, int status) => Output(Init,
            Assistant("""{"type":"text","text":"API Error"}""", "<synthetic>", $$""","error":"{{category}}","api_error_status":{{status}}"""),
            Result($$"""
                "subtype":"success","is_error":true,"terminal_reason":"api_error","api_error_status":{{status}},"result":"API Error"
                """));
        var overloaded = await Assert.ThrowsAsync<HttpRequestException>(() => Generate(Fake(_ => With("overloaded", 529))));
        Assert.Equal((HttpStatusCode)529, overloaded.StatusCode);
        var server = await Assert.ThrowsAsync<HttpRequestException>(() => Generate(Fake(_ => With("server_error", 503))));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, server.StatusCode);
        await Assert.ThrowsAsync<LlmTruncatedException>(() => Generate(Fake(_ => With("max_output_tokens", 200))));
        var login = await Assert.ThrowsAsync<InvalidOperationException>(() => Generate(Fake(_ => With("authentication_failed", 401))));
        Assert.Equal(PipelineFailure.ClaudeCodeLogin, PipelineErrors.Classify(login));
    }

    [Fact]
    public async Task ProcessFailuresWithoutAResultUseStandardError()
    {
        var network = await Assert.ThrowsAsync<IOException>(() =>
            Generate(Fake(_ => new(1, "", "Error: connect ECONNREFUSED 127.0.0.1:443"))));
        Assert.Contains("ECONNREFUSED", network.Message);
        var other = await Assert.ThrowsAsync<InvalidOperationException>(() => Generate(Fake(_ => new(2, "", "boom"))));
        Assert.Contains("boom", other.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Generate(Fake(_ => new(0, "", ""))));
    }

    [Fact]
    public async Task ApiKeyBillingAfterTheLoginCheckStopsTheRunAndRecordsTheCost()
    {
        var fake = Fake(_ => Output(Init.Replace("\"none\"", "\"ANTHROPIC_API_KEY\""), StructuredCall, Success));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Generate(fake));
        Assert.Equal(PipelineFailure.ClaudeCodeLogin, PipelineErrors.Classify(error));
        Assert.Contains("ANTHROPIC_API_KEY", error.Message);
        using var entry = JsonDocument.Parse(Assert.Single(await File.ReadAllLinesAsync(Paths.Llm, Ct)));
        Assert.Equal(0.0123m, entry.RootElement.GetProperty("cost").GetDecimal());
        Assert.Equal(LlmCallLog.Failed, entry.RootElement.GetProperty("result").GetString());
        Assert.False(entry.RootElement.TryGetProperty("billing", out _));

        // 登录缓存已清掉，下一个请求重新检查
        await Assert.ThrowsAsync<InvalidOperationException>(() => Generate(fake));
        Assert.Equal(2, fake.Calls.Count(IsAuth));
    }

    [Fact]
    public async Task ApiKeyBillingSeenAtInitEndsClaudeBeforeTheModelCall()
    {
        string paidInit = Init.Replace("\"none\"", "\"ANTHROPIC_API_KEY\"");
        var fake = new FakeProcess(async (request, ct) =>
        {
            if (IsAuth(request)) return new(0, LoggedIn, "");
            request.OnOutput!(paidInit);
            await Task.Delay(Timeout.Infinite, ct);
            return Output(paidInit, StructuredCall, Success);
        });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Generate(fake));
        Assert.Equal(PipelineFailure.ClaudeCodeLogin, PipelineErrors.Classify(error));
        using var entry = JsonDocument.Parse(Assert.Single(await File.ReadAllLinesAsync(Paths.Llm, Ct)));
        Assert.Equal(0m, entry.RootElement.GetProperty("cost").GetDecimal());
    }

    [Fact]
    public async Task ConcurrentRequestsShareOneLoginCheck()
    {
        var fake = new FakeProcess(async (request, ct) =>
        {
            if (!IsAuth(request)) return Output(Init, StructuredCall, Success);
            await Task.Delay(200, ct);
            return new(0, LoggedIn, "");
        });
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Generate(fake)));
        Assert.Equal(1, fake.Calls.Count(IsAuth));
    }

    [Fact]
    public void EnvironmentDropsOuterSessionAndApiKeyVariables()
    {
        string[] inherited = ["ANTHROPIC_API_KEY", "ANTHROPIC_BASE_URL", "CLAUDECODE", "CLAUDE_PID", "CLAUDE_CODE_ENTRYPOINT",
            "CLAUDE_CODE_USE_BEDROCK", "CLAUDE_CODE_OAUTH_TOKEN", "CLAUDE_CODE_GIT_BASH_PATH", "CLAUDE_CONFIG_DIR", "PATH"];
        var system = ClaudeCodeCli.EnvironmentOverrides((ProxyMode.System, null), inherited, 32768);
        foreach (string name in inherited.Take(6))
        {
            Assert.True(system.TryGetValue(name, out var value), name);
            Assert.Null(value);
        }
        foreach (string name in inherited.Skip(6)) Assert.False(system.ContainsKey(name), name);
        Assert.Equal("1", system["DISABLE_AUTOUPDATER"]);
        Assert.Equal("32768", system["CLAUDE_CODE_MAX_OUTPUT_TOKENS"]);
        Assert.False(system.ContainsKey("HTTPS_PROXY"));

        var http = ClaudeCodeCli.EnvironmentOverrides((ProxyMode.Http, new Uri("http://127.0.0.1:7890")), []);
        Assert.Equal("http://127.0.0.1:7890", http["HTTPS_PROXY"]);
        Assert.Equal("http://127.0.0.1:7890", http["https_proxy"]);
        Assert.False(http.ContainsKey("NO_PROXY"));
        var none = ClaudeCodeCli.EnvironmentOverrides((ProxyMode.None, null), []);
        Assert.Null(none["HTTPS_PROXY"]);
        Assert.Equal("*", none["NO_PROXY"]);
        var socks = Assert.Throws<ArgumentException>(() => ClaudeCodeCli.EnvironmentOverrides((ProxyMode.Socks5, new Uri("socks5://127.0.0.1:7890")), []));
        Assert.Equal(Messages.ClaudeCodeSocksUnsupported, socks.Message);
    }

    [Fact]
    public async Task SocksProxyFailsBeforeStartingClaude()
    {
        var fake = Fake(_ => throw new InvalidOperationException("不能启动"));
        var config = settings with { Proxy = new(ProxyMode.Socks5, "127.0.0.1:7890") };
        var error = await Assert.ThrowsAsync<ArgumentException>(() => Generate(fake, config));
        Assert.Equal(Messages.ClaudeCodeSocksUnsupported, error.Message);
        Assert.Empty(fake.Calls);
    }

    [Theory]
    [InlineData("LOW")]
    [InlineData("xhigh")]
    [InlineData("Max")]
    [InlineData(null)]
    public void ClaudeCodeRouteRoundTrips(string? effort)
    {
        string suffix = effort == null ? "" : ":" + effort;
        var route = LlmRoute.Parse("claudecode:claude-opus-5-5" + suffix);
        Assert.Equal(LlmProvider.ClaudeCode, route.Provider);
        Assert.Equal("claude-opus-5-5", route.Model);
        Assert.Equal(effort?.ToUpperInvariant(), route.ThinkingLevel);
        Assert.Equal(route, LlmRoute.Parse(route.ToString()));
        Assert.Equal("claudecode:claude-opus-5-5" + suffix.ToUpperInvariant(), route.ToString());
        Assert.True(route.Provider.UsesSubscription());
    }

    [Fact]
    public void RejectsInvalidClaudeCodeRoutes()
    {
        Assert.Contains("LOW、MEDIUM、HIGH、XHIGH、MAX", Assert.Throws<ArgumentException>(() => LlmRoute.Parse("claudecode:sonnet:MINIMAL")).Message);
        Assert.Contains("Claude Code", Assert.Throws<ArgumentException>(() => LlmRoute.Parse("claudecode:sonnet:LOW:flex")).Message);
        Assert.Contains("claudecode:", Assert.Throws<ArgumentException>(() => LlmRoute.Parse("claudecode:")).Message);
        Assert.Contains("模型名不能包含冒号", Assert.Throws<ArgumentException>(() => (Route with { Model = "a:b" }).ValidateCliRoute()).Message);
        Assert.Contains("Vertex", Assert.Throws<ArgumentException>(() => (settings with { Translate = Route }).ResolveTranslationMode(true, false)).Message);
        Assert.Equal(TranslationMode.FullContext, settings.ResolveTranslationMode(false, false, Route, fullContext: true));
    }

    [Fact]
    public async Task LoadsDefaultsAndValidatesOnlyWhenUsed()
    {
        string path = Path.Combine(directory.FullName, "settings.json");
        var store = new SettingsStore(path);
        var defaults = await store.LoadAsync(Ct);
        Assert.Equal(new ClaudeCodeSettings { ClaudePath = null, TimeoutSeconds = 900, MaxConcurrency = 2, MaxAttempts = 3, RetryWaitBudgetSeconds = 300 },
            defaults.ClaudeCode);
        await File.WriteAllTextAsync(path, """{"claudeCode":{"maxConcurrency":1}}""", Ct);
        Assert.Equal(defaults.ClaudeCode with { MaxConcurrency = 1 }, (await store.LoadAsync(Ct)).ClaudeCode);
        await store.SaveAsync(settings with { Analyze = Route with { ThinkingLevel = "high" } }, Ct);
        Assert.Equal(Route with { ThinkingLevel = "HIGH" }, (await store.LoadAsync(Ct)).Analyze);
        await store.SaveAsync(settings with { ClaudeCode = new() { TimeoutSeconds = 0 } }, Ct);
        foreach (var invalid in new[] { new ClaudeCodeSettings { TimeoutSeconds = 0 }, new() { MaxConcurrency = 65 },
            new() { MaxAttempts = 0 }, new() { RetryWaitBudgetSeconds = -1 } })
        {
            var error = await Assert.ThrowsAsync<ArgumentException>(async () =>
                await store.SaveAsync(settings with { Translate = Route, ClaudeCode = invalid }, Ct));
            Assert.Contains("Claude Code", error.Message);
        }
    }

    [Fact]
    public void FindsConfiguredPathBeforePathAndLocalBin()
    {
        string file = OperatingSystem.IsWindows() ? "claude.exe" : "claude";
        string pathDir = directory.CreateSubdirectory("path").FullName;
        string homeBin = directory.CreateSubdirectory("home").CreateSubdirectory(".local").CreateSubdirectory("bin").FullName;
        string onPath = Path.Combine(pathDir, file);
        string local = Path.Combine(homeBin, file);
        File.WriteAllBytes(onPath, []);
        File.WriteAllBytes(local, []);
        var env = new TestPlayerEnvironment();
        env.Variables["PATH"] = pathDir;
        env.Variables[OperatingSystem.IsWindows() ? "USERPROFILE" : "HOME"] = Path.Combine(directory.FullName, "home");
        var locations = new PlayerLocations(env);
        Assert.Equal(settings.ClaudeCode.ClaudePath, new ToolLocator(settings, locations).Find("claude"));
        var auto = new ToolLocator(new(), locations);
        Assert.Equal(onPath, auto.Find("claude"));
        File.Delete(onPath);
        Assert.Equal(local, auto.Find("claude"));
    }

    [Fact]
    public async Task MissingClaudeBlocksStagesThatUseIt()
    {
        var missing = new AppSettings { ClaudeCode = new() { ClaudePath = Path.Combine(directory.FullName, "missing.exe") }, Translate = Route };
        var plan = new RunPlan([StageName.Translate], false);
        var (message, _) = WorkspaceSettings.KeyErrorFor(missing, new ProjectOptions { Translate = Route }, plan);
        Assert.Equal(Messages.ClaudeCodeNotFound, message);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Generate(Fake(_ => throw new InvalidOperationException()), missing));
        Assert.Equal(Messages.ClaudeCodeNotFound, error.Message);
    }

    [Fact]
    public void InstalledChecksFilesOnlyAndFallsBackFromABrokenConfiguredPath()
    {
        string pathDir = directory.CreateSubdirectory("bin").FullName;
        var env = new TestPlayerEnvironment();
        env.Variables["PATH"] = pathDir;
        env.Variables[OperatingSystem.IsWindows() ? "USERPROFILE" : "HOME"] = Path.Combine(directory.FullName, "no-home");
        var locations = new PlayerLocations(env);
        var none = new AppSettings();
        Assert.False(SettingsChecks.ClaudeCodeInstalled(none, locations));
        Assert.False(SettingsChecks.AntigravityInstalled(none, locations));

        // npm 版只有脚本，不算装好
        string script = Path.Combine(pathDir, "claude.cmd");
        File.WriteAllBytes(script, []);
        Assert.False(SettingsChecks.ClaudeCodeInstalled(new AppSettings { ClaudeCode = new() { ClaudePath = script } }, locations));

        File.WriteAllBytes(Path.Combine(pathDir, OperatingSystem.IsWindows() ? "claude.exe" : "claude"), []);
        File.WriteAllBytes(Path.Combine(pathDir, OperatingSystem.IsWindows() ? "agy.exe" : "agy"), []);
        Assert.True(SettingsChecks.ClaudeCodeInstalled(none, locations));
        Assert.True(SettingsChecks.AntigravityInstalled(none, locations));
        // 设置的路径失效时，自动查找到的仍算装好：能选上，卡片里再改路径
        string missing = Path.Combine(directory.FullName, "missing.exe");
        Assert.True(SettingsChecks.ClaudeCodeInstalled(new AppSettings { ClaudeCode = new() { ClaudePath = missing } }, locations));
        Assert.True(SettingsChecks.AntigravityInstalled(new AppSettings { Antigravity = new() { AgyPath = missing } }, locations));
    }

    [Theory]
    [InlineData("claude.cmd")]
    [InlineData("CLAUDE.BAT")]
    [InlineData("claude.ps1")]
    public async Task ScriptShimsAreRejectedBeforeStartingClaude(string name)
    {
        string script = Path.Combine(directory.FullName, name);
        File.WriteAllBytes(script, []);
        var shim = new AppSettings { ClaudeCode = new() { ClaudePath = script }, Translate = Route };
        var (message, _) = WorkspaceSettings.KeyErrorFor(shim, new ProjectOptions { Translate = Route }, new RunPlan([StageName.Translate], false));
        Assert.Equal(Messages.ClaudeCodeScriptUnsupported, message);
        var fake = Fake(_ => throw new InvalidOperationException("不应启动脚本"));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Generate(fake, shim));
        Assert.Equal(Messages.ClaudeCodeScriptUnsupported, error.Message);
        Assert.Equal(Messages.ClaudeCodeScriptUnsupported, (await SettingsChecks.ClaudeCodeStatusAsync(shim, fake, Ct)).Message);
        Assert.Empty(fake.Calls);
    }

    [Fact]
    public async Task StatusCheckReportsPlanLoginAndLatestQuota()
    {
        var ok = await SettingsChecks.ClaudeCodeStatusAsync(settings, Fake(_ => throw new InvalidOperationException()), Ct);
        Assert.True(ok.LoggedIn);
        Assert.Contains("Pro", ok.Message);
        Assert.Contains(settings.ClaudeCode.ClaudePath!, ok.Message);

        var signedOut = await SettingsChecks.ClaudeCodeStatusAsync(settings,
            Fake(_ => throw new InvalidOperationException(), """{"loggedIn":false,"authMethod":"none"}"""), Ct);
        Assert.False(signedOut.LoggedIn);
        Assert.Contains(Messages.ClaudeCodeLoginRequired, signedOut.Message);

        var apiKey = await SettingsChecks.ClaudeCodeStatusAsync(settings,
            Fake(_ => throw new InvalidOperationException(), """{"loggedIn":true,"authMethod":"api_key"}"""), Ct);
        Assert.False(apiKey.LoggedIn);
        Assert.Contains("api_key", apiKey.Message);

        var broken = await SettingsChecks.ClaudeCodeStatusAsync(settings, new FakeProcess(_ => new ProcessResult(1, "oops", "")), Ct);
        Assert.Null(broken.LoggedIn);

        await Generate(Fake(_ => Output(Init, StructuredCall, RateLimit, Success)));
        var after = await SettingsChecks.ClaudeCodeStatusAsync(settings, Fake(_ => throw new InvalidOperationException()), Ct);
        Assert.Contains(SettingsChecks.DescribeQuota(new("five_hour", .27, DateTimeOffset.FromUnixTimeSeconds(1796923200))), after.Message);
    }

    [Fact]
    public async Task ModelListUsesTheFreeInitializeRequest()
    {
        var fake = new FakeProcess(request =>
        {
            Assert.Equal(SettingsChecks.ClaudeCodeInitializeRequest + "\n", request.StandardInput);
            Assert.Equal([.. ClaudeCodeCli.BaseArguments, "--tools", ""], request.ArgumentList);
            Assert.DoesNotContain("--model", request.ArgumentList);
            return new(0, """
                {"type":"system","subtype":"init"}
                {"type":"control_response","response":{"subtype":"success","request_id":"v2s-init","response":{"models":[{"value":"default"},{"value":"opus"},{"value":"sonnet"},{"value":"claude-opus-5-5"},{"value":" opus "},{"value":" "},{"value":"bad:id"},{}]}}}
                """, "");
        });
        var result = await SettingsChecks.ClaudeCodeModelsAsync(settings, fake, Ct);
        Assert.True(result.Success);
        Assert.Equal(["default", "opus", "sonnet", "claude-opus-5-5"], result.Models);
        Assert.Equal(["opus", "sonnet", "claude-opus-5-5"], SettingsChecks.ClaudeCodeModelCandidates(result));

        var failed = await SettingsChecks.ClaudeCodeModelsAsync(settings, new FakeProcess(_ => new ProcessResult(1, "", "Not logged in · Please run /login")), Ct);
        Assert.False(failed.Success);
        Assert.Equal(Messages.ClaudeCodeLoginRequired, failed.Message);
        string[] fallback = ["opus", "sonnet", "haiku", "fable",
            "claude-opus-5-5", "claude-sonnet-5-5", "claude-haiku-5-5", "claude-fable-5-2"];
        Assert.Equal(fallback, SettingsChecks.ClaudeCodeModelCandidates(null));
        Assert.Equal(fallback, SettingsChecks.ClaudeCodeModelCandidates(failed));
        Assert.Equal(fallback, SettingsChecks.ClaudeCodeModelCandidates(new(true, "", [])));
        Assert.Equal(fallback, SettingsChecks.ClaudeCodeModelCandidates(new(true, "", ["default"])));
    }

    [Fact]
    public void ProgressLineShowsQuotaUse()
    {
        var attempt = new LlmAttempt(DateTimeOffset.UtcNow, "translate", "claudecode", "sonnet", null, "LOW", null, 1, null, 1500,
            new(1000, 10, 0, 500), 0m, "completed", LlmCallLog.Completed, null, null, null, 0, null, Billing: LlmCallLog.Subscription,
            Quota: [new("five_hour", .27, DateTimeOffset.UtcNow), new("seven_day", .42, DateTimeOffset.UtcNow)]);
        string line = LlmProgress.FormatAttempt(attempt);
        Assert.Contains(Messages.LlmLogSubscription, line);
        Assert.EndsWith(UiCulture.Format(Messages.LlmLogQuota, string.Join(Messages.ListSeparator,
            UiCulture.Format(Messages.LlmLogQuotaWindow, Messages.QuotaFiveHourShort, .27),
            UiCulture.Format(Messages.LlmLogQuotaWindow, Messages.QuotaSevenDayShort, .42))), line);
    }

    [Fact(Timeout = 600_000), Trait("Category", "Live")]
    public async Task TranslatesOneLineWithTheLocalSubscription()
    {
        if (Environment.GetEnvironmentVariable("V2S_LIVE") != "1") Assert.Skip("需要 V2S_LIVE=1 才会消耗订阅额度");
        var live = new AppSettings { ClaudeCode = new() { MaxAttempts = 1 } };
        if (!File.Exists(new ToolLocator(live).Find("claude"))) Assert.Skip("本机未安装 Claude Code");
        var client = new LlmRouter(live, Paths);
        var request = new LlmRequest(LlmRoute.Parse("claudecode:haiku:LOW"), "把日语台词译成简体中文字幕。没有识别错误时 src_fix 为 null。",
            """{"items":[{"id":1,"src":"おはよう"}]}""", 4096, LlmPurpose.Ping);
        var result = await client.GenerateJsonAsync(request, LlmSchema.TranslationItems, LlmTestJson.Default.JsonElement,
            TestContext.Current.CancellationToken);
        Assert.Equal(1, result.Value.GetProperty("items")[0].GetProperty("id").GetInt32());
        Assert.Equal(0m, result.Cost);
        Assert.NotNull(result.Quota);
    }
}
