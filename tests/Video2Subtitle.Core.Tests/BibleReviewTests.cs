using System.Text.Json;
using System.Text.Json.Nodes;
using Video2Subtitle.Core.Editing;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Translation;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Workspace;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed partial class ProjectTranslationTests
{
    private async Task<BibleDocument> ChangedNames()
    {
        var cues = await WriteCues(3);
        cues[0].Source = cues[2].Source = "朝";
        await store.WriteCuesAsync(project, cues, Ct);
        var before = new FilmBible("旧称留在概要中", "清楚", [new("朝","旧称")], [new("舟","小船")]);
        await store.WriteBibleAsync(project, before, Ct);
        await new ProjectTranslation(store, settings, new LlmSplitterTests.Fake(Answer)).RunAsync(Video, ct: Ct);
        var bible = new BibleStore(store, settings);
        var doc = await bible.LoadAsync(project, Ct);
        await bible.SaveAsync(doc, doc.FileHash, before with { Characters = [new("朝","新称")], Terms = [new("塔","高塔")] }, Ct);
        return await bible.LoadAsync(project, Ct);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StagedBibleRetryKeepsPublishedPairAndReusesFirstBatch(bool cancel)
    {
        var doc = await ChangedNames();
        byte[] original = await File.ReadAllBytesAsync(Paths.Cues, Ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var sent = new List<int>();
        bool failing = true;
        var llm = new LlmSplitterTests.Fake(r =>
        {
            int id = Input(r).Items.Single().Id;
            sent.Add(id);
            if (id == 3 && failing)
            {
                if (cancel) { stop.Cancel(); stop.Token.ThrowIfCancellationRequested(); }
                else return """{"items":[]}""";
            }
            return $$"""{"items":[{"id":{{id}},"zh":"新称"}]}""";
        });
        var run = new ProjectTranslation(store,settings,llm).TranslateBibleAsync(doc,false,null,stop.Token);
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        else await Assert.ThrowsAsync<InvalidOperationException>(() => run);
        Assert.Equal(original, await File.ReadAllBytesAsync(Paths.Cues, Ct));
        Assert.Equal(doc.Used!.TranslationHash, (await Manifest()).UsedBible!.TranslationHash);
        failing = false;
        sent.Clear();
        var retry = await new BibleStore(store, settings).LoadAsync(project,Ct);
        await new ProjectTranslation(store,settings,llm).TranslateBibleAsync(retry,false,null,Ct);
        Assert.Equal([3],sent);
        var saved = await store.ReadCuesAsync(project,Ct);
        Assert.Equal(["新称","译文2","新称"], saved.Select(c => c.Translation));
        Assert.Equal("新称", (await Manifest()).UsedBible!.Bible.Characters[0].Target);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReanalysisPreservesExternalSaveDuringModelRequest(bool existing)
    {
        await WriteCues(2);
        if (existing) await store.WriteBibleAsync(project,Bible,Ct);
        var read = await new BibleStore(store,settings).LoadAsync(project,Ct);
        var session = new ProjectSession();
        await session.OpenAsync(Video,settings,Ct);
        var fake = new ScriptedClient(async (_,ct) =>
        {
            await store.WriteBibleAsync(project,Bible with { Tone="外部编辑" },ct);
            return """{"synopsis":"模型版本","tone":"不同","characters":[],"terms":[]}""";
        });
        var host = new PipelineHost { CreateAnalysis = (s,c) => new(s,c,fake) };
        await Assert.ThrowsAsync<EditorConflictException>(() => host.ReanalyzeAsync(session,settings,read,_=>Task.FromResult(true),new ProgressLog(),Ct));
        Assert.Equal("外部编辑",(await store.ReadBibleAsync(project,Ct)).Tone);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BibleFinalRecheckPreservesExternalVersions(bool changeBible)
    {
        var data = await ChangedNames();
        var llm = new ScriptedClient(async (r, ct) =>
        {
            if (Input(r).Items[0].Id == 3)
            {
                if (changeBible) await store.WriteBibleAsync(project, data.Bible! with { Tone = "外部基调" }, ct);
                else await store.WriteCuesAsync(project, CueEditing.Replace(data.Cues, CueEditing.Translation(data.Cues[1], "人工定稿")), ct);
            }
            return $$"""{"items":[{"id":{{Input(r).Items[0].Id}},"zh":"暂存结果"}]}""";
        });
        await Assert.ThrowsAsync<EditorConflictException>(() => new ProjectTranslation(store, settings, llm)
            .TranslateBibleAsync(data, false, null, Ct));
        var disk = await store.ReadCuesAsync(project, Ct);
        Assert.DoesNotContain(disk, c => c.Translation == "暂存结果");
        if (changeBible) Assert.Equal("外部基调", (await store.ReadBibleAsync(project, Ct)).Tone);
        else Assert.Equal("人工定稿", disk[1].Translation);
        Assert.Equal(data.Used!.TranslationHash, (await Manifest()).UsedBible!.TranslationHash);
    }

    [Fact]
    public async Task LocalBibleRequestExplainsCurrentAndAllTermChanges()
    {
        var reviewed = await ChangedNames();
        var llm = new LlmSplitterTests.Fake(Answer);
        var config = settings with { Translate = settings.Translate with { Model = "revised-model" } };
        await new ProjectTranslation(store,config,llm).TranslateBibleAsync(reviewed,false,"语气坚定",null,Ct);
        Assert.All(llm.Requests,r =>
        {
            Assert.Equal(config.Translate, r.Route);
            Assert.Contains("必须遵循",r.System);
            Assert.Contains("current",r.System);
            var body = GeminiClient.RenderRequest(r, LlmSchema.TranslationItems);
            Assert.Equal(r.System, (string?)body["systemInstruction"]!["parts"]![0]!["text"]);
            Assert.Equal(r.User, (string?)body["contents"]![0]!["parts"]![0]!["text"]);
            string feedback = Input(r).Feedback!;
            foreach (string s in new[] {"朝","旧称","新称","新增","塔","删除","舟","以新译名为准","语气坚定"}) Assert.Contains(s,feedback);
            Assert.NotNull(Input(r).Items.Single().Current);
        });
        var current = await Manifest();
        Assert.Equal(reviewed.Project.Options.Translate, current.Options.Translate);
        Assert.Equal(StageStatus.Done, current.Stages[StageName.Translate].Status);
    }

    [Theory]
    [InlineData(false,false)]
    [InlineData(false,true)]
    [InlineData(true,false)]
    [InlineData(true,true)]
    public async Task ChineseKanaRetriesThenAcceptsCleanOrFlagsLatest(bool local,bool repeated)
    {
        await WriteCues(1);
        await store.WriteBibleAsync(project,Bible,Ct);
        int calls = 0;
        var llm = new LlmSplitterTests.Fake(r =>
        {
            string value = ++calls == 1 ? "あ旧称" : repeated ? "カ新称" : "新・称ー";
            return $$"""{"items":[{"id":1,"zh":"{{value}}"}]}""";
        });
        var service = new ProjectTranslation(store,settings,llm);
        var cues = local ? (await service.RetranslateAsync(Video,[1],null,null,null,Ct)).Cues :
            (await service.RunAsync(Video,ct:Ct)).Cues;
        Assert.Equal(2,calls);
        Assert.Contains("假名",Input(llm.Requests[1]).Feedback);
        Assert.Equal(repeated ? "カ新称" : "新・称ー",cues[0].Translation);
        Assert.Equal(repeated,cues[0].Flags.HasFlag(CueFlags.NeedsReview));
        Assert.Equal(repeated ? "译文混入日文假名，请复核" : null,cues[0].ReviewNote);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BatchKanaUsesRepairRoundWithFeedback(bool repeated)
    {
        await WriteCues(2);
        await store.WriteBibleAsync(project,Bible,Ct);
        var server = new BatchHandler { Output = (round,_,req) =>
        {
            var items = BatchHandler.Payload(req).Items.Select(i => (JsonNode)new JsonObject { ["id"]=i.Id,
                ["zh"]=i.Id==2 ? "正常" : round==1 ? "あ初稿" : repeated ? "改メ" : "新稿" }).ToArray();
            return BatchHandler.Prediction(req,new JsonArray(items));
        } };
        using var http = new HttpClient(server);
        var result = await BatchService(http).RunBatchAsync(Video,ct:Ct);
        Assert.Equal(2,server.Jobs.Count);
        var repair = Assert.Single(server.Jobs[1].Input);
        Assert.Equal(1, Assert.Single(BatchHandler.Payload(repair).Items).Id);
        Assert.Contains("假名",repair["systemInstruction"]!["parts"]![0]!["text"]!.GetValue<string>());
        var first = result.Cues![0];
        Assert.Equal(repeated ? "改メ" : "新稿",first.Translation);
        Assert.Equal(repeated ? "译文混入日文假名，请复核" : null,first.ReviewNote);
        Assert.Equal(repeated,first.Flags.HasFlag(CueFlags.NeedsReview));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyCacheRepairsOnlyUnreviewedKanaAndThenReplaysWithoutRequests(bool repeated)
    {
        var cues = await WriteCues(3);
        string answer = "新・称ー";
        var fake = new LlmSplitterTests.Fake(r => JsonSerializer.Serialize(new TranslationAnswer(Input(r).Items
            .Select(i => new TranslationItem(i.Id, answer)).ToArray()), TranslationText.Json.TranslationAnswer));
        var translator = new Translator(fake, settings.Translate, "固定模板", settings.Anime, true, null);
        var cache = new TranslationBatchCache(Path.Combine(directory.FullName, "cache"), []);
        await translator.TranslateSegmentAsync(cues, 0, cues.Length, cache, false, "第一次", Ct);
        var stored = await AtomicJson.ReadAsync(cache.PathFor(0), TranslationText.Json.CachedTranslation, Ct);
        stored.Lines[1] = stored.Lines[1] with { Translation = "旧ｶ稿" };
        await AtomicJson.WriteAsync(cache.PathFor(0), stored, TranslationText.Json.CachedTranslation, Ct);
        fake.Requests.Clear();
        if (repeated) answer = "二稿カ";
        await translator.TranslateSegmentAsync(cues, 0, cues.Length, cache, false, "旧缓存", Ct);
        var repair = Assert.Single(fake.Requests);
        Assert.Equal(2, Assert.Single(Input(repair).Items).Id);
        Assert.Contains("假名", Input(repair).Feedback);
        fake.Requests.Clear();
        var replay = await translator.TranslateSegmentAsync(cues, 0, cues.Length, cache, false, "再次运行", Ct);
        Assert.True(Assert.Single(replay.Batches).Cached);
        Assert.Empty(fake.Requests);
        Assert.Equal(repeated ? ChineseTextReview.KanaNote : null, cues[1].ReviewNote);
    }

    [Fact]
    public async Task NonChineseTargetKeepsKanaOnFirstPass()
    {
        project.Options = project.Options with { TargetLanguage = "ja" };
        await store.SaveAsync(project, Ct);
        await WriteCues(1);
        await store.WriteBibleAsync(project, Bible, Ct);
        var llm = new LlmSplitterTests.Fake(_ => """{"items":[{"id":1,"zh":"カタカナ"}]}""");
        var result = await new ProjectTranslation(store, settings, llm).RunAsync(Video, ct: Ct);
        Assert.Single(llm.Requests);
        Assert.False(result.Cues[0].Flags.HasFlag(CueFlags.NeedsReview));
        Assert.Null(result.Cues[0].ReviewNote);
    }

    [Fact]
    public async Task ChangedHintStartsNewBibleRequestsInsteadOfAcceptingOldDraft()
    {
        var data = await ChangedNames();
        var first = new LlmSplitterTests.Fake(r => Input(r).Items[0].Id == 3 ? throw new IOException("测试中断") : Answer(r));
        await Assert.ThrowsAsync<IOException>(() => new ProjectTranslation(store, settings, first)
            .TranslateBibleAsync(data, false, "说明甲", null, Ct));
        var next = new LlmSplitterTests.Fake(Answer);
        await new ProjectTranslation(store, settings, next).TranslateBibleAsync(data, false, "说明乙", null, Ct);
        Assert.Equal([1, 3], next.Requests.SelectMany(r => Input(r).Items.Select(i => i.Id)));
        Assert.All(next.Requests, r => Assert.Contains("说明乙", Input(r).Feedback));
    }

    [Fact]
    public async Task BiblePublicationRecoversSnapshotLedgerAndCuesAfterLastManifestWriteFails()
    {
        var data = await ChangedNames();
        var llm = new LlmSplitterTests.Fake(r => JsonSerializer.Serialize(new TranslationAnswer(Input(r).Items
            .Select(i => new TranslationItem(i.Id, "已定稿")).ToArray()), TranslationText.Json.TranslationAnswer));
        var work = new ProjectTranslation(store, settings, llm) { FinishBibleManifestAsync = (_, _) => throw new IOException("模拟清单收尾失败") };
        var result = await work.TranslateBibleAsync(data, true, null, Ct);
        Assert.Equal(3, result.Translated);
        var journal = await AtomicJson.ReadAsync(Paths.Manifest, V2sJsonContext.Default.Project, Ct);
        Assert.NotNull(journal.PendingEdit?.FinishedBibleRun);
        var recovered = await Manifest();
        var installed = await store.ReadCuesAsync(recovered, Ct);
        Assert.All(installed, c => Assert.Equal("已定稿", c.Translation));
        Assert.Null(recovered.PendingEdit);
        Assert.Null(recovered.PendingBibleTranslation);
        Assert.Equal("新称", recovered.UsedBible!.Bible.Characters[0].Target);
        Assert.StartsWith(journal.PendingEdit!.FinishedBibleRun!.Value.ToString("N"), recovered.LastFullTranslation!.Prefix);
        Assert.True(await ProjectTranslation.IsCompleteAsync(recovered, Paths, installed, data.Bible!, recovered.Options.Translate, settings.Anime, false, Ct));
    }

    [Fact]
    public async Task CompletedAnalysisTimeSurvivesCueAndBibleAdoption()
    {
        await WriteCues(2);
        var fake = new LlmSplitterTests.Fake(_ => """{"synopsis":"生成概要","tone":"平静","characters":[],"terms":[]}""");
        await new ProjectAnalysis(store, settings, fake).RunAsync(Video, ct: Ct);
        var generated = await Manifest();
        var editor = new EditorStore(store, settings);
        var rows = await editor.LoadAsync(generated, Ct);
        await editor.SaveAsync(generated, rows.FileHash, CueEditing.Replace(rows.Cues, CueEditing.Source(rows.Cues[0], "校订")), Ct);
        var bible = new BibleStore(store, settings);
        var read = await bible.LoadAsync(generated, Ct);
        await bible.SaveAsync(read, read.FileHash, read.Bible! with { Tone = "手改" }, Ct);
        var actual = await Manifest();
        Assert.NotNull(generated.LastAnalysis);
        Assert.Equal(generated.LastAnalysis, actual.LastAnalysis);
        Assert.Equal(generated.Stages[StageName.Analyze].UpdatedUtc, actual.Stages[StageName.Analyze].UpdatedUtc);
    }

    [Fact]
    public async Task RecoversAntigravityAnalysisStampFromItsLedgerWhenManifestStampIsMissing()
    {
        await WriteCues(1);
        string executable = Path.Combine(directory.FullName, "agy.exe");
        await File.WriteAllBytesAsync(executable, [], Ct);
        var route = LlmRoute.Parse("antigravity:test-analysis:LOW");
        var config = settings with { Antigravity = new() { AgyPath = executable, DeleteConversations = false } };
        var fake = new AntigravityTests.FakeProcess(_ => AntigravityTests.Output("""
            {"status":"SUCCESS","structured_output":{"synopsis":"简介","tone":"平静","characters":[],"terms":[]}}
            """));
        var llm = new LlmRouter(config, Paths, http: null, budget: null, fake);
        await new ProjectAnalysis(store, config, llm).RunAsync(Video, routeOverride: route, ct: Ct);
        var generated = await Manifest();
        var stamp = Assert.IsType<AnalysisStamp>(generated.LastAnalysis);
        generated.LastAnalysis = null;
        await store.SaveAsync(generated, Ct);
        var read = await new BibleStore(store, config).LoadAsync(generated, Ct);
        var historical = Assert.IsType<AnalysisStamp>(read.LastLoggedAnalysis);
        Assert.Equal(stamp.Model, historical.Model);
        Assert.True(historical.Time <= stamp.Time);
        using var log = JsonDocument.Parse(Assert.Single(File.ReadLines(Paths.Llm)));
        Assert.Equal("完成", log.RootElement.GetProperty("result").GetString());
        Assert.Equal(JsonValueKind.Null, log.RootElement.GetProperty("usage").ValueKind);
    }

    [Fact]
    public async Task LegacyAnalysisDisplayReadsOnlySuccessfulAnalysisLedgerTimes()
    {
        await WriteCues(1);
        await store.WriteBibleAsync(project, Bible, Ct);
        await File.WriteAllLinesAsync(Paths.Llm, [
            """{"purpose":"analyze","correlationId":"a/analyze/1","time":"2026-12-06T22:23:00Z","model":"历史模型","result":"完成"}""",
            """{"purpose":"translate","correlationId":"b/translate/0","time":"2026-12-06T23:18:00Z","model":"翻译模型","result":"完成","cost":1}""",
            """{"purpose":"analyze","correlationId":"c/analyze/1","time":"2026-12-06T23:30:00Z","model":"错误模型","result":"失败"}"""
        ], Ct);
        var read = await new BibleStore(store, settings).LoadAsync(project, Ct);
        Assert.Equal(new AnalysisStamp(DateTimeOffset.Parse("2026-12-06T22:23:00Z"), "历史模型"), read.LastLoggedAnalysis);
        Assert.Null(read.Project.LastAnalysis);
    }
}
