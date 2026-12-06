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
        settings = new() { ProjectsRoot = directory.FullName, LlmMaxConcurrency = 1 };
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
    public async Task ZeroBudgetReachesInjectedHttpClientBeforeSend()
    {
        var handler = new CountingHandler();
        using var http = new HttpClient(handler);
        var injected = new VertexGeminiClient(settings, new(false, Paths), http,
            (_, _, _) => Task.FromResult(new LlmEndpoint(new("https://example.invalid"), "test")));
        var operation = new ProjectSegmentation(store, settings, injected);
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

    public ValueTask DisposeAsync()
    {
        directory.Delete(true);
        return ValueTask.CompletedTask;
    }
}
