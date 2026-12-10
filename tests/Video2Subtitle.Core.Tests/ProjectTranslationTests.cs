using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Translation;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed partial class ProjectTranslationTests : IAsyncLifetime
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("v2s-translate-");
    private readonly ProjectStore store;
    private readonly AppSettings settings;
    private Project project = null!;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private string Video => Path.Combine(directory.FullName, "sample.mkv");
    private ProjectPaths Paths => store.GetPaths(project);
    private static readonly FilmBible Bible = new("从早到晚", "轻快", [new("七海", "小七", "女", "对老师用敬语")],
        [new("岬", "海角", "地名")]);

    // 流水线预检要求 STT 的 OpenRouter 密钥；用本类专属的假密钥，不依赖本机或 CI 的 OR_API。
    private readonly string keyVariable = "V2S_TEST_OR_" + Guid.NewGuid().ToString("N");

    public ProjectTranslationTests()
    {
        Environment.SetEnvironmentVariable(keyVariable, Guid.NewGuid().ToString("N"));
        settings = new() { ProjectsRoot = directory.FullName, LlmMaxConcurrency = 1, Translate = LlmRoute.AnalysisDefault,
            Analyze = LlmRoute.AnalysisDefault, Split = LlmRoute.SplitDefault, OpenRouterKeyRef = new("env:" + keyVariable) };
        store = new(settings, new MediaProbe(new(settings), new ProcessRunner()));
    }

    public async ValueTask InitializeAsync()
    {
        await File.WriteAllBytesAsync(Video, [1], Ct);
        var file = new FileInfo(Video);
        project = new() { Id = "test", VideoPath = Video, VideoSize = file.Length, VideoMtimeUtc = file.LastWriteTimeUtc };
        project.ResetStages();
        project.Stages[StageName.Segment] = new(StageStatus.Done, DateTimeOffset.UtcNow);
        await store.SaveAsync(project, Ct);
    }

    private async Task<Cue[]> WriteCues(int count)
    {
        var cues = Enumerable.Range(1, count).Select(i => new Cue { Id = i, Source = $"台詞{i}",
            StartMs = i * 1000L, EndMs = i * 1000L + 850 }).ToArray();
        await store.WriteCuesAsync(project, cues, Ct);
        return cues;
    }

    private static BatchInput Input(LlmRequest request) =>
        JsonSerializer.Deserialize(request.User, TranslationText.Json.BatchInput)!;
    private static string Answer(LlmRequest request) =>
        JsonSerializer.Serialize(new TranslationAnswer(Input(request).Items.Select(i =>
            new TranslationItem(i.Id, $"译文{i.Id}")).ToArray()), TranslationText.Json.TranslationAnswer);
    private Task<Project> Manifest() => store.OpenOrCreateAsync(Video, Ct);

    [Fact]
    public async Task MissingCompatibleTranslationPriceStopsBeforeUpstreamAnalysis()
    {
        await WriteCues(2);
        var fake = new LlmSplitterTests.Fake(_ => throw new InvalidOperationException("不应触发分析"));
        var config = settings with { OpenAiCompatible = new() { BaseUrl = "http://localhost:1234/v1" } };
        var op = new ProjectTranslation(store, config, fake);
        var error = await Assert.ThrowsAsync<LlmBudgetException>(() => op.RunAsync(Video,
            routeOverride: config.OpenAiCompatible.Bind(LlmRoute.Parse("openai:test")), budget: LlmCostBudget.FromLimits(1, 0), ct: Ct));
        Assert.Contains("输入和输出单价", error.Message);
        Assert.Empty(fake.Requests);
        Assert.False(File.Exists(Paths.Bible));
    }

    [Fact]
    public async Task PipelineExportRejectsCuesReplacedAfterTranslation()
    {
        await WriteCues(2);
        await store.WriteBibleAsync(project, Bible, Ct);
        var fake = new LlmSplitterTests.Fake(Answer);
        await new ProjectTranslation(store, settings, fake).RunAsync(Video, ct: Ct);
        var stages = new ProjectStages(store, settings) { TranslationService = new ProjectTranslation(store, settings, fake) };
        var run = new PipelineRun(Video, new(), TranslationMode.Realtime, new LlmCostBudget(0), "offline");
        Assert.True((await stages.ExecuteAsync(StageName.Translate, run, false, (_, _, _, _, _) => { }, Ct)).Skipped);
        var changed = await store.ReadCuesAsync(project, Ct);
        changed[0].Translation = "另一版";
        await store.WriteCuesAsync(project, changed, Ct);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            stages.ExecuteAsync(StageName.Export, run, false, (_, _, _, _, _) => { }, Ct));
        Assert.Contains("字幕", error.Message);
        Assert.False(File.Exists(Path.ChangeExtension(Video, ".ass")));
    }

    [Fact]
    public async Task PipelineConsoleShowsRequestAndStageSummaryBeforeCompletionAndSkipsCachedRun()
    {
        await WriteCues(1);
        await store.WriteBibleAsync(project, Bible, Ct);
        using var http = new HttpClient(new OfflineGeminiReply());
        var llm = new VertexGeminiClient(settings, new(false, Paths), http,
            (_, _, _) => Task.FromResult(new LlmEndpoint(new("https://example.invalid"), "")));
        var stages = new ProjectStages(store, settings) { Llm = llm };
        var runner = new PipelineRunner(settings, new AnalyzedProject(stages));
        using var output = new StringWriter();
        var console = new PipelineCommands.ConsoleStages(output);
        Assert.Equal(PipelineOutcome.Completed, (await runner.RunAsync(Video, new(), console, Ct)).Outcome);
        var lines = output.ToString().Split(Environment.NewLine);
        int request = Array.FindIndex(lines, line => line.Contains("输入 1,234（缓存 100）"));
        int summary = Array.FindIndex(lines, line => line.Contains("本阶段 1 次请求"));
        int end = Array.FindIndex(lines, line => line.StartsWith("Translate 完成", StringComparison.Ordinal));
        Assert.True(request >= 0 && request < summary && summary < end, output.ToString());

        output.GetStringBuilder().Clear();
        Assert.Equal(PipelineOutcome.Completed, (await runner.RunAsync(Video, new(), console, Ct)).Outcome);
        Assert.DoesNotContain("本阶段", output.ToString());
        Assert.Single(File.ReadLines(Paths.Llm));
    }

    private sealed class OfflineGeminiReply : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"candidates":[{"finishReason":"STOP","content":{"parts":[
                      {"text":"{\"items\":[{\"id\":1,\"zh\":\"一句台词\",\"src_fix\":null}]}"}]}}],
                     "usageMetadata":{"promptTokenCount":1234,"cachedContentTokenCount":100,"candidatesTokenCount":12,"thoughtsTokenCount":3}}
                    """)
            });
    }

    [Fact]
    public async Task AnalysisUsesSchemaTimeOrderAndMergesLongFilm()
    {
        var cues = await WriteCues(2);
        cues[0].StartMs = 7_325_000;
        cues[1].StartMs = 90_000;
        foreach (var cue in cues) cue.Source = new string('甲', 52_000);
        await store.WriteCuesAsync(project, cues, Ct);
        const string first = """{"synopsis":"开课","tone":"平静","characters":[{"src":"七海","zh":"小七","gender":"未知","notes":"用敬语"}],"terms":[{"src":"S","zh":"速度","note":"符号"}]}""";
        const string last = """{"synopsis":"下课","tone":"平静","characters":[{"src":"七海","zh":"七","gender":"女","notes":"称老师为先生"}],"terms":[{"src":"S","zh":"速","note":"符号"}]}""";
        int index = 0;
        var fake = new LlmSplitterTests.Fake(_ => ++index == 1 ? first : last);
        var operation = new ProjectAnalysis(store, settings, fake);
        using var doc = JsonDocument.Parse(first);
        Assert.True(FilmAnalyzer.Schema.Matches(doc.RootElement, strict: true));
        var result = await operation.RunAsync(Video, ct: Ct);
        Assert.Equal(2, fake.Requests.Count);
        string label = AnalysisContext.VideoLabel(Video, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        string header = $"视频文件：{label}\n\n";
        Assert.StartsWith(header + "2\t01:30\t", fake.Requests[0].User);
        Assert.StartsWith(header + "1\t122:05\t", fake.Requests[1].User);
        Assert.All(fake.Requests, request =>
        {
            Assert.Equal(settings.Analyze, request.Route);
            Assert.Contains("zh-Hans", request.System);
            Assert.InRange(request.User[header.Length..].Length, 1, FilmAnalyzer.CharacterLimit);
            Assert.True(request.MaxOutputTokens >= 16384);
        });
        Assert.Equal("开课\n下课", result.Bible.Synopsis);
        Assert.Equal("平静", result.Bible.Tone);
        Assert.Equal(new Character("七海", "小七", "女", "用敬语\n称老师为先生"), Assert.Single(result.Bible.Characters));
        Assert.Equal(new Term("S", "速度", "符号"), Assert.Single(result.Bible.Terms));
        Assert.Equal(result.Bible.Characters, (await store.ReadBibleAsync(project, Ct)).Characters);
        Assert.True((await operation.RunAsync(Video, ct: Ct)).Skipped);
        Assert.Equal(2, fake.Requests.Count);
    }

    [Fact]
    public void TermsKeepCaseSensitiveUnitsAcrossParts()
    {
        AnalysisAnswer[] parts =
        [
            new("一", "平静", [], [new("mW", "毫瓦", "功率")]),
            new("二", "平静", [], [new("MW", "兆瓦", "功率"), new("mW", "毫瓦", "小单位")])
        ];
        Assert.Equal([new Term("mW", "毫瓦", "功率\n小单位"), new Term("MW", "兆瓦", "功率")],
            FilmAnalyzer.Merge(parts).Terms);
    }

    [Fact]
    public void EmbeddedPromptsUseGenericCorrectionExamples()
    {
        var assembly = typeof(ProjectTranslation).Assembly;
        var prompts = assembly.GetManifestResourceNames().Where(n => n.Contains(".Prompts.")).ToArray();
        Assert.NotEmpty(prompts);
        foreach (var name in prompts)
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
            var prompt = reader.ReadToEnd();
            Assert.DoesNotContain("三馬身", prompt);
            if (name.EndsWith("anime.txt") || name.EndsWith("lecture.txt"))
            {
                Assert.Contains("機能の会議で決まった", prompt);
                Assert.Contains("昨日の会議で決まった", prompt);
            }
        }
    }

    [Theory]
    [InlineData("旧版", 1, false)]
    [InlineData("新版", 0, false)]
    [InlineData("人工", 0, true)]
    public async Task InterruptedBibleCommitRecognizesOldNewAndManualContent(string disk, int calls, bool manual)
    {
        await WriteCues(1);
        string summary = "旧版";
        var fake = new LlmSplitterTests.Fake(_ => JsonSerializer.Serialize(
            new AnalysisAnswer(summary, "平和", [], []), TranslationText.Json.AnalysisAnswer));
        var analysis = new ProjectAnalysis(store, settings, fake);
        var original = (await analysis.RunAsync(Video, ct: Ct)).Bible;
        summary = "新版";
        var updated = original with { Synopsis = summary };
        string newHash = TranslationText.Hash(updated, V2sJsonContext.Default.FilmBible);
        // 同名目录阻止原子替换。模型已经返回，此时待提交哈希应当在清单中。
        File.Move(Paths.Bible, Paths.Bible + ".bak");
        Directory.CreateDirectory(Paths.Bible);
        var error = await Record.ExceptionAsync(() => analysis.RunAsync(Video, force: true, ct: Ct));
        Assert.True(error is IOException or UnauthorizedAccessException);
        Directory.Delete(Paths.Bible);
        File.Move(Paths.Bible + ".bak", Paths.Bible);
        Assert.Equal(newHash, (await Manifest()).PendingBibleHash);
        if (disk != "旧版") await store.WriteBibleAsync(project, updated with { Synopsis = disk }, Ct);
        int priorCalls = fake.Requests.Count;
        var recovered = await analysis.RunAsync(Video, ct: Ct);
        Assert.Equal(priorCalls + calls, fake.Requests.Count);
        Assert.Equal(manual, recovered.ManuallyEdited);
        Assert.Equal(manual ? "人工" : "新版", recovered.Bible.Synopsis);
        var state = await Manifest();
        Assert.Null(state.PendingBibleHash);
        Assert.Equal(StageStatus.Done, state.Stages[StageName.Analyze].Status);
        Assert.Equal(manual ? TranslationText.Hash(original, V2sJsonContext.Default.FilmBible) : newHash, state.GeneratedBibleHash);
    }

    [Fact]
    public async Task ManualBibleSurvivesInvalidationAndEvaluationAndForceCanReplaceIt()
    {
        var cues = await WriteCues(2);
        var fake = new LlmSplitterTests.Fake(_ => """{"synopsis":"自动","tone":"平和","characters":[],"terms":[]}""");
        var operation = new ProjectAnalysis(store, settings, fake);
        await operation.RunAsync(Video, ct: Ct);
        project = await Manifest();
        project.InvalidateAfter(StageName.Segment);
        project.Stages[StageName.Translate] = new(StageStatus.Done, DateTimeOffset.UtcNow);
        await store.SaveAsync(project, Ct);
        cues[1].Source = "新しい";
        await store.WriteCuesAsync(project, cues, Ct);
        await store.WriteBibleAsync(project, Bible, Ct);
        byte[] manual = await File.ReadAllBytesAsync(Paths.Bible, Ct);
        Assert.True((await operation.RunAsync(Video, ct: Ct)).ManuallyEdited);
        Assert.Single(fake.Requests);
        Assert.Equal(StageStatus.Pending, (await Manifest()).Stages[StageName.Translate].Status);
        byte[] manifest = await File.ReadAllBytesAsync(Paths.Manifest, Ct);
        await operation.RunAsync(Video, evaluation: true, routeOverride: LlmRoute.SplitDefault, ct: Ct);
        Assert.Equal(LlmRoute.SplitDefault, fake.Requests[^1].Route);
        Assert.Equal(manual, await File.ReadAllBytesAsync(Paths.Bible, Ct));
        Assert.Equal(manifest, await File.ReadAllBytesAsync(Paths.Manifest, Ct));
        await operation.RunAsync(Video, force: true, ct: Ct);
        Assert.Equal("自动", (await store.ReadBibleAsync(project, Ct)).Synopsis);
    }

    [Fact]
    public async Task AutoAnalysisAndTranslationShareBudgetAndEvaluationLeavesNoFiles()
    {
        await WriteCues(4);
        var budget = new LlmCostBudget(5);
        var route = new LlmRoute(LlmProvider.OpenRouter, "test");
        var fake = new LlmSplitterTests.Fake(r => r.Purpose == LlmPurpose.Analyze
            ? """{"synopsis":"测试概要","tone":"温和","characters":[],"terms":[]}""" : Answer(r));
        var operation = new ProjectTranslation(store, settings, fake);
        var manifest = await File.ReadAllBytesAsync(Paths.Manifest, Ct);
        var cues = await File.ReadAllBytesAsync(Paths.Cues, Ct);
        List<string> messages = [];
        var result = await operation.RunAsync(Video, evaluation: true, routeOverride: route, budget: budget,
            progress: messages.Add, ct: Ct);
        Assert.All(fake.Requests, r => Assert.Same(budget, r.Budget));
        Assert.Equal(LlmPurpose.Analyze, fake.Requests[0].Purpose);
        Assert.Contains("缺少 bible.json", Assert.Single(messages));
        Assert.All(fake.Requests.Skip(1), r =>
        {
            Assert.Equal(route, r.Route);
            Assert.Contains("测试概要", r.System);
        });
        Assert.Equal(4, result.Batches.Length);
        Assert.Equal(manifest, await File.ReadAllBytesAsync(Paths.Manifest, Ct));
        Assert.Equal(cues, await File.ReadAllBytesAsync(Paths.Cues, Ct));
        Assert.False(File.Exists(Paths.Bible));
        Assert.False(Directory.Exists(Path.Combine(Paths.DirectoryPath, "translate")));
        await operation.RunAsync(Video, ct: Ct);
        Assert.True(File.Exists(Paths.Bible));
        Assert.True((await operation.RunAsync(Video, ct: Ct)).Skipped);
    }

    [Fact]
    public async Task WindowsRespectSegmentsAndIncludeEditedTranslations()
    {
        var cues = await WriteCues(208);
        foreach (int id in new[] { 24, 27 })
        {
            cues[id - 1].Flags = CueFlags.Edited;
            cues[id - 1].Translation = $"手工，{id}。";
        }
        await store.WriteCuesAsync(project, cues, Ct);
        await store.WriteBibleAsync(project, Bible, Ct);
        var fake = new LlmSplitterTests.Fake(Answer);
        var result = await new ProjectTranslation(store, settings, fake).RunAsync(Video, ct: Ct);
        Assert.Equal(12, fake.Requests.Count);
        var calls = fake.Requests.Select(Input).ToArray();
        for (int segment = 0; segment < 4; segment++)
        {
            int start = segment * 52 + 1;
            var first = calls[segment * 3];
            var middle = calls[segment * 3 + 1];
            var last = calls[segment * 3 + 2];
            Assert.Empty(first.Previous);
            Assert.Equal(Enumerable.Range(start + 25, 4), first.Following.Select(l => l.Id));
            Assert.Equal(Enumerable.Range(start + 19, 6), middle.Previous.Select(l => l.Id));
            Assert.Equal(Enumerable.Range(start + 50, 2), middle.Following.Select(l => l.Id));
            Assert.Equal(Enumerable.Range(start + 44, 6), last.Previous.Select(l => l.Id));
            Assert.Empty(last.Following);
            Assert.All(middle.Previous, line =>
                Assert.Equal(($"台詞{line.Id}", line.Id == 24 ? "手工，24。" : $"译文{line.Id}"), (line.Src, line.Zh)));
            Assert.All(middle.Items, line => Assert.Equal(0.85m, line.Dur));
        }
        Assert.Equal(24, Assert.Single(calls[0].Edited).Id);
        Assert.Equal(27, Assert.Single(calls[1].Edited).Id);
        Assert.DoesNotContain(calls.SelectMany(c => c.Items), i => i.Id is 24 or 27);
        Assert.Equal("手工，27。", result.Cues[26].Translation);
        Assert.Contains("小七", fake.Requests[0].System);
        Assert.Contains("海角", fake.Requests[0].System);
        byte[] production = await File.ReadAllBytesAsync(Paths.Cues, Ct);
        var eval = await new ProjectTranslation(store, settings, fake).RunAsync(Video, evaluation: true, ct: Ct);
        Assert.Equal("译文24", eval.Cues[23].Translation);
        Assert.DoesNotContain(fake.Requests.Skip(12), r => r.User.Contains("手工"));
        Assert.Equal(production, await File.ReadAllBytesAsync(Paths.Cues, Ct));
    }

    private sealed class BudgetModelHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource fourStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int AnalyzeCalls, TranslateCalls;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var payload = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
            var config = payload["generationConfig"]!;
            Assert.Equal(32768, (int)config["maxOutputTokens"]!);
            string output;
            if (config["responseSchema"]!["properties"]!["synopsis"] != null)
            {
                Interlocked.Increment(ref AnalyzeCalls);
                output = """{"synopsis":"概要","tone":"平和","characters":[],"terms":[]}""";
            }
            else
            {
                if (Interlocked.Increment(ref TranslateCalls) == 4) fourStarted.SetResult();
                await fourStarted.Task.WaitAsync(ct);
                var input = JsonSerializer.Deserialize((string)payload["contents"]![0]!["parts"]![0]!["text"]!, TranslationText.Json.BatchInput)!;
                output = JsonSerializer.Serialize(new TranslationAnswer(input.Items.Select(i => new TranslationItem(i.Id, $"译文{i.Id}")).ToArray()),
                    TranslationText.Json.TranslationAnswer);
            }
            var part = new JsonObject { ["text"] = output };
            var candidate = new JsonObject { ["finishReason"] = "STOP", ["content"] = new JsonObject { ["parts"] = new JsonArray(part) } };
            var response = new JsonObject { ["candidates"] = new JsonArray(candidate),
                ["usageMetadata"] = new JsonObject { ["promptTokenCount"] = 4000, ["candidatesTokenCount"] = 250 } };
            return new(System.Net.HttpStatusCode.OK) { Content = new StringContent(response.ToJsonString()) };
        }
    }

    private AppSettings ArgonSettings => settings with { LlmMaxConcurrency = 4, Vertex = new() { Location = "eu", FallbackLocations = [] },
        LlmPricing = new() { ["gemini-4-argon"] = new(4, 20, .20m, 1.1m) } };
    private VertexGeminiClient BudgetClient(HttpClient http) => new(ArgonSettings, new(false, Paths), http,
        (_, _, _) => Task.FromResult(new LlmEndpoint(new("https://example.invalid"), "test")));

    [Fact]
    public async Task ArgonAnalysisFitsSixtyCentSoftBudgetWithFullOutputLimit()
    {
        var cues = await WriteCues(475);
        foreach (var cue in cues) cue.Source = new string('字', 12);
        await store.WriteCuesAsync(project, cues, Ct);
        var handler = new BudgetModelHandler();
        using var http = new HttpClient(handler);
        var result = await new ProjectAnalysis(store, ArgonSettings, BudgetClient(http)).RunAsync(Video, budget: new(.6m), ct: Ct);
        Assert.Equal("概要", result.Bible.Synopsis);
        Assert.Equal(1, handler.AnalyzeCalls);
    }

    private sealed class EditingClient(Func<CancellationToken, Task> save) : ILlmClient
    {
        private int calls;
        public async Task<LlmResult<T>> GenerateJsonAsync<T>(LlmRequest request, LlmSchema schema, JsonTypeInfo<T> type, CancellationToken ct)
        {
            if (Interlocked.Increment(ref calls) == 1) await save(ct);
            string json = Answer(request);
            return new(JsonSerializer.Deserialize(json, type)!, json, new(1, 1, 0, 0), 0, TimeSpan.Zero, "mock", null, "STOP", 1);
        }
    }

    [Fact]
    public async Task CommitPreservesEditsSavedDuringTranslation()
    {
        var disk = await WriteCues(8);
        await store.WriteBibleAsync(project, Bible, Ct);
        var client = new EditingClient(async ct =>
        {
            disk[0].Translation = "用户刚保存";
            disk[0].Flags |= CueFlags.Edited;
            disk[0].StartMs += 20;
            disk[0].SourceFix = "用户订正";
            await store.WriteCuesAsync(project, [.. disk, disk[0] with { Id = 9, Translation = "新增" }], ct);
        });
        var result = await new ProjectTranslation(store, settings, client).RunAsync(Video, ct: Ct);
        Assert.Equal(disk[0], result.Cues[0]);
        Assert.Equal(disk[0], (await store.ReadCuesAsync(project, Ct))[0]);
        Assert.All(result.Cues[1..^1], c => Assert.Equal($"译文{c.Id}", c.Translation));
        Assert.Equal("新增", result.Cues[^1].Translation);
    }

    [Fact]
    public async Task BlankEditedTranslationsSurviveForceUntilExplicitRelease()
    {
        var cues = await WriteCues(4);
        string?[] blank = [null, "", " "];
        for (int i = 0; i < blank.Length; i++)
        {
            cues[i].Flags = CueFlags.Edited;
            cues[i].Translation = blank[i];
        }
        await store.WriteCuesAsync(project, cues, Ct);
        await store.WriteBibleAsync(project, Bible, Ct);
        var fake = new LlmSplitterTests.Fake(Answer);
        var operation = new ProjectTranslation(store, settings, fake);
        foreach (bool force in new[] { false, true })
        {
            var result = await operation.RunAsync(Video, force: force, ct: Ct);
            Assert.Equal(blank, result.Cues.Take(3).Select(c => c.Translation));
            Assert.All(result.Cues.Take(3), c => Assert.True(c.Flags.HasFlag(CueFlags.Edited)));
        }
        Assert.True((await operation.RunAsync(Video, ct: Ct)).Skipped);
        Assert.All(fake.Requests, r => Assert.Equal(4, Assert.Single(Input(r).Items).Id));
        cues = await store.ReadCuesAsync(project, Ct);
        cues[0].ReleaseForRetranslation();
        await store.WriteCuesAsync(project, cues, Ct);
        var released = await operation.RunAsync(Video, ct: Ct);
        Assert.Equal("译文1", released.Cues[0].Translation);
        Assert.False(released.Cues[0].Flags.HasFlag(CueFlags.Edited));
    }

    [Fact]
    public async Task ArgonTranslationBudgetAdmitsFourSegmentsSimultaneously()
    {
        await WriteCues(104);
        await store.WriteBibleAsync(project, Bible, Ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var handler = new BudgetModelHandler();
        using var http = new HttpClient(handler);
        var result = await new ProjectTranslation(store, ArgonSettings, BudgetClient(http)).RunAsync(Video, budget: new(2.5m), ct: timeout.Token);
        Assert.Equal(8, handler.TranslateCalls);
        Assert.Equal(8, result.Batches.Length);
        Assert.All(result.Cues, cue => Assert.Equal($"译文{cue.Id}", cue.Translation));
    }

    [Fact]
    public async Task CancelThenResumeOnlyMissingBatchesAndRespectContentChanges()
    {
        await WriteCues(108);
        await store.WriteBibleAsync(project, Bible, Ct);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        int calls = 0;
        var fake = new LlmSplitterTests.Fake(request =>
        {
            if (++calls == 2)
            {
                cancel.Cancel();
                cancel.Token.ThrowIfCancellationRequested();
            }
            return Answer(request);
        });
        var operation = new ProjectTranslation(store, settings, fake);
        byte[] original = await File.ReadAllBytesAsync(Paths.Cues, Ct);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.RunAsync(Video, ct: cancel.Token));
        Assert.Equal(StageStatus.Pending, (await Manifest()).Stages[StageName.Translate].Status);
        Assert.Equal(original, await File.ReadAllBytesAsync(Paths.Cues, Ct));
        Assert.Single(Directory.GetFiles(Path.Combine(Paths.DirectoryPath, "translate"), "*.json", SearchOption.AllDirectories));
        var result = await operation.RunAsync(Video, ct: Ct);
        Assert.Equal(9, calls);
        Assert.True(result.Batches[0].Cached);
        Assert.Equal(7, result.Batches.Count(b => !b.Cached));
        Assert.Equal("译文25", Input(fake.Requests[2]).Previous[^1].Zh);
        Assert.True((await operation.RunAsync(Video, ct: Ct)).Skipped);
        byte[] manifest = await File.ReadAllBytesAsync(Paths.Manifest, Ct);
        byte[] production = await File.ReadAllBytesAsync(Paths.Cues, Ct);
        var eval = await operation.RunAsync(Video, evaluation: true, routeOverride: LlmRoute.SplitDefault, ct: Ct);
        Assert.Equal(8, eval.Batches.Count(b => !b.Cached));
        Assert.Equal(manifest, await File.ReadAllBytesAsync(Paths.Manifest, Ct));
        Assert.Equal(production, await File.ReadAllBytesAsync(Paths.Cues, Ct));
        await store.WriteBibleAsync(project, Bible with { Tone = "严肃" }, Ct);
        Assert.All((await operation.RunAsync(Video, ct: Ct)).Batches, b => Assert.False(b.Cached));
        Assert.Contains("严肃", fake.Requests[^1].System);
    }

    [Fact]
    public async Task ProductionCacheTracksSourceIdsTimingRouteAndPresetOptions()
    {
        await WriteCues(4);
        await store.WriteBibleAsync(project, Bible, Ct);
        var fake = new LlmSplitterTests.Fake(r => JsonSerializer.Serialize(new TranslationAnswer(
            Input(r).Items.Select(i => new TranslationItem(i.Id, "请，听。")).ToArray()), TranslationText.Json.TranslationAnswer));
        var route = new LlmRoute(LlmProvider.OpenRouter, "candidate");
        Task<TranslationResult> Run(AppSettings config, LlmRoute? selected = null) =>
            new ProjectTranslation(store, config, fake).RunAsync(Video, routeOverride: selected, ct: Ct);
        Assert.Equal("请 听", (await Run(settings)).Cues[0].Translation);
        Assert.True((await Run(settings)).Skipped);
        var changedRoute = await Run(settings, route);
        Assert.True(changedRoute.Skipped);
        Assert.Equal(settings.Translate, (await Manifest()).Options.Translate);
        var cues = changedRoute.Cues;
        cues[0] = cues[0] with { Id = 10 };
        cues[1].StartMs += 250;
        cues[2].Source = "変更";
        await store.WriteCuesAsync(project, cues, Ct);
        var changedSource = await Run(settings, route);
        Assert.All(changedSource.Batches, b => Assert.False(b.Cached));
        Assert.Equal(route, (await Manifest()).Options.Translate);
        Assert.All(fake.Requests.Skip(4), r => Assert.Equal(route, r.Route));
        Assert.Contains(fake.Requests.TakeLast(4), r => Input(r).Items[0] is { Id: 2, Dur: 0.60m });
        project = await Manifest();
        project.Options = project.Options with { Preset = Preset.Lecture };
        await store.SaveAsync(project, Ct);
        var lecture = await Run(settings, route);
        Assert.All(lecture.Cues, c => Assert.Equal("请，听。", c.Translation));
        Assert.Contains("书面语", fake.Requests[^1].System);
        var strict = settings with { Lecture = settings.Lecture with { TranslationLimit = 2, CpsWarningThreshold = 1 } };
        var limited = await Run(strict, route);
        Assert.All(limited.Cues, c => Assert.True(c.Flags.HasFlag(CueFlags.TooLong | CueFlags.TooFast)));
        Assert.True((await Run(strict, route)).Skipped);
        Assert.Equal(16, fake.Requests.Count);
    }

    [Fact]
    public async Task ZeroBudgetMakesNoAnalysisOrTranslationRequests()
    {
        await WriteCues(4);
        var fake = new LlmSplitterTests.Fake(_ => throw new InvalidOperationException("不应发送"));
        var operation = new ProjectTranslation(store, settings, fake);
        await Assert.ThrowsAsync<LlmBudgetException>(() => operation.RunAsync(Video, budget: new(0), ct: Ct));
        await store.WriteBibleAsync(project, Bible, Ct);
        await Assert.ThrowsAsync<LlmBudgetException>(() => operation.RunAsync(Video, budget: new(0), ct: Ct));
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task ProjectJsonWritesReadableCjkEscapesUnsafeCharactersAndRoundTrips()
    {
        const string value = "中文かな<>&\"\n";
        var cues = await WriteCues(1);
        cues[0].Source = value;
        cues[0].SourceFix = "修正";
        await store.WriteCuesAsync(project, cues, Ct);
        await store.WriteBibleAsync(project, Bible with { Synopsis = value }, Ct);
        await store.WriteTokensAsync(project, [new(value, 0, 1)], Ct);
        foreach (var path in new[] { Paths.Cues, Paths.Bible, Paths.Tokens })
        {
            string json = await File.ReadAllTextAsync(path, Ct);
            Assert.Contains("中文かな", json);
            Assert.DoesNotContain("<", json);
        }
        Assert.Equal(cues[0], Assert.Single(await store.ReadCuesAsync(project, Ct)));
        Assert.Equal(value, (await store.ReadBibleAsync(project, Ct)).Synopsis);
        Assert.Equal(value, Assert.Single(await store.ReadTokensAsync(project, Ct)).Text);
    }

    public ValueTask DisposeAsync()
    {
        Environment.SetEnvironmentVariable(keyVariable, null);
        directory.Delete(true);
        return ValueTask.CompletedTask;
    }
}
