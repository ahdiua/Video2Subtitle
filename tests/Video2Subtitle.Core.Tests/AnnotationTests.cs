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

    [Fact]
    public async Task AnnotationWritersRespectTimingEscapingLayoutAndExportOptions()
    {
        var cues = await WriteCues(2);
        cues[0].Annotation = new(@"note{\b1}");
        cues[1].Annotation = new("another", true, 3500, 8100);
        Assert.Equal((1000L, 5000L), cues[0].Annotation!.Interval(1000));
        Assert.Equal((0L, 8000L), new SubtitleAnnotation(new string('x', 60)).Interval(0));
        await store.WriteCuesAsync(project, cues, Ct);
        var service = new ProjectExport(store, settings);
        var options = new ExportOptions(SubtitleLayout.SourceAbove, Format: SubtitleFormat.Both);
        var result = await service.RunAsync(Video, options, ct: Ct);
        string ass = result.Files.Single(f => f.EndsWith(".ass", StringComparison.Ordinal));
        string srt = result.Files.Single(f => f.EndsWith(".srt", StringComparison.Ordinal));
        string text = await File.ReadAllTextAsync(ass, Ct);
        Assert.Contains(@"Dialogue: 1,0:00:01.00,0:00:03.50,Annotation,,0,0,0,,{\an7}note｛", text);
        Assert.Contains(@"Dialogue: 1,0:00:03.50,0:00:08.10,Annotation,,0,0,0,,{\an9}another", text);
        Assert.DoesNotContain("another", await File.ReadAllTextAsync(srt, Ct));
        await service.RunAsync(Video, options with { SrtAnnotations = true }, ct: Ct);
        Assert.Contains("[another]", await File.ReadAllTextAsync(srt, Ct));
        await service.RunAsync(Video, options with { HideAnnotations = true }, ct: Ct);
        Assert.DoesNotContain("Annotation", await File.ReadAllTextAsync(ass, Ct));
    }
}
