using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Translation;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed partial class ProjectTranslationTests
{
    private static (string Prefix, BatchInput Batch) FullRequest(LlmRequest request)
    {
        var parts = request.User.Split("【本批请求】\n", StringSplitOptions.None);
        Assert.Equal(2, parts.Length);
        return (parts[0], JsonSerializer.Deserialize(parts[1], TranslationText.Json.BatchInput)!);
    }

    [Theory]
    [InlineData(0, 40)]
    [InlineData(494, 40)]
    [InlineData(1200, 40)]
    [InlineData(1201, 41)]
    [InlineData(2370, 79)]
    [InlineData(2371, 80)]
    [InlineData(2401, 80)]
    [InlineData(int.MaxValue, 80)]
    public void FullContextBatchSizeRoundsUpAndClamps(int count, int expected) =>
        Assert.Equal(expected, FullContextPrompt.BatchSizeFor(count));

    [Fact]
    public async Task FullContextAppendsConfirmedLinesInOrderAndFreezesPrefixDuringRepairs()
    {
        var cues = await WriteCues(122);
        cues[0].Source = "出発？\n「今だ」";
        foreach (var cue in cues.Where(c => c.Id == 2 || c.Id is >= 41 and <= 80))
        {
            cue.Flags |= CueFlags.Edited;
            cue.Translation = $"手动{cue.Id}";
        }
        await store.WriteCuesAsync(project, cues, Ct);
        await store.WriteBibleAsync(project, Bible, Ct);
        ConcurrentQueue<LlmRequest> requests = [];
        int active = 0, maximum = 0;
        var client = new ScriptedClient(async (request, ct) =>
        {
            int concurrent = Interlocked.Increment(ref active);
            lock (requests) maximum = Math.Max(maximum, concurrent);
            requests.Enqueue(request);
            await Task.Delay(5, ct);
            var (_, batch) = FullRequest(request);
            var rows = batch.Items.Where(s => s.Id != 37 && (s.Id != 36 || batch.Items.Length == 1))
                .Select(s => new TranslationItem(s.Id, s.Id == 11 && batch.Feedback == null ? "まだ" : $"好，走{s.Id}。"));
            Interlocked.Decrement(ref active);
            return JsonSerializer.Serialize(new TranslationAnswer(rows.Reverse().ToArray()), TranslationText.Json.TranslationAnswer);
        });
        var stages = new ProjectStages(store, settings with { LlmMaxConcurrency = 4 }) { Llm = client };
        var run = new PipelineRun(Video, new() { FullContext = true }, TranslationMode.FullContext, new LlmCostBudget(), "prefix");
        Assert.False((await stages.ExecuteAsync(StageName.Translate, run, false, (_, _, _, _, _) => { }, Ct)).Skipped);
        Assert.Equal(1, maximum);
        var sent = requests.ToArray();
        Assert.Equal(7, sent.Length); // 首批三次整批请求、两次单条补译；第二批全为人工译文。
        Assert.All(sent, r =>
        {
            Assert.Equal(sent[0].System, r.System);
            Assert.Contains("全片原文", r.System);
            Assert.Contains(Bible.Synopsis, r.System);
            Assert.StartsWith("prefix/translate/full-context/", r.CorrelationId);
            var (_, batch) = FullRequest(r);
            Assert.Empty(batch.Previous);
            Assert.Empty(batch.Following);
            Assert.DoesNotContain(batch.Items, i => i.Id == 2 || i.Id is >= 41 and <= 80);
        });
        var messages = sent.Select(FullRequest).ToArray();
        Assert.Equal([11, 36, 37], messages[1].Batch.Items.Select(i => i.Id));
        Assert.Contains(ChineseTextReview.KanaRetry, messages[1].Batch.Feedback);
        Assert.Equal([36, 37], messages[2].Batch.Items.Select(i => i.Id));
        Assert.Equal([36, 37], messages.Skip(3).Take(2).Select(m => Assert.Single(m.Batch.Items).Id));
        Assert.All(messages.Take(5), m => Assert.Equal(messages[0].Prefix, m.Prefix));
        string source = string.Concat(cues.Select(c => JsonSerializer.Serialize(Translator.Source(c), TranslationText.Json.SourceLine) + "\n"));
        string initial = "【全片原文】\n" + source + "【已定译文】\n";
        Assert.Equal(initial, messages[0].Prefix);
        var saved = await store.ReadCuesAsync(project, Ct);
        Assert.Equal(cues[36].Source, saved[36].Translation);
        Assert.Equal("手动2", saved[1].Translation);
        Assert.Equal("好 走36", saved[35].Translation);
        for (int i = 1; i < sent.Length; i++)
            Assert.True(Encoding.UTF8.GetBytes(sent[i].User).AsSpan().StartsWith(Encoding.UTF8.GetBytes(messages[i - 1].Prefix)));
        foreach (var (index, count) in new[] { (5, 80), (6, 120) })
        {
            string expected = string.Concat(saved.Take(count).Where(c => c.Id != 37).Select(c =>
                JsonSerializer.Serialize(new ConfirmedTranslation(c.Id, c.Translation!), TranslationText.Json.ConfirmedTranslation) + "\n"));
            Assert.Equal(initial + expected, messages[index].Prefix);
        }
        Assert.Equal("prefix/translate/", (await Manifest()).LastFullTranslation!.Prefix);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FullContextResumesAfterThirdBatchFailureAndSharesCompletionWithRealtime(bool forcedPipeline)
    {
        await WriteCues(130);
        await store.WriteBibleAsync(project, Bible, Ct);
        var requests = new List<LlmRequest>();
        var full = new ProjectTranslation(store, settings with { TranslationMode = TranslationMode.FullContext },
            new ScriptedClient((request, _) =>
            {
                requests.Add(request);
                if (requests.Count == 3) throw new HttpRequestException("限流", null, HttpStatusCode.TooManyRequests);
                var (_, input) = FullRequest(request);
                return Task.FromResult(JsonSerializer.Serialize(new TranslationAnswer(input.Items.Select(i =>
                    new TranslationItem(i.Id, $"译文{i.Id}")).ToArray()), TranslationText.Json.TranslationAnswer));
            }));
        var stages = new ProjectStages(store, settings);
        var options = new PipelineOptions(FromStage: StageName.Translate) { FullContext = true };
        var run = new PipelineRun(Video, options, TranslationMode.FullContext, new LlmCostBudget(), "first");
        if (forcedPipeline)
        {
            run.ApplicableStages = await stages.ApplicableStagesAsync(run, Ct);
            Assert.Equal(StageName.Translate, await stages.PrepareAsync(run, Ct));
            await stages.SaveCheckpointAsync(run, StageName.Translate, true, Ct);
        }
        var error = await Assert.ThrowsAsync<TranslationIncompleteException>(() => full.RunAsync(Video, force: forcedPipeline, ct: Ct));
        Assert.Equal(2, error.UnfinishedBatches);
        Assert.Equal(2, error.CompletedBatches.Length);
        Assert.Equal(3, requests.Count);
        Assert.All(await store.ReadCuesAsync(project, Ct), c => Assert.Null(c.Translation));
        if (forcedPipeline)
            Assert.Equal(StageName.Export, await stages.PrepareAsync(run with { Correlation = "retry" }, Ct));
        var resumed = await full.RunAsync(Video, ct: Ct);
        Assert.Equal([true, true, false, false], resumed.Batches.Select(b => b.Cached));
        Assert.Equal(5, requests.Count);
        Assert.Equal(requests[2].System, requests[3].System);
        Assert.Equal(Encoding.UTF8.GetBytes(requests[2].User), Encoding.UTF8.GetBytes(requests[3].User));
        Assert.All(resumed.Cues, c => Assert.Equal($"译文{c.Id}", c.Translation));

        string? fullHash = (await Manifest()).Stages[StageName.Translate].InputHash;
        var realtime = new ProjectTranslation(store, settings, new LlmSplitterTests.Fake(Answer));
        Assert.True((await realtime.RunAsync(Video, budget: new(0), ct: Ct)).Skipped);
        Assert.False((await realtime.RunAsync(Video, force: true, ct: Ct)).Skipped);
        Assert.Equal(fullHash, (await Manifest()).Stages[StageName.Translate].InputHash);
        Assert.True((await full.RunAsync(Video, budget: new(0), ct: Ct)).Skipped);
        Assert.Equal(5, requests.Count);
    }

    [Fact]
    public async Task FullContextCacheRejectsChangesToRenderedHistorySystemAndEndpoint()
    {
        var cache = new TranslationBatchCache(directory.FullName, []);
        var fake = new LlmSplitterTests.Fake(r => JsonSerializer.Serialize(new TranslationAnswer(
            FullRequest(r).Batch.Items.Select(i => new TranslationItem(i.Id, $"新译{i.Id}")).ToArray()), TranslationText.Json.TranslationAnswer));
        var original = await WriteCues(82);
        var route = new LlmRoute(LlmProvider.OpenAiCompatible, "model") { Endpoint = "http://localhost:1234/v1" };
        async Task CheckCache(string system, LlmRoute endpoint, bool[] expectedHits)
        {
            var working = original.Select(c => c with { }).ToArray();
            var translator = new Translator(fake, endpoint, system, new(), true, null) { FullContext = new(working) };
            var result = await translator.TranslateSegmentAsync(working, 0, working.Length, cache, false, "cache", Ct);
            Assert.Equal(expectedHits, result.Batches.Select(b => b.Cached));
        }
        await CheckCache("系统", route, [false, false, false]);
        await CheckCache("系统", route, [true, true, true]);
        // 同一份后续 items，前文采纳了另一版有效译文，必须重发。
        var first = await AtomicJson.ReadAsync(cache.PathFor(0), TranslationText.Json.CachedTranslation, Ct);
        first.Lines[0] = first.Lines[0] with { Translation = "另一版" };
        await AtomicJson.WriteAsync(cache.PathFor(0), first, TranslationText.Json.CachedTranslation, Ct);
        await CheckCache("系统", route, [true, false, false]);
        Assert.Contains("另一版", FullRequest(fake.Requests[^1]).Prefix);
        await CheckCache("新系统", route, [false, false, false]);
        await CheckCache("新系统", route with { Endpoint = "http://localhost:5678/v1" }, [false, false, false]);
    }
}
