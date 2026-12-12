using System.CommandLine;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Video2Subtitle.Core.Asr;
using Video2Subtitle.Core.Audio;
using Video2Subtitle.Core.Editing;
using Video2Subtitle.Core.Export;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Media;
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

public sealed class ProofreadTests : IDisposable
{
    private readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("v2s-proofread-");
    private readonly string video;
    private readonly string env = "V2S_TEST_" + Guid.NewGuid().ToString("N");
    private readonly AppSettings settings;
    private readonly ProjectStore store;
    private readonly FakeRunner runner = new();
    private readonly FakeApi api = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ProofreadTests()
    {
        Environment.SetEnvironmentVariable(env, "test-secret");
        video = Path.Combine(dir.FullName, "sample.mkv");
        File.WriteAllBytes(video, [1, 2, 3, 4]);
        settings = new AppSettings
        {
            ProjectsRoot = Path.Combine(dir.FullName, "projects"),
            FfmpegPath = video,
            FfprobePath = video,
            OpenRouterKeyRef = new("env:" + env),
            Translate = LlmRoute.OpenRouterAnalysis,
            Analyze = LlmRoute.OpenRouterAnalysis,
            Split = LlmRoute.OpenRouterSplit,
            LlmMaxConcurrency = 2
        };
        store = new(settings, new MediaProbe(new(settings), runner));
    }

    private sealed class FakeRunner : IProcessRunner
    {
        public async Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken ct)
        {
            if (request.ArgumentList.Contains("-show_format"))
                return new(0, """{"streams":[{"codec_type":"video","width":1920,"height":1080,"r_frame_rate":"24/1"},{"index":1,"codec_type":"audio","codec_name":"aac","channels":2,"sample_rate":"48000"},{"index":2,"codec_type":"audio"}],"format":{"duration":"20"}}""", "");
            if (request.StdoutHandler is { } consume)
            {
                using var pcm = new MemoryStream(new byte[20 * 16000 * sizeof(float)]);
                await consume(pcm, ct);
                return new(0, "", "");
            }
            await File.WriteAllBytesAsync(request.ArgumentList[^1], [1, 2, 3, 4], ct);
            return new(0, "", "");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SourceOnlyUpstreamRerunProofreadsNewTranscript(bool changeTrack)
    {
        var llm = new LlmSplitterTests.Fake(r => r.Purpose switch
        {
            LlmPurpose.Analyze => DefaultBibleJson,
            LlmPurpose.Translate => """{"items":[{"id":1,"zh":"昨日开会"}]}""",
            LlmPurpose.Proofread => """{"fixes":[]}""",
            _ => """{"groups":[]}"""
        });
        var pipeline = OfflineRunner(settings, llm);
        var first = await pipeline.RunAsync(video, new(), ct: Ct);
        Assert.True(first.Outcome == PipelineOutcome.Completed, first.Error);
        var planner = new RunPlanner(store, settings);
        var source = new PipelineOptions(Export: new(SubtitleLayout.SourceOnly));
        var export = await planner.PlanAsync(video, source, Ct);
        Assert.Equal([StageName.Export], export.Stages);
        Assert.DoesNotContain(StageName.Proofread, export.Applicable);
        var options = changeTrack ? source with { AudioIndex = 1 } : source with { FromStage = StageName.Extract };
        var plain = await planner.PlanAsync(video, options with { Proofread = false }, Ct);
        Assert.DoesNotContain(StageName.Analyze, plain.Applicable);
        Assert.DoesNotContain(StageName.Proofread, plain.Applicable);
        var plan = await planner.PlanAsync(video, options, Ct);
        Assert.Equal(plan.Stages, plan.Applicable);
        Assert.Contains(StageName.Analyze, plan.Stages);
        Assert.Contains(StageName.Proofread, plan.Stages);
        Assert.DoesNotContain(StageName.Proofread, plan.PaidReruns);
        api.Response = """{"words":[{"word":"明日の予定","start":1,"end":3}],"segments":[{"start":0,"end":4}]}""";
        var result = await pipeline.RunAsync(video, options, ct: Ct);
        Assert.True(result.Outcome == PipelineOutcome.Completed, result.Error);
        Assert.Equal(plan.Applicable, result.Stages.Keys);
        Assert.Equal(StageStatus.Done, result.Stages[StageName.Analyze]);
        Assert.Contains(llm.Requests, r => r.Purpose == LlmPurpose.Analyze && r.User.Contains("明日の予定"));
        Assert.Contains(llm.Requests, r => r.Purpose == LlmPurpose.Proofread && r.User.Contains("明日の予定"));
    }

    [Fact]
    public async Task ExistingTranslationAddsNotesWithoutRetranslation()
    {
        var llm = new LlmSplitterTests.Fake(r => r.Purpose switch
        {
            LlmPurpose.Analyze => DefaultBibleJson,
            LlmPurpose.Translate => """{"items":[{"id":1,"zh":"昨日开会"}]}""",
            LlmPurpose.Annotate => """{"items":[{"id":1,"concept":"meeting","text":"note"}]}""",
            _ => """{"groups":[]}"""
        });
        var pipeline = OfflineRunner(settings, llm);
        var first = await pipeline.RunAsync(video, new(), ct: Ct);
        Assert.True(first.Outcome == PipelineOutcome.Completed, first.Error);
        Assert.DoesNotContain(StageName.Annotate, first.Stages.Keys);
        llm.Requests.Clear();
        var options = new PipelineOptions { Annotations = AnnotationMode.Selected };
        var planner = new RunPlanner(store, settings);
        Assert.Equal([StageName.Annotate, StageName.Export], (await planner.PlanAsync(video, options, Ct)).Stages);
        var result = await pipeline.RunAsync(video, options, ct: Ct);
        Assert.True(result.Outcome == PipelineOutcome.Completed, result.Error);
        Assert.Equal(StageStatus.Done, result.Stages[StageName.Annotate]);
        Assert.Equal(LlmPurpose.Annotate, Assert.Single(llm.Requests).Purpose);
        Assert.Contains("Annotation", await File.ReadAllTextAsync(Assert.Single(result.OutputFiles), Ct));
        Assert.Empty((await planner.PlanAsync(video, options, Ct)).Stages);
        Assert.Empty((await planner.PlanAsync(video, new(), Ct)).Stages);
    }

    [Fact]
    public async Task PrepareRejectsChangedTraversalBeforeExtract()
    {
        var llm = new LlmSplitterTests.Fake(r => r.Purpose switch
        {
            LlmPurpose.Analyze => DefaultBibleJson,
            LlmPurpose.Translate => """{"items":[{"id":1,"zh":"昨日开会"}]}""",
            _ => """{"groups":[]}"""
        });
        var first = await OfflineRunner(settings, llm).RunAsync(video, new(), ct: Ct);
        Assert.True(first.Outcome == PipelineOutcome.Completed, first.Error);
        var options = new PipelineOptions(Export: new(SubtitleLayout.SourceOnly));
        var run = new PipelineRun(video, options, TranslationMode.Realtime, new(), "test");
        var stages = new ProjectStages(store, settings);
        run.ApplicableStages = await stages.ApplicableStagesAsync(run, Ct);
        var project = await store.OpenOrCreateAsync(video, Ct);
        File.Delete(store.GetPaths(project).Audio);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => stages.PrepareAsync(run, Ct));
        Assert.Equal(RunPlan.ChangedMessage, error.Message);
        Assert.Equal(StageStatus.Done, (await store.OpenOrCreateAsync(video, Ct)).Stages[StageName.Translate].Status);
    }

