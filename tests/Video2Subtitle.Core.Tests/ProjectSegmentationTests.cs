using System.Text.Json;
using Video2Subtitle.Core.Audio;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Segmentation;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed class ProjectSegmentationTests : IAsyncLifetime
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("v2s-split-");
    private readonly AppSettings settings;
    private readonly ProjectStore store;
    private readonly Token[] tokens = Enumerable.Range(0, 900)
        .Select(i => new Token("は", i * 50, i * 50 + 40, SegmentBreakAfter: i % 10 == 9)).ToArray();
    private Project project = null!;
    private string Video => Path.Combine(directory.FullName, "sample.mkv");
    private ProjectPaths Paths => store.GetPaths(project);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ProjectSegmentationTests()
    {
        settings = new() { ProjectsRoot = directory.FullName, LlmMaxConcurrency = 1, Anime = new() { LlmSplitMinLength = 0 } };
        store = new(settings, new MediaProbe(new(settings), new ProcessRunner()));
    }

    public async ValueTask InitializeAsync()
    {
        await File.WriteAllBytesAsync(Video, [1], Ct);
        var file = new FileInfo(Video);
        project = new Project
        {
            Id = "test",
            VideoPath = Video,
            VideoSize = file.Length,
            VideoMtimeUtc = file.LastWriteTimeUtc,
            Media = new() { FrameRateNum = 25 }
        };
        project.ResetStages();
        project.Stages[StageName.Transcribe] = new(StageStatus.Done, DateTimeOffset.UtcNow);
        await store.SaveAsync(project, Ct);
        await store.WriteTokensAsync(project, tokens, Ct);
        var vad = new VadResult(45000, 32, new byte[(45000 + 31) / 32], []);
        await AtomicJson.WriteAsync(Paths.Vad, vad, SttJsonContext.Default.VadResult, Ct);
    }

    private static string AnswerAll(LlmRequest request)
    {
        var rows = request.User.Split('\n').Where(s => s.Contains('\t')).Select(s =>
            new SplitAnswer(int.Parse(s.Split('\t')[0]), [], null)).ToArray();
        return JsonSerializer.Serialize(new SplitAnswers(rows), SplitJson.Default.SplitAnswers);
    }

    [Fact]
    public async Task ResumeUsesCompletedBatchesAndEvaluationPreservesProductionFiles()
    {
        var ct = Ct;
        string video = Video;
        var paths = Paths;
        int calls = 0;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var fake = new LlmSplitterTests.Fake(request =>
        {
            if (++calls == 2)
            {
                stop.Cancel();
                stop.Token.ThrowIfCancellationRequested();
            }
            return AnswerAll(request);
        });
        var operation = new ProjectSegmentation(store, settings, fake);
        Task<SplitResult> Run(CancellationToken token, bool evaluation = false) =>
            operation.RunAsync(video, null, false, SplitFormat.Ids, false, token, evaluation);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(stop.Token));
        Assert.Equal(StageStatus.Pending, (await store.OpenOrCreateAsync(video, ct)).Stages[StageName.Segment].Status);
        Assert.Single(Directory.GetFiles(Path.Combine(paths.DirectoryPath, "split"), "*.json", SearchOption.AllDirectories));
        var result = await Run(ct);
        Assert.Equal(3, calls);
        Assert.Equal(2, result.Batches.Length);
        Assert.True((await Run(ct)).Skipped);
        byte[] manifest = await File.ReadAllBytesAsync(paths.Manifest, ct);
        byte[] cues = await File.ReadAllBytesAsync(paths.Cues, ct);
        await Run(ct, true);
        Assert.Equal(5, calls);
        Assert.Equal(manifest, await File.ReadAllBytesAsync(paths.Manifest, ct));
        Assert.Equal(cues, await File.ReadAllBytesAsync(paths.Cues, ct));
        await store.WriteTokensAsync(project, tokens[..10], ct);
        Assert.False((await Run(ct)).Skipped);
        Assert.Equal(6, calls);
    }

    [Fact]
    public async Task DpIgnoresFormatAndRouteAndPreservesEditedCueBytes()
    {
        var operation = new ProjectSegmentation(store, settings);
        var result = await operation.RunAsync(Video, null, true, SplitFormat.Ids, false, Ct);
        result.Cues[0].Translation = "人工修改";
        await store.WriteCuesAsync(project, result.Cues, Ct);
        byte[] edited = await File.ReadAllBytesAsync(Paths.Cues, Ct);
        var next = await operation.RunAsync(Video, null, true, SplitFormat.Pipe, false, Ct, routeOverride: LlmRoute.AnalysisDefault);
        Assert.True(next.Skipped);
        Assert.Equal("人工修改", next.Cues[0].Translation);
        Assert.Equal(edited, await File.ReadAllBytesAsync(Paths.Cues, Ct));
    }

    private sealed class CountingHandler : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            throw new InvalidOperationException("零预算请求到达了测试 HTTP 层");
        }
    }

    [Fact]
    public async Task UpgradeAndPunctuationToggleReuseCompletedV4Split()
    {
        var original = (await new ProjectSegmentation(store, settings).RunAsync(Video, null, true, SplitFormat.Ids, false, Ct)).Cues;
        original[0].Translation = "人工";
        original[0].Flags |= CueFlags.Edited;
        await store.WriteCuesAsync(project, original, Ct);
        var bytes = await File.ReadAllBytesAsync(Paths.Cues, Ct);
        static string Hash(byte[] b) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(b));
        var groups = PreSplitter.Groups(tokens, settings.Anime).Select((span, i) => new SplitGroup(i + 1, span, tokens, new WordBreaker())).ToArray();
        var vad = await AtomicJson.ReadAsync(Paths.Vad, SttJsonContext.Default.VadResult, Ct);
        var old = new SplitInputsV4(Hash(JsonSerializer.SerializeToUtf8Bytes(tokens, V2sJsonContext.Default.TokenArray)),
            Hash(JsonSerializer.SerializeToUtf8Bytes(vad, SttJsonContext.Default.VadResult)), Preset.Anime, settings.Anime, null,
            ProjectSegmentation.BoundaryHash(groups), project.Media, 4);
        project = await store.OpenOrCreateAsync(Video, Ct);
        string v4 = Hash(JsonSerializer.SerializeToUtf8Bytes(old, SplitJson.Default.SplitInputsV4));
        project.Stages[StageName.Segment] = new(StageStatus.Done, DateTimeOffset.UtcNow, v4);
        project.Stages[StageName.Translate] = new(StageStatus.Done, DateTimeOffset.UtcNow);
        await store.SaveAsync(project, Ct);
        var changed = settings with { Anime = settings.Anime with { NormalizeChinesePunctuation = false } };
        var result = await new ProjectSegmentation(store, changed).RunAsync(Video, null, true, SplitFormat.Ids, false, Ct);
        Assert.True(result.Skipped);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Paths.Cues, Ct));
        project = await store.OpenOrCreateAsync(Video, Ct);
        Assert.NotEqual(v4, project.Stages[StageName.Segment].InputHash);
        Assert.Equal(StageStatus.Done, project.Stages[StageName.Translate].Status);
    }

    [Fact]
    public async Task TranslationOptionsPreserveSplitCacheAndRecutMigratesExactTokenSpans()
    {
        Task<SplitResult> Split(AppSettings s, bool force = false) =>
            new ProjectSegmentation(store, s).RunAsync(Video, null, true, SplitFormat.Ids, force, Ct);
        var initial = (await Split(settings)).Cues;
        initial[0].Translation = "保留";
        initial[0].SourceFix = "修正";
        initial[0].Flags |= CueFlags.Edited;
        initial[1].Translation = "原文不同";
        initial[1].Source += "改";
        initial[2].Translation = "区间不同";
        initial[2].TokenEnd--;
        await store.WriteCuesAsync(project, initial, Ct);
        var bytes = await File.ReadAllBytesAsync(Paths.Cues, Ct);
        var changed = settings with { Anime = settings.Anime with
            { NormalizeChinesePunctuation = false, TranslationLimit = 10, CpsWarningThreshold = 5 } };
        Assert.True((await Split(changed)).Skipped);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Paths.Cues, Ct));
        var recut = await Split(changed with { Anime = changed.Anime with { StartLeadMs = 120 } });
        Assert.False(recut.Skipped);
        Assert.Equal(("保留", "修正"), (recut.Cues[0].Translation, recut.Cues[0].SourceFix));
        Assert.True(recut.Cues[0].Flags.HasFlag(CueFlags.Edited | CueFlags.NeedsReview));
        Assert.Null(recut.Cues[1].Translation);
        Assert.Null(recut.Cues[2].Translation);
    }

    [Fact]
    public async Task ZeroBudgetReachesInjectedHttpClientBeforeSend()
    {
        var handler = new CountingHandler();
        using var http = new HttpClient(handler);
        var injected = new VertexGeminiClient(settings, new(false, Paths), http,
            (_, _, _) => Task.FromResult(new LlmEndpoint(new("https://example.invalid"), "test")));
        var operation = new ProjectSegmentation(store, settings with { Split = LlmRoute.SplitDefault }, injected);
        await Assert.ThrowsAsync<LlmBudgetException>(() =>
            operation.RunAsync(Video, null, false, SplitFormat.Ids, false, Ct, budget: new(0)));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task BlockOnRetryFallsBackForPendingGroupsAndContinuesNextBatch()
    {
        int calls = 0;
        var fake = new LlmSplitterTests.Fake(request => ++calls switch
        {
            1 => """{"groups":[{"id":1,"cuts":[]}]}""",
            2 => throw new LlmBlockedException("SAFETY"),
            _ => AnswerAll(request)
        });
        var result = await new ProjectSegmentation(store, settings, fake)
            .RunAsync(Video, null, false, SplitFormat.Ids, false, Ct);
        Assert.Equal(3, calls);
        Assert.Equal(2, result.Batches.Length);
        var first = result.Batches[0];
        Assert.Equal("SAFETY", first.BlockedReason);
        Assert.True(first.Groups[0].FirstPass);
        Assert.False(first.Groups[0].Dp);
        Assert.All(first.Groups.Skip(1), g => Assert.True(g.Dp));
        Assert.All(result.Batches[1].Groups, g => Assert.True(g.FirstPass && !g.Dp));
        Assert.Equal(tokens.Length, result.Cues[^1].TokenEnd);
        Assert.Equal(StageStatus.Done, (await store.OpenOrCreateAsync(Video, Ct)).Stages[StageName.Segment].Status);
    }

    [Fact]
    public async Task AuthAndExhaustedRetriesPropagateAndReuseCompletedBatch()
    {
        int calls = 0;
        var fake = new LlmSplitterTests.Fake(request => ++calls switch
        {
            2 => throw new InvalidOperationException("鉴权失败"),
            3 => throw new HttpRequestException("区域重试已耗尽", null, System.Net.HttpStatusCode.TooManyRequests),
            _ => AnswerAll(request)
        });
        var operation = new ProjectSegmentation(store, settings, fake);
        Task<SplitResult> Run() => operation.RunAsync(Video, null, false, SplitFormat.Ids, false, Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(Run);
        await Assert.ThrowsAsync<HttpRequestException>(Run);
        Assert.Equal(StageStatus.Failed, (await store.OpenOrCreateAsync(Video, Ct)).Stages[StageName.Segment].Status);
        Assert.Equal(2, (await Run()).Batches.Length);
        Assert.Equal(4, calls);
        Assert.All(fake.Requests.Skip(2), request => Assert.Equal(fake.Requests[1].User, request.User));
    }

    [Fact]
    public async Task ChangingOnlyPromptInvalidatesStageAndAllBatchCaches()
    {
        var fake = new LlmSplitterTests.Fake(AnswerAll);
        string prompt = LlmSplitter.LoadPrompt(SplitFormat.Ids);
        var operation = new ProjectSegmentation(store, settings, fake) { LoadPrompt = _ => prompt };
        Task<SplitResult> Run() => operation.RunAsync(Video, null, false, SplitFormat.Ids, false, Ct);
        Assert.Equal(2, (await Run()).Batches.Length);
        string? originalHash = (await store.OpenOrCreateAsync(Video, Ct)).Stages[StageName.Segment].InputHash;
        Assert.True((await Run()).Skipped);
        prompt += "\n保留呼吸停顿。";
        var changed = await Run();
        Assert.False(changed.Skipped);
        Assert.NotEqual(originalHash, (await store.OpenOrCreateAsync(Video, Ct)).Stages[StageName.Segment].InputHash);
        Assert.Equal(4, fake.Requests.Count);
        Assert.All(fake.Requests.Skip(2), request => Assert.Equal(prompt, request.System));
        Assert.True((await Run()).Skipped);
    }

    [Fact]
    public async Task ThresholdKeepsShortGroupsWholeAndInvalidatesStageAndBatchFingerprint()
    {
        var fake = new LlmSplitterTests.Fake(AnswerAll);
        await store.WriteTokensAsync(project, tokens[..10], Ct);
        Task<SplitResult> Run(int min, long maxMs = 7000) =>
            new ProjectSegmentation(store, settings with { Anime = new() { LlmSplitMinLength = min, MaxDurationMs = maxMs,
                MinDurationMs = 1 } }, fake).RunAsync(Video, null, false, SplitFormat.Ids, false, Ct);
        Assert.Single((await Run(9)).Batches);
        string? first = (await store.OpenOrCreateAsync(Video, Ct)).Stages[StageName.Segment].InputHash;
        var kept = await Run(10);
        Assert.Empty(kept.Batches);
        Assert.Equal(new string('は', 10), Assert.Single(kept.Cues).Source);
        Assert.Single(fake.Requests);
        Assert.NotEqual(first, (await store.OpenOrCreateAsync(Video, Ct)).Stages[StageName.Segment].InputHash);
        Assert.True((await Run(10)).Skipped);
        Assert.Single((await Run(10, 300)).Batches);
        Assert.Single((await Run(0)).Batches);
        Assert.Equal(3, fake.Requests.Count);
        Assert.Equal(3, Directory.GetDirectories(Path.Combine(Paths.DirectoryPath, "split")).Length);
    }

    public ValueTask DisposeAsync()
    {
        directory.Delete(true);
        return ValueTask.CompletedTask;
    }
}
