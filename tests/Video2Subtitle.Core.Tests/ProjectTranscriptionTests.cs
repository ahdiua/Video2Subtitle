using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Video2Subtitle.Core.Asr;
using Video2Subtitle.Core.Audio;
using Video2Subtitle.Core.Workspace;
using Video2Subtitle.Core.Editing;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Settings;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed class ProjectTranscriptionTests : IDisposable
{
    private readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("v2s-transcription-");
    private readonly string video, env = "V2S_STT_TEST_" + Guid.NewGuid().ToString("N");
    private readonly Runner runner = new();
    private readonly Api api = new();
    private readonly HttpClient client;
    private readonly ProjectStore store;
    private readonly AppSettings settings;
    private readonly ProjectTranscription pipeline;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ProjectTranscriptionTests()
    {
        video = Path.Combine(dir.FullName, "sample.mkv");
        File.WriteAllBytes(video, [1]);
        Environment.SetEnvironmentVariable(env, Guid.NewGuid().ToString("N"));
        settings = new AppSettings { ProjectsRoot = dir.FullName, FfmpegPath = video, FfprobePath = video,
            OpenRouterKeyRef = new("env:" + env), Translate = LlmRoute.AnalysisDefault,
            Analyze = LlmRoute.AnalysisDefault, Split = LlmRoute.SplitDefault };
        var locator = new ToolLocator(settings);
        store = new(settings, new MediaProbe(locator, runner));
        client = new(api);
        pipeline = new(store, new AudioExtractor(locator, runner), new SileroVad(locator, runner),
            new OpenRouterTranscriber(settings, client), settings);
    }

    private sealed class Runner : IProcessRunner
    {
        public int Decodes;
        public async Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken ct)
        {
            if (request.ArgumentList.Contains("-show_format"))
                return new(0, """{"streams":[{"codec_type":"audio","index":0}],"format":{"duration":"120"}}""", "");
            if (request.StdoutHandler is { } handler)
            {
                Decodes++;
                using var pcm = new MemoryStream(new byte[120 * 16000 * sizeof(float)]);
                await handler(pcm, ct);
            }
            else
            {
                var args = request.ArgumentList.ToList();
                decimal seconds = args.Contains("-t") ? decimal.Parse(args[args.IndexOf("-t") + 1], CultureInfo.InvariantCulture) : 120;
                await File.WriteAllBytesAsync(args[^1], BitConverter.GetBytes((int)(seconds * 1000)), ct);
            }
            return new(0, "", "");
        }
    }

    private sealed class Api : HttpMessageHandler
    {
        internal int Calls;
        internal int MaxMs = int.MaxValue;
        internal bool Fail;
        internal string Response = Raw;
        internal Action? BeforeSuccess;
        internal const string Raw = """{ "words":[{"word":"Hello!","start":3,"end":3.5}], "segments":[{"start":0,"end":4}],"usage":{"seconds":30,"cost":0.01} }""";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(ct));
            int ms = BitConverter.ToInt32(doc.RootElement.GetProperty("input_audio").GetProperty("data").GetBytesFromBase64());
            if (ms > MaxMs) return new(HttpStatusCode.RequestEntityTooLarge);
            if (Fail) return new(HttpStatusCode.BadRequest) { Content = new StringContent("无效请求") };
            BeforeSuccess?.Invoke();
            ct.ThrowIfCancellationRequested();
            return new(HttpStatusCode.OK) { Content = new StringContent(Response) };
        }
    }

    [Fact]
    public async Task RecursiveSplitSurvivesCancellationAndResumesOnlyMissingLeaves()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        api.MaxMs = 61000;
        int successes = 0;
        api.BeforeSuccess = () => { if (++successes == 2) cancel.Cancel(); };
        var options = new TranscriptionOptions(Concurrency: 1);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pipeline.TranscribeAsync(video, options, null, cancel.Token));
        var project = await store.OpenOrCreateAsync(video, Ct);
        Assert.Equal(StageStatus.Done, project.Stages[StageName.Vad].Status);
        Assert.Equal(StageStatus.Pending, project.Stages[StageName.Transcribe].Status);
        var paths = store.GetPaths(project);
        Assert.Single(Directory.GetFiles(paths.Stt, "*.json", SearchOption.AllDirectories));
        api.BeforeSuccess = null;
        var recovered = await pipeline.TranscribeAsync(video, options, null, Ct);
        Assert.Equal((4, 1, .03m), (recovered.ChunkCount, recovered.CachedCount, recovered.Cost));
        Assert.Equal([3000L, 31000L, 61000L, 91000L], recovered.Tokens.Select(t => t.StartMs));
        int before = api.Calls;
        var replay = await pipeline.TranscribeAsync(video, options with { Concurrency = 3 }, null, Ct);
        Assert.Equal((4, 0m), (replay.CachedCount, replay.Cost));
        Assert.Equal(before, api.Calls);
        Assert.Equal(1, runner.Decodes);
        Assert.Equal(recovered.Tokens, replay.Tokens);
        Assert.All(Directory.GetFiles(paths.Stt, "*.json", SearchOption.AllDirectories),
            file => Assert.Equal(Api.Raw, File.ReadAllText(file)));
        var lines = await File.ReadAllLinesAsync(paths.SttLog, Ct);
        Assert.Equal(before, lines.Length);
        Assert.Contains(lines, line => line.Contains("完成", StringComparison.Ordinal));
        Assert.All(lines, line =>
        {
            Assert.DoesNotContain(Environment.GetEnvironmentVariable(env)!, line);
            Assert.DoesNotContain("input_audio", line);
            using var doc = JsonDocument.Parse(line);
            Assert.True(doc.RootElement.TryGetProperty("chunk", out _));
        });
    }

    [Fact]
    public async Task FailedStageAndChangedParametersCannotReuseWrongOrIncompleteResponses()
    {
        api.Fail = true;
        var options = new TranscriptionOptions();
        await Assert.ThrowsAsync<InvalidOperationException>(() => pipeline.TranscribeAsync(video, options, null, Ct));
        var project = await store.OpenOrCreateAsync(video, Ct);
        Assert.Equal(StageStatus.Failed, project.Stages[StageName.Transcribe].Status);
        api.Fail = false;
        var first = await pipeline.TranscribeAsync(video, options, null, Ct);
        string raw = Assert.Single(Directory.GetFiles(first.Paths.Stt, "*.json", SearchOption.AllDirectories));
        await File.WriteAllTextAsync(raw, "{}", Ct);
        Assert.Equal(0, (await pipeline.TranscribeAsync(video, options, null, Ct)).CachedCount);
        var lecture = options with { Preset = Preset.Lecture };
        Assert.Equal(0, (await pipeline.TranscribeAsync(video, lecture, null, Ct)).CachedCount);
        Assert.Equal(1, (await pipeline.TranscribeAsync(video, lecture with { Style = "clean" }, null, Ct)).CachedCount);
        Assert.Equal(0, (await pipeline.TranscribeAsync(video, lecture with { Language = "en" }, null, Ct)).CachedCount);
        Assert.Equal(0, (await pipeline.TranscribeAsync(video, lecture with { Keyterms = ["A"] }, null, Ct)).CachedCount);
        Assert.Equal(1, runner.Decodes);
        Assert.Equal(StageStatus.Done, (await store.OpenOrCreateAsync(video, Ct)).Stages[StageName.Transcribe].Status);
        await File.WriteAllTextAsync(first.Paths.Vad, "{}", Ct);
        Assert.Equal(1, (await pipeline.TranscribeAsync(video, lecture with { Keyterms = ["A"] }, null, Ct)).CachedCount);
        Assert.Equal(2, runner.Decodes);
        Assert.Equal(0, (await pipeline.TranscribeAsync(video, lecture with { Keyterms = ["A"], Force = true }, null, Ct)).CachedCount);
        Assert.Equal(3, runner.Decodes);
    }

    [Fact]
    public async Task PipelineReusesTokensAndForceSttLeavesVadCached()
    {
        var original = await pipeline.TranscribeAsync(video, new(), null, Ct);
        int calls = api.Calls;
        string raw = Assert.Single(Directory.GetFiles(original.Paths.Stt, "*.json", SearchOption.AllDirectories));
        await File.WriteAllTextAsync(raw, "{}", Ct);
        var cached = await pipeline.RunSttAsync(video, false, null, Ct);
        Assert.True(cached.Skipped);
        Assert.Equal(original.Tokens, cached.Tokens);
        Assert.Equal(calls, api.Calls);
        Assert.True(await pipeline.RunVadAsync(video, false, Ct));
        Assert.False((await pipeline.RunSttAsync(video, true, null, Ct)).Skipped);
        Assert.Equal(calls + 1, api.Calls);
        Assert.Equal(1, runner.Decodes);
    }

    [Fact]
    public async Task PipelinePersistsLanguageOptionsAndForcedBatchCheckpoint()
    {
        var stages = new ProjectStages(store, settings);
        using var lease = stages.LockRun(video);
        Assert.Throws<IOException>(() => stages.LockRun(video));
        var options = new PipelineOptions(Preset.Lecture, "ja", "en", StageName.Segment, Batch: true);
        var run = new PipelineRun(video, options, TranslationMode.Batch, new LlmCostBudget(1), "trial");
        Assert.Equal(StageName.Segment, await stages.PrepareAsync(run, Ct));
        var project = await store.OpenOrCreateAsync(video, Ct);
        Assert.Equal((Preset.Lecture, "ja", "en"), (project.Options.Preset, project.Options.SourceLanguage, project.Options.TargetLanguage));
        project.Stages[StageName.Segment] = new(StageStatus.Done, DateTimeOffset.UtcNow, "split");
        project.Stages[StageName.Translate] = new(StageStatus.Running, DateTimeOffset.UtcNow, "translate");
        await store.SaveAsync(project, Ct);
        await stages.SaveCheckpointAsync(run, StageName.Export, false, Ct);
        var resumed = new ProjectStages(store, settings);
        Assert.Equal(StageName.Export, await resumed.PrepareAsync(run, Ct));
        Assert.Equal(StageName.Segment, await resumed.PrepareAsync(run with { Options = options with { MaxCost = 2 } }, Ct));
        var differentStage = run with { Options = options with { FromStage = StageName.Translate } };
        Assert.Equal(StageName.Translate, await resumed.PrepareAsync(differentStage, Ct));
        await resumed.SaveCheckpointAsync(differentStage, null, false, Ct);
        Assert.Equal(StageName.Segment, await resumed.PrepareAsync(run, Ct));
    }

    [Fact]
    public async Task OpeningSessionProbesMediaAndPreservesProjectOnOpenFailure()
    {
        var session = new ProjectSession();
        // 已有项目直接读取清单，本测试的探测结果来自同一套离线媒体替身。
        var expected = await store.OpenOrCreateAsync(video, Ct);
        int changes = 0;
        session.Changed += () => changes++;
        await session.OpenAsync(video, settings, Ct);
        Assert.Equal(expected.Id, session.Project!.Id);
        Assert.Equal(video, session.Video);
        Assert.Equal(store.GetPaths(expected).Manifest, session.Paths!.Manifest);
        Assert.NotEmpty(session.Project.Media.AudioTracks);
        await Assert.ThrowsAsync<FileNotFoundException>(() => session.OpenAsync(video + ".missing", settings, Ct));
        Assert.Equal(expected.Id, session.Project.Id);
        Assert.Equal(1, changes);
        Assert.Equal(0, api.Calls);
    }

    private sealed class StageHistory : IProgress<PipelineProgress>
    {
        public List<StageName> Executed { get; } = [];
        public void Report(PipelineProgress p)
        {
            if (p.Event == PipelineEvent.Ended && p.Message != "已复用，跳过") Executed.Add(p.Stage);
        }
    }

    [Theory]
    [InlineData("新项目", StageName.Extract)]
    [InlineData("已转写", StageName.Segment)]
    [InlineData("更改源语言", StageName.Transcribe)]
    [InlineData("更改译文语言", StageName.Analyze)]
    [InlineData("更改布局", StageName.Export)]
    [InlineData("全部完成", null)]
    public async Task ReadOnlyPlanAgreesWithExecutedStages(string scenario, StageName? expected)
    {
        var llm = new LlmSplitterTests.Fake(r => r.Purpose == LlmPurpose.Analyze ?
            """{"synopsis":"简介","tone":"平和","characters":[],"terms":[]}""" :
            """{"items":[{"id":1,"zh":"你好"}]}""");
        var stages = new ProjectStages(store, settings) { Process = runner, Transcriber = new OpenRouterTranscriber(settings, client), Llm = llm };
        var pipelineRunner = new PipelineRunner(settings, stages);
        if (scenario == "已转写") await pipeline.TranscribeAsync(video, new(), null, Ct);
        else if (scenario != "新项目")
        {
            var setup = await pipelineRunner.RunAsync(video, new(), ct: Ct);
            Assert.True(setup.Outcome == PipelineOutcome.Completed, setup.Error);
        }
        PipelineOptions options = scenario switch
        {
            "更改布局" => new(Export: new(SubtitleLayout.SourceOnly)),
            "更改源语言" => new(SourceLanguage: "en"),
            "更改译文语言" => new(TargetLanguage: "zh-Hant"),
            _ => new()
        };
        var paths = store.GetPaths(video, 1);
        var manifest = File.Exists(paths.Manifest) ? await File.ReadAllBytesAsync(paths.Manifest, Ct) : null;
        var before = (api.Calls, llm.Requests.Count, runner.Decodes);
        var plan = await new RunPlanner(store, settings).PlanAsync(video, options, Ct);
        Assert.Equal(before, (api.Calls, llm.Requests.Count, runner.Decodes));
        Assert.Equal(manifest, File.Exists(paths.Manifest) ? await File.ReadAllBytesAsync(paths.Manifest, Ct) : null);
        Assert.Equal(expected, plan.First);
        if (scenario == "更改译文语言")
        {
            Assert.Equal([StageName.Analyze, StageName.Translate], plan.PaidReruns);
            Assert.Contains("目标语言", plan.RerunReason);
        }
        if (scenario is "新项目" or "更改布局" or "全部完成") Assert.Empty(plan.PaidReruns);
        var history = new StageHistory();
        var run = await pipelineRunner.RunAsync(video, options, history, Ct);
        Assert.True(run.Outcome == PipelineOutcome.Completed, run.Error);
        Assert.Equal(plan.Stages, history.Executed);
        if (scenario == "更改译文语言") Assert.Contains(llm.Requests, r => r.System.Contains("zh-Hant"));
    }

    [Fact]
    public async Task BatchPlanDistinguishesCollectionFromCompletedReceiptWithoutPolling()
    {
        var config = settings with { TranslationMode = TranslationMode.Batch,
            Vertex = new() { BatchBucket = "gs://test-bucket/output" } };
        var llm = new LlmSplitterTests.Fake(_ => """{"synopsis":"简介","tone":"平和","characters":[],"terms":[]}""");
        var handler = new BatchHandler();
        using var http = new HttpClient(handler);
        var stages = new ProjectStages(store, config)
        {
            Process = runner, Transcriber = new OpenRouterTranscriber(config, client), Llm = llm,
            TranslationService = new ProjectTranslation(store, config, llm)
            { BatchHttp = VertexBatchTests.Cloud(http), BatchDelay = (_, _) => Task.CompletedTask }
        };
        var real = new PipelineRunner(config, stages);
        var planner = new RunPlanner(store, config);
        var launched = await real.RunAsync(video, new(NoWait: true), ct: Ct);
        Assert.True(launched.Outcome == PipelineOutcome.WaitingForCloud, launched.Error);
        int calls = handler.Sent.Count;
        var plan = await planner.PlanAsync(video, new(), Ct);
        Assert.Equal(calls, handler.Sent.Count);
        Assert.Equal("收取批量结果", plan.StartText);
        var paths = store.GetPaths(video, 1);
        Assert.True((await ProjectOverview.ReadAsync(paths, plan, Ct)).HasPendingBatch);
        Assert.Equal(StageName.Translate, plan.First);
        var run = await real.RunAsync(video, new(), ct: Ct);
        Assert.True(run.Outcome == PipelineOutcome.Completed, run.Error);
        calls = handler.Sent.Count;
        Assert.Null((await planner.PlanAsync(video, new(), Ct)).First);
        Assert.False((await ProjectOverview.ReadAsync(paths, null, Ct)).HasPendingBatch);
        Assert.Equal(calls, handler.Sent.Count);
        Assert.Single(handler.Jobs);
    }

    private PipelineRunner OfflineRunner(AppSettings config, LlmSplitterTests.Fake llm, HttpClient batchHttp) =>
        new(config, new ProjectStages(store, config)
        {
            Process = runner, Transcriber = new OpenRouterTranscriber(config, client), Llm = llm,
            TranslationService = new ProjectTranslation(store, config, llm)
            { BatchHttp = VertexBatchTests.Cloud(batchHttp), BatchDelay = (_, _) => Task.CompletedTask }
        });

    [Fact]
    public async Task LimitedPipelineChecksThePlannedCompatibleRouteBeforeTranscription()
    {
        var config = settings with { Translate = LlmRoute.Parse("openai:local"), MaxCostPerRun = 1,
            OpenAiCompatible = new() { BaseUrl = "http://localhost:1234/v1" } };
        var llm = OfflineLlm();
        using var http = new HttpClient(new BatchHandler());
        var pipeline = OfflineRunner(config, llm, http);
        var result = await pipeline.RunAsync(video, new() { UseSettingsModels = true }, ct: Ct);
        Assert.Equal(PipelineOutcome.Failed, result.Outcome);
        Assert.Contains("上限设为 0", result.Error);
        Assert.Equal(0, api.Calls);
        Assert.Empty(llm.Requests);
        var zero = await pipeline.RunAsync(video, new(MaxCost: 0) { UseSettingsModels = true }, ct: Ct);
        Assert.Contains("输入和输出单价", zero.Error);
        Assert.Equal(0, api.Calls);
        Assert.Empty(llm.Requests);
    }

    [Theory]
    [InlineData(StageName.Segment)]
    [InlineData(StageName.Analyze)]
    [InlineData(StageName.Translate)]
    public async Task PipelineRefusesMissingAgyBeforeAnyTranscriptionOrLlmRequest(StageName stage)
    {
        var route = LlmRoute.Parse("antigravity:test-model:LOW");
        var config = settings with
        {
            Split = stage == StageName.Segment ? route : settings.Split,
            Analyze = stage == StageName.Analyze ? route : settings.Analyze,
            Translate = stage == StageName.Translate ? route : settings.Translate,
            Antigravity = new() { AgyPath = Path.Combine(dir.FullName, "missing.exe") }
        };
        var llm = OfflineLlm();
        using var http = new HttpClient(new BatchHandler());
        var result = await OfflineRunner(config, llm, http).RunAsync(video, new() { UseSettingsModels = true }, ct: Ct);
        Assert.Equal(PipelineOutcome.Failed, result.Outcome);
        Assert.Contains("找不到 agy", result.Error);
        Assert.Equal(StageStatus.Failed, result.Stages[StageName.Extract]);
        Assert.Equal(StageStatus.Pending, result.Stages[StageName.Transcribe]);
        Assert.Equal(0, api.Calls);
        Assert.Empty(llm.Requests);
    }

    [Fact]
    public async Task PipelineAllowsExportWithoutAgyButRejectsPlannedAntigravityTranslationEvenWithBatches()
    {
        string exe = Path.Combine(dir.FullName, "agy.exe");
        await File.WriteAllBytesAsync(exe, [], Ct);
        var config = settings with { Translate = LlmRoute.Parse("antigravity:test-model:LOW"), Antigravity = new() { AgyPath = exe } };
        var llm = OfflineLlm();
        using var http = new HttpClient(new BatchHandler());
        var offline = OfflineRunner(config, llm, http);
        var options = new PipelineOptions();
        var initial = await offline.RunAsync(video, options with { UseSettingsModels = true }, ct: Ct);
        Assert.True(initial.Outcome == PipelineOutcome.Completed, initial.Error);
        Assert.Contains(llm.Requests, request => request.Purpose == LlmPurpose.Translate);
        File.Delete(exe);
        string output = Assert.Single(initial.OutputFiles);
        File.Delete(output);

        var planner = new RunPlanner(store, config);
        var used = (api.Calls, llm.Requests.Count);
        Assert.Equal([StageName.Export], (await planner.PlanAsync(video, options, Ct)).Stages);
        var exported = await offline.RunAsync(video, options, ct: Ct);
        Assert.True(exported.Outcome == PipelineOutcome.Completed, exported.Error);
        Assert.True(File.Exists(output));
        Assert.Equal(used, (api.Calls, llm.Requests.Count));

        var project = await store.OpenOrCreateAsync(video, Ct);
        string batches = Path.Combine(store.GetPaths(project).DirectoryPath, "translate");
        Assert.NotEmpty(Directory.EnumerateFiles(batches, "*.json", SearchOption.AllDirectories));
        project.Stages[StageName.Translate] = project.Stages[StageName.Translate] with { Status = StageStatus.Failed };
        await store.SaveAsync(project, Ct);
        Assert.Contains(StageName.Translate, (await planner.PlanAsync(video, options, Ct)).Stages);
        var missing = await offline.RunAsync(video, options, ct: Ct);
        Assert.Equal(PipelineOutcome.Failed, missing.Outcome);
        Assert.Contains("找不到 agy", missing.Error);
        Assert.Equal(used, (api.Calls, llm.Requests.Count));
    }

    [Fact]
    public async Task PlannerDistinguishesSubscriptionRerunsIncludingGlossaryChanges()
    {
        string exe = Path.Combine(dir.FullName, "agy.exe");
        await File.WriteAllBytesAsync(exe, [], Ct);
        var config = settings with { Translate = LlmRoute.Parse("antigravity:test-model"), Antigravity = new() { AgyPath = exe } };
        using var http = new HttpClient(new BatchHandler());
        var initial = await OfflineRunner(config, OfflineLlm(), http).RunAsync(video, new() { UseSettingsModels = true }, ct: Ct);
        Assert.True(initial.Outcome == PipelineOutcome.Completed, initial.Error);
        var project = await store.OpenOrCreateAsync(video, Ct);
        project.EditorChangedIds = [1];
        await store.SaveAsync(project, Ct);
        var planner = new RunPlanner(store, config);
        var mixed = await planner.PlanAsync(video, new(FromStage: StageName.Segment), Ct);
        Assert.Equal([StageName.Segment, StageName.Analyze], mixed.PaidReruns);
        Assert.Equal([StageName.Translate], mixed.SubscriptionReruns);
        Assert.Equal(1, mixed.ReplacedEditCount);

        var bible = new BibleStore(store, config);
        var document = await bible.LoadAsync(project, Ct);
        await bible.SaveAsync(document, document.FileHash, document.Bible! with { Terms = [new("港", "港口")] }, Ct);
        project = await store.OpenOrCreateAsync(video, Ct);
        project.Stages[StageName.Translate] = project.Stages[StageName.Translate] with { Status = StageStatus.Pending };
        await store.SaveAsync(project, Ct);
        var glossary = await planner.PlanAsync(video, new(), Ct);
        Assert.True(glossary.GlossaryChanged);
        Assert.Empty(glossary.PaidReruns);
        Assert.Equal([StageName.Translate], glossary.SubscriptionReruns);
    }

    [Fact]
    public async Task ZeroLimitRefusesNewTranscriptionAndAllowsCompletedRun()
    {
        var config = settings with { MaxCostPerRun = 3 };
        var llm = OfflineLlm();
        using var http = new HttpClient(new BatchHandler());
        var pipeline = OfflineRunner(config, llm, http);
        var zero = new PipelineOptions(MaxCost: 0);
        var blocked = await pipeline.RunAsync(video, zero, ct: Ct);
        Assert.Contains("预算为零", blocked.Error);
        Assert.Equal(0, api.Calls);
        Assert.Empty(llm.Requests);
        Assert.Equal(PipelineOutcome.Completed, (await pipeline.RunAsync(video, new(), ct: Ct)).Outcome);
        var completed = (api.Calls, llm.Requests.Count);
        Assert.Equal(PipelineOutcome.Completed, (await pipeline.RunAsync(video, zero, ct: Ct)).Outcome);
        Assert.Equal(completed, (api.Calls, llm.Requests.Count));
    }

    [Fact]
    public async Task EndpointChangeRequiresAdoptionAndFreshTranslationBatches()
    {
        var first = settings with { OpenAiCompatible = new() { BaseUrl = "http://localhost:1234/v1" },
            Translate = LlmRoute.Parse("openai:same") };
        var second = first with { OpenAiCompatible = first.OpenAiCompatible with { BaseUrl = "https://example.invalid/v1" } };
        var adopt = new PipelineOptions { UseSettingsModels = true };
        using var http = new HttpClient(new BatchHandler());
        var oldModel = OfflineLlm();
        var run = await OfflineRunner(first, oldModel, http).RunAsync(video, adopt, ct: Ct);
        Assert.True(run.Outcome == PipelineOutcome.Completed, run.Error);
        var p = await store.OpenOrCreateAsync(video, Ct);
        string oldHash = p.Stages[StageName.Translate].InputHash!;
        Assert.Equal(first.OpenAiCompatible.Identity, p.Options.Translate.Endpoint);
        var nextModel = OfflineLlm();
        var planner = new RunPlanner(store, second);
        async Task VerifyBlocked(string oldIdentity)
        {
            var failed = await OfflineRunner(second, nextModel, http).RunAsync(video, new(), ct: Ct);
            Assert.Equal(PipelineOutcome.Failed, failed.Outcome);
            Assert.Contains(oldIdentity, failed.Error);
            Assert.Contains(second.OpenAiCompatible.Identity!, failed.Error);
            Assert.Contains("在项目页采用设置中的模型", failed.Error);
            Assert.Empty(nextModel.Requests);
        }
        await VerifyBlocked(first.OpenAiCompatible.Identity!);
        p.Options = p.Options with { Translate = p.Options.Translate with { Endpoint = null } };
        await store.SaveAsync(p, Ct);
        await VerifyBlocked("身份未知");
        var reviewed = await planner.PlanAsync(video, adopt, Ct);
        Assert.Equal(StageName.Translate, reviewed.First);
        Assert.Contains(StageName.Translate, reviewed.PaidReruns);
        var adopted = await planner.ApplySettingsModelsAsync(video, new(), reviewed, Ct);
        Assert.Equal(second.Translate, adopted.Options.Translate);
        // 即使编辑恢复路径提供旧批次，也要核对批次自身携带的端点指纹。
        var bible = await store.ReadBibleAsync(adopted, Ct);
        string newHash = ProjectTranslation.CompletionHash(adopted, await store.ReadCuesAsync(adopted, Ct), bible, second.Translate, settings.Anime);
        adopted.EditorCacheFallback = new(newHash, [oldHash]);
        await store.SaveAsync(adopted, Ct);
        var replay = await OfflineRunner(second, nextModel, http).RunAsync(video, new(), ct: Ct);
        Assert.True(replay.Outcome == PipelineOutcome.Completed, replay.Error);
        var batches = oldModel.Requests.Where(r => r.Purpose == LlmPurpose.Translate).ToArray();
        Assert.NotEmpty(batches);
        Assert.Equal(batches.Select(r => r.User), nextModel.Requests.Select(r => r.User));
        Assert.All(nextModel.Requests, r => Assert.Equal(second.Translate, r.Route));
        Assert.NotEqual(oldHash, (await store.OpenOrCreateAsync(video, Ct)).Stages[StageName.Translate].InputHash);
        Assert.Empty((await planner.PlanAsync(video, new(), Ct)).Stages);
    }

    [Fact]
    public async Task ResegmentationWarnsAboutSourceEdits()
    {
        using var http = new HttpClient(new BatchHandler());
        var real = OfflineRunner(settings, OfflineLlm(), http);
        Assert.Equal(PipelineOutcome.Completed, (await real.RunAsync(video, new(), ct: Ct)).Outcome);
        var p = await store.OpenOrCreateAsync(video, Ct);
        var editor = new EditorStore(store, settings);
        var force = new PipelineOptions(FromStage: StageName.Segment);
        var doc = await editor.LoadAsync(p, Ct);
        await editor.SaveAsync(p, doc.FileHash, [CueEditing.Source(doc.Cues[0], "原文校对")], Ct);
        var plan = await new RunPlanner(store, settings).PlanAsync(video, force, Ct);
        Assert.Contains("重新断句会替换校对页的 1 处人工修改", plan.RerunReason);
        Assert.Equal(PipelineOutcome.Completed, (await real.RunAsync(video, force, ct: Ct)).Outcome);
        // 确认框是唯一的保护，重新断句不留备份文件
        Assert.Empty(Directory.GetFiles(store.GetPaths(p).DirectoryPath, "cues-backup-*.json"));
    }

    private static LlmSplitterTests.Fake OfflineLlm() => new(r => r.Purpose == LlmPurpose.Analyze ?
        """{"synopsis":"简介","tone":"平和","characters":[],"terms":[]}""" :
        """{"items":[{"id":1,"zh":"你好"}]}""");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PartiallyTranslatedMergePlansAndFillsOnlyMergedCue(bool batch)
    {
        var config = settings with { Vertex = new() { BatchBucket = "gs://test-bucket/output" } };
        var cloud = new BatchHandler();
        using var http = new HttpClient(cloud);
        var llm = OfflineLlm();
        var pipeline = OfflineRunner(config, llm, http);
        var options = new PipelineOptions(Batch: batch);
        Assert.Equal(PipelineOutcome.Completed, (await pipeline.RunAsync(video, options, ct: Ct)).Outcome);
        var project = await store.OpenOrCreateAsync(video, Ct);
        var editor = new EditorStore(store, config);
        var doc = await editor.LoadAsync(project, Ct);
        var first = CueEditing.Translation(Assert.Single(doc.Cues), "人工半句") with { ReviewNote = CueEditing.SplitReview };
        var second = first with { Id = 2, Source = "第二句", StartMs = 10000, EndMs = 12000, TokenStart = first.TokenEnd };
        var untouched = second with { Id = 3, StartMs = 15000, EndMs = 18000, Source = "第三句" };
        var hash = await editor.SaveAsync(project, doc.FileHash, [first, second, untouched], Ct);
        second = CueEditing.Translation(second, "");
        hash = await editor.SaveAsync(project, hash, [first, second, untouched], Ct);
        var merged = CueEditing.Merge([first, second, untouched], new HashSet<int> { first.Id });
        await editor.SaveAsync(project, hash, merged, Ct);
        var planner = new RunPlanner(store, config);
        var plan = await planner.PlanAsync(video, options, Ct);
        Assert.Equal("补译 1 条", plan.StartText);
        Assert.Equal([first.Id], plan.MissingIds);
        var partial = (await store.ReadCuesAsync(project, Ct))[0];
        Assert.Equal("人工半句", partial.Translation);
        const string reason = "合并前有未翻译的部分，译文不完整";
        Assert.Contains(reason, CueEditing.Issue(partial, null, config.Anime));
        var manual = CueEditing.Translation(partial, "人工补全");
        Assert.False(ProjectTranslation.IsMissing(manual));
        Assert.DoesNotContain(reason, CueEditing.Issue(manual, null, config.Anime) ?? "");
        Assert.Equal(CueEditing.SplitReview, manual.ReviewNote);
        var before = (api.Calls, cloud.Sent.Count);
        int requests = llm.Requests.Count;
        var result = await pipeline.RunAsync(video, options, ct: Ct);
        Assert.True(result.Outcome == PipelineOutcome.Completed, result.Error);
        using var payload = JsonDocument.Parse(Assert.Single(llm.Requests.Skip(requests)).User);
        Assert.Equal(first.Id, Assert.Single(payload.RootElement.GetProperty("items").EnumerateArray()).GetProperty("id").GetInt32());
        Assert.Equal(before, (api.Calls, cloud.Sent.Count));
        var saved = await store.ReadCuesAsync(project, Ct);
        Assert.Equal(untouched, saved[1]);
        Assert.False(ProjectTranslation.IsMissing(saved[0]));
        Assert.DoesNotContain(reason, CueEditing.Issue(saved[0], null, config.Anime) ?? "");
        Assert.Equal(CueEditing.SplitReview, saved[0].ReviewNote);
        Assert.Empty((await planner.PlanAsync(video, options, Ct)).Stages);
    }

    public static TheoryData<bool, string> FinalizationCases
    {
        get
        {
            var data = new TheoryData<bool, string>();
            foreach (bool batch in new[] { false, true })
            foreach (string edit in new[] { "原文", "译文", "时间", "合并", "拆分", "删除", "采用修正", "局部重译" })
                data.Add(batch, edit);
            return data;
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task BibleAcceptanceTouchesOnlyAffectedMachineRowsAndCancellationKeepsTranslationStale(bool batch, bool cancel)
    {
        var config = settings with { Vertex = new() { BatchBucket = "gs://test-bucket/output" } };
        var cloud = new BatchHandler();
        using var http = new HttpClient(cloud);
        var options = new PipelineOptions(Batch: batch);
        var real = OfflineRunner(config, OfflineLlm(), http);
        Assert.Equal(PipelineOutcome.Completed, (await real.RunAsync(video, options, ct: Ct)).Outcome);
        var p = await store.OpenOrCreateAsync(video, Ct);
        Assert.NotNull(p.UsedBible);
        var editor = new EditorStore(store, config);
        var doc = await editor.LoadAsync(p, Ct);
        var rows = Enumerable.Range(1, 4).Select(i => doc.Cues[0] with { Id=i, StartMs=i*2000, EndMs=i*2000+1500,
            Source=i==2 ? "白天" : "港", Translation="旧译", Flags=i==4 ? CueFlags.Edited : CueFlags.None }).ToArray();
        await editor.SaveAsync(p, doc.FileHash, rows, Ct);
        var bible = new BibleStore(store, config);
        var before = await bible.LoadAsync(p, Ct);
        var edited = before.Bible! with { Terms=[new("港","港口")] };
        await bible.SaveAsync(before, before.FileHash, edited, Ct);
        var reviewed = await bible.LoadAsync(p, Ct);
        var planner = new RunPlanner(store, config);
        var plan = await planner.PlanAsync(video, options, Ct);
        Assert.Equal([StageName.Translate, StageName.Export], plan.Stages);
        Assert.Equal([StageName.Translate], plan.PaidReruns);
        Assert.Equal("从翻译继续", plan.StartText);
        Assert.Contains("术语表已修改", plan.RerunReason);
        Assert.Contains("术语页", plan.RerunReason);
        var impact = reviewed.Impact(edited);
        Assert.Equal([1,3,4], impact.Ids);
        Assert.Equal(1, impact.Edited);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        List<int> sent = [];
        var fake = new LlmSplitterTests.Fake(r =>
        {
            var id = JsonNode.Parse(r.User)!["items"]![0]!["id"]!.GetValue<int>();
            sent.Add(id);
            if (cancel && id == 3) stop.Cancel();
            return new JsonObject { ["items"] = new JsonArray(new JsonObject { ["id"] = id, ["zh"] = "新译" }) }.ToJsonString();
        });
        var work = new ProjectTranslation(store, config, fake);
        var run = work.TranslateBibleAsync(reviewed, false, null, stop.Token);
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        else
        {
            var result = await run;
            Assert.Equal((2,1), (result.Translated, result.SkippedEdited));
        }
        Assert.Equal([1,3], sent);
        var latest = await bible.LoadAsync(p, Ct);
        Assert.Equal(cancel, latest.Impact(latest.Bible!).Dirty);
        Assert.Equal(rows[1], latest.Cues[1]);
        Assert.Equal(rows[3], latest.Cues[3]);
        Assert.Equal(cancel ? rows[0].Translation : "新译", latest.Cues[0].Translation);
        var after = await planner.PlanAsync(video, options, Ct);
        if (cancel) Assert.Contains(StageName.Translate, after.Stages);
        else Assert.Equal([StageName.Export], after.Stages);
    }

    [Theory, MemberData(nameof(FinalizationCases))]
    public async Task EveryEditorOperationAdoptsVerifiedRealtimeOrLegacyBatchReceipt(bool batch, string edit)
    {
        api.Response = """{"words":[{"word":"Morning!","start":3,"end":3.5},{"word":"Evening!","start":18,"end":18.5}],"segments":[{"start":0,"end":19}],"usage":{"seconds":30,"cost":0.01}}""";
        var config = settings with { LlmMaxConcurrency = 1, Vertex = new() { BatchBucket = "gs://test-bucket/output" } };
        JsonArray Items(IEnumerable<int> ids) => new(ids.Select(id => (JsonNode)new JsonObject
            { ["id"] = id, ["zh"] = "测试译文", ["src_fix"] = edit == "采用修正" && id == 1 ? "Good morning!" : null }).ToArray());
        var cloud = new BatchHandler { Output = (_, _, req) => BatchHandler.Prediction(req, Items(BatchHandler.Payload(req).Items.Select(i => i.Id))) };
        using var http = new HttpClient(cloud);
        var llm = new LlmSplitterTests.Fake(r =>
        {
            if (r.Purpose == LlmPurpose.Analyze) return """{"synopsis":"简介","tone":"平和","characters":[],"terms":[]}""";
            using var payload = JsonDocument.Parse(r.User);
            var ids = payload.RootElement.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetInt32());
            return new JsonObject { ["items"] = Items(ids) }.ToJsonString();
        });
        var real = OfflineRunner(config, llm, http);
        var options = new PipelineOptions(Batch: batch);
        var setup = await real.RunAsync(video, options, ct: Ct);
        Assert.True(setup.Outcome == PipelineOutcome.Completed, setup.Error);
        var p = await store.OpenOrCreateAsync(video, Ct);
        if (batch)
        {
            p.Stages[StageName.Translate] = p.Stages[StageName.Translate] with { TranslationInputHash = null };
            await store.SaveAsync(p, Ct);
        }
        var editor = new EditorStore(store, config);
        var doc = await editor.LoadAsync(p, Ct);
        Assert.Equal(2, doc.Cues.Length);
        var c = doc.Cues[0];
        if (edit == "采用修正") Assert.Equal("Good morning!", c.SourceFix);
        if (edit == "局部重译")
            await new ProjectTranslation(store, config, llm).RetranslateAsync(video, [c.Id], null, null, null, Ct);
        else
        {
            var next = edit switch
            {
                "原文" => CueEditing.Replace(doc.Cues, CueEditing.Source(c, "早晨")),
                "译文" => CueEditing.Replace(doc.Cues, CueEditing.Translation(c, "早上好")),
                "时间" => CueEditing.Replace(doc.Cues, CueEditing.Timing(c, c.StartMs + 5, c.EndMs, p.Media.DurationMs)),
                "合并" => CueEditing.Merge(doc.Cues, new HashSet<int> { c.Id }),
                "拆分" => CueEditing.Split(doc.Cues, c.Id, 3, doc.Tokens, p.Media.AudioOffsetMs),
                "删除" => CueEditing.Delete(doc.Cues, new HashSet<int> { c.Id }),
                _ => CueEditing.Replace(doc.Cues, CueEditing.ApplySourceFix(c))
            };
            await editor.SaveAsync(p, doc.FileHash, next, Ct);
        }
        var before = (api.Calls, llm.Requests.Count, cloud.Sent.Count);
        Assert.Equal([StageName.Export], (await new RunPlanner(store, config).PlanAsync(video, options, Ct)).Stages);
        var replay = await real.RunAsync(video, options, ct: Ct);
        Assert.True(replay.Outcome == PipelineOutcome.Completed, replay.Error);
        Assert.Equal(before, (api.Calls, llm.Requests.Count, cloud.Sent.Count));
    }

    [Fact]
    public async Task LegacyManualBibleAlreadyOnDiskStartsAtTranslation()
    {
        using var http = new HttpClient(new BatchHandler());
        var llm = OfflineLlm();
        var pipeline = OfflineRunner(settings, llm, http);
        Assert.Equal(PipelineOutcome.Completed, (await pipeline.RunAsync(video, new(), ct: Ct)).Outcome);
        var p = await store.OpenOrCreateAsync(video, Ct);
        var old = await store.ReadBibleAsync(p, Ct);
        await store.WriteBibleAsync(p, old with { Terms = [new("朝", "晨间")] }, Ct);
        int analysisCalls = llm.Requests.Count(r => r.Purpose == LlmPurpose.Analyze);
        var plan = await new RunPlanner(store, settings).PlanAsync(video, new(), Ct);
        Assert.Equal([StageName.Translate, StageName.Export], plan.Stages);
        Assert.Equal([StageName.Translate], plan.PaidReruns);
        var history = new StageHistory();
        Assert.Equal(PipelineOutcome.Completed, (await pipeline.RunAsync(video, new(), history, Ct)).Outcome);
        Assert.Equal(plan.Stages, history.Executed);
        Assert.Equal(analysisCalls, llm.Requests.Count(r => r.Purpose == LlmPurpose.Analyze));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EditorFinalizationKeepsPaidStagesCurrent(bool batch)
    {
        var config = settings with { Vertex = new() { BatchBucket = "gs://test-bucket/output" } };
        var cloud = new BatchHandler();
        using var http = new HttpClient(cloud);
        var llm = OfflineLlm();
        var real = OfflineRunner(config, llm, http);
        var options = new PipelineOptions(Batch: batch);
        Assert.Equal(PipelineOutcome.Completed, (await real.RunAsync(video, options, ct: Ct)).Outcome);
        var project = await store.OpenOrCreateAsync(video, Ct);
        if (batch)
        {
            project.Stages[StageName.Translate] = project.Stages[StageName.Translate] with { TranslationInputHash = null };
            await store.SaveAsync(project, Ct);
        }
        var editor = new EditorStore(store, config);
        var planner = new RunPlanner(store, config);
        async Task CheckExportOnly()
        {
            var before = (api.Calls, llm.Requests.Count, cloud.Sent.Count);
            Assert.Equal([StageName.Export], (await planner.PlanAsync(video, options, Ct)).Stages);
            var replay = await real.RunAsync(video, options, ct: Ct);
            Assert.True(replay.Outcome == PipelineOutcome.Completed, replay.Error);
            Assert.Equal(before, (api.Calls, llm.Requests.Count, cloud.Sent.Count));
        }
        async Task Edit(Func<Cue[], Cue[]> change)
        {
            var opened = await editor.LoadAsync(project, Ct);
            await editor.SaveAsync(project, opened.FileHash, change(opened.Cues), Ct);
            await CheckExportOnly();
        }
        await Edit(c => [CueEditing.Source(c[0], "修正原文")]);
        await Edit(c => [CueEditing.Translation(c[0], "修改好的译文")]);
        await Edit(c => [CueEditing.Timing(c[0], c[0].StartMs + 3, c[0].EndMs, project.Media.DurationMs)]);
        await Edit(c => CueEditing.Split(c, c[0].Id, 2, [], 0));
        await Edit(c => CueEditing.Merge(c, new HashSet<int> { c[0].Id, c[1].Id }));
        await Edit(c => [CueEditing.ApplySourceFix(c[0] with { SourceFix = "采用修正" })]);
        var service = new ProjectTranslation(store, config, llm);
        Assert.Equal(1, (await service.RetranslateAsync(video, [1], "口语", null, null, Ct)).Applied);
        await CheckExportOnly();
        await Edit(c => CueEditing.Split(c, 1, 2, [], 0));
        var document = await editor.LoadAsync(project, Ct);
        var second = document.Cues[1] with { };
        await editor.SaveAsync(project, document.FileHash, CueEditing.Replace(document.Cues, CueEditing.Translation(document.Cues[0], "")), Ct);
        var fill = await planner.PlanAsync(video, options, Ct);
        Assert.Equal("补译 1 条", fill.StartText);
        Assert.Equal("补译 1 条", fill.RerunReason);
        Assert.Equal([StageName.Translate, StageName.Export], fill.Stages);
        int calls = llm.Requests.Count;
        var otherCalls = (api.Calls, cloud.Sent.Count);
        Assert.Equal(PipelineOutcome.Completed, (await real.RunAsync(video, options, ct: Ct)).Outcome);
        Assert.Equal(otherCalls, (api.Calls, cloud.Sent.Count));
        var request = Assert.Single(llm.Requests.Skip(calls));
        using var payload = JsonDocument.Parse(request.User);
        Assert.Equal(1, Assert.Single(payload.RootElement.GetProperty("items").EnumerateArray()).GetProperty("id").GetInt32());
        Assert.Equal(second, (await store.ReadCuesAsync(project, Ct))[1]);
        await Edit(c => CueEditing.Delete(c, new HashSet<int> { c[1].Id }));
        var changed = config with { Translate = config.Translate with { Model = "changed" } };
        Assert.Equal(StageName.Translate, (await new RunPlanner(store, changed).PlanAsync(video, options with { UseSettingsModels = true }, Ct)).First);
        var bible = await store.ReadBibleAsync(project, Ct);
        await store.WriteBibleAsync(project, bible with { Tone = "变化" }, Ct);
        Assert.Contains(StageName.Translate, (await planner.PlanAsync(video, options, Ct)).Stages);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CompletedTranslationSurvivesModeSwitchButDetectsChangedInputs(bool batchFirst)
    {
        var config = settings with { Vertex = new() { BatchBucket = "gs://test-bucket/output" } };
        var handler = new BatchHandler();
        using var http = new HttpClient(handler);
        var llm = OfflineLlm();
        var real = OfflineRunner(config, llm, http);
        var planner = new RunPlanner(store, config);
        var first = await real.RunAsync(video, new(Batch: batchFirst), ct: Ct);
        Assert.True(first.Outcome == PipelineOutcome.Completed, first.Error);
        if (batchFirst)
        {
            var legacy = await store.OpenOrCreateAsync(video, Ct);
            Assert.StartsWith("batch-write-", legacy.Stages[StageName.Translate].InputHash);
            legacy.Stages[StageName.Translate] = legacy.Stages[StageName.Translate] with { TranslationInputHash = null };
            await store.SaveAsync(legacy, Ct);
        }
        var before = (api.Calls, llm.Requests.Count, handler.Sent.Count);
        var other = new PipelineOptions(Batch: !batchFirst);
        Assert.Empty((await planner.PlanAsync(video, other, Ct)).Stages);
        var replay = await real.RunAsync(video, other, ct: Ct);
        Assert.True(replay.Outcome == PipelineOutcome.Completed, replay.Error);
        Assert.Equal(before, (api.Calls, llm.Requests.Count, handler.Sent.Count));

        var project = await store.OpenOrCreateAsync(video, Ct);
        var original = project.Options;
        project.Options = original with { Translate = original.Translate with { Model = "different" } };
        await store.SaveAsync(project, Ct);
        foreach (bool batch in new[] { true, false })
            Assert.Equal(StageName.Translate, (await planner.PlanAsync(video, new(Batch: batch), Ct)).First);
        project.Options = original;
        await store.SaveAsync(project, Ct);
        var cues = await store.ReadCuesAsync(project, Ct);
        cues[0].EndMs += 37;
        await store.WriteCuesAsync(project, cues, Ct);
        foreach (bool batch in new[] { true, false })
            Assert.Contains(StageName.Translate, (await planner.PlanAsync(video, new(Batch: batch), Ct)).Stages);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReexportAfterPreviewCannotEnterPaidStages(bool changeCues)
    {
        var handler = new BatchHandler();
        using var http = new HttpClient(handler);
        var llm = OfflineLlm();
        var real = OfflineRunner(settings, llm, http);
        var completed = await real.RunAsync(video, new(), ct: Ct);
        Assert.Equal(PipelineOutcome.Completed, completed.Outcome);
        var preview = await new RunPlanner(store, settings).PlanAsync(video, new(), Ct);
        Assert.Empty(preview.Stages);
        var project = await store.OpenOrCreateAsync(video, Ct);
        var paths = store.GetPaths(project);
        if (changeCues)
        {
            var cues = await store.ReadCuesAsync(project, Ct);
            cues[0].Source += "变";
            await store.WriteCuesAsync(project, cues, Ct);
        }
        else File.Delete(paths.Tokens);
        var before = (api.Calls, llm.Requests.Count, handler.Sent.Count);
        var session = new ProjectSession();
        await session.OpenAsync(video, settings, Ct);
        var host = new PipelineHost { CreateRunner = (_, _, _) => real };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            host.RunAsync(session, settings, new(), preview, new StageHistory(), Ct));
        Assert.Equal(before, (api.Calls, llm.Requests.Count, handler.Sent.Count));
        Assert.Contains("项目内容已变化，请重新确认处理步骤", error.Message);
    }

    [Fact]
    public async Task ProjectRoutesRemainPinnedUntilExplicitlyChanged()
    {
        var handler = new BatchHandler();
        using var http = new HttpClient(handler);
        var llm = OfflineLlm();
        Assert.Equal(PipelineOutcome.Completed, (await OfflineRunner(settings, llm, http).RunAsync(video, new(), ct: Ct)).Outcome);
        var changed = settings with { Stt = settings.Stt with { Model = "new-stt" }, Split = settings.Split with { Model = "new-split" },
            Analyze = settings.Analyze with { Model = "new-analyze" }, Translate = settings.Translate with { Model = "new-translate" } };
        var planner = new RunPlanner(store, changed);
        Assert.Empty((await planner.PlanAsync(video, new(), Ct)).Stages);
        var before = (api.Calls, llm.Requests.Count, handler.Sent.Count);
        Assert.Equal(PipelineOutcome.Completed, (await OfflineRunner(changed, llm, http).RunAsync(video, new(), ct: Ct)).Outcome);
        Assert.Equal(before, (api.Calls, llm.Requests.Count, handler.Sent.Count));
        var requested = new PipelineOptions { UseSettingsModels = true };
        var next = await planner.PlanAsync(video, requested, Ct);
        Assert.Equal(StageName.Transcribe, next.First);
        Assert.Equal([StageName.Transcribe, StageName.Segment, StageName.Analyze, StageName.Translate], next.PaidReruns);
        var applied = await planner.ApplySettingsModelsAsync(video, new(), next, Ct);
        Assert.Equal((changed.Stt, changed.Split, changed.Analyze, changed.Translate),
            (applied.Options.Stt, applied.Options.Split, applied.Options.Analyze, applied.Options.Translate));
        Assert.Equal(next.Stages, (await planner.PlanAsync(video, new(), Ct)).Stages);
        // CLI run 用同一个选项，在持锁的 Prepare 中落盘，然后执行。
        applied.Options = applied.Options with { Stt = settings.Stt, Split = settings.Split, Analyze = settings.Analyze, Translate = settings.Translate };
        await store.SaveAsync(applied, Ct);
        var rerun = await OfflineRunner(changed, llm, http).RunAsync(video, requested, ct: Ct);
        Assert.True(rerun.Outcome == PipelineOutcome.Completed, rerun.Error);
        var disk = await store.OpenOrCreateAsync(video, Ct);
        Assert.Equal((changed.Stt, changed.Split, changed.Analyze, changed.Translate),
            (disk.Options.Stt, disk.Options.Split, disk.Options.Analyze, disk.Options.Translate));
    }

    [Fact]
    public async Task MissingModelFieldsAreBackfilledWithoutInvalidatingPaidResults()
    {
        var config = settings with { Translate = settings.Translate with { Model = "archived-model" } };
        var otherStore = new ProjectStore(config, new MediaProbe(new(config), runner));
        await otherStore.OpenOrCreateAsync(video, Ct);
        using var http = new HttpClient(new BatchHandler());
        Assert.Equal(PipelineOutcome.Completed, (await OfflineRunner(config, OfflineLlm(), http).RunAsync(video, new(), ct: Ct)).Outcome);
        var path = otherStore.GetPaths(video, 1).Manifest;
        var json = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(path, Ct))!;
        json["options"]!.AsObject().Remove("translate");
        await File.WriteAllTextAsync(path, json.ToJsonString(), Ct);
        var repaired = await otherStore.OpenOrCreateAsync(video, Ct);
        Assert.Equal(config.Translate, repaired.Options.Translate);
        Assert.Contains("archived-model", await File.ReadAllTextAsync(path, Ct));
        Assert.Empty((await new RunPlanner(otherStore, config).PlanAsync(video, new(), Ct)).Stages);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BackfillingDifferentDefaultsPreservesOnlyVerifiedOldInputs(bool editCue)
    {
        using var http = new HttpClient(new BatchHandler());
        var llm = OfflineLlm();
        Assert.Equal(PipelineOutcome.Completed, (await OfflineRunner(settings, llm, http).RunAsync(video, new(), ct: Ct)).Outcome);
        var p = await store.OpenOrCreateAsync(video, Ct);
        if (editCue)
        {
            var cues = await store.ReadCuesAsync(p, Ct);
            cues[0].EndMs += 100;
            await store.WriteCuesAsync(p, cues, Ct);
        }
        var path = store.GetPaths(p).Manifest;
        var raw = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(path, Ct))!;
        foreach (string name in new[] { "stt", "split", "analyze", "translate" }) raw["options"]!.AsObject().Remove(name);
        await File.WriteAllTextAsync(path, raw.ToJsonString(), Ct);
        var config = settings with { Stt = settings.Stt with { Model = "updated-stt" }, Split = settings.Split with { Model = "updated-split" },
            Analyze = settings.Analyze with { Model = "updated-analysis" }, Translate = settings.Translate with { Model = "updated-translation" } };
        var migratedStore = new ProjectStore(config, new MediaProbe(new(config), runner));
        var preview = new RunPlanner(migratedStore, config);
        var before = await preview.PlanAsync(video, new(), Ct);
        Assert.Equal(editCue ? StageName.Translate : (StageName?)null, before.First);
        var filled = await migratedStore.OpenOrCreateAsync(video, Ct);
        Assert.Equal((config.Stt, config.Split, config.Analyze, config.Translate),
            (filled.Options.Stt, filled.Options.Split, filled.Options.Analyze, filled.Options.Translate));
        Assert.Equal(before.Stages, (await preview.PlanAsync(video, new(), Ct)).Stages);
    }

    [Fact]
    public async Task ArchivedRoundDirectoryVerifiesOldBatchWithoutTheJournal()
    {
        var config = settings with { Vertex = new() { BatchBucket = "gs://test-bucket/output" } };
        var server = new BatchHandler();
        using var http = new HttpClient(server);
        var llm = OfflineLlm();
        var real = OfflineRunner(config, llm, http);
        Assert.Equal(PipelineOutcome.Completed, (await real.RunAsync(video, new(Batch: true), ct: Ct)).Outcome);
        var project = await store.OpenOrCreateAsync(video, Ct);
        project.Stages[StageName.Translate] = project.Stages[StageName.Translate] with { TranslationInputHash = null };
        await store.SaveAsync(project, Ct);
        var folder = Path.Combine(store.GetPaths(project).DirectoryPath, "batch", "v2");
        File.Delete(Assert.Single(Directory.GetFiles(folder, "translate-*.json")));
        int calls = llm.Requests.Count;
        Assert.Null((await new RunPlanner(store, config).PlanAsync(video, new(), Ct)).First);
        Assert.Equal(PipelineOutcome.Completed, (await real.RunAsync(video, new(), ct: Ct)).Outcome);
        Assert.Equal(calls, llm.Requests.Count);
        Assert.Single(server.Jobs);
    }

    [Fact]
    public async Task InvalidStudioReferenceStopsPipelineBeforeUpstreamPaidWork()
    {
        var config = settings with { Translate = new(LlmProvider.AiStudio, "offline"), AiStudio = new() { ApiKey = SecretRef.Unconfigured } };
        var server = new BatchHandler();
        using var http = new HttpClient(server);
        var llm = OfflineLlm();
        var result = await OfflineRunner(config, llm, http).RunAsync(video, new() { UseSettingsModels = true }, ct: Ct);
        Assert.Equal(PipelineOutcome.Failed, result.Outcome);
        Assert.Contains("AI Studio", result.Error);
        Assert.Equal(0, api.Calls);
        Assert.Empty(llm.Requests);
        Assert.Empty(server.Sent);
    }

    [Fact]
    public async Task ReexportRewritesOutputWithProjectAndPipelineLocksHeld()
    {
        using var http = new HttpClient(new BatchHandler());
        var completed = await OfflineRunner(settings, OfflineLlm(), http).RunAsync(video, new(), ct: Ct);
        Assert.Equal(PipelineOutcome.Completed, completed.Outcome);
        var preview = await new RunPlanner(store, settings).PlanAsync(video, new(), Ct);
        var paths = store.GetPaths(video, 1);
        int writes = 0;
        var exporter = new Core.Export.ProjectExport(store, settings) { BeforeCommit = _ =>
        {
            Assert.Throws<IOException>(() => ProjectStore.Lock(paths));
            Assert.Throws<IOException>(() => ProjectStore.Lock(paths, ".pipeline.lock"));
            writes++;
        } };
        var result = await exporter.ReexportAsync(video, new(), preview, Ct);
        Assert.Equal(1, writes);
        Assert.False(result.Skipped);
        Assert.Equal(completed.OutputFiles, result.Files);
    }

    public void Dispose()
    {
        client.Dispose();
        Environment.SetEnvironmentVariable(env, null);
        dir.Delete(true);
    }
}
