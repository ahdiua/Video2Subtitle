using Video2Subtitle.Core.Audio;
using Video2Subtitle.Core.Editing;
using Video2Subtitle.Core.Export;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed class ProjectStoreTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("v2s-store-");
    private readonly ProjectStore store;
    private readonly ProjectExtraction extraction;
    private readonly AppSettings settings;
    private readonly StubRunner runner = new();
    private readonly string video;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ProjectStoreTests()
    {
        video = Path.Combine(directory.FullName, "中文 作品.mkv");
        File.WriteAllBytes(video, [0, 1, 2]);
        settings = new AppSettings { ProjectsRoot = directory.FullName, FfmpegPath = video,
            FfprobePath = video, Split = new(LlmProvider.OpenRouter, "custom-split") };
        var locator = new ToolLocator(settings);
        store = new(settings, new MediaProbe(locator, runner));
        extraction = new(store, new AudioExtractor(locator, runner));
    }

    private sealed class StubRunner : IProcessRunner
    {
        public int Extractions;
        public int Probes;
        public int WaveformDecodes;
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
            if (request.StdoutHandler is { } consume)
            {
                WaveformDecodes++;
                using var pcm = new MemoryStream(Enumerable.Repeat((byte)44, 320).ToArray());
                await consume(pcm, ct);
                return new(0, "", "");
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
        Assert.Equal(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS(),
            ProjectStore.DirectoryName(video, 3) == same);
        Assert.NotEqual(same, ProjectStore.DirectoryName(video, 4));
    }

    [Fact]
    public async Task NewProjectPinsNormalizedCompatibleRoutes()
    {
        var route = LlmRoute.Parse("openai:vendor/model:low#high");
        var config = settings with { Translate = route, Analyze = route, Split = route,
            OpenAiCompatible = new() { BaseUrl = "https://EXAMPLE.invalid:8443/Tenant/v1/" } };
        var projects = new ProjectStore(config, new MediaProbe(new(config), runner));
        var p = await projects.OpenOrCreateAsync(video, Ct);
        Assert.All(new[] { p.Options.Split, p.Options.Analyze, p.Options.Translate },
            r => Assert.Equal("https://example.invalid:8443/Tenant/v1", r.Endpoint));
    }

    [Theory]
    [InlineData(null, "ass-default")]
    [InlineData("ass-serif", "ass-serif")]
    public async Task NewProjectRecordsItsDefaultAndOldProjectsKeepLegacyFallback(string? newStyle, string expected)
    {
        var config = settings with { StylePreset = "ass-default", NewProjectStyle = newStyle };
        var projects = new ProjectStore(config, new MediaProbe(new(config), runner));
        var project = await projects.OpenOrCreateAsync(video, Ct);
        Assert.Equal(expected, project.Options.Style);
        Assert.Equal(expected, (await projects.OpenOrCreateAsync(video, Ct)).Options.Style);

        project.Options = project.Options with { Style = null };
        await projects.SaveAsync(project, Ct);
        var changed = config with { NewProjectStyle = "ass-box" };
        var existing = await new ProjectStore(changed, new MediaProbe(new(changed), runner)).OpenOrCreateAsync(video, Ct);
        Assert.Null(existing.Options.Style);
        Assert.Equal("ass-default", ProjectExport.Inputs(existing, changed, new(), "cues").Preset);
        Assert.Equal(1, runner.Probes);
    }

    [Fact]
    public async Task SettingsRoundTripKnownNewProjectStyleAndIgnoreInvalidValues()
    {
        string path = Path.Combine(directory.FullName, "settings.json");
        var settingsStore = new SettingsStore(path);
        await settingsStore.SaveAsync(settings with { NewProjectStyle = "ass-shadow" }, Ct);
        Assert.Equal("ass-shadow", (await settingsStore.LoadAsync(Ct)).NewProjectStyle);
        await settingsStore.SaveAsync(settings with { NewProjectStyle = "unknown" }, Ct);
        Assert.DoesNotContain("newProjectStyle", await File.ReadAllTextAsync(path, Ct));
        Assert.Null((await settingsStore.LoadAsync(Ct)).NewProjectStyle);
        await File.WriteAllTextAsync(path, """{"newProjectStyle":"unknown"}""", Ct);
        Assert.Null((await settingsStore.LoadAsync(Ct)).NewProjectStyle);
        await File.WriteAllTextAsync(path, """{"newProjectStyle":12}""", Ct);
        Assert.Null((await settingsStore.LoadAsync(Ct)).NewProjectStyle);
    }

    [Fact]
    public async Task OpensExistingManifestAndReadsAtomicallyPublishedArtifacts()
    {
        var project = await store.OpenOrCreateAsync(video, Ct);
        Assert.Equal("custom-split", project.Options.Split.Model);
        Assert.Equal(Enum.GetValues<StageName>().Length, project.Stages.Count);
        project.Options = project.Options with { Translate = LlmRoute.AnalysisDefault, Analyze = LlmRoute.Parse("openai:qwen3:14b") };
        await store.SaveAsync(project, Ct);
        var again = await store.OpenOrCreateAsync(video, Ct);
        Assert.Equal(project.Options, again.Options);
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReopenedEditorRejectsOldTrackAfterCancelledOrFailedExtraction(bool cancel)
    {
        var a = await extraction.ExtractAsync(video, 0, false, null, Ct);
        var editor = new EditorStore(store, settings);
        var cache = new WaveformCache(new(settings), runner);
        Token[] words = [new("词", 50, 70)];
        var vad = new VadResult(3000, 32, new byte[94], [new(40, 80)]);
        string vadHash = ProjectTranscription.VadHash(a.Project.Stages[StageName.Extract].InputHash!, new());
        await store.RunStageAsync(a.Project, StageName.Vad, vadHash, async token =>
        {
            await AtomicJson.WriteAsync(a.Paths.Vad, vad, SttJsonContext.Default.VadResult, token);
            return vad;
        }, Ct);
        string sttHash = ProjectTranscription.SttInputs(a.Project, settings, vadHash, new(Keyterms: ["词"])).Hash;
        await store.RunStageAsync(a.Project, StageName.Transcribe, sttHash, async token =>
        {
            await store.WriteTokensAsync(a.Project, words, token);
            return words;
        }, Ct);
        await store.WriteCuesAsync(a.Project, [new() { Id = 1, Source = "词", StartMs = 60, EndMs = 180 }], Ct);
        var first = await editor.LoadAsync(a.Project, Ct);
        Assert.Equal(words, first.Tokens);
        Assert.Equal(new SpeechInterval(50, 90), Assert.Single(first.Overview.VadSpeech));
        Assert.Equal(1, (await cache.LoadAsync(a.Paths, first.Project, Ct)).Sample(10, 20, 1)[0].Peak);
        var stamp = File.GetLastWriteTimeUtc(a.Paths.Audio);
        using var canceled = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        runner.OnExtract = token =>
        {
            if (!cancel) throw new IOException("解码失败");
            canceled.Cancel();
            return Task.FromCanceled(token);
        };
        Task SwitchAsync() => extraction.ExtractAsync(video, 1, false, null, canceled.Token);
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(SwitchAsync);
        else await Assert.ThrowsAsync<IOException>(SwitchAsync);

        var reopened = await editor.LoadAsync(a.Project, Ct);
        Assert.Equal(1, reopened.Project.Options.AudioIndex);
        Assert.Equal(20, reopened.Project.Media.AudioOffsetMs);
        Assert.Equal(cancel ? StageStatus.Pending : StageStatus.Failed, reopened.Project.Stages[StageName.Extract].Status);
        Assert.Equal(first.Cues, reopened.Cues);
        Assert.True(File.Exists(a.Paths.Tokens) && File.Exists(a.Paths.Vad) && File.Exists(a.Paths.Waveform));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(a.Paths.Audio));
        Assert.Empty(reopened.Tokens);
        Assert.Empty(reopened.Overview.VadSpeech);
        await Assert.ThrowsAsync<AudioTrackUnavailableException>(() => cache.LoadAsync(a.Paths, reopened.Project, Ct));
        await Assert.ThrowsAsync<AudioTrackUnavailableException>(() => cache.LoadAsync(a.Paths, first.Project, Ct));
        Assert.Equal(1, runner.WaveformDecodes);

        runner.OnExtract = null;
        var b = await extraction.ExtractAsync(video, 1, false, null, Ct);
        // 即使两轨文件大小和修改时间相同，也只能命中自己的缓存。
        File.SetLastWriteTimeUtc(b.Paths.Audio, stamp);
        Assert.Equal(1, (await cache.LoadAsync(b.Paths, b.Project, Ct)).Sample(20, 30, 1)[0].Peak);
        Assert.Equal(2, runner.WaveformDecodes);
        var extracted = await editor.LoadAsync(a.Project, Ct);
        Assert.Empty(extracted.Tokens);
        Assert.Empty(extracted.Overview.VadSpeech);
        b.Project.Stages[StageName.Vad] = new(StageStatus.Done, DateTimeOffset.UtcNow,
            ProjectTranscription.VadHash(b.Project.Stages[StageName.Extract].InputHash!, new()));
        await AtomicJson.WriteAsync(b.Paths.Vad, vad with { Speech = [new(100, 200)] }, SttJsonContext.Default.VadResult, Ct);
        await store.SaveAsync(b.Project, Ct);
        var analyzed = await editor.LoadAsync(a.Project, Ct);
        Assert.Equal(new SpeechInterval(120, 220), Assert.Single(analyzed.Overview.VadSpeech));
        Assert.Empty(analyzed.Tokens);
    }

    [Fact]
    public async Task DoneWithPreviousTrackFingerprintCannotServeCachedWaveform()
    {
        var a = await extraction.ExtractAsync(video, 0, false, null, Ct);
        var cache = new WaveformCache(new(settings), runner);
        await cache.LoadAsync(a.Paths, a.Project, Ct);
        a.Project.Options = a.Project.Options with { AudioIndex = 1 };
        a.Project.Media = a.Project.Media with { AudioOffsetMs = 20 };
        await store.SaveAsync(a.Project, Ct);
        var loaded = await new EditorStore(store, settings).LoadAsync(a.Project, Ct);
        await Assert.ThrowsAsync<AudioTrackUnavailableException>(() => cache.LoadAsync(a.Paths, loaded.Project, Ct));
        Assert.Equal(1, runner.WaveformDecodes);
    }

    [Fact]
    public void DirectoryNameHonorsInjectedPathCaseAndPinsLegacyHash()
    {
        bool win = OperatingSystem.IsWindows();
        string path = win ? @"C:\Shows\Episode.wav" : "/Shows/Episode.wav";
        Assert.Equal(win ? "Episode-42d8d4b4" : "Episode-cbcbc037", ProjectStore.DirectoryName(path, 42, true));
        Assert.Equal(win ? "Episode-34afaa6c" : "Episode-a0c40d4d", ProjectStore.DirectoryName(path, 42, false));
    }

    [Fact]
    public async Task CaseSensitivePathsReuseOnlyExactReadableLegacyManifest()
    {
        var probe = new MediaProbe(new(settings), runner);
        var legacy = new ProjectStore(settings, probe) { IgnorePathCase = true };
        var sensitive = new ProjectStore(settings, probe) { IgnorePathCase = false };
        string other = Path.Combine(directory.FullName, "Media", "Show", "episode.wav");
        string lower = Path.Combine(directory.FullName, "Media", "show", "episode.wav");
        Directory.CreateDirectory(Path.GetDirectoryName(other)!);
        File.WriteAllBytes(other, [1]);
        var newPaths = sensitive.GetPaths(other, 1);
        Assert.NotEqual(newPaths.DirectoryPath, sensitive.GetPaths(lower, 1).DirectoryPath);
        var original = await legacy.OpenOrCreateAsync(other, Ct);
        var oldPaths = legacy.GetPaths(original);
        Assert.NotEqual(newPaths.DirectoryPath, oldPaths.DirectoryPath);
        Assert.Equal(oldPaths.DirectoryPath, sensitive.GetPaths(other, 1).DirectoryPath);
        Assert.NotEqual(oldPaths.DirectoryPath, sensitive.GetPaths(lower, 1).DirectoryPath);
        await Assert.ThrowsAsync<IOException>(() => sensitive.ReadManifestAsync(oldPaths, lower, false, Ct));
        await File.WriteAllTextAsync(oldPaths.Manifest, "{", Ct);
        Assert.Equal(newPaths.DirectoryPath, sensitive.GetPaths(other, 1).DirectoryPath);
    }

    [Fact]
    public async Task LowercaseSourceCanCoexistWithLegacyMixedCaseOwner()
    {
        var sensitive = new ProjectStore(settings, new(new(settings), runner)) { IgnorePathCase = false };
        string lower = Path.Combine(directory.FullName, "show", "episode.wav").ToLowerInvariant();
        string mixed = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(lower))!, "Show", "episode.wav");
        var old = sensitive.GetPaths(lower, 3);
        Directory.CreateDirectory(old.DirectoryPath);
        await AtomicJson.WriteAsync(old.Manifest, new Project { Id = "old", VideoPath = mixed, VideoSize = 3 },
            V2sJsonContext.Default.Project, Ct);
        Assert.Equal(old.DirectoryPath, sensitive.GetPaths(mixed, 3).DirectoryPath);
        var distinct = sensitive.GetPaths(lower, 3);
        Assert.NotEqual(old.DirectoryPath, distinct.DirectoryPath);
        var newer = new Project { Id = "new", VideoPath = lower, VideoSize = 3 };
        await sensitive.SaveAsync(newer, Ct);
        Assert.Equal(distinct.DirectoryPath, sensitive.GetPaths(newer).DirectoryPath);
        Assert.Equal("new", (await sensitive.ReadManifestAsync(distinct, lower, false, Ct)).Id);
        Assert.Equal("old", (await sensitive.ReadManifestAsync(old, mixed, false, Ct)).Id);
    }

    public void Dispose() => directory.Delete(true);
}