    private sealed class FakeApi : ITranscriber
    {
        public string Response { get; set; } = """{"words":[{"word":"昨日の会議で決まった","start":1,"end":3}],"segments":[{"start":0,"end":4}],"usage":{"seconds":20,"cost":0.01}}""";
        public Task<TranscriptionResponse> TranscribeAsync(string audioPath, SttOptions options, CancellationToken ct) =>
            Task.FromResult(new TranscriptionResponse(Response, SttResponse.Parse(Response), "gen-1"));
    }

    private PipelineRunner OfflineRunner(AppSettings config, ILlmClient llm) =>
        new(config, new ProjectStages(store, config) { Process = runner, Transcriber = api, Llm = llm });

    private async Task<Project> SeedSegmentedAsync(Cue[] cues, string segmentHash = "seg-hash-v1", string sourceLanguage = "ja")
    {
        var project = await store.OpenOrCreateAsync(video, Ct);
        project.Options = project.Options with { SourceLanguage = sourceLanguage };
        project.Stages[StageName.Segment] = new(StageStatus.Done, DateTimeOffset.UtcNow, segmentHash);
        await store.SaveAsync(project, Ct);
        await store.WriteCuesAsync(project, cues, Ct);
        return project;
    }

    private static string DefaultBibleJson => """{"synopsis":"关于昨日会议的对话","tone":"日常","characters":[],"terms":[]}""";

    [Theory]
    [InlineData(StageName.Extract, "e055ee2f8bb465c56663bedf0cd8b04c31e2602f8c3b8d865f61472a2b7ea209", 0)]
    [InlineData(StageName.Segment, "5103aaca0dc6592e866b6faf53afc06526ba42523ea5feac5d73037759e11ae1", 3)]
    [InlineData(StageName.Analyze, "e7f21c30c759fb7d61e1af801abc7b74e49e68601126764cd5eb06ce3bf09378", 4)]
    [InlineData(StageName.Translate, "0640be1f5515e8ece8c3e012858711b8840ed16cd87f1bbb00c253ed96d39fc2", 5)]
    [InlineData(StageName.Export, "a202314f4dd6d0208d439d559658fa0c4fbab5c719fe7f47a55a94f066193ba6", 6)]
    public void ForcedRunInputsHashMatchesHeadLiteralsAfterEnumInsertion(StageName stage, string expectedHash, int expectedLegacyInt)
    {
        var export = new ExportOptions(SubtitleLayout.TranslationAbove, "ass-anime", SubtitleFormat.Ass, @"C:\videos\demo.ass");
        var options = new PipelineOptions(Preset.Anime, "ja", "zh-Hans", stage, false, true, false, null, export);
        var inputs = new ForcedRunInputs(options, 123456, 639000000000000000L);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(inputs, PipelineJson.Default.ForcedRunInputs);
        string actualHash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        Assert.Equal(expectedHash, actualHash);
        using var doc = JsonDocument.Parse(bytes);
        Assert.Equal(expectedLegacyInt, doc.RootElement.GetProperty("Options").GetProperty("FromStage").GetInt32());
        Assert.False(doc.RootElement.GetProperty("Options").TryGetProperty("Proofread", out _));

        // 确认新阶段 Proofread 有独立固定整数 7 且不与 Export(6) 碰撞。
        var proofreadBytes = JsonSerializer.SerializeToUtf8Bytes(
            new ForcedRunInputs(options with { FromStage = StageName.Proofread }, 123456, 639000000000000000L),
            PipelineJson.Default.ForcedRunInputs);
        using var proofreadDoc = JsonDocument.Parse(proofreadBytes);
        Assert.Equal(7, proofreadDoc.RootElement.GetProperty("Options").GetProperty("FromStage").GetInt32());
        Assert.NotEqual(expectedHash, Convert.ToHexStringLower(SHA256.HashData(proofreadBytes)));
    }

