using System.Text.Json;
using Video2Subtitle.Core.Editing;
using Video2Subtitle.Core.Export;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Settings;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed partial class ProjectTranslationTests
{
    [Fact]
    public async Task AnnotationBatchesResumeDeduplicateProtectManualAndSkip()
    {
        var cues = await WriteCues(81);
        foreach (var c in cues) c.Translation = "translated";
        cues[1].Annotation = new("manual");
        cues[2].Annotation = new("");
        await store.WriteCuesAsync(project, cues, Ct);
        await store.WriteBibleAsync(project, Bible, Ct);
        int calls = 0;
        var client = new ScriptedClient((request, _) =>
        {
            Assert.Equal(LlmPurpose.Annotate, request.Purpose);
            Assert.Contains("Standard", request.System);
            Assert.Contains(Bible.Synopsis, request.System);
            var input = JsonSerializer.Deserialize(request.User, AnnotationJson.Default.AnnotationInput)!;
            Assert.DoesNotContain(2, input.Eligible);
            Assert.DoesNotContain(3, input.Eligible);
            calls++;
            if (input.Eligible[0] == 1)
                return Task.FromResult("""{"items":[{"id":1,"concept":"Term","text":"Meaning"}]}""");
            Assert.Contains("Term", input.Explained);
            return Task.FromResult(calls == 2
                ? """{"items":[{"id":2,"concept":"bad","text":"bad"}]}"""
                : """{"items":[{"id":81,"concept":"term","text":"duplicate"}]}""");
        });
        var service = new ProjectAnnotations(store, settings, client);
        var options = new PipelineOptions { Annotations = AnnotationMode.Standard, AnnotationsRight = true };
        await Assert.ThrowsAsync<LlmFormatException>(() => service.RunAsync(Video, options, ct: Ct));
        Assert.Equal(cues, await store.ReadCuesAsync(project, Ct));
        var result = await service.RunAsync(Video, options, ct: Ct);
        Assert.Equal(3, calls);
        Assert.Equal(new SubtitleAnnotation("Meaning", true, Concept: "Term", Manual: false), result.Cues[0].Annotation);
        Assert.Equal(cues[1..], result.Cues[1..]);
        Assert.True((await service.RunAsync(Video, options, ct: Ct)).Skipped);
        Assert.Equal(3, calls);
        await service.RunAsync(Video, options, true, Ct);
        Assert.Equal(5, calls);
    }

    [Fact]
    public async Task AnnotationSettingsRecoveredForOlderProjectFiles()
    {
        var cues = await WriteCues(2);
        foreach (var c in cues) c.Translation = "translated";
        await store.WriteCuesAsync(project, cues, Ct);
        await store.WriteBibleAsync(project, Bible, Ct);
        var service = new ProjectAnnotations(store, settings, new ScriptedClient((_, _) => Task.FromResult("""{"items":[]}""")));
        Assert.Null(await service.RecoverOptionsAsync(Video, new(), Ct));
        // 直接运行译注不经过项目选项，相当于旧版项目文件：模式没记录，但阶段指纹里有
        await service.RunAsync(Video, new PipelineOptions { Annotations = AnnotationMode.Standard, AnnotationsRight = true }, ct: Ct);
        Assert.Equal((AnnotationMode.Standard, true), await service.RecoverOptionsAsync(Video, new(), Ct));
        // 字幕改过之后指纹对不上，不再猜
        var edited = await store.ReadCuesAsync(project, Ct);
        edited[0].Translation = "changed";
        await store.WriteCuesAsync(project, edited, Ct);
        Assert.Null(await service.RecoverOptionsAsync(Video, new(), Ct));
    }

    [Fact]
    public async Task AnnotationConcurrencyAndBudget()
    {
        var cues = await WriteCues(1);
        cues[0].Translation = "translated";
        await store.WriteCuesAsync(project, cues, Ct);
        var service = new ProjectAnnotations(store, settings, new ScriptedClient(async (_, ct) =>
        {
            cues[0].Annotation = new("edited");
            await store.WriteCuesAsync(project, cues, ct);
            return """{"items":[]}""";
        }));
        var options = new PipelineOptions { Annotations = AnnotationMode.Selected };
        await Assert.ThrowsAsync<LlmBudgetException>(() => service.RunAsync(Video, options with { MaxCost = 0 }, ct: Ct));
        await Assert.ThrowsAsync<EditorConflictException>(() => service.RunAsync(Video, options, ct: Ct));
        Assert.Equal("edited", (await store.ReadCuesAsync(project, Ct))[0].Annotation!.Text);
    }

    [Fact]
    public void AnnotationSurvivesSplitAndMergeOnce()
    {
        var cue = new Cue { Id = 1, Source = "世界", StartMs = 0, EndMs = 1000, TokenEnd = 1,
            Annotation = new("note", true, 150, 1200) };
        var halves = CueEditing.Split([cue], 1, 1, [new("世界", 0, 1000)], 0);
        Assert.Equal(cue.Annotation, halves[0].Annotation);
        Assert.Null(halves[1].Annotation);
        Assert.Equal(cue.Annotation, Assert.Single(CueEditing.Merge(halves, new HashSet<int> { 1 })).Annotation);
        halves[1].Annotation = new("second");
        Assert.Equal("note\nsecond", Assert.Single(CueEditing.Merge(halves, new HashSet<int> { 1 })).Annotation!.Text);
    }

    [Fact]
    public async Task FocusedAnnotationIsOnlyASuggestion()
    {
        var cues = await WriteCues(2);
        var service = new ProjectAnnotations(store, settings, new ScriptedClient((request, _) =>
        {
            var input = JsonSerializer.Deserialize(request.User, AnnotationJson.Default.AnnotationInput)!;
            Assert.Equal("focus", input.Focus);
            Assert.Equal([2], input.Eligible);
            return Task.FromResult("""{"items":[{"id":2,"concept":"focus","text":"note"}]}""");
        }));
        var note = await service.SuggestAsync(project, cues, 2, "focus", new() { Annotations = AnnotationMode.Detailed }, Ct);
        Assert.True(note!.Manual);
        Assert.Equal("note", note.Text);
        Assert.Equal(cues, await store.ReadCuesAsync(project, Ct));
    }

    [Theory]
    [InlineData("短注", 1850L, null, 3000L)]
    [InlineData("短注", 5200L, null, 5200L)]
    [InlineData("短注", 5200L, 2000L, 5200L)]
    [InlineData("短注", 9500L, null, 7000L)]
    [InlineData("1234567e\u0301", 1850L, null, 3200L)]
    [InlineData("1234567890", 1850L, 3000L, 5500L)]
    public void AutomaticAnnotationUsesCueEndAndReadingTime(string text, long cueEnd, long? start, long expectedEnd)
    {
        var note = new SubtitleAnnotation(text, StartMs: start);
        Assert.Equal((start ?? 1000L, expectedEnd), note.Interval(1000, cueEnd));
    }

    [Fact]
    public void AnnotationDurationCapOnlyAppliesToAutomaticEnd()
    {
        var note = new SubtitleAnnotation(new string('x', 60));
        Assert.Equal((0L, 6000L), note.Interval(0, 850));
        Assert.Equal((0L, 9000L), (note with { EndMs = 9000 }).Interval(0, 850));
        Assert.Equal((0L, 500L), (note with { EndMs = 500 }).Interval(0, 850));
    }

    [Fact]
    public async Task AnnotationWritersRespectTimingEscapingLayoutAndExportOptions()
    {
        var cues = await WriteCues(3);
        cues[0].Annotation = new(@"note{\b1}");
        cues[1].Annotation = new("another", true, 2500, 9100);
        cues[2] = cues[2] with { StartMs = 10000, EndMs = 14500, Annotation = new("last") };
        Assert.Equal((1000L, 3350L), cues[0].Annotation!.Interval(cues[0].StartMs, cues[0].EndMs));
        await store.WriteCuesAsync(project, cues, Ct);
        var service = new ProjectExport(store, settings);
        var options = new ExportOptions(SubtitleLayout.SourceAbove, Format: SubtitleFormat.Both);
        var result = await service.RunAsync(Video, options, ct: Ct);
        string ass = result.Files.Single(f => f.EndsWith(".ass", StringComparison.Ordinal));
        string srt = result.Files.Single(f => f.EndsWith(".srt", StringComparison.Ordinal));
        string text = await File.ReadAllTextAsync(ass, Ct);
        Assert.Contains(@"Dialogue: 1,0:00:01.00,0:00:02.50,Annotation,,0,0,0,,{\an7}note｛", text);
        Assert.Contains(@"Dialogue: 1,0:00:02.50,0:00:09.10,Annotation,,0,0,0,,{\an9}another", text);
        Assert.Contains(@"Dialogue: 1,0:00:10.00,0:00:14.50,Annotation,,0,0,0,,{\an7}last", text);
        Assert.DoesNotContain("another", await File.ReadAllTextAsync(srt, Ct));
        await service.RunAsync(Video, options with { SrtAnnotations = true }, ct: Ct);
        Assert.Contains("[another]", await File.ReadAllTextAsync(srt, Ct));
        await service.RunAsync(Video, options with { HideAnnotations = true }, ct: Ct);
        Assert.DoesNotContain("Annotation", await File.ReadAllTextAsync(ass, Ct));
    }
}
