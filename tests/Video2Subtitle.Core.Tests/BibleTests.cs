using System.Text.Json;
using Video2Subtitle.Core.Editing;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Translation;
using Video2Subtitle.Core.Workspace;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed partial class ProjectTranslationTests
{
    [Fact]
    public void BibleChangesMatchSourceAndOldTranslationIncludingManualRows()
    {
        var old = new FilmBible("开场", "平静", [new("甲", "阿甲", "女", "平辈")], [new("川", "河流"), new("灯", "灯火")]);
        var next = old with { Characters = [old.Characters[0] with { Notes = "师生" }], Terms = [new("灯", "明灯"), new("港", "码头")] };
        Cue[] cues = [new() { Id=4,Source="甲来了" }, new() { Id=8,Source="昨日", Translation="河流",Flags=CueFlags.Edited },
            new() { Id=9,Source="港",Translation="船" }, new() { Id=10,Source="天晴",Translation="灯火" }, new() { Id=12,Source="木" }];
        var impact = BibleStore.Compare(old, next, cues);
        Assert.Equal([4,8,9,10], impact.Ids);
        Assert.Equal(1, impact.Edited);
        Assert.False(impact.WholeFilm);
        Assert.True(BibleStore.Compare(old, next with { Tone="激烈" }, cues).WholeFilm);
        Assert.Equal(cues.Length, BibleStore.Compare(old, next with { Synopsis="尾声" }, cues).Ids.Length);
        Assert.False(BibleStore.Compare(old, old, cues).Dirty);
    }

    [Fact]
    public async Task BibleCloseFlushProtectsManualReferenceAndRejectsExternalEdits()
    {
        await WriteCues(2);
        var service = new BibleStore(store, settings);
        Assert.Null((await service.LoadAsync(project, Ct)).Bible);
        await store.WriteBibleAsync(project, Bible, Ct);
        var data = await service.LoadAsync(project, Ct);
        var draft = Bible with { Synopsis = "手工写的概要" };
        string hash = data.FileHash;
        var autosave = new EditorAutosave(async ct => hash = await service.SaveAsync(data, hash, draft, ct));
        autosave.Changed();
        var closing = new WorkspaceSettings(null, settings) { FlushEditor = autosave.FlushAsync };
        await closing.FlushAsync(Ct);
        var fake = new LlmSplitterTests.Fake(_ => throw new InvalidOperationException("不应调用模型"));
        var result = await new ProjectAnalysis(store, settings, fake).RunAsync(Video, ct: Ct);
        Assert.True(result.ManuallyEdited);
        Assert.Empty(fake.Requests);
        Assert.Equal(draft.Synopsis, result.Bible.Synopsis);
        await File.AppendAllTextAsync(Paths.Bible, " ", Ct);
        var external = await File.ReadAllBytesAsync(Paths.Bible, Ct);
        autosave.Changed();
        await Assert.ThrowsAsync<EditorConflictException>(() => closing.FlushAsync(Ct));
        Assert.True(autosave.Pending && autosave.Conflicted);
        Assert.False(closing.IsClosing);
        Assert.Equal(external, await File.ReadAllBytesAsync(Paths.Bible, Ct));
    }

    [Fact]
    public async Task ReanalyzeConfirmsBeforeCallingAndInvalidatesOnlyAfterAcceptance()
    {
        await WriteCues(2);
        await store.WriteBibleAsync(project, Bible, Ct);
        var session = new ProjectSession();
        await session.OpenAsync(Video, settings, Ct);
        var read = await new BibleStore(store, settings).LoadAsync(project, Ct);
        var fake = new LlmSplitterTests.Fake(_ => """{"synopsis":"新概要","tone":"低沉","characters":[],"terms":[]}""");
        var host = new PipelineHost { CreateAnalysis = (s,c) => new(s,c,fake) };
        Assert.False(await host.ReanalyzeAsync(session, settings, read, message =>
        {
            Assert.Contains("覆盖", message);
            Assert.Contains("费用", message);
            Assert.NotNull(host.Active);
            return Task.FromResult(false);
        }, new ProgressLog(), Ct));
        Assert.Empty(fake.Requests);
        Assert.True(await host.ReanalyzeAsync(session, settings, read, _ => Task.FromResult(true), new ProgressLog(), Ct));
        Assert.Single(fake.Requests);
        Assert.Equal("新概要", (await store.ReadBibleAsync(project, Ct)).Synopsis);
        Assert.Equal(StageStatus.Pending, (await Manifest()).Stages[StageName.Translate].Status);
    }

    [Fact]
    public async Task FullTranslationEstimateUsesOnlyLastFullLedgerAndUnknownCostsStayUnknown()
    {
        await File.WriteAllLinesAsync(Paths.Llm, [
            """{"purpose":"translate","correlationId":"old/translate/0","cost":100}""",
            """{"purpose":"translate","correlationId":"run/translate/0","cost":0.12}""",
            """{"purpose":"analyze","correlationId":"run/analyze/0","cost":1}""",
            """{"purpose":"translate","correlationId":"run/translate/25","cost":0.08}""",
            """{"purpose":"translate","correlationId":"local/retranslate/8","cost":0.3}"""
        ], Ct);
        Assert.Equal(.20m, await BibleStore.EstimateAsync(Paths.Llm, null, Ct));
        Assert.Equal(.20m, await BibleStore.EstimateAsync(Paths.Llm, new("run/translate/", []), Ct));
        Assert.Null(await BibleStore.EstimateAsync(Paths.Llm, new("absent/translate/", []), Ct));
        await File.AppendAllTextAsync(Paths.Llm, """{"purpose":"translate","correlationId":"run/translate/50","cost":null}""", Ct);
        Assert.Null(await BibleStore.EstimateAsync(Paths.Llm, new("run/translate/", []), Ct));
        await File.WriteAllLinesAsync(Paths.Llm, [
            """{"purpose":"translate","jobName":"job1","correlationId":"submit/a","cost":0.30}""",
            """{"purpose":"translate","jobName":"job2","correlationId":"collect/b","cost":0.01}"""
        ], Ct);
        Assert.Equal(.31m, await BibleStore.EstimateAsync(Paths.Llm, new(null, ["job1", "job2"]), Ct));
        Assert.Null(await BibleStore.EstimateAsync(Paths.Llm, new(null, ["job1", "missing"]), Ct));
    }

    [Fact]
    public void WholeFilmBatchJsonRemainsByteCompatible()
    {
        var batch = new BatchInput([], [new(17,"abc",1.25m)], [], []);
        const string historical = """{"previous":[],"items":[{"id":17,"src":"abc","dur":1.25}],"following":[],"edited":[],"feedback":null}""";
        Assert.Equal(historical, JsonSerializer.Serialize(batch, TranslationText.Json.BatchInput));
        Assert.Equal(TranslationText.Hash(historical), TranslationText.Hash(batch, TranslationText.Json.BatchInput));
    }

    [Fact]
    public async Task FullBibleActionConfirmsLedgerEstimateAndPreservesHumanTranslation()
    {
        await WriteCues(4);
        await store.WriteBibleAsync(project, Bible, Ct);
        var llm = new LlmSplitterTests.Fake(Answer);
        var translate = new ProjectTranslation(store, settings, llm);
        await translate.RunAsync(Video, correlationPrefix: "film", ct: Ct);
        await File.WriteAllTextAsync(Paths.Llm, """{"purpose":"translate","correlationId":"film/translate/0","cost":0.0123}""", Ct);
        var editor = new EditorStore(store, settings);
        var old = await editor.LoadAsync(project, Ct);
        await editor.SaveAsync(project, old.FileHash, CueEditing.Replace(old.Cues, CueEditing.Translation(old.Cues[1], "保留手稿")), Ct);
        var data = await new BibleStore(store, settings).LoadAsync(project, Ct);
        var session = new ProjectSession();
        await session.OpenAsync(Video, settings, Ct);
        var host = new PipelineHost { CreateTranslation = (_, _) => translate };
        int requests = llm.Requests.Count;
        Assert.Null(await host.TranslateBibleAsync(session, settings, data, true, text =>
        {
            Assert.Contains("$0.0123", text);
            Assert.NotNull(host.Active);
            return Task.FromResult(false);
        }, new ProgressLog(), Ct));
        Assert.Equal(requests, llm.Requests.Count);
        var done = await host.TranslateBibleAsync(session, settings, data, true, _ => Task.FromResult(true), new ProgressLog(), Ct);
        Assert.Equal((3,1), (done!.Translated, done.SkippedEdited));
        Assert.Equal([1,3,4], llm.Requests.Skip(requests).SelectMany(r => Input(r).Items.Select(i => i.Id)));
        Assert.Equal("保留手稿", (await store.ReadCuesAsync(project, Ct))[1].Translation);
        var noCost = await new BibleStore(store, settings).LoadAsync(project, Ct);
        Assert.Null(await host.TranslateBibleAsync(session, settings, noCost, true, text =>
        {
            Assert.Contains("无法估算", text);
            return Task.FromResult(false);
        }, new ProgressLog(), Ct));
    }

    [Fact]
    public async Task LegacyVerifiedTranslationCapturesBaselineBeforeFirstBibleEdit()
    {
        await WriteCues(2);
        await store.WriteBibleAsync(project, Bible, Ct);
        await new ProjectTranslation(store, settings, new LlmSplitterTests.Fake(Answer)).RunAsync(Video, ct: Ct);
        var old = await Manifest();
        old.UsedBible = null;
        await store.SaveAsync(old, Ct);
        var service = new BibleStore(store, settings);
        var loaded = await service.LoadAsync(old, Ct);
        Assert.NotNull(loaded.Used);
        await service.SaveAsync(loaded, loaded.FileHash, Bible with { Tone = "不同的基调" }, Ct);
        Assert.Equal(Bible.Tone, (await Manifest()).UsedBible!.Bible.Tone);
        var refreshed = await service.LoadAsync(old, Ct);
        Assert.True(refreshed.Impact(refreshed.Bible!).WholeFilm);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TermEditDoesNotPurchaseUnrelatedGapsOrAdoptAChangedRoute(bool changeRoute)
    {
        await WriteCues(4);
        await store.WriteBibleAsync(project, Bible, Ct);
        var llm = new LlmSplitterTests.Fake(Answer);
        var translation = new ProjectTranslation(store, settings, llm);
        await translation.RunAsync(Video, ct: Ct);
        var editor = new EditorStore(store, settings);
        var doc = await editor.LoadAsync(project, Ct);
        await editor.SaveAsync(project, doc.FileHash, CueEditing.Replace(doc.Cues, CueEditing.Translation(doc.Cues[^1], null)), Ct);
        var bible = new BibleStore(store, settings);
        var baseline = await bible.LoadAsync(project, Ct);
        await bible.SaveAsync(baseline, baseline.FileHash, Bible with { Terms = [.. Bible.Terms, new("台詞1","第一句")] }, Ct);
        if (changeRoute)
        {
            var p = await Manifest();
            p.Options = p.Options with { Translate = p.Options.Translate with { Model = "新模型" } };
            await store.SaveAsync(p, Ct);
        }
        var reviewed = await bible.LoadAsync(project, Ct);
        int requests = llm.Requests.Count;
        var run = translation.TranslateBibleAsync(reviewed, false, null, Ct);
        if (changeRoute)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => run);
            Assert.Equal(requests, llm.Requests.Count);
            Assert.True((await bible.LoadAsync(project, Ct)).Impact(reviewed.Bible!).Dirty);
        }
        else
        {
            Assert.Equal(1, (await run).Translated);
            Assert.Equal(1, Assert.Single(Input(Assert.Single(llm.Requests.Skip(requests))).Items).Id);
            var after = await bible.LoadAsync(project, Ct);
            Assert.Null(after.Cues[^1].Translation);
            Assert.False(after.Impact(after.Bible!).Dirty);
        }
    }
}
