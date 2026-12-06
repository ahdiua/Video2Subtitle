using Video2Subtitle.Core.Export;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Settings;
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

    [Theory]
    [InlineData(SubtitleFormat.Ass)]
    [InlineData(SubtitleFormat.Srt)]
    public async Task ProtectsForeignSubtitlesEvenOnCacheHit(SubtitleFormat format)
    {
        await SeedAsync();
        var options = new ExportOptions(Format: format);
        string path = Assert.Single((await export.RunAsync(project.VideoPath, options, ct: Ct)).Files);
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
