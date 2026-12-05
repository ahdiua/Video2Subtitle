using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Settings;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed class ProjectStoreTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("v2s-store-");
    private readonly ProjectStore store;
    private readonly ProjectExtraction extraction;
    private readonly StubRunner runner = new();
    private readonly string video;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ProjectStoreTests()
    {
        video = Path.Combine(directory.FullName, "中文 作品.mkv");
        File.WriteAllBytes(video, [0, 1, 2]);
        var settings = new AppSettings { ProjectsRoot = directory.FullName, FfmpegPath = video,
            FfprobePath = video, Split = new(LlmProvider.OpenRouter, "custom-split") };
        var locator = new ToolLocator(settings);
        store = new(settings, new MediaProbe(locator, runner));
        extraction = new(store, new AudioExtractor(locator, runner));
    }

    private sealed class StubRunner : IProcessRunner
    {
        public int Extractions;
        public int Probes;
        public Func<CancellationToken, Task>? OnExtract;
        public async Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken ct)
        {
            if (request.ArgumentList.Contains("-show_format"))
            {
                Probes++;
                return new(0, """
                    {"streams":[{"codec_type":"video","start_time":"0"},
                      {"index":1,"codec_type":"audio","start_time":"0.010"},
                      {"index":2,"codec_type":"audio","start_time":"0.020"}],"format":{"duration":"3"}}
                    """, "");
            }
            Extractions++;
            await File.WriteAllTextAsync(request.ArgumentList[^1], $"音轨 {Extractions}", ct);
            if (OnExtract is not null)
                await OnExtract(ct);
            return new(0, "", "");
        }
    }

    [Fact]
    public void DirectoryNameCleansAndTruncatesWithoutSplittingUnicode()
    {
        var name = ProjectStore.DirectoryName(Path.Combine(directory.FullName, "作品アニメ<>:\"|?*.mkv"), 42);
        Assert.Matches("^作品アニメ-[a-f0-9]{8}$", name);
        var prefix = new string('日', 39);
        var longName = ProjectStore.DirectoryName(Path.Combine(directory.FullName, prefix + "𠮷第二集.mkv"), 42);
        Assert.Equal(prefix, longName[..longName.LastIndexOf('-')]);
        Assert.Matches("^日{40}-[a-f0-9]{8}$", ProjectStore.DirectoryName(Path.Combine(directory.FullName, new string('日', 50) + ".mkv"), 42));
        var same = ProjectStore.DirectoryName(Path.Combine(directory.FullName.ToUpperInvariant(), ".", "中文 作品.mkv"), 3);
        Assert.Equal(ProjectStore.DirectoryName(video, 3), same);
        Assert.NotEqual(same, ProjectStore.DirectoryName(video, 4));
    }

    [Fact]
    public async Task OpensExistingManifestAndReadsAtomicallyPublishedArtifacts()
    {
        var project = await store.OpenOrCreateAsync(video, Ct);
        Assert.Equal("custom-split", project.Options.Split.Model);
        Assert.Equal(7, project.Stages.Count);
        var again = await store.OpenOrCreateAsync(video, Ct);
        Assert.Equal(project.Id, again.Id);
        Assert.Equal(1, runner.Probes);
        Cue[] cues = [new() { Id = 2, Source = "話す" }];
        await store.WriteCuesAsync(project, cues, Ct);
        cues[0].Translation = "说话";
        await store.WriteCuesAsync(project, cues, Ct);
        Assert.Equal(cues, await store.ReadCuesAsync(project, Ct));
        Token[] tokens = [new("話", 2000)];
        await store.WriteTokensAsync(project, tokens, Ct);
        Assert.Equal(tokens, await store.ReadTokensAsync(project, Ct));
        var bible = new FilmBible("摘要", "轻松", [], []);
        await store.WriteBibleAsync(project, bible, Ct);
        Assert.Equivalent(bible, await store.ReadBibleAsync(project, Ct), strict: true);
        Assert.Empty(Directory.EnumerateFiles(store.GetPaths(project).DirectoryPath, "*.tmp"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedSourceInvalidatesAllStages(bool resize)
    {
        var project = await store.OpenOrCreateAsync(video, Ct);
        foreach (var stage in Enum.GetValues<StageName>())
            project.Stages[stage] = new(StageStatus.Done, DateTimeOffset.UtcNow, "previous");
        await store.SaveAsync(project, Ct);
        if (resize)
            await File.WriteAllBytesAsync(video, [1], Ct);
        else
            File.SetLastWriteTimeUtc(video, project.VideoMtimeUtc.UtcDateTime.AddMinutes(-1));
        var updated = await store.OpenOrCreateAsync(video, Ct);
        Assert.Equal(resize, store.GetPaths(project).DirectoryPath != store.GetPaths(updated).DirectoryPath);
        Assert.Equal(new FileInfo(video).Length, updated.VideoSize);
        Assert.Equal(File.GetLastWriteTimeUtc(video), updated.VideoMtimeUtc);
        Assert.All(updated.Stages.Values, state =>
        {
            Assert.Equal(StageStatus.Pending, state.Status);
            Assert.Null(state.InputHash);
        });
        Assert.Equal(2, runner.Probes);
    }

    [Fact]
    public async Task SkipsOnlyMatchingCompletedOutputAndResetsDownstreamOnTrackChange()
    {
        var first = await extraction.ExtractAsync(video, null, false, null, Ct);
        Assert.False(first.Skipped);
        first.Project.Stages[StageName.Export] = new(StageStatus.Done, DateTimeOffset.UtcNow);
        await store.SaveAsync(first.Project, Ct);
        Assert.True((await extraction.ExtractAsync(video, 0, false, null, Ct)).Skipped);
        var changed = await extraction.ExtractAsync(video, 1, false, null, Ct);
        Assert.False(changed.Skipped);
        Assert.Equal(20, changed.Project.Media.AudioOffsetMs);
        Assert.Equal(StageStatus.Pending, changed.Project.Stages[StageName.Export].Status);
        Assert.True((await extraction.ExtractAsync(video, null, false, null, Ct)).Skipped);
        Assert.False((await extraction.ExtractAsync(video, 1, true, null, Ct)).Skipped);
        File.Delete(first.Paths.Audio);
        Assert.False((await extraction.ExtractAsync(video, 1, false, null, Ct)).Skipped);
        Assert.Equal(4, runner.Extractions);
    }

    [Fact]
    public async Task FailedOrCancelledReplacementLeavesOldAudioAndCanRetry()
    {
        var first = await extraction.ExtractAsync(video, 0, false, null, Ct);
        var previous = await File.ReadAllBytesAsync(first.Paths.Audio, Ct);
        runner.OnExtract = _ => throw new IOException("提取失败");
        await Assert.ThrowsAsync<IOException>(() => extraction.ExtractAsync(video, 1, false, null, Ct));
        Assert.Equal(StageStatus.Failed, (await store.OpenOrCreateAsync(video, Ct)).Stages[StageName.Extract].Status);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        runner.OnExtract = token =>
        {
            cancel.Cancel();
            return Task.FromCanceled(token);
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => extraction.ExtractAsync(video, 1, false, null, cancel.Token));
        Assert.Equal(StageStatus.Pending, (await store.OpenOrCreateAsync(video, Ct)).Stages[StageName.Extract].Status);
        Assert.Equal(previous, await File.ReadAllBytesAsync(first.Paths.Audio, Ct));
        Assert.Empty(Directory.EnumerateFiles(first.Paths.DirectoryPath, "*.tmp.flac"));
        runner.OnExtract = null;
        Assert.False((await extraction.ExtractAsync(video, 1, false, null, Ct)).Skipped);
    }

    [Fact]
    public async Task ConcurrentTrackChangeCannotOverwriteRunningExtraction()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.OnExtract = token =>
        {
            entered.SetResult();
            return release.Task.WaitAsync(token);
        };
        var first = extraction.ExtractAsync(video, 0, false, null, Ct);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            await Assert.ThrowsAsync<IOException>(() => extraction.ExtractAsync(video, 1, false, null, Ct));
        }
        finally { release.SetResult(); }
        Assert.Equal(0, (await first).Project.Options.AudioIndex);
        Assert.Equal(1, runner.Extractions);
    }

    public void Dispose() => directory.Delete(true);
}
