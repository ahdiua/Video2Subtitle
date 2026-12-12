using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Translation;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed partial class ProjectTranslationTests
{
    private sealed class ScriptedClient(Func<LlmRequest, CancellationToken, Task<string>> answer) : ILlmClient
    {
        public async Task<LlmResult<T>> GenerateJsonAsync<T>(LlmRequest request, LlmSchema schema, JsonTypeInfo<T> type, CancellationToken ct)
        {
            string json = await answer(request, ct);
            return new(JsonSerializer.Deserialize(json, type)!, json, new(1, 1, 0, 0), 0m, TimeSpan.Zero, "mock", null, "STOP", 1);
        }
    }

    [Fact]
    public async Task AntigravityRateLimitExhaustionLeavesFullContextReadyToResume()
    {
        await WriteCues(41);
        await store.WriteBibleAsync(project, Bible, Ct);
        string executable = Path.Combine(directory.FullName, "agy.exe");
        await File.WriteAllBytesAsync(executable, [], Ct);
        var route = LlmRoute.Parse("antigravity:gemini-4-hydrogen:LOW");
        var config = settings with { Translate = route, Antigravity = new() { AgyPath = executable, MaxAttempts = 2 } };
        List<int> started = [];
        bool recovered = false;
        var fake = new AntigravityTests.FakeProcess(request =>
        {
            if (request.ArgumentList[0] == "--version") return new ProcessResult(0, "1.5.29", "");
            if (request.ArgumentList[0] == "conversations") return new ProcessResult(0, "Deleted 1 conversation(s).", "");
            Assert.Contains("--agent", request.ArgumentList);
            using var input = JsonDocument.Parse(request.StandardInput!);
            string prompt = input.RootElement.GetProperty("message").GetProperty("content").GetString()!;
            int marker = prompt.LastIndexOf(FullContextPrompt.RequestMarker, StringComparison.Ordinal);
            Assert.True(marker >= 0);
            var batch = JsonSerializer.Deserialize(prompt[(marker + FullContextPrompt.RequestMarker.Length)..], TranslationText.Json.BatchInput)!;
            int id = batch.Items[0].Id;
            started.Add(id);
            if (id == 41 && !recovered)
                return AntigravityTests.Output("""{"status":"ERROR","error":"Weekly quota exhausted. Sign in to view usage. Please sign in."}""", code: 1);
            var items = batch.Items.Select(item => new TranslationItem(item.Id, $"译文{item.Id}")).ToArray();
            string json = JsonSerializer.Serialize(new TranslationAnswer(items), TranslationText.Json.TranslationAnswer);
            return AntigravityTests.Output($$"""{"status":"SUCCESS","structured_output":{{json}}}""");
        });
        var budget = LlmCostBudget.FromLimits(0, 0);
        var llm = new LlmRouter(config, Paths, http: null, budget, fake);
        var translation = new ProjectTranslation(store, config, llm);
        var failure = await Assert.ThrowsAsync<TranslationIncompleteException>(() =>
            translation.RunOnlineAsync(Video, fullContext: true, routeOverride: route, budget: budget, correlationPrefix: "quota", ct: Ct));
        Assert.Equal(1, failure.UnfinishedBatches);
        Assert.Single(failure.CompletedBatches);
        Assert.Equal(HttpStatusCode.TooManyRequests, Assert.IsType<HttpRequestException>(failure.InnerException).StatusCode);
        Assert.Contains("重跑会续译", failure.Message);
        Assert.Equal([1, 41, 41], started);
        Assert.Equal(3, fake.Calls.Count(call => call.ArgumentList[0] == "conversations"));
        Assert.Equal((0m, 0), await LlmCostBudget.ReadCostsAsync(Paths.Llm, "quota", Ct));
        Assert.Equal(3, (await LlmCostBudget.ReadTranslationUsageAsync(Paths.Llm, "quota", Ct)).MissingUsage);
        Assert.Equal(["完成", "重试", "失败"], File.ReadLines(Paths.Llm).Select(line =>
        {
            using var log = JsonDocument.Parse(line);
            return log.RootElement.GetProperty("result").GetString();
        }));

        started.Clear();
        recovered = true;
        var completed = await translation.RunOnlineAsync(Video, fullContext: true, routeOverride: route, budget: budget, ct: Ct);
        Assert.Equal([41], started);
        Assert.True(completed.Batches[0].Cached);
        Assert.All(completed.Cues, cue => Assert.Equal($"译文{cue.Id}", cue.Translation));
    }

    [Theory]
    [InlineData(1, "429")]
    [InlineData(1, "网络")]
    [InlineData(26, "超时")]
    public async Task ExhaustedSegmentLeavesOtherThreeRunningAndOnlyMissingBatchesResume(int failedId, string cause)
    {
        await WriteCues(104);
        await store.WriteBibleAsync(project, Bible, Ct);
        byte[] original = await File.ReadAllBytesAsync(Paths.Cues, Ct);
        var starts = new ConcurrentBag<int>();
        var four = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int entered = 0;
        bool recover = false;
        var llm = new ScriptedClient(async (r, ct) =>
        {
            int id = Input(r).Items[0].Id;
            starts.Add(id);
            if (Interlocked.Increment(ref entered) == 4) four.SetResult();
            await four.Task.WaitAsync(ct);
            if (!recover && id == failedId)
            {
                if (cause == "429") throw new HttpRequestException("限流", null, HttpStatusCode.TooManyRequests);
                if (cause == "超时") throw new TaskCanceledException("远端请求超时");
                throw new IOException("连接重试耗尽");
            }
            return Answer(r);
        });
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var operation = new ProjectTranslation(store, settings with { LlmMaxConcurrency = 4 }, llm);
        var error = await Assert.ThrowsAsync<TranslationIncompleteException>(() => operation.RunAsync(Video, ct: timeout.Token));
        int missing = failedId == 1 ? 2 : 1;
        Assert.Equal(missing, error.UnfinishedBatches);
        Assert.Equal(8 - missing, error.CompletedBatches.Length);
        var state = (await Manifest()).Stages[StageName.Translate];
        Assert.Equal(StageStatus.Failed, state.Status);
        Assert.Contains($"{missing} 批未完成，重跑会续译", state.Error);
        Assert.Equal(original, await File.ReadAllBytesAsync(Paths.Cues, Ct));
        Assert.Equal(8 - missing, Directory.GetFiles(Path.Combine(Paths.DirectoryPath, "translate"), "*.json", SearchOption.AllDirectories).Length);
        recover = true;
        starts.Clear();
        var success = await operation.RunAsync(Video, ct: timeout.Token);
        Assert.Equal(failedId == 1 ? [1, 26] : new[] { 26 }, starts.Order());
        Assert.Equal(8 - missing, success.Batches.Count(b => b.Cached));
        Assert.All(success.Cues, c => Assert.Equal($"译文{c.Id}", c.Translation));
        Assert.Equal(StageStatus.Done, (await Manifest()).Stages[StageName.Translate].Status);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(0)]
    public async Task AuthenticationAndBudgetErrorsCancelInflightSegments(int status)
    {
        await WriteCues(4);
        await store.WriteBibleAsync(project, Bible, Ct);
        int entered = 0, canceled = 0;
        var four = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var llm = new ScriptedClient(async (r, ct) =>
        {
            if (Interlocked.Increment(ref entered) == 4) four.SetResult();
            if (Input(r).Items[0].Id == 1)
            {
                await four.Task.WaitAsync(ct);
                if (status == 0) throw new LlmBudgetException("额度用尽");
                throw new HttpRequestException("鉴权失败", null, (HttpStatusCode)status);
            }
            // 续延异步调度：取消可能先于 WaitAsync 返回，两处等待都要计入
            try
            {
                await four.Task.WaitAsync(ct);
                await Task.Delay(Timeout.Infinite, ct);
            }
            finally { Interlocked.Increment(ref canceled); }
            return Answer(r);
        });
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var operation = new ProjectTranslation(store, settings with { LlmMaxConcurrency = 4 }, llm);
        var error = await Record.ExceptionAsync(() => operation.RunAsync(Video, ct: timeout.Token));
        if (status == 0) Assert.IsType<LlmBudgetException>(error);
        else Assert.Equal((HttpStatusCode)status, Assert.IsType<HttpRequestException>(error).StatusCode);
        Assert.False(timeout.IsCancellationRequested);
        Assert.Equal(3, canceled);
    }

    [Fact]
    public async Task EightLegacyBatchesAreCleanedWithoutCallingModel()
    {
        var cues = await WriteCues(104);
        await store.WriteBibleAsync(project, Bible, Ct);
        string template = TranslationText.Prompt("anime").ReplaceLineEndings("\r\n")
            .Replace("没有识别错误时 src_fix 为 null。", "其余只返回 id 和 zh，或将 src_fix 设为 null。");
        string legacySystem = template.Replace("{language}", "zh-Hans").Replace("{limit}", "20")
            .Replace("{bible}", JsonSerializer.Serialize(Bible, V2sJsonContext.Readable.FilmBible))
            + "\n句中停顿用空格，省略句末句号，保留？！…以及引号内作为内容的标点。";
        var inputs = new TranslationInputs(cues.Select(c => new TranslationCueInput(c.Id, c.Source, c.StartMs, c.EndMs,
            false, null, null)).ToArray(), settings.Translate, TranslationText.Hash(legacySystem), 20, 9, true, 2);
        string key = TranslationText.Hash(inputs, TranslationJson.Default.TranslationInputs);
        string legacy = Path.Combine(Paths.DirectoryPath, "translate", key, Guid.Empty.ToString("N"));
        Directory.CreateDirectory(legacy);
        static SourceLine Src(Cue c) => new(c.Id, c.Source, .85m);
        for (int start = 0; start < 104; start += 26)
        for (int offset = start; offset < start + 26; offset += 25)
        {
            int end = Math.Min(offset + 25, start + 26);
            var input = new BatchInput(cues[Math.Max(start, offset - 6)..offset].Select(c => new TranslatedLine(c.Id, c.Source, $"译文{c.Id}")).ToArray(),
                cues[offset..end].Select(Src).ToArray(), cues[end..Math.Min(start + 26, end + 4)].Select(Src).ToArray(), []);
            var saved = new CachedTranslation(TranslationText.Hash(input, TranslationText.Json.BatchInput),
                cues[offset..end].Select(c => c.Id switch
                {
                    26 => new SavedLine(c.Id, "有效修正", "台詞二六", true),
                    52 => new SavedLine(c.Id, c.Source, null, true),
                    78 => new SavedLine(c.Id, "葛렉", c.Source, true),
                    _ => new SavedLine(c.Id, $"译文{c.Id}", c.Id % 2 == 1 ? c.Source : "<tag/>", true)
                }).ToArray(), true);
            var json = JsonSerializer.SerializeToNode(saved, TranslationText.Json.CachedTranslation)!.AsObject();
            json.Remove("discardedSourceFixes"); // 35cbeb6 的磁盘格式
            await File.WriteAllTextAsync(Path.Combine(legacy, $"{offset:D6}.json"), json.ToJsonString(), Ct);
        }
        var fake = new LlmSplitterTests.Fake(_ => throw new InvalidOperationException("旧批次不应发请求"));
        var operation = new ProjectTranslation(store, settings, fake);
        var result = await operation.RunAsync(Video, budget: new(0), ct: Ct);
        Assert.Empty(fake.Requests);
        Assert.Equal(8, result.Batches.Count(b => b.Cached));
        Assert.Equal(102, result.Batches.Sum(b => b.DiscardedSourceFixes));
        Assert.Equal("台詞二六", result.Cues[25].SourceFix);
        Assert.Equal(result.Cues[51].Source, result.Cues[51].Translation);
        Assert.Null(result.Cues[77].SourceFix);
        Assert.Equal([26, 52, 78], result.Cues.Where(c => c.Flags.HasFlag(CueFlags.NeedsReview)).Select(c => c.Id));
        Assert.All(result.Cues.Where(c => c.Id is not (26 or 52 or 78)), c =>
        {
            Assert.Equal($"译文{c.Id}", c.Translation);
            Assert.Null(c.SourceFix);
            Assert.False(c.Flags.HasFlag(CueFlags.NeedsReview));
        });
        foreach (var path in Directory.GetFiles(legacy))
        {
            var cleaned = await AtomicJson.ReadAsync(path, TranslationText.Json.CachedTranslation, Ct);
            Assert.Equal(cleaned.Lines.Count(l => l.Id is not (26 or 52)), cleaned.DiscardedSourceFixes);
            Assert.All(cleaned.Lines.Where(l => l.Id != 26), l => Assert.Null(l.SourceFix));
        }
        project = await Manifest();
        project.InvalidateAfter(StageName.Analyze);
        await store.SaveAsync(project, Ct);
        var again = await operation.RunAsync(Video, budget: new(0), ct: Ct);
        Assert.Equal(102, again.Batches.Sum(b => b.DiscardedSourceFixes));
        Assert.All(again.Batches, b => Assert.True(b.Cached));
        Assert.Empty(fake.Requests);
    }

    [Theory]
    [InlineData("zh-Hant", true)]
    [InlineData("ko", false)]
    public async Task TranslationReviewUsesTargetLanguageEvenWhenPunctuationIsDisabled(string language, bool warning)
    {
        await WriteCues(4);
        await store.WriteBibleAsync(project, Bible, Ct);
        project.Options = project.Options with { TargetLanguage = language, Preset = Preset.Lecture };
        await store.SaveAsync(project, Ct);
        var fake = new LlmSplitterTests.Fake(r => JsonSerializer.Serialize(new TranslationAnswer(
            Input(r).Items.Select(i => new TranslationItem(i.Id, "葛렉")).ToArray()), TranslationText.Json.TranslationAnswer));
        var result = await new ProjectTranslation(store, settings, fake).RunAsync(Video, ct: Ct);
        Assert.All(result.Cues, c => Assert.Equal(warning, c.Flags.HasFlag(CueFlags.NeedsReview)));
    }

    [Fact]
    public async Task ChineseBibleWarningsAreFieldSpecificAndDoNotBlockTranslation()
    {
        await WriteCues(4);
        var bible = Bible with { Synopsis = "普lei阿得斯", Tone = "평静",
            Characters = [new("한글", "正常", Notes: "葛렉"), new("A", "葛렉")],
            Terms = [new("한글", "用途", "有한字"), new("x", "汉lei字")] };
        await store.WriteBibleAsync(project, bible, Ct);
        var fake = new LlmSplitterTests.Fake(Answer);
        var result = await new ProjectAnalysis(store, settings, fake).RunAsync(Video, ct: Ct);
        Assert.Equal(["概要", "基调", "人物 1 备注", "人物 2 译名", "术语 1 备注", "术语 2 译名"], result.SuspiciousFields);
        List<string> messages = [];
        await new ProjectTranslation(store, settings, fake).RunAsync(Video, progress: messages.Add, ct: Ct);
        Assert.Contains(messages, m => m.Contains("异常字符"));
        Assert.Equal(StageStatus.Done, (await Manifest()).Stages[StageName.Translate].Status);
        project = await Manifest();
        project.Options = project.Options with { TargetLanguage = "ko" };
        await store.SaveAsync(project, Ct);
        Assert.Empty((await new ProjectAnalysis(store, settings, fake).RunAsync(Video, ct: Ct)).SuspiciousFields);
    }
}
