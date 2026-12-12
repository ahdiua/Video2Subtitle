using System.CommandLine;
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
using Video2Subtitle.Core.Translation;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed partial class ProjectTranscriptionTests : IDisposable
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

    [Theory]
    [InlineData("", 0, 1)]
    [InlineData(",\"usage\":{\"seconds\":2}", 0, 1)]
    [InlineData(",\"usage\":{\"cost\":0}", 0, 0)]
    [InlineData(",\"usage\":{\"cost\":2}", 2, 0)]
    public async Task SttLedgerAndSummaryDistinguishMissingAndZero(string usage, int known, int unknown)
    {
        api.Response = "{\"words\":[],\"segments\":[]" + usage + "}";
        var progress = new SttProgressCapture();
        var result = await pipeline.TranscribeAsync(video, new(), progress, Ct);
        var path = result.Paths.SttLog;
        Assert.Equal(((decimal)known, unknown), await LlmCostBudget.ReadCostsAsync(path, null, false, Ct));
        Assert.Equal(((decimal)known, unknown), (result.Cost, result.UnknownCostRequests));
        Assert.Equal(unknown, progress.Last!.UnknownCostRequests);
        await File.AppendAllTextAsync(path, "{\"cost\":0}\n{}\n{\"cost\":null}\n", Ct);
        Assert.Equal(((decimal)known, unknown + 2), await LlmCostBudget.ReadCostsAsync(path, null, false, Ct));
        File.Delete(result.Paths.Tokens);
        var cached = await pipeline.TranscribeAsync(video, new(), progress, Ct);
        Assert.Equal((1, 0, 0m), (cached.CachedCount, cached.UnknownCostRequests, cached.Cost));
        Assert.Equal(0, progress.Last.UnknownCostRequests);
    }

    [Fact]
    public async Task RunCountsOnlySuccessfulChunksWithMissingCostAfterSplit()
    {
        api.MaxMs = 61000;
        api.Response = """{"words":[{"word":"Hello!","start":3,"end":3.5}],"segments":[{"start":0,"end":4}]}""";
        var output = new StringWriter();
        using var http = new HttpClient(new BatchHandler());
        var run = await OfflineRunner(settings, OfflineLlm(), http).RunAsync(video,
            new(Export: new(SubtitleLayout.SourceOnly)) { Proofread = false }, new PipelineCommands.ConsoleStages(output), Ct);
        Assert.True(run.Outcome == PipelineOutcome.Completed, run.Error);
        var log = store.GetPaths(video, 1).SttLog;
        var rows = await ReadSttAttemptsAsync(log);
        Assert.Contains((413, (decimal?)0m), rows);
        int successful = rows.Count(row => row.Status == 200);
        Assert.True(successful > 0);
        var costs = await LlmCostBudget.ReadCostsAsync(log, null, false, Ct);
        Assert.Equal((0m, successful), costs);
        Assert.Equal(costs.UnknownRows, run.UnknownCostRows);
        Assert.Contains($"，另有 {costs.UnknownRows} 次请求费用未知", output.ToString());
    }

    [Theory]
    [InlineData(429, 2, true)]
    [InlineData(503, 1, false)]
    public async Task RetryCostsFollowSuccessfulResponse(int status, int retries, bool hasCost)
    {
        api.RetryStatuses = Enumerable.Repeat((HttpStatusCode)status, retries).ToArray();
        api.Response = hasCost ? Api.Raw : """{"words":[],"segments":[],"usage":{"seconds":30}}""";
        var progress = new SttProgressCapture();
        var result = await pipeline.TranscribeAsync(video, new(), progress, Ct);
        decimal? cost = hasCost ? .01m : null;
        var expected = Enumerable.Repeat((status, (decimal?)0m), retries).Append((200, cost));
        Assert.Equal(expected, await ReadSttAttemptsAsync(result.Paths.SttLog));
        var totals = (cost ?? 0m, hasCost ? 0 : 1);
        Assert.Equal(totals, (result.Cost, result.UnknownCostRequests));
        Assert.Equal(totals, (progress.Last!.TotalCost, progress.Last.UnknownCostRequests));
        Assert.Equal(totals, await LlmCostBudget.ReadCostsAsync(result.Paths.SttLog, null, false, Ct));
    }

    [Fact]
    public async Task MalformedSuccessfulSttResponseReportsOneUnknownCost()
    {
        api.Response = "{";
        var progress = new SttProgressCapture();
        await Assert.ThrowsAsync<InvalidDataException>(() => pipeline.TranscribeAsync(video, new(), progress, Ct));
        Assert.Equal([(200, (decimal?)null)], await ReadSttAttemptsAsync(store.GetPaths(video, 1).SttLog));
        Assert.Equal((0m, 1), (progress.Last!.TotalCost, progress.Last.UnknownCostRequests));
    }

    private static async Task<(int Status, decimal? Cost)[]> ReadSttAttemptsAsync(string path) =>
        (await File.ReadAllLinesAsync(path, Ct)).Select(line =>
        {
            using var doc = JsonDocument.Parse(line);
            var cost = doc.RootElement.GetProperty("cost");
            return (doc.RootElement.GetProperty("statusCode").GetInt32(),
                cost.ValueKind == JsonValueKind.Null ? (decimal?)null : cost.GetDecimal());
        }).ToArray();

    private sealed class SttProgressCapture : IProgress<TranscriptionProgress>
    {
        internal TranscriptionProgress? Last { get; private set; }
        public void Report(TranscriptionProgress value) => Last = value;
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
        internal HttpStatusCode[] RetryStatuses = [];
        internal string Response = Raw;
        internal Action? BeforeSuccess;
        internal const string Raw = """{ "words":[{"word":"Hello!","start":3,"end":3.5}], "segments":[{"start":0,"end":4}],"usage":{"seconds":30,"cost":0.01} }""";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            int index = Interlocked.Increment(ref Calls) - 1;
            if (index < RetryStatuses.Length) return new(RetryStatuses[index]);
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
        Assert.True(replay.Skipped);
        Assert.Equal(0m, replay.Cost);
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
        File.Delete(first.Paths.Tokens);
        Assert.Equal(0, (await pipeline.TranscribeAsync(video, options, null, Ct)).CachedCount);
        var lecture = options with { Preset = Preset.Lecture };
        Assert.Equal(0, (await pipeline.TranscribeAsync(video, lecture, null, Ct)).CachedCount);
        Assert.True((await pipeline.TranscribeAsync(video, lecture with { Style = "clean" }, null, Ct)).Skipped);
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
        var cached = await pipeline.RunSttAsync(video, false, null, null, Ct);
        Assert.True(cached.Skipped);
        Assert.Equal(original.Tokens, cached.Tokens);
        Assert.Equal(calls, api.Calls);
        Assert.True(await pipeline.RunVadAsync(video, false, Ct));
        Assert.False((await pipeline.RunSttAsync(video, true, null, null, Ct)).Skipped);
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
        run.ApplicableStages = await stages.ApplicableStagesAsync(run, Ct);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingBatchUsesReceiptRouteAfterSettingsChange(bool switchToRealtime)
    {
        var config = settings with { TranslationMode = TranslationMode.Batch,
            Vertex = new() { BatchBucket = "gs://test-bucket/output" } };
        var llm = OfflineLlm();
        var handler = new BatchHandler();
        using var http = new HttpClient(handler);
        var real = OfflineRunner(config, llm, http);
        var launched = await real.RunAsync(video, new(NoWait: true), ct: Ct);
        Assert.True(launched.Outcome == PipelineOutcome.WaitingForCloud, launched.Error);
        int calls = handler.Sent.Count;
        var changed = switchToRealtime
            ? config with { Translate = LlmRoute.OpenRouterAnalysis, TranslationMode = TranslationMode.Realtime }
            : config with { Translate = config.Translate with { Model = "gemini-4-hydrogen" } };
        var planner = new RunPlanner(store, changed);
        var plan = await planner.PlanAsync(video, new(), Ct);
        Assert.Equal(calls, handler.Sent.Count);
        Assert.Equal("收取批量结果", plan.StartText);
        var paths = store.GetPaths(video, 1);
        Assert.True((await ProjectOverview.ReadAsync(paths, plan, true, Ct)).HasPendingBatch);
        Assert.Equal(StageName.Translate, plan.First);
        Assert.True(plan.WaitingForBatch);
        Assert.Equal(config.Translate, plan.PlannedOptions!.Translate);
        var run = await OfflineRunner(changed, llm, http).RunAsync(video, new(), ct: Ct);
        Assert.True(run.Outcome == PipelineOutcome.Completed, run.Error);
        var project = await store.OpenOrCreateAsync(video, Ct);
        Assert.Equal(config.Translate, project.Options.Translate);
        Assert.Equal(StageStatus.Done, project.Stages[StageName.Translate].Status);
        Assert.DoesNotContain(llm.Requests, r => r.Purpose == LlmPurpose.Translate);
        calls = handler.Sent.Count;
        Assert.Empty((await planner.PlanAsync(video, new(), Ct)).Stages);
        Assert.False((await ProjectOverview.ReadAsync(paths, null, true, Ct)).HasPendingBatch);
        Assert.Equal(calls, handler.Sent.Count);
        Assert.Single(handler.Jobs);
    }

    [Fact]
    public async Task PendingLegacyOverrideCollectsWithReceiptRouteAndRepairsManifest()
    {
        var config = settings with { TranslationMode = TranslationMode.Batch,
            Vertex = new() { BatchBucket = "gs://test-bucket/output" } };
        var receiptRoute = config.Translate with { Model = "gemini-4-hydrogen" };
        var llm = OfflineLlm();
        var handler = new BatchHandler { PollsBeforeFinish = 3 };
        using var http = new HttpClient(handler);
        var launched = await OfflineRunner(config with { Translate = receiptRoute }, llm, http)
            .RunAsync(video, new(NoWait: true), ct: Ct);
        Assert.True(launched.Outcome == PipelineOutcome.WaitingForCloud, launched.Error);

        var project = await store.OpenOrCreateAsync(video, Ct);
        var paths = store.GetPaths(project);
        var receipt = Assert.Single(await ProjectTranslation.ReadRunsAsync(Path.Combine(paths.DirectoryPath, "batch"), Ct)).Run;
        Assert.Equal(receiptRoute, receipt.Route);
        Assert.Equal(receipt.WriteHash, project.Stages[StageName.Translate].InputHash);
        project.Options = project.Options with { Translate = config.Translate };
        await store.SaveAsync(project, Ct);

        var planner = new RunPlanner(store, config);
        var preview = await planner.PlanAsync(video, new(), Ct);
        Assert.True(preview.WaitingForBatch);
        Assert.Equal(StageName.Translate, preview.First);
        Assert.Equal(receiptRoute, preview.PlannedOptions!.Translate);

        var service = new ProjectTranslation(store, config, llm) { BatchHttp = VertexBatchTests.Cloud(http) };
        var pending = await service.RunBatchAsync(video, noWait: true, routeOverride: LlmRoute.OpenRouterAnalysis, ct: Ct);
        Assert.Null(pending.Cues);
        Assert.Equal(config.Translate, (await store.OpenOrCreateAsync(video, Ct)).Options.Translate);

        var collected = await OfflineRunner(config, llm, http).RunAsync(video, new(), ct: Ct);
        Assert.True(collected.Outcome == PipelineOutcome.Completed, collected.Error);
        var finished = await store.OpenOrCreateAsync(video, Ct);
        Assert.Equal(receiptRoute, finished.Options.Translate);
        Assert.Equal(StageStatus.Done, finished.Stages[StageName.Translate].Status);
        Assert.DoesNotContain(llm.Requests, r => r.Purpose == LlmPurpose.Translate);
        Assert.Single(handler.Jobs);
        Assert.Empty((await planner.PlanAsync(video, new(), Ct)).Stages);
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
        var result = await pipeline.RunAsync(video, new(), ct: Ct);
        Assert.Equal(PipelineOutcome.Failed, result.Outcome);
        Assert.Contains("上限设为 0", result.Error);
        Assert.Equal(0, api.Calls);
        Assert.Empty(llm.Requests);
        var zero = await pipeline.RunAsync(video, new(MaxCost: 0), ct: Ct);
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
        var result = await OfflineRunner(config, llm, http).RunAsync(video, new(), ct: Ct);
        Assert.Equal(PipelineOutcome.Failed, result.Outcome);
        Assert.Contains("找不到 agy", result.Error);
        Assert.Equal(StageStatus.Failed, result.Stages[StageName.Extract]);
        Assert.Equal(StageStatus.Pending, result.Stages[StageName.Transcribe]);
        Assert.Equal(0, api.Calls);
        Assert.Empty(llm.Requests);
    }

    [Fact]
    public async Task CodexApiLoginBlocksPipelineBeforeSpeechRecognition()
    {
        var config = settings with { Translate = LlmRoute.Parse("codex:gpt-test:low"), Codex = new() { CodexPath = video } };
        var fake = new AntigravityTests.FakeProcess(_ => new(0, "", "Logged in using an API key"));
        var stages = new ProjectStages(store, config) { Process = fake, Transcriber = new OpenRouterTranscriber(config, client) };
        var result = await new PipelineRunner(config, stages).RunAsync(video, new(), ct: Ct);
        Assert.Equal(PipelineOutcome.Failed, result.Outcome);
        Assert.Contains("ChatGPT", result.Error);
        Assert.Equal(0, api.Calls);
        Assert.Equal(["login", "status"], Assert.Single(fake.Calls).ArgumentList);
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
        var initial = await offline.RunAsync(video, options, ct: Ct);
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
        var initial = await OfflineRunner(config, OfflineLlm(), http).RunAsync(video, new(), ct: Ct);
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
    public async Task EndpointChangePreservesCompletedWorkAndRejectsOldEndpointBatchesOnRetry()
    {
        var first = settings with { OpenAiCompatible = new() { BaseUrl = "http://localhost:1234/v1" },
            Translate = LlmRoute.Parse("openai:same") };
        var second = first with { OpenAiCompatible = first.OpenAiCompatible with { BaseUrl = "https://example.invalid/v1" } };
        using var http = new HttpClient(new BatchHandler());
        var oldModel = OfflineLlm();
        var run = await OfflineRunner(first, oldModel, http).RunAsync(video, new(), ct: Ct);
        Assert.True(run.Outcome == PipelineOutcome.Completed, run.Error);
        var p = await store.OpenOrCreateAsync(video, Ct);
        string oldHash = p.Stages[StageName.Translate].InputHash!;
        Assert.Equal(first.OpenAiCompatible.Identity, p.Options.Translate.Endpoint);
        var nextModel = OfflineLlm();
        var planner = new RunPlanner(store, second);
        var next = OfflineRunner(second, nextModel, http);
        Assert.Empty((await planner.PlanAsync(video, new(), Ct)).Stages);
        Assert.Equal(PipelineOutcome.Completed, (await next.RunAsync(video, new(), ct: Ct)).Outcome);
        Assert.Empty(nextModel.Requests);
        Assert.Equal(first.Translate, (await store.OpenOrCreateAsync(video, Ct)).Options.Translate);
        p.Stages[StageName.Translate] = p.Stages[StageName.Translate] with { Status = StageStatus.Failed };
        await store.SaveAsync(p, Ct);
        var reviewed = await planner.PlanAsync(video, new(), Ct);
        Assert.Equal(StageName.Translate, reviewed.First);
        Assert.Equal(second.Translate, reviewed.PlannedOptions!.Translate);
        var replay = await next.RunAsync(video, new(), ct: Ct);
        Assert.True(replay.Outcome == PipelineOutcome.Completed, replay.Error);
        var batches = oldModel.Requests.Where(r => r.Purpose == LlmPurpose.Translate).ToArray();
        Assert.NotEmpty(batches);
        Assert.Equal(batches.Select(r => r.User), nextModel.Requests.Select(r => r.User));
        Assert.All(nextModel.Requests, r => Assert.Equal(second.Translate, r.Route));
        var finished = await store.OpenOrCreateAsync(video, Ct);
        Assert.Equal(second.Translate, finished.Options.Translate);
        Assert.NotEqual(oldHash, finished.Stages[StageName.Translate].InputHash);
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
        var changed = config with { Translate = LlmRoute.OpenRouterAnalysis };
        var changedPlanner = new RunPlanner(store, changed);
        var fillWithNewRoute = await changedPlanner.PlanAsync(video, options, Ct);
        Assert.Equal([1], fillWithNewRoute.MissingIds);
        Assert.Equal(changed.Translate, fillWithNewRoute.PlannedOptions!.Translate);
        Assert.Equal(PipelineOutcome.Completed, (await OfflineRunner(changed, llm, http).RunAsync(video, options, ct: Ct)).Outcome);
        Assert.Equal(otherCalls, (api.Calls, cloud.Sent.Count));
        var request = Assert.Single(llm.Requests.Skip(calls));
        Assert.Equal(changed.Translate, request.Route);
        using var payload = JsonDocument.Parse(request.User);
        Assert.Equal(1, Assert.Single(payload.RootElement.GetProperty("items").EnumerateArray()).GetProperty("id").GetInt32());
        Assert.Equal(second, (await store.ReadCuesAsync(project, Ct))[1]);
        var filled = await store.OpenOrCreateAsync(video, Ct);
        Assert.Equal(config.Translate, filled.Options.Translate);
        Assert.Equal(StageStatus.Done, filled.Stages[StageName.Translate].Status);
        Assert.Empty((await changedPlanner.PlanAsync(video, options, Ct)).Stages);
        await Edit(c => CueEditing.Delete(c, new HashSet<int> { c[1].Id }));
        Assert.Empty((await new RunPlanner(store, changed).PlanAsync(video, options, Ct)).Stages);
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
    public async Task CompletedRoutesArePreservedUntilTheirStagesNeedToRun()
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
        var disk = await store.OpenOrCreateAsync(video, Ct);
        Assert.Equal((settings.Stt, settings.Split, settings.Analyze, settings.Translate),
            (disk.Options.Stt, disk.Options.Split, disk.Options.Analyze, disk.Options.Translate));
        var overview = await ProjectOverview.ReadAsync(store.GetPaths(disk), null, true, Ct);
        Assert.Equal([StageName.Transcribe, StageName.Segment, StageName.Analyze, StageName.Translate],
            overview.CompletedModelDifferences(changed));
        Assert.Empty(overview.CompletedModelDifferences(settings));

        File.Delete(store.GetPaths(disk).Bible);
        var next = await planner.PlanAsync(video, new(), Ct);
        Assert.Equal([StageName.Analyze, StageName.Translate, StageName.Export], next.Stages);
        Assert.Equal([StageName.Analyze, StageName.Translate], next.PaidReruns);
        Assert.Equal((settings.Stt, settings.Split, changed.Analyze, changed.Translate),
            (next.PlannedOptions!.Stt, next.PlannedOptions.Split, next.PlannedOptions.Analyze, next.PlannedOptions.Translate));
        var rerun = await OfflineRunner(changed, llm, http).RunAsync(video, new(), ct: Ct);
        Assert.True(rerun.Outcome == PipelineOutcome.Completed, rerun.Error);
        Assert.Equal([changed.Analyze, changed.Translate], llm.Requests.Skip(before.Item2).Select(r => r.Route));
        disk = await store.OpenOrCreateAsync(video, Ct);
        Assert.Equal((settings.Stt, settings.Split, changed.Analyze, changed.Translate),
            (disk.Options.Stt, disk.Options.Split, disk.Options.Analyze, disk.Options.Translate));
        Assert.Empty((await planner.PlanAsync(video, new(), Ct)).Stages);
    }

    private static BatchInput TranslationInput(LlmRequest request) =>
        JsonSerializer.Deserialize(request.User.Split("【本批请求】\n", StringSplitOptions.None)[^1],
            TranslationText.Json.BatchInput)!;

    private static string TranslateAnswer(LlmRequest request) => JsonSerializer.Serialize(
        new TranslationAnswer(TranslationInput(request).Items.Select(i => new TranslationItem(i.Id, $"译文{i.Id}")).ToArray()),
        TranslationText.Json.TranslationAnswer);

    [Theory]
    [InlineData(false, 26, false)]
    [InlineData(true, 81, false)]
    [InlineData(false, 26, true)]
    [InlineData(true, 81, true)]
    public async Task InterruptedTranslationReusesValidatedBatchesAfterModelChange(bool fullContext, int failedId, bool force)
    {
        var original = settings with { LlmMaxConcurrency = 1 };
        var changed = original with { Translate = LlmRoute.OpenRouterAnalysis };
        var options = new PipelineOptions(FromStage: force ? StageName.Translate : null) { FullContext = fullContext };
        await pipeline.TranscribeAsync(video, new(), null, Ct);
        await new Core.Segmentation.ProjectSegmentation(store, original, OfflineLlm())
            .RunAsync(video, null, false, Core.Segmentation.SplitFormat.Ids, false, Ct);
        var project = await store.OpenOrCreateAsync(video, Ct);
        await store.WriteCuesAsync(project, Enumerable.Range(1, 130).Select(i => new Cue
        { Id = i, StartMs = i * 900, EndMs = i * 900 + 700, Source = $"Question {i}?" }).ToArray(), Ct);
        var first = new LlmSplitterTests.Fake(r =>
        {
            if (r.Purpose == LlmPurpose.Analyze) return """{"synopsis":"简介","tone":"平和","characters":[],"terms":[]}""";
            if (TranslationInput(r).Items[0].Id == failedId) throw new HttpRequestException("429", null, HttpStatusCode.TooManyRequests);
            return TranslateAnswer(r);
        });
        using var http = new HttpClient(new BatchHandler());
        var stopped = await OfflineRunner(original, first, http).RunAsync(video, options, ct: Ct);
        Assert.Equal(PipelineOutcome.Failed, stopped.Outcome);
        var before = await store.OpenOrCreateAsync(video, Ct);
        Assert.Equal(StageStatus.Failed, before.Stages[StageName.Translate].Status);
        Assert.Equal(original.Translate, before.Options.Translate);
        var completed = first.Requests.Where(r => r.Purpose == LlmPurpose.Translate)
            .Select(r => TranslationInput(r).Items[0].Id).Where(id => id != failedId).ToArray();
        Assert.NotEmpty(completed);

        if (!fullContext)
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            var interrupted = new LlmSplitterTests.Fake(_ =>
            {
                cancel.Cancel();
                throw new OperationCanceledException(cancel.Token);
            });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                OfflineRunner(changed, interrupted, http).RunAsync(video, options, ct: cancel.Token));
            Assert.Equal(failedId, TranslationInput(Assert.Single(interrupted.Requests)).Items[0].Id);
        }
        var resume = new LlmSplitterTests.Fake(TranslateAnswer);
        var planner = new RunPlanner(store, changed);
        Assert.Equal(changed.Translate, (await planner.PlanAsync(video, options, Ct)).PlannedOptions!.Translate);
        var result = await OfflineRunner(changed, resume, http).RunAsync(video, options, ct: Ct);
        Assert.True(result.Outcome == PipelineOutcome.Completed, result.Error);
        Assert.Equal(fullContext ? [81, 121] : [26], resume.Requests.Select(r => TranslationInput(r).Items[0].Id));
        Assert.All(resume.Requests, r => Assert.Equal(changed.Translate, r.Route));
        var after = await store.OpenOrCreateAsync(video, Ct);
        Assert.Equal(before.TranslationCacheGeneration, after.TranslationCacheGeneration);
        Assert.Equal(changed.Translate, after.Options.Translate);
        Assert.Equal(StageStatus.Done, after.Stages[StageName.Translate].Status);
        Assert.Empty((await planner.PlanAsync(video, options with { FromStage = null }, Ct)).Stages);
    }

    [Fact]
    public async Task OrdinaryCompletionClearsInterruptedForceAndNextForceRetranslatesOnlyAutomaticLines()
    {
        api.Response = """{"words":[{"word":"Morning!","start":3,"end":3.5},{"word":"Evening!","start":18,"end":18.5}],"segments":[{"start":0,"end":19}],"usage":{"seconds":30,"cost":0.01}}""";
        var config = settings with { LlmMaxConcurrency = 1 };
        var changed = config with { Translate = LlmRoute.OpenRouterAnalysis };
        using var http = new HttpClient(new BatchHandler());
        var first = new LlmSplitterTests.Fake(r => r.Purpose switch
        {
            LlmPurpose.Analyze => """{"synopsis":"简介","tone":"平和","characters":[],"terms":[]}""",
            LlmPurpose.Translate => TranslateAnswer(r),
            _ => """{"groups":[]}"""
        });
        Assert.Equal(PipelineOutcome.Completed, (await OfflineRunner(config, first, http).RunAsync(video, new(), ct: Ct)).Outcome);
        var project = await store.OpenOrCreateAsync(video, Ct);
        var editor = new EditorStore(store, config);
        var doc = await editor.LoadAsync(project, Ct);
        await editor.SaveAsync(project, doc.FileHash, [CueEditing.Translation(doc.Cues[0], "人工译文"), doc.Cues[1]], Ct);
        var forced = new PipelineOptions(FromStage: StageName.Translate);
        var planner = new RunPlanner(store, changed);
        var plan = await planner.PlanAsync(video, forced, Ct);
        Assert.Equal(InputChange.Forced, plan.Change);
        Assert.Equal("按要求从翻译重跑", plan.RerunReason);
        Assert.Equal([StageName.Translate], plan.PaidReruns);
        var abort = new LlmSplitterTests.Fake(_ => throw new HttpRequestException("429", null, HttpStatusCode.TooManyRequests));
        Assert.Equal(PipelineOutcome.Failed, (await OfflineRunner(changed, abort, http).RunAsync(video, forced, ct: Ct)).Outcome);
        Assert.NotNull((await store.OpenOrCreateAsync(video, Ct)).ForcedRun);

        var client = new LlmSplitterTests.Fake(TranslateAnswer);
        var runner = OfflineRunner(changed, client, http);
        Assert.Equal(PipelineOutcome.Completed, (await runner.RunAsync(video, new(), ct: Ct)).Outcome);
        Assert.Null((await store.OpenOrCreateAsync(video, Ct)).ForcedRun);
        Assert.Equal(PipelineOutcome.Completed, (await runner.RunAsync(video, forced, ct: Ct)).Outcome);
        Assert.Equal(2, client.Requests.Count);
        Assert.All(client.Requests, r =>
        {
            Assert.Equal(changed.Translate, r.Route);
            Assert.Equal(2, Assert.Single(TranslationInput(r).Items).Id);
        });
        var final = await store.OpenOrCreateAsync(video, Ct);
        Assert.Equal(changed.Translate, final.Options.Translate);
        Assert.Equal("人工译文", (await store.ReadCuesAsync(final, Ct))[0].Translation);
        Assert.Null(final.ForcedRun);
    }

    [Fact]
    public async Task CliLegacyModelFlagIsHiddenAndDoesNotReplaceCompletedRoutes()
    {
        using var http = new HttpClient(new BatchHandler());
        Assert.Equal(PipelineOutcome.Completed, (await OfflineRunner(settings, OfflineLlm(), http).RunAsync(video, new(), ct: Ct)).Outcome);
        var before = await store.OpenOrCreateAsync(video, Ct);
        var current = settings with { Translate = LlmRoute.OpenRouterAnalysis };
        var cliSettings = new SettingsStore(Path.Combine(dir.FullName, "settings.json"));
        await cliSettings.SaveAsync(current, Ct);
        var root = new RootCommand { PipelineCommands.Create(true, cliSettings) };
        using var output = new StringWriter();
        var invocation = new InvocationConfiguration { Output = output, Error = output };
        Assert.Equal(0, await root.Parse(["run", "--help"]).InvokeAsync(invocation, Ct));
        Assert.DoesNotContain("--use-settings-models", output.ToString());
        output.GetStringBuilder().Clear();
        Assert.Equal(0, await root.Parse(["run", video, "--use-settings-models", "--max-cost", "0"]).InvokeAsync(invocation, Ct));
        Assert.Equal("模型已默认跟随设置，此选项不再需要；要用新模型重做已完成的阶段，请用 --from-stage",
            Assert.Single(output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)));
        var after = await store.OpenOrCreateAsync(video, Ct);
        Assert.Equal(before.Options.Translate, after.Options.Translate);
        Assert.Equal(before.Stages[StageName.Translate], after.Stages[StageName.Translate]);
    }

    [Fact]
    public async Task CliTranslateRouteOverridesSettingsWhenTranslating()
    {
        using var http = new HttpClient(new BatchHandler());
        Assert.Equal(PipelineOutcome.Completed, (await OfflineRunner(settings, OfflineLlm(), http).RunAsync(video, new(), ct: Ct)).Outcome);
        var cliSettings = new SettingsStore(Path.Combine(dir.FullName, "settings.json"));
        await cliSettings.SaveAsync(settings, Ct);
        var fake = new LlmSplitterTests.Fake(TranslateAnswer);
        var root = new RootCommand { TranslationCommands.Translate(cliSettings, fake) };
        const string route = "openrouter:cli-override";
        Assert.Equal(0, await root.Parse(["translate", video, "--route", route]).InvokeAsync(null, Ct));
        Assert.Empty(fake.Requests);
        Assert.Equal(0, await root.Parse(["translate", video, "--force", "--route", route]).InvokeAsync(null, Ct));
        Assert.Equal(LlmRoute.Parse(route), Assert.Single(fake.Requests).Route);
        Assert.Equal(LlmRoute.Parse(route), (await store.OpenOrCreateAsync(video, Ct)).Options.Translate);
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
        var result = await OfflineRunner(config, llm, http).RunAsync(video, new(), ct: Ct);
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

    [Fact]
    public async Task BilingualPlanApplicableContainsAllSevenStages()
    {
        StageName[] all = StageApplicability.ApplicableStages(SubtitleLayout.TranslationAbove);
        Assert.Equal(7, all.Length);
        Assert.DoesNotContain(StageName.Proofread, all);
        var planner = new RunPlanner(store, settings);
        var fresh = await planner.PlanAsync(video, new(), Ct);
        Assert.Equal(all, fresh.Applicable);
        Assert.Equal(all, fresh.Stages);

        using var http = new HttpClient(new BatchHandler());
        var completed = await OfflineRunner(settings, OfflineLlm(), http).RunAsync(video, new(), ct: Ct);
        Assert.Equal(PipelineOutcome.Completed, completed.Outcome);
        Assert.Equal(all, completed.Stages.Keys);
        var done = await planner.PlanAsync(video, new(), Ct);
        Assert.Equal(all, done.Applicable);
        Assert.Empty(done.Stages);
    }

    [Fact]
    public async Task SourceOnlyPlanExecutionAndCliSkipAnalysisAndTranslation()
    {
        StageName[] expected = [StageName.Extract, StageName.Vad, StageName.Transcribe, StageName.Segment, StageName.Export];
        var sourceOnly = new PipelineOptions(Export: new(SubtitleLayout.SourceOnly)) { Proofread = false };

        // 1. 批量模式 + OpenRouter 路由（平时会报「批量只支持 Vertex」），仅原文计划不报错；
        //    无密钥的 OpenAI 兼容端点和缺 agy 的 Antigravity 翻译/分析路由在仅原文下也不报错。
        var batchOpenRouter = settings with
        {
            TranslationMode = TranslationMode.Batch,
            Split = LlmRoute.OpenRouterSplit,
            Analyze = LlmRoute.OpenRouterAnalysis,
            Translate = LlmRoute.OpenRouterAnalysis
        };
        var batchPlan = await new RunPlanner(store, batchOpenRouter).PlanAsync(video, sourceOnly, Ct);
        Assert.Equal(expected, batchPlan.Stages);
        Assert.Equal(expected, batchPlan.Applicable);
        Assert.Empty(batchPlan.PaidReruns);
        Assert.Empty(batchPlan.SubscriptionReruns);
        await Assert.ThrowsAsync<ArgumentException>(() => new RunPlanner(store, batchOpenRouter).PlanAsync(video, new(), Ct));

        var missingCompatible = settings with
        {
            Split = LlmRoute.OpenRouterSplit,
            Analyze = LlmRoute.Parse("openai:fixture"),
            Translate = LlmRoute.Parse("openai:fixture"),
            OpenAiCompatible = new()
        };
        var compatiblePlan = await new RunPlanner(store, missingCompatible).PlanAsync(video, sourceOnly, Ct);
        Assert.Equal(expected, compatiblePlan.Stages);
        Assert.Equal("", WorkspaceSettings.KeyErrorFor(missingCompatible, new(), compatiblePlan).Message);

        var missingAgy = settings with
        {
            Split = LlmRoute.OpenRouterSplit,
            Analyze = LlmRoute.Parse("antigravity:gemini-4-hydrogen"),
            Translate = LlmRoute.Parse("antigravity:gemini-4-hydrogen"),
            Antigravity = new() { AgyPath = Path.Combine(dir.FullName, "missing-agy.exe") }
        };
        var agyPlan = await new RunPlanner(store, missingAgy).PlanAsync(video, sourceOnly, Ct);
        Assert.Equal(expected, agyPlan.Stages);
        Assert.Equal("", WorkspaceSettings.KeyErrorFor(missingAgy, new(), agyPlan).Message);

        // 2. FromStage 为 Analyze 或 Translate 时，RunPlanner 与 PipelineRunner 均抛 StageNotNeededForSourceOnly。
        foreach (var skipped in new[] { StageName.Analyze, StageName.Translate })
        {
            string message = $"当前布局只出原文，不需要{WorkspaceProgress.Name(skipped)}。";
            var plannerError = await Assert.ThrowsAsync<ArgumentException>(() =>
                new RunPlanner(store, settings).PlanAsync(video, sourceOnly with { FromStage = skipped }, Ct));
            Assert.Equal(message, plannerError.Message);

            using var unusedHttp = new HttpClient(new BatchHandler());
            var runnerError = await Assert.ThrowsAsync<ArgumentException>(() =>
                OfflineRunner(settings, OfflineLlm(), unusedHttp).RunAsync(video, sourceOnly with { FromStage = skipped }, ct: Ct));
            Assert.Equal(message, runnerError.Message);
        }

        // 3. 执行仅原文流水线：不调用 Analyze / Translate，ConsoleStages 不打印它们，导出仅原文字幕。
        var llm = OfflineLlm();
        using var http = new HttpClient(new BatchHandler());
        using var consoleOut = new StringWriter();
        var runResult = await OfflineRunner(missingAgy, llm, http).RunAsync(video, sourceOnly, new PipelineCommands.ConsoleStages(consoleOut), Ct);
        Assert.True(runResult.Outcome == PipelineOutcome.Completed, runResult.Error);
        Assert.Equal(expected, runResult.Stages.Keys);
        Assert.DoesNotContain(StageName.Analyze, runResult.Stages.Keys);
        Assert.DoesNotContain(StageName.Translate, runResult.Stages.Keys);
        Assert.DoesNotContain(llm.Requests, r => r.Purpose is LlmPurpose.Analyze or LlmPurpose.Translate);
        Assert.DoesNotContain("Analyze", consoleOut.ToString());
        Assert.DoesNotContain("Translate", consoleOut.ToString());
        string assPath = Assert.Single(runResult.OutputFiles);
        string ass = await File.ReadAllTextAsync(assPath, Ct);
        Assert.Contains("Hello!", ass);
        Assert.DoesNotContain("你好", ass);
        var project = await store.OpenOrCreateAsync(video, Ct);
        Assert.False(File.Exists(store.GetPaths(project).Bible));
        Assert.Equal(SubtitleLayout.SourceOnly, project.Options.Layout);

        // 4. 已完成的仅原文项目强制从 Transcribe 重跑时，PaidReruns 不含 Analyze 和 Translate。
        var rerunPlan = await new RunPlanner(store, settings).PlanAsync(video, sourceOnly with { FromStage = StageName.Transcribe }, Ct);
        Assert.Equal([StageName.Transcribe, StageName.Segment, StageName.Export], rerunPlan.Stages);
        Assert.Equal([StageName.Transcribe, StageName.Segment], rerunPlan.PaidReruns);
        Assert.Empty(rerunPlan.SubscriptionReruns);

        // 5. CLI：run --help 说明、--from-stage 报错、run --layout source-only 命中缓存正常退出、单独 translate 不受布局影响。
        var cliSettings = new SettingsStore(Path.Combine(dir.FullName, "cli-settings.json"));
        await cliSettings.SaveAsync(settings, Ct);
        var root = new RootCommand { PipelineCommands.Create(true, cliSettings) };
        using var helpOut = new StringWriter();
        var helpInv = new InvocationConfiguration { Output = helpOut, Error = helpOut };
        Assert.Equal(0, await root.Parse(["run", "--help"]).InvokeAsync(helpInv, Ct));
        Assert.Contains("--no-proofread", helpOut.ToString());

        Assert.Equal(1, await root.Parse(["run", video, "--layout", "source-only", "--no-proofread", "--from-stage", "translate"]).InvokeAsync(null, Ct));
        Assert.Equal(0, await root.Parse(["run", video, "--layout", "source-only", "--no-proofread", "--max-cost", "0"]).InvokeAsync(null, Ct));

        await store.WriteBibleAsync(project, new("简介", "平和", [], []), Ct);
        var standaloneLlm = OfflineLlm();
        var translateRoot = new RootCommand { TranslationCommands.Translate(cliSettings, standaloneLlm) };
        Assert.Equal(0, await translateRoot.Parse(["translate", video]).InvokeAsync(null, Ct));
        Assert.Contains(standaloneLlm.Requests, r => r.Purpose == LlmPurpose.Translate);
    }

    [Fact]
    public async Task BilingualProjectSwitchesToSourceOnlyAndBackWithoutInvalidatingTranslation()
    {
        StageName[] all = StageApplicability.ApplicableStages(SubtitleLayout.TranslationAbove);
        StageName[] sourceOnlyStages = [StageName.Extract, StageName.Vad, StageName.Transcribe, StageName.Segment, StageName.Export];
        var llm = OfflineLlm();
        using var http = new HttpClient(new BatchHandler());
        var runnerService = OfflineRunner(settings, llm, http);
        var planner = new RunPlanner(store, settings);

        var first = await runnerService.RunAsync(video, new(), ct: Ct);
        Assert.True(first.Outcome == PipelineOutcome.Completed, first.Error);
        var before = (api.Calls, llm.Requests.Count);

        // 改成仅原文：只需重新导出，不产生付费重跑；不删除也不作废已有的分析与翻译。
        var toSourceOnly = new PipelineOptions(Export: new(SubtitleLayout.SourceOnly));
        var planToSourceOnly = await planner.PlanAsync(video, toSourceOnly, Ct);
        Assert.Equal([StageName.Export], planToSourceOnly.Stages);
        Assert.Equal(sourceOnlyStages, planToSourceOnly.Applicable);
        Assert.Empty(planToSourceOnly.PaidReruns);
        Assert.Empty(planToSourceOnly.SubscriptionReruns);

        var exportedSourceOnly = await runnerService.RunAsync(video, toSourceOnly, ct: Ct);
        Assert.True(exportedSourceOnly.Outcome == PipelineOutcome.Completed, exportedSourceOnly.Error);
        Assert.Equal(before, (api.Calls, llm.Requests.Count));
        Assert.Equal(sourceOnlyStages, exportedSourceOnly.Stages.Keys);
        string assPath = Assert.Single(exportedSourceOnly.OutputFiles);
        string sourceOnlyAss = await File.ReadAllTextAsync(assPath, Ct);
        Assert.Contains("Hello!", sourceOnlyAss);
        Assert.DoesNotContain("你好", sourceOnlyAss);
        var project = await store.OpenOrCreateAsync(video, Ct);
        Assert.Equal(StageStatus.Done, project.Stages[StageName.Analyze].Status);
        Assert.Equal(StageStatus.Done, project.Stages[StageName.Translate].Status);
        Assert.True(File.Exists(store.GetPaths(project).Bible));

        // 术语变化和缺译文在仅原文布局下不触发 BibleHint 或 MissingIds。
        var savedBible = await store.ReadBibleAsync(project, Ct);
        await store.WriteBibleAsync(project, savedBible with { Tone = "已改动" }, Ct);
        var afterBibleEdit = await planner.PlanAsync(video, toSourceOnly, Ct);
        Assert.Empty(afterBibleEdit.Stages);
        Assert.False(afterBibleEdit.GlossaryChanged);
        Assert.Empty(afterBibleEdit.MissingIds);
        await store.WriteBibleAsync(project, savedBible, Ct);

        // 改回双语：译文依然有效，计划只需重新导出。
        var toBilingual = new PipelineOptions(Export: new(SubtitleLayout.TranslationAbove));
        var planBack = await planner.PlanAsync(video, toBilingual, Ct);
        Assert.Equal([StageName.Export], planBack.Stages);
        Assert.Equal(all, planBack.Applicable);
        Assert.Empty(planBack.PaidReruns);
        Assert.Empty(planBack.SubscriptionReruns);

        var exportedBilingual = await runnerService.RunAsync(video, toBilingual, ct: Ct);
        Assert.True(exportedBilingual.Outcome == PipelineOutcome.Completed, exportedBilingual.Error);
        Assert.Equal(before, (api.Calls, llm.Requests.Count));
        Assert.Equal(all, exportedBilingual.Stages.Keys);
        string bilingualAss = await File.ReadAllTextAsync(Assert.Single(exportedBilingual.OutputFiles), Ct);
        Assert.Contains("你好", bilingualAss);
    }

    [Fact]
    public async Task SourceOnlyWithPendingCloudBatchStillCollectsTranslation()
    {
        var config = settings with { Vertex = new() { BatchBucket = "gs://test-bucket/output" } };
        var handler = new BatchHandler();
        using var http = new HttpClient(handler);
        var llm = OfflineLlm();
        var runnerService = OfflineRunner(config, llm, http);
        var planner = new RunPlanner(store, config);

        // 1. 发起云端批量任务并停在等待收集。
        var submitted = await runnerService.RunAsync(video, new(Batch: true, NoWait: true), ct: Ct);
        Assert.Equal(PipelineOutcome.WaitingForCloud, submitted.Outcome);

        // 2. 切到仅原文：因有未收回的批量任务，Translate 仍适用，Analyze 不适用。
        var sourceOnly = new PipelineOptions(Export: new(SubtitleLayout.SourceOnly));
        var collectPlan = await planner.PlanAsync(video, sourceOnly, Ct);
        Assert.True(collectPlan.WaitingForBatch);
        Assert.Equal([StageName.Extract, StageName.Vad, StageName.Transcribe, StageName.Segment, StageName.Translate, StageName.Export],
            collectPlan.Applicable);
        Assert.Equal([StageName.Translate, StageName.Export], collectPlan.Stages);
        await Assert.ThrowsAsync<ArgumentException>(() => planner.PlanAsync(video, sourceOnly with { FromStage = StageName.Analyze }, Ct));

        // 3. 执行收集：完成翻译收集并导出仅原文，不再调用 Analyze。
        int llmBefore = llm.Requests.Count;
        var collected = await runnerService.RunAsync(video, sourceOnly, ct: Ct);
        Assert.True(collected.Outcome == PipelineOutcome.Completed, collected.Error);
        Assert.Contains(StageName.Translate, collected.Stages.Keys);
        Assert.DoesNotContain(StageName.Analyze, collected.Stages.Keys);
        Assert.Equal(llmBefore, llm.Requests.Count);
        string ass = await File.ReadAllTextAsync(Assert.Single(collected.OutputFiles), Ct);
        Assert.Contains("Hello!", ass);
        Assert.DoesNotContain("翻译1", ass);

        // 4. 收集完成后，仅原文计划不再包含 Analyze 与 Translate。
        var settled = await planner.PlanAsync(video, sourceOnly, Ct);
        Assert.False(settled.WaitingForBatch);
        Assert.Empty(settled.Stages);
        Assert.Equal([StageName.Extract, StageName.Vad, StageName.Transcribe, StageName.Segment, StageName.Export], settled.Applicable);
    }

    public void Dispose()
    {
        client.Dispose();
        Environment.SetEnvironmentVariable(env, null);
        dir.Delete(true);
    }
}