    [Fact]
    public async Task HeadManifestLiteralReadsAndPlansWithoutInvalidatingExistingStages()
    {
        // 先跑完双语项目拿到真实产物和各阶段哈希，再把清单替换成 HEAD 格式（无 proofread 字段、无 Proofread 阶段键、无 proofreadCacheGeneration）。
        var llm = new LlmSplitterTests.Fake(r => r.Purpose switch
        {
            LlmPurpose.Analyze => DefaultBibleJson,
            LlmPurpose.Translate => """{"items":[{"id":1,"zh":"昨天的会议决定的"}]}""",
            _ => """{"groups":[]}"""
        });
        var first = await OfflineRunner(settings, llm).RunAsync(video, new(), ct: Ct);
        Assert.True(first.Outcome == PipelineOutcome.Completed, first.Error);

        var paths = store.GetPaths(video, new FileInfo(video).Length);
        var current = await store.OpenOrCreateAsync(video, Ct);
        string assPath = Assert.Single(first.OutputFiles);
        string headManifestLiteral = $$"""
            {
              "id": "{{current.Id}}",
              "videoPath": {{JsonSerializer.Serialize(current.VideoPath)}},
              "videoSize": {{current.VideoSize}},
              "videoMtimeUtc": {{JsonSerializer.Serialize(current.VideoMtimeUtc)}},
              "media": {{JsonSerializer.Serialize(current.Media, V2sJsonContext.Default.MediaInfo)}},
              "options": {
                "preset": "Anime",
                "sourceLanguage": "auto",
                "targetLanguage": "zh-Hans",
                "audioIndex": 0,
                "layout": "TranslationAbove",
                "style": "ass-anime",
                "exportFormat": "Ass",
                "stt": { "provider": "OpenRouter", "model": "microsoft/mai-transcribe-2.5" },
                "translate": { "provider": "OpenRouter", "model": "google/gemini-4-argon", "thinkingLevel": "MEDIUM" },
                "analyze": { "provider": "OpenRouter", "model": "google/gemini-4-argon", "thinkingLevel": "MEDIUM" },
                "split": { "provider": "OpenRouter", "model": "google/gemini-3.5-flash-lite", "thinkingLevel": "MINIMAL" }
              },
              "generatedBibleHash": {{JsonSerializer.Serialize(current.GeneratedBibleHash)}},
              "usedBible": {{JsonSerializer.Serialize(current.UsedBible, V2sJsonContext.Default.BibleReference)}},
              "translationCacheGeneration": "00000000-0000-0000-0000-000000000000",
              "exportedFileHashes": {
                {{JsonSerializer.Serialize(assPath)}}: {{JsonSerializer.Serialize(current.ExportedFileHashes[assPath])}}
              },
              "editorChangedIds": [],
              "stages": {
                "Extract": { "status": "Done", "updatedUtc": "2026-12-09T00:00:00Z", "inputHash": {{JsonSerializer.Serialize(current.Stages[StageName.Extract].InputHash)}} },
                "Vad": { "status": "Done", "updatedUtc": "2026-12-09T00:00:00Z", "inputHash": {{JsonSerializer.Serialize(current.Stages[StageName.Vad].InputHash)}} },
                "Transcribe": { "status": "Done", "updatedUtc": "2026-12-09T00:00:00Z", "inputHash": {{JsonSerializer.Serialize(current.Stages[StageName.Transcribe].InputHash)}} },
                "Segment": { "status": "Done", "updatedUtc": "2026-12-09T00:00:00Z", "inputHash": {{JsonSerializer.Serialize(current.Stages[StageName.Segment].InputHash)}} },
                "Analyze": { "status": "Done", "updatedUtc": "2026-12-09T00:00:00Z", "inputHash": {{JsonSerializer.Serialize(current.Stages[StageName.Analyze].InputHash)}} },
                "Translate": { "status": "Done", "updatedUtc": "2026-12-09T00:00:00Z", "inputHash": {{JsonSerializer.Serialize(current.Stages[StageName.Translate].InputHash)}} },
                "Export": { "status": "Done", "updatedUtc": "2026-12-09T00:00:00Z", "inputHash": {{JsonSerializer.Serialize(current.Stages[StageName.Export].InputHash)}} }
              }
            }
            """;
        await File.WriteAllTextAsync(paths.Manifest, headManifestLiteral, Ct);

        var loaded = await store.OpenOrCreateAsync(video, Ct);
        Assert.Null(loaded.Options.Proofread);
        Assert.False(loaded.Stages.ContainsKey(StageName.Proofread));
        Assert.Equal(current.Stages[StageName.Export].InputHash, loaded.Stages[StageName.Export].InputHash);

        var plan = await new RunPlanner(store, settings).PlanAsync(video, new(), Ct);
        Assert.Empty(plan.Stages);
        Assert.Equal([StageName.Extract, StageName.Vad, StageName.Transcribe, StageName.Segment, StageName.Analyze, StageName.Translate, StageName.Export],
            plan.Applicable);
    }

    [Fact]
    public async Task StageApplicabilityCoversSourceOnlyProofreadToggleTranslatedAndBilingual()
    {
        StageName[] bilingual = [StageName.Extract, StageName.Vad, StageName.Transcribe, StageName.Segment, StageName.Analyze, StageName.Translate, StageName.Export];
        StageName[] sourceOnlyProofread = [StageName.Extract, StageName.Vad, StageName.Transcribe, StageName.Segment, StageName.Analyze, StageName.Proofread, StageName.Export];
        StageName[] sourceOnlyPlain = [StageName.Extract, StageName.Vad, StageName.Transcribe, StageName.Segment, StageName.Export];

        var planner = new RunPlanner(store, settings);

        // 1. 双语布局：不含 Proofread，与 6a 一致。
        foreach (var layout in new[] { SubtitleLayout.TranslationAbove, SubtitleLayout.SourceAbove, SubtitleLayout.TranslationOnly })
        {
            var plan = await planner.PlanAsync(video, new(Export: new(layout)), Ct);
            Assert.Equal(bilingual, plan.Applicable);
            Assert.Equal(bilingual, plan.Stages);
        }

        // 2. 仅原文 + 默认校对开：包含 Analyze 与 Proofread，不含 Translate。
        var sourceOnly = new PipelineOptions(Export: new(SubtitleLayout.SourceOnly));
        var onPlan = await planner.PlanAsync(video, sourceOnly, Ct);
        Assert.Equal(sourceOnlyProofread, onPlan.Applicable);
        Assert.Equal(sourceOnlyProofread, onPlan.Stages);

        // 3. 仅原文 + 校对关（设置关闭或选项显式关闭）：无 Analyze、Proofread、Translate。
        var offByOption = await planner.PlanAsync(video, sourceOnly with { Proofread = false }, Ct);
        Assert.Equal(sourceOnlyPlain, offByOption.Applicable);
        Assert.Equal(sourceOnlyPlain, offByOption.Stages);

        var offSettings = settings with { ProofreadSourceOnly = false };
        var offBySetting = await new RunPlanner(store, offSettings).PlanAsync(video, sourceOnly, Ct);
        Assert.Equal(sourceOnlyPlain, offBySetting.Applicable);
        // 显式 --proofread 优先于设置关闭。
        var onOverride = await new RunPlanner(store, offSettings).PlanAsync(video, sourceOnly with { Proofread = true }, Ct);
        Assert.Equal(sourceOnlyProofread, onOverride.Applicable);

        // 4. 双语下 FromStage = Proofread 抛 StageNotNeeded（中英两语验证）。
        var errZh = await Assert.ThrowsAsync<ArgumentException>(() => planner.PlanAsync(video, new(FromStage: StageName.Proofread), Ct));
        Assert.Equal("当前设置下不需要校对原文。", errZh.Message);
        var originalCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            var errEn = await Assert.ThrowsAsync<ArgumentException>(() => planner.PlanAsync(video, new(FromStage: StageName.Proofread), Ct));
            Assert.Equal("Proofread source isn't needed with the current settings.", errEn.Message);
        }
        finally { CultureInfo.CurrentUICulture = originalCulture; }

