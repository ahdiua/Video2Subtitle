using System.Text.Json;
using Video2Subtitle.Core.Editing;
using Video2Subtitle.Core.Export;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Segmentation;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Translation;
using Video2Subtitle.Core.Workspace;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed partial class ProjectTranslationTests
{
    [Fact]
    public async Task ReviewBlockedRetranslationKeepsManualText()
    {
        var cue = Assert.Single(await WriteCues(1));
        var manual = CueEditing.Translation(cue, "人工定稿") with { SourceFix = "原文修正", ReviewNote = "保留备注" };
        await store.WriteCuesAsync(project, [manual], Ct);
        await store.WriteBibleAsync(project, Bible, Ct);
        var fake = new LlmSplitterTests.Fake(_ => throw new LlmBlockedException("BLOCKED"));
        var service = new ProjectTranslation(store, settings, fake);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RetranslateAsync(Video, [1], null, null, null, Ct));
        var saved = Assert.Single(await store.ReadCuesAsync(project, Ct));
        Assert.NotEmpty(fake.Requests);
        Assert.Equal(manual, saved);
        Assert.Contains("人工定稿", SrtWriter.Write([saved], SubtitleLayout.TranslationOnly, Ct));
    }

    [Fact]
    public async Task ReviewMixedRetranslationCommitsOnlySuccessfulRows()
    {
        var cues = (await WriteCues(2)).Select(c => CueEditing.Translation(c, $"旧译{c.Id}")).ToArray();
        await store.WriteCuesAsync(project, cues, Ct);
        await store.WriteBibleAsync(project, Bible, Ct);
        int calls = 0;
        var fake = new LlmSplitterTests.Fake(_ => ++calls == 1
            ? """{"items":[{"id":1,"zh":"新译"}]}""" : throw new LlmBlockedException("BLOCKED"));
        var service = new ProjectTranslation(store, settings, fake);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RetranslateAsync(Video, [1, 2], null, null, null, Ct));
        var saved = await store.ReadCuesAsync(project, Ct);
        Assert.Equal("新译", saved[0].Translation);
        Assert.False(saved[0].Flags.HasFlag(CueFlags.Edited));
        Assert.Equal(cues[1], saved[1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReviewChangedGlossaryDuringInterruption(bool legacy)
    {
        var cues = await WriteCues(4);
        foreach (var cue in cues) cue.Source = "七海";
        await store.WriteCuesAsync(project, cues, Ct);
        await store.WriteBibleAsync(project, Bible, Ct);
        static string Reply(LlmRequest request, string target) =>
            JsonSerializer.Serialize(new { items = new[] { new { id = Input(request).Items.Single().Id, zh = target } } });
        var fake = new LlmSplitterTests.Fake(r => Input(r).Items.Single().Id == 4
            ? throw new IOException("模拟中断") : Reply(r, "小七"));
        await Assert.ThrowsAsync<TranslationIncompleteException>(() =>
            new ProjectTranslation(store, settings, fake).RunAsync(Video, ct: Ct));
        if (legacy)
        {
            // 旧版只对 user 计算摘要，即使内容相同也不能跨术语版本复用。
            foreach (var file in Directory.EnumerateFiles(Path.Combine(Paths.DirectoryPath, "translate"), "*.json", SearchOption.AllDirectories))
            {
                var saved = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(file, Ct))!;
                int id = saved["lines"]![0]!["id"]!.GetValue<int>();
                var request = fake.Requests.Single(r => Input(r).Items.Single().Id == id);
                saved["inputHash"] = TranslationText.Hash(request.User);
                await File.WriteAllTextAsync(file, saved.ToJsonString(), Ct);
            }
        }

        var bibleStore = new BibleStore(store, settings);
        var doc = await bibleStore.LoadAsync(project, Ct);
        var revision = Bible with { Characters = [new("七海", "新译名")] };
        await bibleStore.SaveAsync(doc, doc.FileHash, revision, Ct);
        var resumed = new LlmSplitterTests.Fake(r => Reply(r, "新译名"));
        var result = await new ProjectTranslation(store, settings, resumed).RunAsync(Video, ct: Ct);
        var disk = await Manifest();
        Assert.Equal(StageStatus.Done, disk.Stages[StageName.Translate].Status);
        Assert.Equal("新译名", disk.UsedBible?.Bible.Characters[0].Target);
        Assert.Equal(4, resumed.Requests.Count);
        Assert.Equal(Enumerable.Repeat("新译名", 4), result.Cues.Select(c => c.Translation));
    }

    [Fact]
    public async Task ReviewConfirmingAssShouldNotOverwriteUnlistedSrt()
    {
        await WriteCues(1);
        var doc = await new EditorStore(store, settings).LoadAsync(project, Ct);
        var session = new ProjectSession();
        await session.OpenAsync(Video, settings, Ct);
        var ass = Path.ChangeExtension(Video, ".ass");
        var srt = Path.ChangeExtension(Video, ".srt");
        await File.WriteAllTextAsync(ass, "外部 ASS", Ct);
        await File.WriteAllTextAsync(srt, "外部 SRT", Ct);
        var messages = new List<string>();
        await new PipelineHost().ExportEditorAsync(session, settings,
            new(SubtitleLayout.SourceOnly, Format: SubtitleFormat.Both), doc.FileHash,
            msg => { messages.Add(msg); return Task.FromResult(true); }, Ct);
        var confirmation = Assert.Single(messages);
        Assert.Contains(ass, confirmation);
        Assert.Contains(srt, confirmation);
        Assert.DoesNotContain("外部 SRT", await File.ReadAllTextAsync(srt, Ct));
        foreach (var file in new[] { ass, srt })
        {
            var backup = Assert.Single(Directory.GetFiles(directory.FullName, "*.v2s-conflict-*" + Path.GetExtension(file)));
            Assert.Equal(file == ass ? "外部 ASS" : "外部 SRT", await File.ReadAllTextAsync(backup, Ct));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReviewExportRechecksNewAndChangedTargetsBeforeWriting(bool alreadyExisted)
    {
        await WriteCues(1);
        var doc = await new EditorStore(store, settings).LoadAsync(project, Ct);
        var session = new ProjectSession();
        await session.OpenAsync(Video, settings, Ct);
        var ass = Path.ChangeExtension(Video, ".ass");
        var srt = Path.ChangeExtension(Video, ".srt");
        await File.WriteAllTextAsync(ass, "外部 ASS", Ct);
        if (alreadyExisted) await File.WriteAllTextAsync(srt, "外部 SRT", Ct);
        int prompts = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new PipelineHost().ExportEditorAsync(session, settings,
            new(SubtitleLayout.SourceOnly, Format: SubtitleFormat.Both), doc.FileHash, async message =>
            {
                if (++prompts == 1)
                {
                    Assert.Equal(alreadyExisted, message.Contains(srt, StringComparison.Ordinal));
                    await File.WriteAllTextAsync(srt, "刚保存", Ct);
                    return true;
                }
                Assert.Contains(srt, message);
                return false;
            }, Ct));
        Assert.Equal(2, prompts);
        Assert.Equal("外部 ASS", await File.ReadAllTextAsync(ass, Ct));
        Assert.Equal("刚保存", await File.ReadAllTextAsync(srt, Ct));
    }

    [Fact]
    public void ReviewBothKeepsExplicitExtension()
    {
        var path = Path.ChangeExtension(Video, ".SRT");
        var both = ProjectExport.OutputFiles(Video, new(Format: SubtitleFormat.Both, Out: path));
        Assert.Equal([Path.ChangeExtension(Video, ".ass"), path], both);
    }

    [Fact]
    public async Task ReviewLinuxIndependentOutputReceipts()
    {
        if (!OperatingSystem.IsLinux()) Assert.Skip("仅验证 Linux 区分大小写的路径");
        var cues = await WriteCues(1);
        var export = new ProjectExport(store, settings);
        var first = Path.Combine(directory.FullName, "A.srt");
        var second = Path.Combine(directory.FullName, "a.srt");
        var output = new ExportOptions(SubtitleLayout.SourceOnly, Format: SubtitleFormat.Srt, Out: first);
        await export.RunAsync(Video, output, ct: Ct);
        if (File.Exists(second)) Assert.Skip("文件系统不区分大小写");
        File.Copy(first, second);
        var before = File.ReadAllText(second);
        cues[0].Source = "新字幕";
        await store.WriteCuesAsync(project, cues, Ct);
        var error = await Record.ExceptionAsync(() => export.RunAsync(Video, output with { Out = second }, ct: Ct));
        Assert.Equal(before, File.ReadAllText(second));
        Assert.True(ProjectExport.RequiresOverwrite(Assert.IsType<InvalidOperationException>(error)));
    }

    [Fact]
    public async Task ReviewLinuxExplicitUppercaseExtension()
    {
        if (!OperatingSystem.IsLinux()) Assert.Skip("仅验证 Linux 区分大小写的路径");
        await WriteCues(1);
        var export = new ProjectExport(store, settings);
        var requested = Path.Combine(directory.FullName, "out.SRT");
        var other = Path.Combine(directory.FullName, "out.srt");
        File.WriteAllText(other, "其他文件");
        if (File.Exists(requested)) Assert.Skip("文件系统不区分大小写");
        var options = new ExportOptions(SubtitleLayout.SourceOnly, Format: SubtitleFormat.Srt, Out: requested, Overwrite: true);
        await export.RunAsync(Video, options, ct: Ct);
        Assert.Equal("其他文件", File.ReadAllText(other));
        Assert.True(File.Exists(requested));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(9000L)]
    public void ReviewSplitDoesNotInterpolateAcrossSilence(long? wordEnd)
    {
        Token[] tokens = [new("世界", 0, wordEnd), new("別の字幕", 10000)];
        Cue cue = new() { Id = 1, Source = "世界", StartMs = 350, EndMs = 1350, TokenStart = 0, TokenEnd = 1 };
        var halves = CueEditing.Split([cue], 1, 1, tokens, 350);
        Assert.Equal(850, halves[0].EndMs);
        Assert.Equal(850, halves[1].StartMs);
    }

    [Fact]
    public void ReviewSourceOnlyKeepsTimingAndSourceIssuesWithoutDemandingTranslation()
    {
        var timing = settings.Anime;
        var cue = new Cue { Id = 1, Source = "世界", StartMs = 0, EndMs = 2000 };
        string? Issue(Cue c, SubtitleLayout layout) => CueEditing.Issue(CueEditing.Assess(c, timing, true), null, timing, layout);
        Assert.Null(Issue(cue, SubtitleLayout.SourceOnly));
        Assert.NotNull(Issue(cue, SubtitleLayout.TranslationAbove));
        Assert.Null(Issue(cue with { Flags = CueFlags.IncompleteTranslation }, SubtitleLayout.SourceOnly));
        Assert.NotNull(Issue(cue with { EndMs = 1 }, SubtitleLayout.SourceOnly));
        Assert.NotNull(Issue(cue with { SourceFix = "修正" }, SubtitleLayout.SourceOnly));
    }
}

public sealed partial class ProjectTranscriptionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReviewForcedSpeechResumeDoesNotDoubleBill(bool priorRun)
    {
        using var http = new HttpClient(new BatchHandler());
        var run = OfflineRunner(settings, OfflineLlm(), http);
        // 120 秒切成四块。第四块返回前取消，再用同一个强制重跑参数续跑。
        api.MaxMs = 61000;
        int completed = 0;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var options = new PipelineOptions(FromStage: StageName.Transcribe, Export: new(SubtitleLayout.SourceOnly))
            { Proofread = false };
        if (priorRun) Assert.Equal(PipelineOutcome.Completed, (await run.RunAsync(video, options, ct: Ct)).Outcome);
        api.BeforeSuccess = () => { if (Interlocked.Increment(ref completed) == 4) stop.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.RunAsync(video, options, ct: stop.Token));
        var paths = store.GetPaths(video, 1);
        Assert.NotEmpty(Directory.GetFiles(paths.Stt, "*.json", SearchOption.AllDirectories));
        api.BeforeSuccess = null;
        var result = await run.RunAsync(video, options, ct: Ct);
        Assert.Equal(PipelineOutcome.Completed, result.Outcome);
        var successful = (await File.ReadAllLinesAsync(paths.SttLog, Ct))
            .Count(line => JsonSerializer.Deserialize(line, SttJsonContext.Default.SttLogEntry)!.StatusCode == 200);
        Assert.Equal(priorRun ? 8 : 4, successful);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReviewForcedSegmentationResumeSkipsPaidBatches(bool priorRun)
    {
        var config = settings with { LlmMaxConcurrency = 1, Anime = settings.Anime with { LlmSplitMinLength = 0 } };
        using var http = new HttpClient(new BatchHandler());
        // 每条独立成组，累计超过一批。第二批返回前取消。
        var words = Enumerable.Range(0, 100).Select(i => new { word = "Hello!", start = i, end = i + .5 });
        var segments = Enumerable.Range(0, 100).Select(i => new { start = i, end = i + .5 });
        api.Response = JsonSerializer.Serialize(new { words, segments });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        int calls = 0;
        static string Reply(LlmRequest request) => JsonSerializer.Serialize(new
        {
            groups = request.User.Split('\n').Where(s => s.Contains('\t'))
                .Select(s => new { id = int.Parse(s.Split('\t')[0]), cuts = Array.Empty<int>() })
        });
        var first = new LlmSplitterTests.Fake(r =>
        {
            if (++calls == 2) stop.Cancel();
            stop.Token.ThrowIfCancellationRequested();
            return Reply(r);
        });
        var options = new PipelineOptions(FromStage: StageName.Segment, Export: new(SubtitleLayout.SourceOnly))
            { Proofread = false };
        if (priorRun)
        {
            var warm = new LlmSplitterTests.Fake(Reply);
            Assert.Equal(PipelineOutcome.Completed, (await OfflineRunner(config, warm, http).RunAsync(video, options, ct: Ct)).Outcome);
            Assert.Equal(2, warm.Requests.Count);
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            OfflineRunner(config, first, http).RunAsync(video, options, ct: stop.Token));
        var split = Path.Combine(store.GetPaths(video, 1).DirectoryPath, "split");
        Assert.Equal(priorRun ? 2 : 1, Directory.GetFiles(split, "*.json", SearchOption.AllDirectories).Length);
        var resumed = new LlmSplitterTests.Fake(Reply);
        var result = await OfflineRunner(config, resumed, http).RunAsync(video, options, ct: Ct);
        Assert.Equal(PipelineOutcome.Completed, result.Outcome);
        Assert.Equal(first.Requests[1].User, Assert.Single(resumed.Requests).User);
    }

    [Theory]
    [InlineData(StageName.Segment, "[")]
    [InlineData(StageName.Segment, "[null]")]
    [InlineData(StageName.Transcribe, "[")]
    public async Task ReviewForcedSegmentationHandlesCorruptCuesBeforePaidCalls(StageName from, string broken)
    {
        var config = settings with { Anime = settings.Anime with { LlmSplitMinLength = 0 } };
        using var http = new HttpClient(new BatchHandler());
        var options = new PipelineOptions(FromStage: StageName.Segment, Export: new(SubtitleLayout.SourceOnly))
            { Proofread = false };
        var first = await OfflineRunner(config, OfflineLlm(), http).RunAsync(video, options, ct: Ct);
        Assert.Equal(PipelineOutcome.Completed, first.Outcome);
        await File.WriteAllTextAsync(store.GetPaths(video, 1).Cues, broken, Ct);
        int speechCalls = api.Calls;
        var fake = new LlmSplitterTests.Fake(_ => """{"groups":[{"id":1,"cuts":[]}]}""");
        var result = await OfflineRunner(config, fake, http).RunAsync(video, options with { FromStage = from }, ct: Ct);
        Assert.Equal(PipelineOutcome.Failed, result.Outcome);
        Assert.Contains("cues.json", result.Error);
        // 独立 split 命令不经过流水线预检，也应在调用模型前停止。
        await Assert.ThrowsAsync<InvalidDataException>(() => new ProjectSegmentation(store, config, fake)
            .RunAsync(video, null, false, SplitFormat.Ids, true, Ct));
        Assert.Equal(speechCalls, api.Calls);
        Assert.Empty(fake.Requests);
        Assert.Equal(broken, await File.ReadAllTextAsync(store.GetPaths(video, 1).Cues, Ct));
    }
}
