using System.CommandLine;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Video2Subtitle.Core.Asr;
using Video2Subtitle.Core.Export;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Translation;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed class AnalyzeWebSearchTests : IDisposable
{
    private readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("v2s-search-");
    private readonly string key = Guid.NewGuid().ToString("N");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private ProjectPaths Paths => new(dir.FullName);

    public void Dispose() => dir.Delete(recursive: true);

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        internal int Count;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Count);
            return send(request, ct);
        }
    }

    private static HttpResponseMessage Reply(string body, int status = 200) =>
        new((HttpStatusCode)status) { Content = new StringContent(body) };

    private static LlmRequest BaseRequest(LlmRoute route, bool webSearch = false) =>
        new(route, "系统", "用户", 16384, LlmPurpose.Analyze, "run/analyze/1") { WebSearch = webSearch };

    private static Task<LlmResult<JsonElement>> Send(ILlmClient client, LlmRequest request) =>
        client.GenerateJsonAsync(request, LlmSchema.TranslationItems, LlmTestJson.Default.JsonElement, Ct);

    private async Task<(ProjectStore Store, Project Project, string Video)> CreateSegmentedProjectAsync(
        AppSettings settings, string relativeVideoPath, Cue[] cues)
    {
        string video = Path.Combine(dir.FullName, relativeVideoPath);
        Directory.CreateDirectory(Path.GetDirectoryName(video)!);
        await File.WriteAllTextAsync(video, "video", Ct);
        var runner = new AntigravityTests.FakeProcess(_ => new(0, """{"format":{"duration":"10"},"streams":[{"codec_type":"audio","index":0}]}""", ""));
        var store = new ProjectStore(settings, new MediaProbe(new(settings), runner));
        var project = await store.OpenOrCreateAsync(video, Ct);
        project.Stages[StageName.Segment] = new(StageStatus.Done, DateTimeOffset.UtcNow, "seg-hash");
        await store.SaveAsync(project, Ct);
        await store.WriteCuesAsync(project, cues, Ct);
        return (store, project, video);
    }

    // ---- 一、VideoLabel ----

    [Theory]
    [InlineData(@"E:\Anime\Re：从零开始的异世界生活\第四季\[xx] Re Zero - 67 [1080p].mkv", @"C:\Users\Alice",
        "Re：从零开始的异世界生活/第四季/[xx] Re Zero - 67 [1080p].mkv")]
    [InlineData(@"E:\第四季\ep01.mkv", @"C:\Users\Alice", "第四季/ep01.mkv")]
    [InlineData(@"E:\ep01.mkv", @"C:\Users\Alice", "ep01.mkv")]
    [InlineData(@"\\server\share\Anime\S1\ep01.mkv", @"C:\Users\Alice", "Anime/S1/ep01.mkv")]
    [InlineData(@"\\server\share\S1\ep01.mkv", @"C:\Users\Alice", "S1/ep01.mkv")]
    [InlineData(@"\\server\share\ep01.mkv", @"C:\Users\Alice", "ep01.mkv")]
    [InlineData(@"C:\Users\Alice\Videos\ep01.mkv", @"C:\Users\Alice", "Videos/ep01.mkv")]
    [InlineData(@"C:\Users\Alice\Videos\Show\ep01.mkv", @"C:\Users\Alice\", "Videos/Show/ep01.mkv")]
    [InlineData(@"C:\Users\Alice\ep01.mkv", @"C:\Users\Alice", "ep01.mkv")]
    [InlineData(@"C:\Users\ep01.mkv", @"C:\Users\Alice", "ep01.mkv")]
    [InlineData(@"C:/Users/Alice/Videos/ep01.mkv", @"C:\Users\Alice", "Videos/ep01.mkv")]
    [InlineData(@"C:\Users\Alice2\Videos\ep01.mkv", @"C:\Users\Alice", "Alice2/Videos/ep01.mkv")]
    [InlineData(@"Show\S2\ep01.mkv", null, "Show/S2/ep01.mkv")]
    public void VideoLabelExtractsUpToTwoSafeParentFolders(string videoPath, string? userProfile, string expected)
    {
        // 盘符、UNC 和反斜杠只是 Windows 上的路径写法；其他系统上反斜杠是文件名里的普通字符。
        if (!OperatingSystem.IsWindows()) Assert.Skip("Windows 路径写法");
        Assert.Equal(expected, AnalysisContext.VideoLabel(videoPath, userProfile));
    }

    [Theory]
    [InlineData("/home/alice/Videos/Show/ep01.mkv", "/home/alice", "Videos/Show/ep01.mkv")]
    [InlineData("/home/alice/Videos/ep01.mkv", "/home/alice/", "Videos/ep01.mkv")]
    [InlineData("/home/alice/ep01.mkv", "/home/alice", "ep01.mkv")]
    [InlineData("/home/ep01.mkv", "/home/alice", "ep01.mkv")]
    [InlineData("/home/alice2/Videos/ep01.mkv", "/home/alice", "alice2/Videos/ep01.mkv")]
    [InlineData("/Users/alice/Movies/Anime/S1/ep01.mkv", "/Users/alice", "Anime/S1/ep01.mkv")]
    [InlineData("/mnt/nas/Anime/第四季/ep01.mkv", "/home/alice", "Anime/第四季/ep01.mkv")]
    [InlineData("/ep01.mkv", "/home/alice", "ep01.mkv")]
    [InlineData("ep01.mkv", "/home/alice", "ep01.mkv")]
    [InlineData("ep01.mkv", null, "ep01.mkv")]
    [InlineData("Show/S2/ep01.mkv", null, "Show/S2/ep01.mkv")]
    public void VideoLabelHandlesUnixStylePaths(string videoPath, string? userProfile, string expected)
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("Unix 路径写法");
        Assert.Equal(expected, AnalysisContext.VideoLabel(videoPath, userProfile));
    }

    [Theory]
    [InlineData("ep01.mkv", "ep01.mkv")]
    [InlineData("", "")]
    public void VideoLabelKeepsBareFileNames(string videoPath, string expected)
    {
        Assert.Equal(expected, AnalysisContext.VideoLabel(videoPath, null));
        Assert.Equal(expected, AnalysisContext.VideoLabel(videoPath, OperatingSystem.IsWindows() ? @"C:\Users\Alice" : "/home/alice"));
    }

    // ---- 二、分析请求内容、多段、评测与兼容端点 ----

    [Fact]
    public async Task AnalysisRequestsCarryVideoLabelOnEveryPartAndConditionalSearchPrompt()
    {
        var settings = new AppSettings
        {
            ProjectsRoot = Path.Combine(dir.FullName, "projects"),
            Analyze = LlmRoute.OpenRouterAnalysis,
            AnalyzeWebSearch = true
        };
        Cue[] cues =
        [
            new() { Id = 1, StartMs = 1000, EndMs = 2000, Source = new string('甲', 52_000) },
            new() { Id = 2, StartMs = 3000, EndMs = 4000, Source = new string('乙', 52_000) }
        ];
        var (store, _, video) = await CreateSegmentedProjectAsync(settings, Path.Combine("某作品", "第二季", "ep03.mkv"), cues);
        const string bibleJson = """{"synopsis":"概要","tone":"轻松","characters":[],"terms":[]}""";
        var fake = new LlmSplitterTests.Fake(_ => bibleJson);

        // 1. 开关打开且路由支持搜索：两段均带片名首行，system 含第一节和第二节追加段，WebSearch = true。
        var analysis = new ProjectAnalysis(store, settings, fake) { UserProfile = @"C:\Users\FakeUser" };
        await analysis.RunAsync(video, ct: Ct);
        Assert.Equal(2, fake.Requests.Count);
        string expectedHeader = "视频文件：某作品/第二季/ep03.mkv\n\n";
        string baseSystem = TranslationText.Prompt("analyze").Replace("{language}", "zh-Hans").TrimEnd('\n');
        string expectedWithSearch = baseSystem + "\n\n" + AnalysisContext.VideoLabelPrompt + "\n\n" + AnalysisContext.WebSearchPrompt;
        Assert.All(fake.Requests, r =>
        {
            Assert.StartsWith(expectedHeader, r.User);
            Assert.Equal(expectedWithSearch, r.System);
            Assert.True(r.WebSearch);
        });

        // 2. 开关关闭：保留片名和第一节追加段，不含第二节追加段，WebSearch = false。
        fake.Requests.Clear();
        string expectedWithoutSearch = baseSystem + "\n\n" + AnalysisContext.VideoLabelPrompt;
        await new ProjectAnalysis(store, settings with { AnalyzeWebSearch = false }, fake) { UserProfile = @"C:\Users\FakeUser" }
            .RunAsync(video, force: true, ct: Ct);
        Assert.Equal(2, fake.Requests.Count);
        Assert.All(fake.Requests, r =>
        {
            Assert.StartsWith(expectedHeader, r.User);
            Assert.Equal(expectedWithoutSearch, r.System);
            Assert.False(r.WebSearch);
        });

        // 3. 评测模式同样带片名；OpenAI 兼容端点即使开关打开也不追加搜索提示、WebSearch = false。
        fake.Requests.Clear();
        var endpoint = new OpenAiEndpointSettings { BaseUrl = "http://localhost:11434/v1" };
        var compatSettings = settings with
        {
            OpenAiCompatible = endpoint,
            Analyze = endpoint.Bind(LlmRoute.Parse("openai:qwen3:14b")),
            AnalyzeWebSearch = true
        };
        await new ProjectAnalysis(store, compatSettings, fake) { UserProfile = @"C:\Users\FakeUser" }
            .RunAsync(video, evaluation: true, ct: Ct);
        Assert.Equal(2, fake.Requests.Count);
        Assert.All(fake.Requests, r =>
        {
            Assert.StartsWith(expectedHeader, r.User);
            Assert.Equal(expectedWithoutSearch, r.System);
            Assert.False(r.WebSearch);
        });
    }

    // ---- 三、已有项目 Analyze 哈希不变，升级后不重跑 ----

    [Fact]
    public async Task ExistingCompletedProjectAnalysisRemainsCurrentAfterUpgrade()
    {
        var route = LlmRoute.OpenRouterAnalysis;
        var settings = new AppSettings
        {
            ProjectsRoot = Path.Combine(dir.FullName, "projects"),
            Analyze = route,
            AnalyzeWebSearch = true
        };
        Cue[] cues = [new() { Id = 1, StartMs = 1500, EndMs = 3000, Source = "おはよう" }];
        var (store, project, video) = await CreateSegmentedProjectAsync(settings, Path.Combine("Show", "S1", "ep1.mkv"), cues);

        // 用旧算法（不含片名、追加段、搜索开关）独立计算并锁定字面量哈希。
        string legacyPrompt = TranslationText.Prompt("analyze").Replace("{language}", "zh-Hans");
        string[] legacyParts = FilmAnalyzer.Parts(cues, FilmAnalyzer.CharacterLimit).ToArray();
        string legacyHash = TranslationText.Hash(
            new AnalysisInputs(TranslationText.Hash(string.Concat(legacyParts)), route, TranslationText.Hash(legacyPrompt),
                FilmAnalyzer.CharacterLimit, 2),
            TranslationJson.Default.AnalysisInputs);
        const string expectedLiteralHash = "15bd0cfc4249ea46acb51d6b09e07568ef76a734089de51782372f00dc5e9145";
        Assert.Equal(expectedLiteralHash, legacyHash);
        Assert.Equal(expectedLiteralHash, ProjectAnalysis.Inputs("zh-Hans", cues, route).Hash);

        var bible = new FilmBible("已有概要", "温和", [], []);
        await store.WriteBibleAsync(project, bible, Ct);
        project.GeneratedBibleHash = TranslationText.Hash(bible, V2sJsonContext.Default.FilmBible);
        project.Stages[StageName.Analyze] = new(StageStatus.Done, DateTimeOffset.UtcNow, expectedLiteralHash);
        await store.SaveAsync(project, Ct);

        var fake = new LlmSplitterTests.Fake(_ => throw new InvalidOperationException("不应重新请求分析"));
        var resOn = await new ProjectAnalysis(store, settings with { AnalyzeWebSearch = true }, fake).RunAsync(video, ct: Ct);
        var resOff = await new ProjectAnalysis(store, settings with { AnalyzeWebSearch = false }, fake).RunAsync(video, ct: Ct);
        Assert.True(resOn.Skipped);
        Assert.True(resOff.Skipped);
        Assert.Empty(fake.Requests);
    }

    // ---- 四、PipelineOptions 检查点哈希与设置持久化 ----

    [Fact]
    public void PipelineOptionsCheckpointHashMatchesLegacyLiteralWhenAnalyzeWebSearchIsNull()
    {
        var export = new ExportOptions(SubtitleLayout.TranslationAbove, "ass-anime", SubtitleFormat.Ass, @"C:\videos\demo.ass");
        var options = new PipelineOptions(Preset.Anime, "ja", "zh-Hans", StageName.Analyze, false, true, false, null, export);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new ForcedRunInputs(options, 123456, 639000000000000000L),
            PipelineJson.Default.ForcedRunInputs);
        // 与 ProofreadTests 锁定的 HEAD 字面量一致。
        Assert.Equal("e7f21c30c759fb7d61e1af801abc7b74e49e68601126764cd5eb06ce3bf09378",
            Convert.ToHexStringLower(SHA256.HashData(bytes)));
        using var doc = JsonDocument.Parse(bytes);
        Assert.False(doc.RootElement.GetProperty("Options").TryGetProperty("AnalyzeWebSearch", out _));

        byte[] enabledBytes = JsonSerializer.SerializeToUtf8Bytes(
            new ForcedRunInputs(options with { AnalyzeWebSearch = true }, 123456, 639000000000000000L),
            PipelineJson.Default.ForcedRunInputs);
        byte[] disabledBytes = JsonSerializer.SerializeToUtf8Bytes(
            new ForcedRunInputs(options with { AnalyzeWebSearch = false }, 123456, 639000000000000000L),
            PipelineJson.Default.ForcedRunInputs);
        using var enabledDoc = JsonDocument.Parse(enabledBytes);
        Assert.True(enabledDoc.RootElement.GetProperty("Options").GetProperty("AnalyzeWebSearch").GetBoolean());
        Assert.NotEqual(Convert.ToHexStringLower(SHA256.HashData(bytes)), Convert.ToHexStringLower(SHA256.HashData(enabledBytes)));
        Assert.NotEqual(Convert.ToHexStringLower(SHA256.HashData(enabledBytes)), Convert.ToHexStringLower(SHA256.HashData(disabledBytes)));
    }

    [Fact]
    public async Task AnalyzeWebSearchSettingDefaultsBackfillsAndRoundTrips()
    {
        var store = new SettingsStore(Path.Combine(dir.FullName, "settings.json"));
        Assert.True((await store.LoadAsync(Ct)).AnalyzeWebSearch);

        await File.WriteAllTextAsync(store.FilePath, "{}", Ct);
        var migrated = await store.LoadAsync(Ct);
        Assert.True(migrated.AnalyzeWebSearch);

        await store.SaveAsync(migrated with { AnalyzeWebSearch = false }, Ct);
        Assert.False((await store.LoadAsync(Ct)).AnalyzeWebSearch);
        await store.SaveAsync(migrated with { AnalyzeWebSearch = true }, Ct);
        Assert.True((await store.LoadAsync(Ct)).AnalyzeWebSearch);
    }

    // ---- 五、CLI --web-search / --no-web-search ----

    [Fact]
    public async Task CliAnalyzeAndRunEnforceMutualExclusionAndOverrideSettings()
    {
        var settings = new AppSettings
        {
            ProjectsRoot = Path.Combine(dir.FullName, "projects"),
            Analyze = LlmRoute.OpenRouterAnalysis,
            AnalyzeWebSearch = true
        };
        Cue[] cues = [new() { Id = 1, StartMs = 0, EndMs = 1000, Source = "おはよう" }];
        var (_, _, video) = await CreateSegmentedProjectAsync(settings, Path.Combine("Anime", "S1", "ep1.mkv"), cues);

        var settingsStore = new SettingsStore(Path.Combine(dir.FullName, "cli-settings.json"));
        await settingsStore.SaveAsync(settings, Ct);

        var fake = new LlmSplitterTests.Fake(_ => """{"synopsis":"概要","tone":"轻松","characters":[],"terms":[]}""");
        var capturedRunOptions = new List<PipelineOptions>();
        var root = new RootCommand
        {
            TranslationCommands.Analyze(settingsStore, fake),
            PipelineCommands.Create(true, settingsStore, (s, cfg) => new PipelineRunner(cfg, new CaptureStages(capturedRunOptions)))
        };

        // 1. 两个命令同时指定 --web-search 和 --no-web-search 时均互斥报错。
        Assert.Contains("互斥", Assert.Single(root.Parse(["analyze", video, "--web-search", "--no-web-search"]).Errors).Message);
        Assert.Contains("互斥", Assert.Single(root.Parse(["run", video, "--web-search", "--no-web-search"]).Errors).Message);

        // 2. analyze --no-web-search 覆盖设置 true -> false。
        Assert.Equal(0, await root.Parse(["analyze", video, "--force", "--no-web-search"]).InvokeAsync(new()
        {
            Output = new StringWriter(), Error = new StringWriter()
        }, Ct));
        Assert.False(Assert.Single(fake.Requests).WebSearch);

        // 3. 设置改为 false 后：analyze 默认 false，analyze --web-search 覆盖为 true。
        await settingsStore.SaveAsync(settings with { AnalyzeWebSearch = false }, Ct);
        fake.Requests.Clear();
        Assert.Equal(0, await root.Parse(["analyze", video, "--force"]).InvokeAsync(new()
        {
            Output = new StringWriter(), Error = new StringWriter()
        }, Ct));
        Assert.False(Assert.Single(fake.Requests).WebSearch);

        fake.Requests.Clear();
        Assert.Equal(0, await root.Parse(["analyze", video, "--force", "--web-search"]).InvokeAsync(new()
        {
            Output = new StringWriter(), Error = new StringWriter()
        }, Ct));
        Assert.True(Assert.Single(fake.Requests).WebSearch);

        // 4. run 的 --web-search / --no-web-search / 省略均正确写入 PipelineOptions.AnalyzeWebSearch。
        Assert.Equal(0, await root.Parse(["run", video]).InvokeAsync(new() { Output = new StringWriter(), Error = new StringWriter() }, Ct));
        Assert.Equal(0, await root.Parse(["run", video, "--web-search"]).InvokeAsync(new() { Output = new StringWriter(), Error = new StringWriter() }, Ct));
        Assert.Equal(0, await root.Parse(["run", video, "--no-web-search"]).InvokeAsync(new() { Output = new StringWriter(), Error = new StringWriter() }, Ct));
        Assert.Equal([null, true, false], capturedRunOptions.Select(o => o.AnalyzeWebSearch));
    }

    [Fact]
    public async Task CliAnnotationGenerationIsOptIn()
    {
        var options = new List<PipelineOptions>();
        var settings = new SettingsStore(Path.Combine(dir.FullName, "notes.json"));
        var command = PipelineCommands.Create(true, settings, (_, cfg) => new PipelineRunner(cfg, new CaptureStages(options)));
        var root = new RootCommand { command };
        foreach (string[] args in new string[][] { [], ["--annotations"], ["--annotations", "standard", "--annotations-right", "--srt-annotations"] })
            Assert.Equal(0, await root.Parse(["run", "movie.mkv", .. args]).InvokeAsync(new()
                { Output = new StringWriter(), Error = new StringWriter() }, Ct));
        Assert.Equal([AnnotationMode.Off, AnnotationMode.Selected, AnnotationMode.Standard], options.Select(o => o.Annotations));
        Assert.True(options.Last().AnnotationsRight);
        Assert.True(options.Last().Export!.SrtAnnotations);
    }

    private sealed class CaptureStages(List<PipelineOptions> seen) : IPipelineStages
    {
        public IDisposable? LockRun(string video) => null;
        public Task<StageName[]> ApplicableStagesAsync(PipelineRun run, CancellationToken ct)
        {
            seen.Add(run.Options);
            return Task.FromResult<StageName[]>([StageName.Export]);
        }
        public Task<StageName?> PrepareAsync(PipelineRun run, CancellationToken ct) => Task.FromResult<StageName?>(null);
        public Task<StageOutcome> ExecuteAsync(StageName stage, PipelineRun run, bool force, StageReporter report, CancellationToken ct) =>
            Task.FromResult(new StageOutcome(Skipped: true, Files: []));
        public Task SaveCheckpointAsync(PipelineRun run, StageName? nextStage, bool starting, CancellationToken ct) => Task.CompletedTask;
    }

    // ---- 六、OpenRouter 搜索请求体、用量、BYOK 费用与预算 ----

    [Fact]
    public async Task OpenRouterWebSearchPayloadUsageByokCostAndBudgetReserve()
    {
        string env = "V2S_OR_SEARCH_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(env, key);
        try
        {
            string fixture = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,
                "Fixtures", "llm", "openrouter_byok_search.json"), Ct);
            var settings = new AppSettings { OpenRouterKeyRef = new("env:" + env) };
            var route = LlmRoute.OpenRouterAnalysis;
            var payloads = new List<JsonObject>();
            string currentResponse = fixture;

            using var http = new HttpClient(new Handler(async (msg, ct) =>
            {
                payloads.Add(JsonNode.Parse(await msg.Content!.ReadAsStringAsync(ct))!.AsObject());
                return Reply(currentResponse);
            }));
            var router = new LlmRouter(settings, Paths, http);

            // 1. 不搜时请求体无 tools，llm.jsonl 无 webSearch 和 searchQueries；同时验证 BYOK 费用生效于所有 OpenRouter 请求。
            var noSearch = await Send(router, BaseRequest(route, webSearch: false));
            Assert.False(payloads[0].ContainsKey("tools"));
            Assert.True((bool)payloads[0]["provider"]!["require_parameters"]!);
            Assert.True(JsonNode.DeepEquals(LlmSchema.TranslationItems.ToOpenRouter("analyze"), payloads[0]["response_format"]));
            Assert.Equal(0.0087706999999999998m, noSearch.Cost);
            Assert.Null(noSearch.SearchQueries);

            // 2. 开启搜索时请求体含 openrouter:web_search 工具，response_format 与 require_parameters 保持不变。
            var withSearch = await Send(router, BaseRequest(route, webSearch: true));
            Assert.True((bool)payloads[1]["provider"]!["require_parameters"]!);
            Assert.True(JsonNode.DeepEquals(LlmSchema.TranslationItems.ToOpenRouter("analyze"), payloads[1]["response_format"]));
            Assert.Equal("""[{"type":"openrouter:web_search","parameters":{"max_uses":8,"max_results":5}}]""",
                payloads[1]["tools"]!.ToJsonString());
            // 去掉 tools 后与不搜时逐字节一致。
            var stripped = payloads[1].DeepClone().AsObject();
            stripped.Remove("tools");
            Assert.Equal(payloads[0].ToJsonString(LogJson.Options), stripped.ToJsonString(LogJson.Options));
            Assert.Equal(0.0087706999999999998m, withSearch.Cost);
            Assert.Equal(1, withSearch.SearchQueries);

            // 3. 非 BYOK（即使带 upstream_inference_cost）照旧只取 cost；is_byok=true 但 upstream 非数字时也只取 cost。
            var nonByokNode = JsonNode.Parse(fixture)!.AsObject();
            nonByokNode["usage"]!["is_byok"] = false;
            currentResponse = nonByokNode.ToJsonString();
            Assert.Equal(0.007m, (await Send(router, BaseRequest(route, webSearch: false))).Cost);

            var nonNumericUpstream = JsonNode.Parse(fixture)!.AsObject();
            nonNumericUpstream["usage"]!["cost_details"]!["upstream_inference_cost"] = "0.002";
            currentResponse = nonNumericUpstream.ToJsonString();
            Assert.Equal(0.007m, (await Send(router, BaseRequest(route, webSearch: false))).Cost);

            // 4. 核对 llm.jsonl 新字段：不搜时不出现，搜索时出现。
            var logLines = await File.ReadAllLinesAsync(Paths.Llm, Ct);
            using var rowOff = JsonDocument.Parse(logLines[0]);
            Assert.False(rowOff.RootElement.TryGetProperty("webSearch", out _));
            Assert.False(rowOff.RootElement.TryGetProperty("searchQueries", out _));
            using var rowOn = JsonDocument.Parse(logLines[1]);
            Assert.Equal("on", rowOn.RootElement.GetProperty("webSearch").GetString());
            Assert.Equal(1, rowOn.RootElement.GetProperty("searchQueries").GetInt32());

            // 5. 预算预留：开启搜索时额外预留 8 * 0.014 ($0.112)。
            var price = settings.LlmPricing[route.Model];
            var searchReq = BaseRequest(route, webSearch: true) with { MaxOutputTokens = 100 };
            decimal baseReserve = price.Estimate(LlmHttpClient.ExpectedUsage(searchReq, payloads[1].ToJsonString(LogJson.Options)));
            decimal withReserve = baseReserve + LlmPricing.WebSearchBudgetReserve;
            await Assert.ThrowsAsync<LlmBudgetException>(() => Send(router, searchReq with { Budget = new(withReserve - 0.0001m) }));
            var allowed = await Send(router, searchReq with { Budget = new(withReserve + 0.001m) });
            Assert.Equal(0.007m, allowed.Cost);
        }
        finally { Environment.SetEnvironmentVariable(env, null); }
    }

    // ---- 七、Gemini 搜索请求体、计数、加费、预留与 400 降级记忆 ----

    [Fact]
    public async Task GeminiWebSearchCountsDeduplicatesChargesReservesAndRemembers400Unsupported()
    {
        string aiEnv = "V2S_AISTUDIO_SEARCH_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(aiEnv, key);
        try
        {
            var settings = new AppSettings
            {
                AiStudio = new() { ApiKey = new("env:" + aiEnv), MaxAttempts = 2 },
                Vertex = new() { FallbackLocations = [] }
            };
            var vertexModel = "gemini-4-argon";
            var vertexRoute = new LlmRoute(LlmProvider.Vertex, vertexModel, "MEDIUM");
            var payloads = new List<JsonObject>();
            string responseBody = "";
            using var http = new HttpClient(new Handler(async (msg, ct) =>
            {
                payloads.Add(JsonNode.Parse(await msg.Content!.ReadAsStringAsync(ct))!.AsObject());
                return Reply(responseBody);
            }));
            var vertex = new VertexGeminiClient(settings, new(false, Paths), http,
                (_, _, _) => Task.FromResult(new LlmEndpoint(new("https://example.invalid"), key)));

            string GeminiSuccess(JsonNode? grounding = null)
            {
                var cand = new JsonObject
                {
                    ["finishReason"] = "STOP",
                    ["content"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = """{"items":[]}""" }) }
                };
                if (grounding != null) cand["groundingMetadata"] = grounding;
                return new JsonObject
                {
                    ["modelVersion"] = "resolved",
                    ["candidates"] = new JsonArray(cand),
                    ["usageMetadata"] = new JsonObject { ["promptTokenCount"] = 125, ["candidatesTokenCount"] = 25, ["cachedContentTokenCount"] = 5 }
                }.ToJsonString();
            }

            // 1. 不搜时不含 tools，费用只有 token 估算费，llm.jsonl 不含新字段。
            responseBody = GeminiSuccess();
            var off = await Send(vertex, BaseRequest(vertexRoute, webSearch: false));
            Assert.False(payloads[0].ContainsKey("tools"));
            Assert.Equal(.000981m, off.Cost);
            Assert.Null(off.SearchQueries);

            // 2. 开启搜索，带 webSearchQueries（含重复、空白与大小写重复）：去重去空得 2 次，费用另加 2 * 0.014。
            responseBody = GeminiSuccess(new JsonObject
            {
                ["webSearchQueries"] = new JsonArray("Re Zero", "re zero", "", "   ", " 爱蜜莉雅 ")
            });
            var searched = await Send(vertex, BaseRequest(vertexRoute, webSearch: true));
            Assert.Equal("""[{"googleSearch":{}}]""", payloads[1]["tools"]!.ToJsonString());
            var stripped = payloads[1].DeepClone().AsObject();
            stripped.Remove("tools");
            Assert.Equal(payloads[0].ToJsonString(LogJson.Options), stripped.ToJsonString(LogJson.Options));
            Assert.Equal(2, searched.SearchQueries);
            Assert.Equal(.000981m + 2 * 0.014m, searched.Cost);

            // 3. 开启搜索但响应无 groundingMetadata：记 0 次，不加搜索费。
            responseBody = GeminiSuccess();
            var zeroSearch = await Send(vertex, BaseRequest(vertexRoute, webSearch: true));
            Assert.Equal(0, zeroSearch.SearchQueries);
            Assert.Equal(.000981m, zeroSearch.Cost);

            // 4. 预算预留：开启搜索额外预留 8 * 0.014。
            var reqBudget = BaseRequest(vertexRoute, webSearch: true) with { MaxOutputTokens = 100 };
            decimal expectedBase = settings.LlmPricing[vertexModel].Estimate(
                LlmHttpClient.ExpectedUsage(reqBudget, GeminiClient.RenderRequest(reqBudget, LlmSchema.TranslationItems).ToJsonString(LogJson.Options)));
            decimal expectedTotal = expectedBase + 8 * 0.014m;
            await Assert.ThrowsAsync<LlmBudgetException>(() => Send(vertex, reqBudget with { Budget = new(expectedTotal - 0.0001m) }));
            await Send(vertex, reqBudget with { Budget = new(expectedTotal) });

            // 5. 400 拒绝工具：去掉 tools 重发一次成功，记住 (provider, model) 之后同模型不再带 tools；不同 provider/model 独立。
            string unsupportedModel = "gemini-test-nosearch-" + Guid.NewGuid().ToString("N")[..8];
            var vertexUnsupported = new LlmRoute(LlmProvider.Vertex, unsupportedModel, "MEDIUM");
            var aiStudioSameModel = new LlmRoute(LlmProvider.AiStudio, unsupportedModel, "MEDIUM", ServiceTier: ServiceTier.Flex);
            var rejectPayloads = new List<JsonObject>();
            int callIndex = 0;
            using var fallbackHttp = new HttpClient(new Handler(async (msg, ct) =>
            {
                var body = JsonNode.Parse(await msg.Content!.ReadAsStringAsync(ct))!.AsObject();
                rejectPayloads.Add(body);
                if (body.ContainsKey("tools") && ++callIndex == 1)
                    return Reply("""{"error":{"code":400,"message":"Search grounding with google_search tool is not supported by this model"}}""", 400);
                return Reply(GeminiSuccess());
            }));
            var fallbackPaths = new ProjectPaths(Path.Combine(dir.FullName, "fallback"));
            var vertexFallback = new VertexGeminiClient(settings, new(false, fallbackPaths), fallbackHttp,
                (_, _, _) => Task.FromResult(new LlmEndpoint(new("https://example.invalid"), key)));
            var aiStudioClient = new AiStudioGeminiClient(settings, new(false, fallbackPaths), fallbackHttp);

            var first = await Send(vertexFallback, BaseRequest(vertexUnsupported, webSearch: true));
            Assert.Equal(2, first.Attempts);
            Assert.Null(first.SearchQueries);
            Assert.True(rejectPayloads[0].ContainsKey("tools"));
            Assert.False(rejectPayloads[1].ContainsKey("tools"));

            // 同一 (Vertex, unsupportedModel) 第二次直接不带 tools，1 次完成。
            var second = await Send(vertexFallback, BaseRequest(vertexUnsupported, webSearch: true));
            Assert.Equal(1, second.Attempts);
            Assert.False(rejectPayloads[2].ContainsKey("tools"));

            // 同一模型换到 AiStudio（不同 provider），仍独立带 tools 和 service_tier。
            var studio = await Send(aiStudioClient, BaseRequest(aiStudioSameModel, webSearch: true));
            Assert.Equal(1, studio.Attempts);
            Assert.True(rejectPayloads[3].ContainsKey("tools"));
            Assert.Equal("flex", (string?)rejectPayloads[3]["service_tier"]);

            // 核对 fallback 日志：第 1 次 400 重试记 on，第 2 次和第 3 次均记 unsupported 且无 searchQueries。
            var fallbackRows = (await File.ReadAllLinesAsync(fallbackPaths.Llm, Ct))
                .Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToArray();
            Assert.Equal(4, fallbackRows.Length);
            Assert.Equal("on", fallbackRows[0].GetProperty("webSearch").GetString());
            Assert.Equal("重试", fallbackRows[0].GetProperty("result").GetString());
            Assert.Equal("unsupported", fallbackRows[1].GetProperty("webSearch").GetString());
            Assert.False(fallbackRows[1].TryGetProperty("searchQueries", out _));
            Assert.Equal("unsupported", fallbackRows[2].GetProperty("webSearch").GetString());
            Assert.False(fallbackRows[2].TryGetProperty("searchQueries", out _));
            Assert.Equal("on", fallbackRows[3].GetProperty("webSearch").GetString());
            Assert.Equal(0, fallbackRows[3].GetProperty("searchQueries").GetInt32());

            // 核对主日志：第 1 条不搜不含新字段，第 2 条搜 2 次，第 3 条搜 0 次。
            var mainRows = (await File.ReadAllLinesAsync(Paths.Llm, Ct))
                .Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToArray();
            Assert.False(mainRows[0].TryGetProperty("webSearch", out _));
            Assert.False(mainRows[0].TryGetProperty("searchQueries", out _));
            Assert.Equal("on", mainRows[1].GetProperty("webSearch").GetString());
            Assert.Equal(2, mainRows[1].GetProperty("searchQueries").GetInt32());
            Assert.Equal("on", mainRows[2].GetProperty("webSearch").GetString());
            Assert.Equal(0, mainRows[2].GetProperty("searchQueries").GetInt32());

            // 无关 400 不触发工具降级。
            string otherModel = "gemini-test-other400-" + Guid.NewGuid().ToString("N")[..8];
            int otherCalls = 0;
            using var badHttp = new HttpClient(new Handler((_, _) =>
            {
                otherCalls++;
                return Task.FromResult(Reply("""{"error":{"code":400,"message":"Invalid argument: bad temperature"}}""", 400));
            }));
            var badClient = new VertexGeminiClient(settings, new(false, fallbackPaths), badHttp,
                (_, _, _) => Task.FromResult(new LlmEndpoint(new("https://example.invalid"), key)));
            await Assert.ThrowsAsync<HttpRequestException>(() =>
                Send(badClient, BaseRequest(new(LlmProvider.Vertex, otherModel, "MEDIUM"), webSearch: true)));
            Assert.Equal(1, otherCalls);
        }
        finally { Environment.SetEnvironmentVariable(aiEnv, null); }
    }

    [Theory]
    [InlineData("""{"error":{"message":"Unknown name \"googleSearch\" at 'tools[0]'"}}""")]
    [InlineData("""{"error":{"message":"google_search is not supported by this model"}}""")]
    [InlineData("""{"error":{"message":"Search grounding is not supported with JSON schema"}}""")]
    [InlineData("""{"error":{"message":"Tool use is not enabled for this model"}}""")]
    public async Task GeminiFallbackRecognizesToolAndGroundingRejections(string errorBody)
    {
        string model = "gemini-test-reject-" + Guid.NewGuid().ToString("N")[..8];
        var route = new LlmRoute(LlmProvider.Vertex, model, "MEDIUM");
        int calls = 0;
        using var http = new HttpClient(new Handler(async (msg, ct) =>
        {
            calls++;
            var body = JsonNode.Parse(await msg.Content!.ReadAsStringAsync(ct))!.AsObject();
            if (body.ContainsKey("tools")) return Reply(errorBody, 400);
            return Reply("""{"candidates":[{"finishReason":"STOP","content":{"parts":[{"text":"{\"items\":[]}"}]}}]}""");
        }));
        var client = new VertexGeminiClient(new() { Vertex = new() { FallbackLocations = [] } }, new(false, Paths), http,
            (_, _, _) => Task.FromResult(new LlmEndpoint(new("https://example.invalid"), key)));
        var res = await Send(client, BaseRequest(route, webSearch: true));
        Assert.Equal(2, res.Attempts);
        Assert.Equal(2, calls);
        var next = await Send(client, BaseRequest(route, webSearch: true));
        Assert.Equal(1, next.Attempts);
        Assert.Equal(3, calls);
    }

    private sealed class OfflineProcessRunner : IProcessRunner
    {
        public async Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken ct)
        {
            if (request.ArgumentList.Contains("-show_format"))
                return new(0, """{"streams":[{"codec_type":"video","width":1920,"height":1080,"r_frame_rate":"24/1"},{"index":1,"codec_type":"audio","codec_name":"aac","channels":2,"sample_rate":"48000"}],"format":{"duration":"20"}}""", "");
            if (request.StdoutHandler is { } consume)
            {
                using var pcm = new MemoryStream(new byte[20 * 16000 * sizeof(float)]);
                await consume(pcm, ct);
                return new(0, "", "");
            }
            await File.WriteAllBytesAsync(request.ArgumentList[^1], [1, 2, 3, 4], ct);
            return new(0, "", "");
        }
    }

    private sealed class FakeTranscriber : ITranscriber
    {
        private const string Body = """{"words":[{"word":"機能の会議で決まった件について","start":1,"end":2},{"word":"明日また詳しく話し合いましょう","start":2.05,"end":3.5}],"segments":[{"start":0,"end":4}],"usage":{"seconds":20,"cost":0.01}}""";
        public Task<TranscriptionResponse> TranscribeAsync(string audioPath, SttOptions options, CancellationToken ct) =>
            Task.FromResult(new TranscriptionResponse(Body, SttResponse.Parse(Body), "gen-1"));
    }

    [Fact]
    public async Task PipelineAnalyzeWebSearchOverrideAffectsOnlyAnalyzeRequests()
    {
        string env = "V2S_PIPE_SEARCH_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(env, key);
        try
        {
            string video = Path.Combine(dir.FullName, "Show", "S1", "ep1.mkv");
            Directory.CreateDirectory(Path.GetDirectoryName(video)!);
            await File.WriteAllTextAsync(video, "video", Ct);
            var process = new OfflineProcessRunner();
            var settings = new AppSettings
            {
                ProjectsRoot = Path.Combine(dir.FullName, "projects"),
                FfmpegPath = video,
                FfprobePath = video,
                OpenRouterKeyRef = new("env:" + env),
                Analyze = LlmRoute.OpenRouterAnalysis,
                Translate = LlmRoute.OpenRouterAnalysis,
                Split = LlmRoute.OpenRouterSplit,
                AnalyzeWebSearch = true
            };
            var store = new ProjectStore(settings, new MediaProbe(new(settings), process));

            // 1. 全流程离线运行，AnalyzeWebSearch=false 覆盖 settings.AnalyzeWebSearch=true；Split 与 Translate 始终为 false。
            var llm = new LlmSplitterTests.Fake(r => r.Purpose switch
            {
                LlmPurpose.Split => """{"groups":[]}""",
                LlmPurpose.Analyze => """{"synopsis":"概要","tone":"轻松","characters":[],"terms":[]}""",
                LlmPurpose.Proofread => """{"fixes":[]}""",
                _ => JsonSerializer.Serialize(new TranslationAnswer(
                    JsonSerializer.Deserialize(r.User, TranslationText.Json.BatchInput)!.Items
                        .Select(i => new TranslationItem(i.Id, $"译文{i.Id}")).ToArray()),
                    TranslationText.Json.TranslationAnswer)
            });
            var runner = new PipelineRunner(settings, new ProjectStages(store, settings)
                { Process = process, Transcriber = new FakeTranscriber(), Llm = llm });
            var result = await runner.RunAsync(video, new PipelineOptions { AnalyzeWebSearch = false }, ct: Ct);
            Assert.True(result.Outcome == PipelineOutcome.Completed, result.Error);
            var analyzeReq = Assert.Single(llm.Requests, r => r.Purpose == LlmPurpose.Analyze);
            var translateReqs = llm.Requests.Where(r => r.Purpose == LlmPurpose.Translate).ToArray();
            var splitReqs = llm.Requests.Where(r => r.Purpose == LlmPurpose.Split).ToArray();
            Assert.NotEmpty(translateReqs);
            Assert.NotEmpty(splitReqs);
            Assert.False(analyzeReq.WebSearch);
            Assert.All(translateReqs, r => Assert.False(r.WebSearch));
            Assert.All(splitReqs, r => Assert.False(r.WebSearch));

            // 2. 设置关掉后，AnalyzeWebSearch=true 覆盖为 true；仅原文校对的 Proofread 请求仍为 false。
            llm.Requests.Clear();
            var offSettings = settings with { AnalyzeWebSearch = false };
            var sourceOnly = new ProjectProofreading(store, offSettings, llm) { AnalyzeWebSearch = true };
            var projectNow = await store.OpenOrCreateAsync(video, Ct);
            projectNow.Stages[StageName.Analyze] = new(StageStatus.Pending, DateTimeOffset.UtcNow);
            await store.SaveAsync(projectNow, Ct);
            File.Delete(store.GetPaths(projectNow).Bible);
            await sourceOnly.RunAsync(video, force: true, ct: Ct);
            Assert.True(Assert.Single(llm.Requests, r => r.Purpose == LlmPurpose.Analyze).WebSearch);
            Assert.False(Assert.Single(llm.Requests, r => r.Purpose == LlmPurpose.Proofread).WebSearch);
        }
        finally { Environment.SetEnvironmentVariable(env, null); }
    }

    // ---- 八、OpenAI 兼容端点忽略 WebSearch 且不写新日志字段 ----

    [Fact]
    public async Task OpenAiCompatibleIgnoresWebSearchAndOmitsLogFields()
    {
        var endpoint = new OpenAiEndpointSettings
        {
            BaseUrl = $"http://localhost:11434/{dir.Name}/v1",
            PricesByEndpoint = new()
            {
                [$"http://localhost:11434/{dir.Name}/v1"] = new() { ["qwen3:14b"] = new(0, 0) }
            }
        };
        var settings = new AppSettings { OpenAiCompatible = endpoint };
        var route = endpoint.Bind(LlmRoute.Parse("openai:qwen3:14b"));
        JsonObject? sent = null;
        using var http = new HttpClient(new Handler(async (msg, ct) =>
        {
            sent = JsonNode.Parse(await msg.Content!.ReadAsStringAsync(ct))!.AsObject();
            return Reply("""{"choices":[{"finish_reason":"stop","message":{"content":"{\"items\":[]}"}}],"usage":{"prompt_tokens":10,"completion_tokens":5}}""");
        }));
        var router = new LlmRouter(settings, Paths, http);
        // 预算只有 0.01，若误加了 0.112 搜索预留会报错。
        var res = await Send(router, BaseRequest(route, webSearch: true) with { Budget = new(0.01m) });
        Assert.False(sent!.ContainsKey("tools"));
        Assert.Null(res.SearchQueries);
        using var row = JsonDocument.Parse(Assert.Single(File.ReadLines(Paths.Llm)));
        Assert.False(row.RootElement.TryGetProperty("webSearch", out _));
        Assert.False(row.RootElement.TryGetProperty("searchQueries", out _));
    }

    // ---- 九、Antigravity 搜索设置、Preamble、计数与 brain 残留清理 ----

    [Fact]
    public async Task AntigravityWebSearchUsesSearchSettingsPreambleCountsQueriesAndLogs()
    {
        string agyExe = Path.Combine(dir.FullName, "agy.exe");
        await File.WriteAllBytesAsync(agyExe, [], Ct);
        var settings = new AppSettings { Antigravity = new() { AgyPath = agyExe } };
        string agyData = Path.Combine(dir.FullName, "agy-data");
        var route = LlmRoute.Parse("antigravity:gemini-4-hydrogen:MEDIUM");
        var calls = new List<ProcessRequest>();

        const string structured = """{"items":[]}""";
        var fake = new AntigravityTests.FakeProcess(req =>
        {
            calls.Add(req);
            if (req.ArgumentList[0] == "conversations") return new(0, "Deleted 1 conversation(s).", "");
            string stdout = string.Join('\n',
                """{"event":"init","conversation_id":"init-id","init":{"model":"gemini-4-hydrogen"}}""",
                """{"event":"step_update","step_update":{"step_type":"tool","tool_name":"search_web","state":"ACTIVE"}}""",
                """{"event":"step_update","step_update":{"step_type":"tool","tool_name":"search_web","state":"DONE"}}""",
                """{"event":"step_update","step_update":{"step_type":"tool","tool_name":"read_url_content","state":"DONE"}}""",
                """{"event":"step_update","step_update":{"step_type":"tool","tool_name":"search_web","state":"ACTIVE"}}""",
                """{"event":"step_update","step_update":{"step_type":"tool","tool_name":"search_web","state":"DONE"}}""",
                """{"event":"step_update","step_update":{"step_type":"thought","tool_name":"search_web","state":"DONE"}}""",
                $$$"""{"event":"result","result":{"conversation_id":"init-id","status":"SUCCESS","structured_output":{{{structured}}},"usage":{"input_tokens":100,"output_tokens":20,"thinking_tokens":5,"cache_read_tokens":0,"total_tokens":120}} }""") + "\n";
            return new(0, stdout, "");
        });

        var router = new LlmRouter(settings, Paths, http: null, budget: LlmCostBudget.FromLimits(0m, 0m), fake, agyData);

        // 1. 不搜时：保持旧 ToolSettings 和旧 Preamble，llm.jsonl 不含新字段。
        var off = await Send(router, BaseRequest(route, webSearch: false));
        Assert.Null(off.SearchQueries);
        var offRun = calls[0];
        using (var toolOff = JsonDocument.Parse(offRun.ArgumentList[5]))
        {
            Assert.False(toolOff.RootElement.GetProperty("permissions").TryGetProperty("allow", out _));
            Assert.Contains("read_url(*)", toolOff.RootElement.GetProperty("permissions").GetProperty("deny")
                .EnumerateArray().Select(e => e.GetString()));
        }
        using (var inOff = JsonDocument.Parse(offRun.StandardInput!.Trim()))
            Assert.StartsWith(AntigravityClient.Preamble, inOff.RootElement.GetProperty("message").GetProperty("content").GetString());

        // 2. 开启搜索：使用允许搜索的 ToolSettings 和 WebSearchPreamble，统计 search_web DONE = 2，记账 $0 + subscription。
        var on = await Send(router, BaseRequest(route, webSearch: true));
        Assert.Equal(2, on.SearchQueries);
        Assert.Equal(0m, on.Cost);
        var onRun = calls[2];
        Assert.Equal(
            """{"toolPermission":"strict","permissions":{"allow":["read_url(*)"],"deny":["command(*)","write_file(*)","read_file(*)","execute_url(*)","download_url(*)","mcp(*)"]}}""",
            onRun.ArgumentList[5]);
        using (var inOn = JsonDocument.Parse(onRun.StandardInput!.Trim()))
            Assert.StartsWith(AntigravityClient.WebSearchPreamble, inOn.RootElement.GetProperty("message").GetProperty("content").GetString());

        var rows = await File.ReadAllLinesAsync(Paths.Llm, Ct);
        using var r0 = JsonDocument.Parse(rows[0]);
        Assert.False(r0.RootElement.TryGetProperty("webSearch", out _));
        Assert.False(r0.RootElement.TryGetProperty("searchQueries", out _));
        using var r1 = JsonDocument.Parse(rows[1]);
        Assert.Equal("on", r1.RootElement.GetProperty("webSearch").GetString());
        Assert.Equal(2, r1.RootElement.GetProperty("searchQueries").GetInt32());
        Assert.Equal("subscription", r1.RootElement.GetProperty("billing").GetString());
        Assert.Equal(0m, r1.RootElement.GetProperty("cost").GetDecimal());
    }

    [Theory]
    [InlineData("guid", true, true, true, false)]        // 正常 GUID + 清理成功 -> 删除 brain/<id>
    [InlineData("not-a-guid", true, true, true, true)]   // 非 GUID -> 保留
    [InlineData("../escape", true, true, true, true)]    // 路径穿越 -> 保留
    [InlineData("guid", true, true, false, false)]       // 目录不存在 -> 不报错、仍返回 Deleted
    [InlineData("guid", false, true, true, true)]        // DeleteConversations 关闭 -> 保留
    [InlineData("guid", true, false, true, true)]        // clean 失败 -> 保留
    public async Task AntigravityDeletesBrainDirectoryOnlyAfterVerifiedGuidCleanup(
        string idKind, bool deleteConversations, bool cleanSucceeds, bool createBrainDir, bool shouldExistAfter)
    {
        string agyExe = Path.Combine(dir.FullName, "agy.exe");
        await File.WriteAllBytesAsync(agyExe, [], Ct);
        string agyData = Path.Combine(dir.FullName, "agy-data-" + Guid.NewGuid().ToString("N")[..6]);
        string id = idKind == "guid" ? Guid.NewGuid().ToString() : idKind;

        string targetPath = idKind == "../escape"
            ? Path.Combine(agyData, "escape")
            : Path.Combine(agyData, "brain", id);
        if (createBrainDir)
        {
            Directory.CreateDirectory(targetPath);
            await File.WriteAllTextAsync(Path.Combine(targetPath, "transcript.txt"), "data", Ct);
        }

        var settings = new AppSettings
        {
            Antigravity = new() { AgyPath = agyExe, DeleteConversations = deleteConversations }
        };
        var fake = new AntigravityTests.FakeProcess(req =>
        {
            if (req.ArgumentList[0] == "conversations")
                return cleanSucceeds ? new(0, "Deleted 1 conversation(s).", "") : new(1, "", "clean failed");
            string resultJson = $$"""{"conversation_id":{{JsonSerializer.Serialize(id)}},"status":"SUCCESS","structured_output":{"items":[]} }""";
            return new(0, $"{{\"event\":\"result\",\"result\":{resultJson}}}\n", "");
        });

        var router = new LlmRouter(settings, Paths, http: null, budget: null, fake, agyData);
        var res = await Send(router, BaseRequest(LlmRoute.Parse("antigravity:gemini-4-hydrogen:LOW")));

        var expectedCleanup = !deleteConversations ? ConversationCleanup.Disabled
            : cleanSucceeds ? ConversationCleanup.Deleted : ConversationCleanup.Failed;
        Assert.Equal(expectedCleanup, res.ConversationCleanup);
        Assert.Equal(shouldExistAfter, Directory.Exists(targetPath));
    }

    [Fact]
    public async Task AntigravitySwallowsBrainDirectoryDeletionFailureWithoutChangingResult()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("只有 Windows 上打开的文件会阻止删除目录");
        string agyExe = Path.Combine(dir.FullName, "agy.exe");
        await File.WriteAllBytesAsync(agyExe, [], Ct);
        string agyData = Path.Combine(dir.FullName, "agy-locked");
        string id = Guid.NewGuid().ToString();
        string brainDir = Path.Combine(agyData, "brain", id);
        Directory.CreateDirectory(brainDir);
        string lockedFile = Path.Combine(brainDir, "locked.bin");

        var settings = new AppSettings { Antigravity = new() { AgyPath = agyExe, DeleteConversations = true } };
        var fake = new AntigravityTests.FakeProcess(req =>
        {
            if (req.ArgumentList[0] == "conversations") return new(0, "Deleted 1 conversation(s).", "");
            string resultJson = $$"""{"conversation_id":"{{id}}","status":"SUCCESS","structured_output":{"items":[]} }""";
            return new(0, $"{{\"event\":\"result\",\"result\":{resultJson}}}\n", "");
        });

        var router = new LlmRouter(settings, Paths, http: null, budget: null, fake, agyData);
        // 独占打开文件，阻止 Windows 删除目录。
        using (new FileStream(lockedFile, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            var res = await Send(router, BaseRequest(LlmRoute.Parse("antigravity:gemini-4-hydrogen:LOW")));
            Assert.Equal(ConversationCleanup.Deleted, res.ConversationCleanup);
            Assert.True(Directory.Exists(brainDir));
        }
    }

    // ---- 十、LlmProgress 搜索次数日志格式 ----

    [Theory]
    [InlineData("zh-CN", "，搜索 3 次")]
    [InlineData("en-US", ", 3 searches")]
    public void LlmProgressAppendsSearchCountOnlyWhenPositive(string culture, string expectedSuffix)
    {
        var original = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            var attempt = new LlmAttempt(DateTimeOffset.UtcNow, "analyze", "vertex", "gemini-4-argon", null,
                "MEDIUM", "run/analyze/1", 1, 200, 4500, new(1000, 200, 50, 0), 0.05m,
                "STOP", LlmCallLog.Completed, null, null, "global", 0, null);
            Assert.EndsWith(expectedSuffix, LlmProgress.FormatAttempt(attempt with { WebSearch = "on", SearchQueries = 3 }));
            Assert.DoesNotContain("搜索", LlmProgress.FormatAttempt(attempt with { WebSearch = "on", SearchQueries = 0 }));
            Assert.DoesNotContain("searches", LlmProgress.FormatAttempt(attempt with { WebSearch = "on", SearchQueries = 0 }));
            Assert.DoesNotContain("搜索", LlmProgress.FormatAttempt(attempt));
            Assert.DoesNotContain("searches", LlmProgress.FormatAttempt(attempt));
        }
        finally { CultureInfo.CurrentUICulture = original; }
    }
}