        // 只有 Translate 有完成记录时仍需从 Extract 开始；显式指定阶段按运行前状态校验。
        var project = await store.OpenOrCreateAsync(video, Ct);
        project.Stages[StageName.Translate] = new(StageStatus.Done, DateTimeOffset.UtcNow, "translated");
        await store.SaveAsync(project, Ct);
        var translatedPlan = await planner.PlanAsync(video, sourceOnly, Ct);
        Assert.Equal(sourceOnlyProofread, translatedPlan.Applicable);
        var translatedProofreadErr = await Assert.ThrowsAsync<ArgumentException>(() =>
            planner.PlanAsync(video, sourceOnly with { FromStage = StageName.Proofread }, Ct));
        Assert.Equal("当前设置下不需要校对原文。", translatedProofreadErr.Message);
    }

    [Fact]
    public async Task ProofreadBatches100With10ContextAndValidUserJsonAndLfSystem()
    {
        var cues = Enumerable.Range(1, 215).Select(i => new Cue
        {
            Id = i, StartMs = i * 1000L, EndMs = i * 1000L + 800, Source = $"台词{i}"
        }).ToArray();
        await SeedSegmentedAsync(cues);

        var fake = new LlmSplitterTests.Fake(r => r.Purpose == LlmPurpose.Analyze ? DefaultBibleJson : """{"fixes":[]}""");
        var progressSteps = new List<(int Done, int Total)>();
        var logs = new List<PipelineProgress>();
        var progress = new SyncProgress<PipelineProgress>(logs.Add);

        var result = await new ProjectProofreading(store, settings with { LlmMaxConcurrency = 1 }, fake)
        {
            BatchProgress = (n, m) => progressSteps.Add((n, m))
        }.RunAsync(video, correlationPrefix: "run1", ct: Ct, logProgress: progress);

        Assert.False(result.Skipped);
        Assert.Equal(3, result.Batches);
        Assert.Equal(0, result.Fixes);
        Assert.Equal(0, result.Discarded);
        Assert.Equal([(1, 3), (2, 3), (3, 3)], progressSteps);
        Assert.Contains(logs, e => e.Stage == StageName.Proofread && e.Event == PipelineEvent.Log && e.Message == "原文校对完成：0 处修正，丢弃 0 处不可信的修正。");

        var requests = fake.Requests.Where(r => r.Purpose == LlmPurpose.Proofread).OrderBy(r => r.CorrelationId, StringComparer.Ordinal).ToArray();
        Assert.Equal(3, requests.Length);
        Assert.All(requests, r =>
        {
            Assert.Equal(32768, r.MaxOutputTokens);
            Assert.Equal(LlmPurpose.Proofread, r.Purpose);
            Assert.DoesNotContain("\r", r.System);
            Assert.Contains("你校对语音识别（STT）生成的字幕原文。", r.System);
            Assert.Contains("关于昨日会议的对话", r.System);
            Assert.DoesNotContain("\n", r.User);
        });

        var byOffset = requests.ToDictionary(r => r.CorrelationId!);
        CheckBatch(byOffset["run1/proofread/0"].User, prev: (0, 0), items: (100, 1), follow: (10, 101));
        CheckBatch(byOffset["run1/proofread/100"].User, prev: (10, 91), items: (100, 101), follow: (10, 201));
        CheckBatch(byOffset["run1/proofread/200"].User, prev: (10, 191), items: (15, 201), follow: (0, 0));

        static void CheckBatch(string userJson, (int Count, int FirstId) prev, (int Count, int FirstId) items, (int Count, int FirstId) follow)
        {
            using var doc = JsonDocument.Parse(userJson);
            var root = doc.RootElement;
            Assert.Equal(["previous", "items", "following"], root.EnumerateObject().Select(p => p.Name));
            CheckArray(root.GetProperty("previous"), prev);
            CheckArray(root.GetProperty("items"), items);
            CheckArray(root.GetProperty("following"), follow);
        }

        static void CheckArray(JsonElement array, (int Count, int FirstId) expected)
        {
            var rows = array.EnumerateArray().ToArray();
            Assert.Equal(expected.Count, rows.Length);
            if (expected.Count > 0)
            {
                Assert.Equal(["id", "src"], rows[0].EnumerateObject().Select(p => p.Name));
                Assert.Equal(expected.FirstId, rows[0].GetProperty("id").GetInt32());
                Assert.Equal($"台词{expected.FirstId}", rows[0].GetProperty("src").GetString());
            }
        }
    }

    [Fact]
    public void ValidateFixesHandlesOutOfRangeDuplicateEmptyIdenticalAndImplausible()
    {
        ProofreadLine[] items =
        [
            new(11, "機能の会議で決まった"),
            new(12, "おはよう"),
            new(13, "こんにちは"),
            new(14, "ありがとう")
        ];
        ProofreadFixItem[] raw =
        [
            new(11, "  昨日の会議で決まった  "), // 合理，去首尾空白
            new(11, "金曜の会議で決まった"),     // 重复 id，只取第一条（忽略）
            new(10, "上下文里的行"),             // 落在上下文里的越界 id → 丢弃
            new(999, "不存在的行"),              // 越界 id → 丢弃
            new(12, "   "),                     // 空 → 忽略（不计丢弃）
            new(13, "こんにちは"),               // 与原文相同 → 忽略（不计丢弃）
            new(14, "完全不相关的长句子胡说八道") // 不合理 → 丢弃
        ];

        var (fixes, discarded) = SourceProofreader.ValidateFixes(items, raw);
        var only = Assert.Single(fixes);
        Assert.Equal(11, only.Id);
        Assert.Equal("昨日の会議で決まった", only.SourceFix);
        Assert.Equal(3, discarded); // 10、999、14
    }

    [Fact]
    public async Task WriteBackAppliesFixesClearsDismissedAndPreservesEditedSource()
    {
        Cue[] initial =
        [
            new() { Id = 1, StartMs = 0, EndMs = 1000, Source = "機能の会議で決まった" },
            new() { Id = 2, StartMs = 1100, EndMs = 2000, Source = "おはよう", SourceFix = "旧修正", Flags = CueFlags.NeedsReview },
            new() { Id = 3, StartMs = 2100, EndMs = 3000, Source = "そのまま", Flags = CueFlags.NeedsReview },
            new() { Id = 4, StartMs = 3100, EndMs = 4000, Source = "機能の予定" }
        ];
        var project = await SeedSegmentedAsync(initial);
        await store.WriteBibleAsync(project, new("简介", "日常", [], []), Ct);
        project.GeneratedBibleHash = TranslationText.Hash(new FilmBible("简介", "日常", [], []), V2sJsonContext.Default.FilmBible);
        project.Stages[StageName.Analyze] = new(StageStatus.Done, DateTimeOffset.UtcNow,
            ProjectAnalysis.Inputs(project.Options.TargetLanguage, initial, project.Options.Analyze).Hash);
        await store.SaveAsync(project, Ct);

        // 在校对请求进行期间模拟校对页修改了第 4 行的原文。
        var fake = new LlmSplitterTests.Fake(r =>
        {
            if (r.Purpose == LlmPurpose.Proofread)
            {
                var edited = initial.Select(c => c.Id == 4 ? c with { Source = "人工已改的原文", SourceFix = null, Flags = CueFlags.Edited } : c).ToArray();
                store.WriteCuesAsync(project, edited, Ct).GetAwaiter().GetResult();
                return """{"fixes":[{"id":1,"src_fix":"昨日の会議で決まった"},{"id":4,"src_fix":"昨日の予定"}]}""";
            }
            return DefaultBibleJson;
        });

        var result = await new ProjectProofreading(store, settings, fake).RunAsync(video, ct: Ct);
        Assert.Equal(2, result.Fixes);
        Assert.Equal(0, result.Discarded);

        var saved = await store.ReadCuesAsync(project, Ct);
        // 1：写入修正并加 NeedsReview
        Assert.Equal("昨日の会議で決まった", saved[0].SourceFix);
        Assert.True(saved[0].Flags.HasFlag(CueFlags.NeedsReview));
        // 2：旧修正被清除时去掉 NeedsReview
        Assert.Null(saved[1].SourceFix);
        Assert.False(saved[1].Flags.HasFlag(CueFlags.NeedsReview));
        // 3：本来没有 SourceFix，保留已有的 NeedsReview
        Assert.Null(saved[2].SourceFix);
        Assert.True(saved[2].Flags.HasFlag(CueFlags.NeedsReview));
        // 4：期间被人工改过原文的行原样保留
        Assert.Equal("人工已改的原文", saved[3].Source);
        Assert.Null(saved[3].SourceFix);
        Assert.Equal(CueFlags.Edited, saved[3].Flags);
    }

    [Fact]
    public async Task FormatErrorRetriesTwiceThenFailsResumesFromBatchCacheAndForceStartsNewGeneration()
    {
        var cues = Enumerable.Range(1, 120).Select(i => new Cue
        {
            Id = i, StartMs = i * 1000L, EndMs = i * 1000L + 500, Source = i == 1 ? "機能の会議" : i == 101 ? "機能の予定" : $"行{i}"
        }).ToArray();
        await SeedSegmentedAsync(cues);

        int batch0Calls = 0, batch1Calls = 0;
        var failing = new LlmSplitterTests.Fake(r =>
        {
            if (r.Purpose == LlmPurpose.Analyze) return DefaultBibleJson;
            if (r.CorrelationId!.EndsWith("/proofread/0", StringComparison.Ordinal))
            {
                batch0Calls++;
                return """{"fixes":[{"id":1,"src_fix":"昨日の会議"}]}""";
            }
            batch1Calls++;
            throw new LlmFormatException("bad json");
        });

        var serialSettings = settings with { LlmMaxConcurrency = 1 };
        await Assert.ThrowsAsync<LlmFormatException>(() =>
            new ProjectProofreading(store, serialSettings, failing).RunAsync(video, ct: Ct));
        Assert.Equal(1, batch0Calls);
        Assert.Equal(3, batch1Calls); // 首次 + 重试 2 次

        var failedProject = await store.OpenOrCreateAsync(video, Ct);
        Assert.Equal(StageStatus.Failed, failedProject.Stages[StageName.Proofread].Status);
        var genBefore = failedProject.ProofreadCacheGeneration;

        // 续跑：第 0 批命中缓存不再请求，只请求第 1 批（本次再测一次 LlmTruncatedException 后成功）。
        int resumeBatch0 = 0, resumeBatch1 = 0;
        var resuming = new LlmSplitterTests.Fake(r =>
        {
            if (r.CorrelationId!.EndsWith("/proofread/0", StringComparison.Ordinal))
            {
                resumeBatch0++;
                return """{"fixes":[]}""";
            }
            if (++resumeBatch1 == 1) throw new LlmTruncatedException();
            return """{"fixes":[{"id":101,"src_fix":"昨日の予定"}]}""";
        });
        var resumed = await new ProjectProofreading(store, serialSettings, resuming).RunAsync(video, ct: Ct);
        Assert.False(resumed.Skipped);
        Assert.Equal(0, resumeBatch0);
        Assert.Equal(2, resumeBatch1);
        Assert.Equal(2, resumed.Fixes);
        Assert.Equal("昨日の会議", resumed.Cues[0].SourceFix);
        Assert.Equal("昨日の予定", resumed.Cues[100].SourceFix);

        // force 换新代：两批都重新请求，ProofreadCacheGeneration 改变。
        int forceCalls = 0;
        var forcedLlm = new LlmSplitterTests.Fake(r =>
        {
            if (r.Purpose == LlmPurpose.Proofread) forceCalls++;
            return """{"fixes":[]}""";
        });
        var forced = await new ProjectProofreading(store, serialSettings, forcedLlm).RunAsync(video, force: true, ct: Ct);
        Assert.False(forced.Skipped);
        Assert.Equal(2, forceCalls);
        var afterForce = await store.OpenOrCreateAsync(video, Ct);
        Assert.NotEqual(genBefore, afterForce.ProofreadCacheGeneration);
    }

    [Fact]
    public async Task ProofreadInputHashIgnoresCuesAndBibleButTracksSegmentRouteTemplateAndSourceLanguage()
    {
        Cue[] cues = [new() { Id = 1, StartMs = 0, EndMs = 1000, Source = "機能の会議" }];
        await SeedSegmentedAsync(cues, segmentHash: "seg-a", sourceLanguage: "ja");

        var llm = new LlmSplitterTests.Fake(r => r.Purpose == LlmPurpose.Analyze
            ? DefaultBibleJson : """{"fixes":[{"id":1,"src_fix":"昨日の会議"}]}""");
        var service = new ProjectProofreading(store, settings, llm);
        Assert.False((await service.RunAsync(video, ct: Ct)).Skipped);
        var project = await store.OpenOrCreateAsync(video, Ct);
        string baseline = project.Stages[StageName.Proofread].InputHash!;

        // 1. 修改字幕文本和全片参考后，校对仍命中跳过且输入哈希不变。
        await store.WriteCuesAsync(project, [cues[0] with { Source = "人工修改后的台词" }], Ct);
        await store.WriteBibleAsync(project, new("完全改写的概要", "严肃", [], []), Ct);
        int callsBefore = llm.Requests.Count;
        Assert.True((await service.RunAsync(video, ct: Ct)).Skipped);
        Assert.Equal(callsBefore, llm.Requests.Count);

        // 2. Segment 哈希、路由、模板、源语言任一变化，输入哈希均变化。
        string template = TranslationText.Prompt("proofread");
        var route = project.Options.Proofread!;
        Assert.Equal(baseline, ProjectProofreading.InputHash(template, route, "seg-a", "ja"));
        Assert.NotEqual(baseline, ProjectProofreading.InputHash(template, route, "seg-b", "ja"));
        Assert.NotEqual(baseline, ProjectProofreading.InputHash(template, route with { Model = "other" }, "seg-a", "ja"));
        Assert.NotEqual(baseline, ProjectProofreading.InputHash(template + "\n额外规则", route, "seg-a", "ja"));
        Assert.NotEqual(baseline, ProjectProofreading.InputHash(template, route, "seg-a", "en"));
    }

    [Fact]
    public async Task ProofreadSourceOnlySettingDefaultsBackfillsAndRoundTrips()
    {
        var path = Path.Combine(dir.FullName, "settings.json");
        var settingsStore = new SettingsStore(path);

        // 无文件默认 true
        Assert.True((await settingsStore.LoadAsync(Ct)).ProofreadSourceOnly);

        // 旧设置缺失字段补齐为 true
        await File.WriteAllTextAsync(path, "{}", Ct);
        var migrated = await settingsStore.LoadAsync(Ct);
        Assert.True(migrated.ProofreadSourceOnly);

        // false 和 true 正常读写往返
        await settingsStore.SaveAsync(migrated with { ProofreadSourceOnly = false }, Ct);
        Assert.False((await settingsStore.LoadAsync(Ct)).ProofreadSourceOnly);
        await settingsStore.SaveAsync(migrated with { ProofreadSourceOnly = true }, Ct);
        Assert.True((await settingsStore.LoadAsync(Ct)).ProofreadSourceOnly);
    }

    [Fact]
    public async Task CliProofreadGuardsCompletedTranslationAndReportsUsageByPurpose()
    {
        Cue[] cues = [new() { Id = 1, StartMs = 0, EndMs = 1000, Source = "機能の会議" }];
        var project = await SeedSegmentedAsync(cues);
        project.Stages[StageName.Translate] = new(StageStatus.Done, DateTimeOffset.UtcNow, "translated-hash");
        await store.SaveAsync(project, Ct);

        var cliSettings = new SettingsStore(Path.Combine(dir.FullName, "cli-settings.json"));
        await cliSettings.SaveAsync(settings with { ProofreadSourceOnly = false }, Ct);

        var fake = new LlmSplitterTests.Fake(r => r.Purpose == LlmPurpose.Analyze
            ? DefaultBibleJson : """{"fixes":[{"id":1,"src_fix":"昨日の会議"}]}""");
        var root = new RootCommand { TranslationCommands.Proofread(cliSettings, fake), PipelineCommands.Create(true, cliSettings) };

        // 1. --proofread 与 --no-proofread 互斥。
        var conflict = root.Parse(["run", video, "--proofread", "--no-proofread"]);
        Assert.Contains("互斥", Assert.Single(conflict.Errors).Message);

        // 2. Translate 已完成且无 --force：打印指定提示、返回非零退出码、不发请求。
        using var out1 = new StringWriter();
        using var err1 = new StringWriter();
        var inv1 = new InvocationConfiguration { Output = out1, Error = err1 };
        int exit1 = await root.Parse(["proofread", video]).InvokeAsync(inv1, Ct);
        Assert.NotEqual(0, exit1);
        Assert.Contains("这个项目已经翻译过，翻译时已给出原文修正。要重新校对请加 --force。", out1.ToString());
        Assert.Empty(fake.Requests);

        // 3. 加 --force 后，即使设置 ProofreadSourceOnly = false 且为双语项目，仍直接执行并打印批/修正/丢弃与按用途统计。
        using var out2 = new StringWriter();
        using var err2 = new StringWriter();
        var inv2 = new InvocationConfiguration { Output = out2, Error = err2 };
        int exit2 = await root.Parse(["proofread", video, "--force", "--route", "openrouter:custom-proofread"]).InvokeAsync(inv2, Ct);
        Assert.Equal(0, exit2);
        string text2 = out2.ToString();
        Assert.Contains("共 1 批，1 处修正，丢弃 0 处。", text2);
        Assert.Contains("本次已入账校对请求", text2);
        Assert.Contains("缓存命中", text2);
        Assert.Contains("含思考", text2);
        Assert.Equal(LlmRoute.Parse("openrouter:custom-proofread"),
            Assert.Single(fake.Requests, r => r.Purpose == LlmPurpose.Proofread).Route);
    }

    [Fact]
    public async Task CliProofreadResumesUnfinishedForcedRunWithoutNewGeneration()
    {
        var cues = Enumerable.Range(1, 120).Select(i => new Cue { Id = i, StartMs = i * 1000, EndMs = i * 1000 + 800, Source = $"台詞{i}" }).ToArray();
        var project = await SeedSegmentedAsync(cues);
        project.Stages[StageName.Translate] = new(StageStatus.Done, DateTimeOffset.UtcNow, "translated-hash");
        await store.SaveAsync(project, Ct);
        var cliSettings = new SettingsStore(Path.Combine(dir.FullName, "cli-resume-settings.json"));
        // 本用例验证已保存的第 0 批能续用，必须让它先落盘再让第 1 批失败。
        await cliSettings.SaveAsync(settings with { LlmMaxConcurrency = 1 }, Ct);

        bool failSecond = true;
        var fake = new LlmSplitterTests.Fake(r =>
        {
            if (r.Purpose == LlmPurpose.Analyze) return DefaultBibleJson;
            if (failSecond && r.CorrelationId!.EndsWith("/proofread/100", StringComparison.Ordinal)) throw new IOException("网络中断");
            return """{"fixes":[]}""";
        });
        var root = new RootCommand { TranslationCommands.Proofread(cliSettings, fake) };

        using var out1 = new StringWriter();
        Assert.NotEqual(0, await root.Parse(["proofread", video, "--force"]).InvokeAsync(new() { Output = out1, Error = new StringWriter() }, Ct));
        var generation = (await store.OpenOrCreateAsync(video, Ct)).ProofreadCacheGeneration;
        int firstBatchCalls = fake.Requests.Count(r => r.CorrelationId!.EndsWith("/proofread/0", StringComparison.Ordinal));
        Assert.Equal(1, firstBatchCalls);

        // 用同一条命令重跑：接着上次的进度，批 0 命中缓存，不换缓存代。
        failSecond = false;
        using var out2 = new StringWriter();
        Assert.Equal(0, await root.Parse(["proofread", video, "--force"]).InvokeAsync(new() { Output = out2, Error = new StringWriter() }, Ct));
        Assert.Contains("上次校对没有完成，接着上次的进度继续。", out2.ToString());
        Assert.Equal(firstBatchCalls, fake.Requests.Count(r => r.CorrelationId!.EndsWith("/proofread/0", StringComparison.Ordinal)));
        var done = await store.OpenOrCreateAsync(video, Ct);
        Assert.Equal(generation, done.ProofreadCacheGeneration);
        Assert.Equal(StageStatus.Done, done.Stages[StageName.Proofread].Status);
    }

    [Fact]
    public async Task EndToEndSourceOnlyProofreadExportsCorrectedSourceAndChecksRoutesAndReruns()
    {
        api.Response = """{"words":[{"word":"機能の会議で決まった","start":1,"end":3}],"segments":[{"start":0,"end":4}],"usage":{"seconds":20,"cost":0.01}}""";
        var llm = new LlmSplitterTests.Fake(r => r.Purpose switch
        {
            LlmPurpose.Analyze => DefaultBibleJson,
            LlmPurpose.Proofread => """{"fixes":[{"id":1,"src_fix":"昨日の会議で決まった"}]}""",
            _ => """{"groups":[]}"""
        });

        // 即使翻译模式为 Batch 且路由为 OpenRouter，仅原文校对一律实时请求，不报批量模式错误。
        var config = settings with { TranslationMode = TranslationMode.Batch };
        var sourceOnly = new PipelineOptions(Export: new(SubtitleLayout.SourceOnly));
        var result = await OfflineRunner(config, llm).RunAsync(video, sourceOnly, ct: Ct);
        Assert.True(result.Outcome == PipelineOutcome.Completed, result.Error);
        Assert.Equal([StageName.Extract, StageName.Vad, StageName.Transcribe, StageName.Segment, StageName.Analyze, StageName.Proofread, StageName.Export],
            result.Stages.Keys);
        Assert.DoesNotContain(llm.Requests, r => r.Purpose == LlmPurpose.Translate);
        Assert.Contains(llm.Requests, r => r.Purpose == LlmPurpose.Analyze);
        Assert.Contains(llm.Requests, r => r.Purpose == LlmPurpose.Proofread);

        string ass = await File.ReadAllTextAsync(Assert.Single(result.OutputFiles), Ct);
        Assert.Contains("昨日の会議で決まった", ass);
        Assert.DoesNotContain("機能の会議で決まった", ass);

        var done = await store.OpenOrCreateAsync(video, Ct);
        Assert.Equal(config.Translate, done.Options.Proofread);
        Assert.Equal(StageStatus.Done, done.Stages[StageName.Proofread].Status);

        // 重跑计划：非 Antigravity 记入 PaidReruns；Antigravity 记入 SubscriptionReruns；缺 agy 时 KeyErrorFor 拦截。
        var paidRerun = await new RunPlanner(store, config).PlanAsync(video, sourceOnly with { FromStage = StageName.Proofread }, Ct);
        Assert.Equal([StageName.Proofread, StageName.Export], paidRerun.Stages);
        Assert.Equal([StageName.Proofread], paidRerun.PaidReruns);
        Assert.Empty(paidRerun.SubscriptionReruns);

        var agyConfig = config with
        {
            Translate = LlmRoute.Parse("antigravity:gemini-4-hydrogen"),
            Antigravity = new() { AgyPath = Path.Combine(dir.FullName, "missing-agy.exe") }
        };
        var subRerun = await new RunPlanner(store, agyConfig).PlanAsync(video, sourceOnly with { FromStage = StageName.Proofread }, Ct);
        Assert.Equal([StageName.Proofread], subRerun.SubscriptionReruns);
        Assert.Empty(subRerun.PaidReruns);
        Assert.NotEmpty(WorkspaceSettings.KeyErrorFor(agyConfig, done.Options, subRerun).Message);

        // LlmSchema 与 ExpectedOutputTokens、ReadUsageAsync 按用途过滤、LlmProgress 阶段映射覆盖。
        using var okDoc = JsonDocument.Parse("""{"fixes":[{"id":1,"src_fix":"a"}]}""");
        using var emptyDoc = JsonDocument.Parse("""{"fixes":[]}""");
        Assert.True(LlmSchema.ProofreadFixes.Matches(okDoc.RootElement, strict: true));
        Assert.True(LlmSchema.ProofreadFixes.Matches(emptyDoc.RootElement, strict: true));
        Assert.True(LlmHttpClient.ExpectedOutputTokens(new(config.Translate, "s", "u", 32768, LlmPurpose.Proofread)) > 0);

        // 路由变化后已完成校对仍保留记录路由，并体现在 CompletedModelDifferences 中。
        var switched = config with { Translate = LlmRoute.Parse("openrouter:other-model#low") };
        var overview = await ProjectOverview.ReadAsync(store.GetPaths(done), null, true, Ct);
        Assert.Equal([StageName.Proofread], overview.CompletedModelDifferences(switched));
        Assert.Empty((await new RunPlanner(store, switched).PlanAsync(video, sourceOnly, Ct)).Stages);

        // ReadUsageAsync 按 LlmPurpose.Proofread 过滤，不混入 analyze/translate。
        string ledgerPath = Path.Combine(dir.FullName, "usage-filter.jsonl");
        var now = DateTimeOffset.UtcNow;
        var baseAttempt = new LlmAttempt(now, "proofread", "openrouter", "model", null, "MEDIUM", "run9/proofread/0",
            1, 200, 1200, new(1000, 120, 80, 400), 0.002m, "STOP", LlmCallLog.Completed, null, null, null, 0, null);
        await File.WriteAllLinesAsync(ledgerPath, [
            JsonSerializer.Serialize(baseAttempt, LlmLogJson.Default.LlmAttempt),
            JsonSerializer.Serialize(baseAttempt with { Purpose = "analyze", CorrelationId = "run9/analyze/1", Cost = 0.005m }, LlmLogJson.Default.LlmAttempt),
            JsonSerializer.Serialize(baseAttempt with { Purpose = "translate", CorrelationId = "run9/translate/0", Cost = 0.009m }, LlmLogJson.Default.LlmAttempt)
        ], Ct);
        var proofreadUsage = await LlmCostBudget.ReadUsageAsync(ledgerPath, LlmPurpose.Proofread, "run9", Ct);
        Assert.Equal(1, proofreadUsage.Requests);
        Assert.Equal((1000, 400, 120, 80, 0.002m), (proofreadUsage.Input, proofreadUsage.Cached, proofreadUsage.Output, proofreadUsage.Thoughts, proofreadUsage.KnownCost));

        // 有未收回批量任务时，ProjectProofreading 拒绝执行并提示先收集或取消。
        done.Stages[StageName.Translate] = new(StageStatus.Running, DateTimeOffset.UtcNow, "batch-write-pending");
        await store.SaveAsync(done, Ct);
        var pendingBatchError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ProjectProofreading(store, config, llm).RunAsync(video, force: true, ct: Ct));
        Assert.Equal(Localization.Messages.CollectOrCancelTheExistingBatchJobFirst, pendingBatchError.Message);
    }

    [Fact]
    public async Task ForcedProofreadResumesFromNewGenerationCacheWithoutRechargingFinishedBatches()
    {
        var cues = Enumerable.Range(1, 120).Select(i => new Cue
        {
            Id = i, StartMs = i * 1000L, EndMs = i * 1000L + 500, Source = i == 1 ? "機能の会議" : i == 101 ? "機能の予定" : $"行{i}"
        }).ToArray();
        api.Response = """{"words":[{"word":"昨日の会議","start":1,"end":3}],"segments":[{"start":0,"end":4}],"usage":{"seconds":20,"cost":0.01}}""";
        var serial = settings with { LlmMaxConcurrency = 1 };
        var sourceOnly = new PipelineOptions(Export: new(SubtitleLayout.SourceOnly));
        var setupLlm = new LlmSplitterTests.Fake(r => r.Purpose switch
        {
            LlmPurpose.Analyze => DefaultBibleJson,
            LlmPurpose.Proofread => """{"fixes":[]}""",
            _ => """{"groups":[]}"""
        });
        Assert.Equal(PipelineOutcome.Completed, (await OfflineRunner(serial, setupLlm).RunAsync(video, sourceOnly, ct: Ct)).Outcome);

        // 替换为 120 条字幕（2 批），使强制从 Proofread 重跑在批 1 失败。
        var project = await store.OpenOrCreateAsync(video, Ct);
        await store.WriteCuesAsync(project, cues, Ct);
        var forcedOptions = sourceOnly with { FromStage = StageName.Proofread };
        int firstAttemptBatch0 = 0, firstAttemptBatch1 = 0;
        var failingLlm = new LlmSplitterTests.Fake(r =>
        {
            if (r.Purpose == LlmPurpose.Analyze) return DefaultBibleJson;
            if (r.CorrelationId!.EndsWith("/proofread/0", StringComparison.Ordinal))
            {
                firstAttemptBatch0++;
                return """{"fixes":[{"id":1,"src_fix":"昨日の会議"}]}""";
            }
            firstAttemptBatch1++;
            throw new IOException("网络中断");
        });
        var failed = await OfflineRunner(serial, failingLlm).RunAsync(video, forcedOptions, ct: Ct);
        Assert.Equal(PipelineOutcome.Failed, failed.Outcome);
        Assert.Equal((1, 1), (firstAttemptBatch0, firstAttemptBatch1));
        var genAfterFail = (await store.OpenOrCreateAsync(video, Ct)).ProofreadCacheGeneration;

        // 用同样选项续跑：不换新代，批 0 命中缓存，只请求批 1，完成后导出并清除 ForcedRun。
        int retryBatch0 = 0, retryBatch1 = 0;
        var resumeLlm = new LlmSplitterTests.Fake(r =>
        {
            if (r.CorrelationId!.EndsWith("/proofread/0", StringComparison.Ordinal))
            {
                retryBatch0++;
                return """{"fixes":[]}""";
            }
            retryBatch1++;
            return """{"fixes":[{"id":101,"src_fix":"昨日の予定"}]}""";
        });
        var resumed = await OfflineRunner(serial, resumeLlm).RunAsync(video, forcedOptions, ct: Ct);
        Assert.True(resumed.Outcome == PipelineOutcome.Completed, resumed.Error);
        Assert.Equal((0, 1), (retryBatch0, retryBatch1));
        var finalProject = await store.OpenOrCreateAsync(video, Ct);
        Assert.Equal(genAfterFail, finalProject.ProofreadCacheGeneration);
        Assert.Null(finalProject.ForcedRun);
        string ass = await File.ReadAllTextAsync(Assert.Single(resumed.OutputFiles), Ct);
        Assert.Contains("昨日の会議", ass);
        Assert.Contains("昨日の予定", ass);
    }

    private sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(env, null);
        dir.Delete(true);
    }
}
