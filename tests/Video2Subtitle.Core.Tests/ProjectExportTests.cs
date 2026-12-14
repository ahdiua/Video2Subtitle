using Video2Subtitle.Core.Export;
using Video2Subtitle.Core.Editing;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Workspace;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed class ProjectExportTests : IDisposable
{
    private readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("v2s-export-");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly Project project;
    private readonly ProjectStore store;
    private readonly ProjectExport export;
    private readonly Cue cue = new() { Id = 1, Source = "朝", Translation = "早晨", StartMs = 1, EndMs = 875 };

    public ProjectExportTests()
    {
        string video = Path.Combine(dir.FullName, "短片.mkv");
        File.WriteAllBytes(video, [0]);
        var settings = new AppSettings { ProjectsRoot = Path.Combine(dir.FullName, "projects") };
        store = new(settings, new MediaProbe(new(settings), new ProcessRunner()));
        export = new(store, settings);
        project = new() { Id = "test", VideoPath = video, VideoSize = 1, VideoMtimeUtc = File.GetLastWriteTimeUtc(video) };
        project.ResetStages();
        project.Stages[StageName.Segment] = new(StageStatus.Done, DateTimeOffset.UtcNow, "segment");
    }

    private async Task SeedAsync()
    {
        await store.SaveAsync(project, Ct);
        await store.WriteCuesAsync(project, [cue], Ct);
    }

    [Fact]
    public void EffectiveStyleUsesOverrideThenProjectThenLegacySettings()
    {
        var settings = new AppSettings { StylePreset = "ass-default", NewProjectStyle = "ass-serif" };
        Assert.Equal("ass-default", ProjectExport.Inputs(project, settings, new(), "cues").Preset);
        project.Options = project.Options with { Style = "ass-box" };
        Assert.Equal("ass-box", ProjectExport.Inputs(project, settings, new(), "cues").Preset);
        var options = new ExportOptions(Style: "ass-shadow");
        Assert.Equal("ass-shadow", ProjectExport.Inputs(project, settings, options, "cues").Preset);
        Assert.Equal("ass-shadow", ProjectStages.EffectiveOptions(project, new(Export: options)).Style);
        Assert.Equal("ass-box", ProjectStages.EffectiveOptions(project, new()).Style);
    }

    [Fact]
    public void EffectiveOptionsRecordAnnotationSettings()
    {
        var run = ProjectStages.EffectiveOptions(project, new(Export: new ExportOptions { HideAnnotations = true })
            { Annotations = AnnotationMode.Selected, AnnotationsRight = true });
        Assert.Equal(AnnotationMode.Selected, run.Annotations);
        Assert.True(run.AnnotationsRight);
        Assert.True(run.HideAnnotations);
        Assert.False(run.SrtAnnotations);
        // 不带导出设置的运行保留项目里记录的导出开关；译注模式按本次运行记录
        project.Options = project.Options with { HideAnnotations = true, SrtAnnotations = true };
        var plain = ProjectStages.EffectiveOptions(project, new());
        Assert.Equal(AnnotationMode.Off, plain.Annotations);
        Assert.True(plain.HideAnnotations);
        Assert.True(plain.SrtAnnotations);
    }

    [Fact]
    public void EffectiveLayoutUsesOverrideThenProjectThenSettings()
    {
        var settings = new AppSettings { Layout = SubtitleLayout.TranslationAbove };
        Assert.Equal(SubtitleLayout.TranslationAbove, ProjectExport.Inputs(project, settings, new(), "cues").Layout);
        project.Options = project.Options with { Layout = SubtitleLayout.SourceOnly };
        Assert.Equal(SubtitleLayout.SourceOnly, ProjectExport.Inputs(project, settings, new(), "cues").Layout);
        var options = new ExportOptions(Layout: SubtitleLayout.SourceAbove);
        Assert.Equal(SubtitleLayout.SourceAbove, ProjectExport.Inputs(project, settings, options, "cues").Layout);
        Assert.Equal(SubtitleLayout.SourceAbove, ProjectStages.EffectiveOptions(project, new(Export: options)).Layout);
        Assert.Equal(SubtitleLayout.SourceOnly, ProjectStages.EffectiveOptions(project, new()).Layout);
    }

    [Fact]
    public void InstallingPreferredFontChangesExportInputFingerprint()
    {
        var options = new ExportOptions(Style: "ass-sans");
        var settings = new AppSettings();
        var before = ProjectExport.Inputs(project, settings, options, "cues", new(["Microsoft YaHei", "Yu Gothic Medium"]));
        var after = ProjectExport.Inputs(project, settings, options, "cues",
            new(["Microsoft YaHei", "Yu Gothic Medium", "FZLanTingHei-DB-GBK"]));
        Assert.Equal("Microsoft YaHei", before.Style.FontName);
        Assert.Equal("FZLanTingHei-DB-GBK", after.Style.FontName);
        Assert.NotEqual(ProjectExport.InputHash(before), ProjectExport.InputHash(after));
    }

    [Fact]
    public async Task SuccessfulDirectAndEditorExportsRecordTheChosenStyle()
    {
        await SeedAsync();
        var first = await export.RunAsync(project.VideoPath, new(), ct: Ct);
        var skipped = await export.RunAsync(project.VideoPath, new(Style: "ass-anime"), ct: Ct);
        Assert.True(skipped.Skipped);
        Assert.Equal("ass-anime", (await store.OpenOrCreateAsync(project.VideoPath, Ct)).Options.Style);

        await File.AppendAllTextAsync(Assert.Single(first.Files), "手工改动", Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => export.RunAsync(project.VideoPath, new(Style: "ass-box"), ct: Ct));
        Assert.Equal("ass-anime", (await store.OpenOrCreateAsync(project.VideoPath, Ct)).Options.Style);
        await export.RunAsync(project.VideoPath, new(Style: "ass-box", Overwrite: true), ct: Ct);
        Assert.Equal("ass-box", (await store.OpenOrCreateAsync(project.VideoPath, Ct)).Options.Style);
        Assert.True((await export.RunAsync(project.VideoPath, new(), ct: Ct)).Skipped);

        string fileHash = await EditorStore.FileHashAsync(store.GetPaths(project).Cues, Ct);
        var edited = await export.ExportEditorAsync(project.VideoPath, new(Style: "ass-shadow"), fileHash, Ct);
        Assert.Equal("ass-shadow", (await store.OpenOrCreateAsync(project.VideoPath, Ct)).Options.Style);
        Assert.Contains("&H66000000", await File.ReadAllTextAsync(Assert.Single(edited.Files), Ct));
    }

    [Fact]
    public async Task StartupValidatesTheEffectiveStyleBeforeRunningStages()
    {
        await SeedAsync();
        var settings = new AppSettings { StylePreset = "invalid" };
        var planner = new RunPlanner(store, settings);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => planner.PlanAsync(project.VideoPath, new(), Ct));
        Assert.Contains("invalid", error.Message);
        project.Options = project.Options with { Style = "ass-sans" };
        await store.SaveAsync(project, Ct);
        Assert.Equal(StageName.Extract, (await planner.PlanAsync(project.VideoPath, new(), Ct)).First);
        var options = new PipelineOptions(Export: new(Style: "bad-override"));
        var overrideError = await Assert.ThrowsAsync<ArgumentException>(() => new PipelineRunner(store, settings)
            .RunAsync(project.VideoPath, options, ct: Ct));
        Assert.Contains("bad-override", overrideError.Message);
    }

    [Fact]
    public void ForcedRunCheckpointUsesTheEffectiveStyle()
    {
        var settings = new AppSettings { StylePreset = "ass-default" };
        var stages = new ProjectStages(store, settings);
        var source = new FileInfo(project.VideoPath);
        string CheckpointHash(string? requested)
        {
            bool changed = false;
            var options = new PipelineOptions(FromStage: StageName.Export, Export: new(Style: requested));
            var run = new PipelineRun(project.VideoPath, options, TranslationMode.Realtime, new(), "test");
            stages.PrepareCheckpoint(run, project, source, ref changed);
            return run.OptionsHash!;
        }
        Assert.Equal(CheckpointHash("ass-default"), CheckpointHash(null));
        project.Options = project.Options with { Style = "ass-box" };
        Assert.Equal(CheckpointHash("ass-box"), CheckpointHash(null));
        Assert.NotEqual(CheckpointHash("ass-shadow"), CheckpointHash(null));
    }

    [Theory]
    [InlineData(SubtitleFormat.Ass)]
    [InlineData(SubtitleFormat.Srt)]
    public async Task ProtectsForeignSubtitlesEvenOnCacheHit(SubtitleFormat format)
    {
        await SeedAsync();
        var options = new ExportOptions(Format: format);
        var initial = await export.RunAsync(project.VideoPath, options, ct: Ct);
        if (format == SubtitleFormat.Ass)
            Assert.Contains(Assert.Single(initial.Fonts).UsedFont, (string[])["Noto Sans CJK SC", "Source Han Sans SC", "Microsoft YaHei"]);
        else Assert.Empty(initial.Fonts);
        string path = Assert.Single(initial.Files);
        Assert.Equal(Path.ChangeExtension(project.VideoPath, format.ToString().ToLowerInvariant()), path);
        Assert.True((await export.RunAsync(project.VideoPath, options, ct: Ct)).Skipped);
        cue.Translation = "清晨";
        await store.WriteCuesAsync(project, [cue], Ct);
        Assert.False((await export.RunAsync(project.VideoPath, options, ct: Ct)).Skipped);
        Assert.Contains("清晨", await File.ReadAllTextAsync(path, Ct));
        string other = (await File.ReadAllTextAsync(path, Ct)).Replace("清晨", "别的字幕");
        await File.WriteAllTextAsync(path, other, Ct);
        var edited = await Assert.ThrowsAsync<InvalidOperationException>(() => export.RunAsync(project.VideoPath, options, ct: Ct));
        Assert.Contains("导出后被修改过", edited.Message);
        Assert.Equal(other, await File.ReadAllTextAsync(path, Ct));
        await File.WriteAllTextAsync(path, "人工字幕", Ct);
        var conflict = await Assert.ThrowsAsync<InvalidOperationException>(() => export.RunAsync(project.VideoPath, options, ct: Ct));
        Assert.Contains("--overwrite", conflict.Message);
        Assert.Equal("人工字幕", await File.ReadAllTextAsync(path, Ct));
        await export.RunAsync(project.VideoPath, options with { Overwrite = true }, ct: Ct);
        Assert.Contains("清晨", await File.ReadAllTextAsync(path, Ct));
        Assert.Equal(StageStatus.Done, (await store.OpenOrCreateAsync(project.VideoPath, Ct)).Stages[StageName.Export].Status);
    }

    [Fact]
    public async Task BothPreflightsAllTargetsAndRecreatesMissingFiles()
    {
        await SeedAsync();
        var options = new ExportOptions(Format: SubtitleFormat.Both, Out: Path.Combine(dir.FullName, "自选.ass"));
        string[] paths = ProjectExport.OutputFiles(project.VideoPath, options);
        await File.WriteAllTextAsync(paths[1], "手工版本", Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => export.RunAsync(project.VideoPath, options, ct: Ct));
        Assert.False(File.Exists(paths[0]));
        await export.RunAsync(project.VideoPath, options with { Overwrite = true }, ct: Ct);
        File.Delete(paths[1]);
        Assert.False((await export.RunAsync(project.VideoPath, options, ct: Ct)).Skipped);
        Assert.All(paths, path => Assert.True(File.Exists(path)));
        Assert.Empty(Directory.GetFiles(dir.FullName, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task FingerprintIncludesLayoutStyleDestinationAndCues()
    {
        await SeedAsync();
        var options = new ExportOptions();
        HashSet<string?> hashes = [];
        foreach (var change in new[] { options, options with { Layout = SubtitleLayout.SourceAbove },
            options with { Style = "ass-default" }, options with { Out = Path.Combine(dir.FullName, "new") } })
        {
            var result = await export.RunAsync(project.VideoPath, change, ct: Ct);
            Assert.False(result.Skipped);
            Assert.True(hashes.Add((await store.OpenOrCreateAsync(project.VideoPath, Ct)).Stages[StageName.Export].InputHash));
        }
        cue.SourceFix = "新";
        await store.WriteCuesAsync(project, [cue], Ct);
        await export.RunAsync(project.VideoPath, options, ct: Ct);
        Assert.True(hashes.Add((await store.OpenOrCreateAsync(project.VideoPath, Ct)).Stages[StageName.Export].InputHash));
    }

    [Fact]
    public async Task UnwritableDestinationSuggestsOutAndCanResume()
    {
        await SeedAsync();
        var blocked = new ExportOptions(Out: Path.Combine(project.VideoPath, "bad.ass"));
        var error = await Assert.ThrowsAsync<IOException>(() => export.RunAsync(project.VideoPath, blocked, ct: Ct));
        Assert.Contains("--out", error.Message);
        Assert.Equal(StageStatus.Failed, (await store.OpenOrCreateAsync(project.VideoPath, Ct)).Stages[StageName.Export].Status);
        await export.RunAsync(project.VideoPath, new(Out: Path.Combine(dir.FullName, "可写")), ct: Ct);
        Assert.Equal(StageStatus.Done, (await store.OpenOrCreateAsync(project.VideoPath, Ct)).Stages[StageName.Export].Status);
    }

    [Fact]
    public async Task OwnershipFollowsRecordedPathEvenWhenTwoOutputsHaveIdenticalBytes()
    {
        await SeedAsync();
        var first = new ExportOptions();
        string owned = Assert.Single((await export.RunAsync(project.VideoPath, first, ct: Ct)).Files);
        var elsewhere = new ExportOptions(Out: Path.Combine(dir.FullName, "另一个.ass"));
        File.Copy(owned, elsewhere.Out!);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => export.RunAsync(project.VideoPath, elsewhere, ct: Ct));
        Assert.Contains("不是本项目导出的文件", error.Message);
        Assert.Contains("--out", error.Message);
        await export.RunAsync(project.VideoPath, elsewhere with { Overwrite = true }, ct: Ct);
        cue.Translation = "重新导出";
        await store.WriteCuesAsync(project, [cue], Ct);
        await export.RunAsync(project.VideoPath, first, ct: Ct);
        await export.RunAsync(project.VideoPath, elsewhere, ct: Ct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FileSwappedAfterCheckIsKeptAtConflictPath(bool overwrite)
    {
        await SeedAsync();
        var options = new ExportOptions(Overwrite: overwrite);
        string file = Assert.Single((await export.RunAsync(project.VideoPath, options, ct: Ct)).Files);
        cue.Translation = "第二版";
        await store.WriteCuesAsync(project, [cue], Ct);
        string manual = Path.Combine(dir.FullName, "手工.ass");
        await File.WriteAllTextAsync(manual, "刚保存的手工字幕", Ct);
        var writer = new ProjectExport(store, new AppSettings()) { BeforeCommit = path => File.Move(manual, path, true) };
        var error = await Record.ExceptionAsync(() => writer.RunAsync(project.VideoPath, options, ct: Ct));
        string backup = Assert.Single(Directory.GetFiles(dir.FullName, "*.v2s-conflict-*.ass"));
        Assert.Contains(backup, error?.Message ?? "");
        Assert.Equal("刚保存的手工字幕", await File.ReadAllTextAsync(backup, Ct));
        Assert.Contains("第二版", await File.ReadAllTextAsync(file, Ct));
    }

    [Fact]
    public async Task LegacyReceiptBindsOnlyVerifiedPathsAndRewritesOldSrt()
    {
        await SeedAsync();
        var options = new ExportOptions(Format: SubtitleFormat.Srt);
        string[] files = ProjectExport.OutputFiles(project.VideoPath, options);
        await File.WriteAllTextAsync(files[0], "1\n00:00:00,001 --> 00:00:00,875 Generated by Video2Subtitle\n早晨\n朝\n\n", Ct);
        var legacy = new ExportInputs(ProjectExport.CuesHash([cue]), SubtitleLayout.TranslationAbove, "ass-anime",
            AssStyle.Load("ass-anime"), files, 0, 0, new AppSettings().Anime.TranslationLimit,
            project.Options.SourceLanguage, project.Options.TargetLanguage, 1);
        string inputs = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(legacy, ExportJson.Default.ExportInputs)));
        project.Stages[StageName.Export] = new(StageStatus.Done, DateTimeOffset.UtcNow, inputs);
        project.ExportContentHashes = [Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(files[0], Ct)))];
        await store.SaveAsync(project, Ct);
        string manifest = store.GetPaths(project).Manifest;
        var old = JsonNode.Parse(await File.ReadAllTextAsync(manifest, Ct))!.AsObject();
        old.Remove("exportedFileHashes");
        await File.WriteAllTextAsync(manifest, old.ToJsonString(), Ct);
        Assert.False((await export.RunAsync(project.VideoPath, options, ct: Ct)).Skipped);
        Assert.DoesNotContain("Generated by", await File.ReadAllTextAsync(files[0], Ct));
        Assert.True((await export.RunAsync(project.VideoPath, options, ct: Ct)).Skipped);
    }

    public void Dispose() => dir.Delete(true);
}
