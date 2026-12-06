using System.Globalization;
using System.Net;
using System.Text.Json;
using Video2Subtitle.Core.Asr;
using Video2Subtitle.Core.Audio;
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
            OpenRouterKeyRef = new("env:" + env) };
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
            return new(HttpStatusCode.OK) { Content = new StringContent(Raw) };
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

    public void Dispose()
    {
        client.Dispose();
        Environment.SetEnvironmentVariable(env, null);
        dir.Delete(true);
    }
}
