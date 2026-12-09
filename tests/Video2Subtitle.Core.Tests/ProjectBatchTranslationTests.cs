using System.Net;
using System.Text.Json.Nodes;
using Video2Subtitle.Core.Audio;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Segmentation;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed partial class ProjectTranslationTests
{
    private AppSettings BatchSettings => settings with
    {
        Vertex = settings.Vertex with { BatchBucket = "gs://test-bucket/字幕 项目", BatchPollSeconds = 1 }
    };

    private ProjectTranslation BatchService(HttpClient http, AppSettings? config = null) =>
        new(store, config ?? BatchSettings) { BatchHttp = VertexBatchTests.Cloud(http), BatchDelay = (_, _) => Task.CompletedTask };

    [Fact]
    public async Task NoWaitResumesMatchesEchoesAndRepairsOnlyMissingIdsInOneJob()
    {
        var cues = await WriteCues(108);
        foreach (int id in new[] { 2, 99 })
        {
            cues[id - 1].Flags = CueFlags.Edited;
            cues[id - 1].Translation = id == 2 ? "人工保留，原样。" : "";
        }
        foreach (var c in cues.Where(c => !c.Flags.HasFlag(CueFlags.Edited))) c.Translation = "旧机译";
        await store.WriteCuesAsync(project, cues, Ct);
        await store.WriteBibleAsync(project, Bible, Ct);
        byte[] original = await File.ReadAllBytesAsync(Paths.Cues, Ct);
        var handler = new BatchHandler { Output = (round, i, req) =>
        {
            var ids = BatchHandler.Payload(req).Items.Select(x => x.Id).ToArray();
            var items = new JsonArray();
            foreach (int id in ids)
            {
                if (id == 4) continue;
                JsonObject Item() => new() { ["id"] = id, ["zh"] = round == 1 && id == 5 ? " " : $"翻译{id}。",
                    ["src_fix"] = id switch { 1 => JsonValue.Create("<tag/>"), 7 => JsonValue.Create(42), _ => null } };
                items.Add(Item());
                if (round == 1 && id == 6) items.Add(Item());
            }
            if (round == 1 && i == 2) return new JsonObject { ["request"] = req.DeepClone(), ["status"] = "429 exhausted" };
            var row = BatchHandler.Prediction(req, items, round == 1 ? i switch { 3 => "MAX_TOKENS", 4 => "SAFETY", _ => "STOP" } : "STOP");
            if (i == 0) row["request"] = new JsonObject { ["labels"] = req["labels"]!.DeepClone() };
            if (i == 1) row["request"] = new JsonObject(req.Reverse().Where(p => p.Key != "labels")
                .Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone())));
            return row;
        } };
        handler.Objects["其他项目/不删除"] = "保留";
        using var http = new HttpClient(handler);
        var submitted = await BatchService(http).RunBatchAsync(Video, noWait: true, budget: new(5), ct: Ct);
        Assert.Null(submitted.Cues);
        var first = Assert.Single(handler.Jobs);
        Assert.Equal(0, first.Polls);
        Assert.Equal("publishers/google/models/gemini-4-argon", (string?)first.Body["model"]);
        Assert.Equal("jsonl", (string?)first.Body["inputConfig"]!["instancesFormat"]);
        Assert.Equal("jsonl", (string?)first.Body["outputConfig"]!["predictionsFormat"]);
        Assert.Equal(8, first.Input.Length);
        Assert.Equal(original, await File.ReadAllBytesAsync(Paths.Cues, Ct));
        Assert.Equal(StageStatus.Running, (await Manifest()).Stages[StageName.Translate].Status);
        foreach (var request in first.Input)
        {
            var payload = BatchHandler.Payload(request);
            Assert.Equal([2, 99], payload.Edited.Select(l => l.Id));
            Assert.DoesNotContain(payload.Items, l => l.Id is 2 or 99);
            Assert.Contains("小七", (string?)request["systemInstruction"]!["parts"]![0]!["text"]);
            var config = request["generationConfig"]!;
            Assert.Equal("application/json", (string?)config["responseMimeType"]);
            Assert.True(JsonNode.DeepEquals(LlmSchema.TranslationItems.ToVertex(), config["responseSchema"]));
            Assert.Equal(32768, (int)config["maxOutputTokens"]!);
            Assert.Equal("MEDIUM", (string?)config["thinkingConfig"]!["thinkingLevel"]);
            var raw = JsonNode.Parse((string)request["contents"]![0]!["parts"]![0]!["text"]!)!;
            Assert.All(raw["previous"]!.AsArray().Concat(raw["following"]!.AsArray()), line => Assert.False(line!.AsObject().ContainsKey("zh")));
            Assert.DoesNotContain("旧机译", raw.ToJsonString());
        }
        Assert.Equal(Enumerable.Range(20, 6), BatchHandler.Payload(first.Input[1]).Previous.Select(l => l.Id));
        Assert.Equal([26, 27], BatchHandler.Payload(first.Input[0]).Following.Select(l => l.Id));
        List<string> messages = [];
        using var output = new StringWriter();
        var logProgress = new PipelineCommands.ConsoleStages(output);
        var done = await BatchService(http).RunBatchAsync(Video, progress: messages.Add, ct: Ct, logProgress: logProgress);
        Assert.Contains(messages, s => s.Contains("JOB_STATE_RUNNING") && s.Contains("已等待"));
        Assert.Contains(messages, s => s.Contains("JOB_STATE_SUCCEEDED"));
        Assert.Equal(2, handler.Jobs.Count);
        var summaries = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Collection(summaries,
            line => Assert.StartsWith($"批量翻译第 1 轮共 {first.Input.Length} 次请求", line),
            line => Assert.StartsWith($"批量翻译第 2 轮共 {handler.Jobs[1].Input.Length} 次请求", line));
        var repairIds = handler.Jobs[1].Input.SelectMany(r => BatchHandler.Payload(r).Items.Select(l => l.Id)).Order();
        var expected = first.Input[2..5].SelectMany(r => BatchHandler.Payload(r).Items.Select(l => l.Id)).Concat([4,5,6]).Order();
        Assert.Equal(expected, repairIds);
        Assert.Equal(2, done.DiscardedSourceFixes);
        Assert.Null(done.Cues![0].SourceFix);
        Assert.Equal("人工保留，原样。", done.Cues[1].Translation);
        Assert.Equal("", done.Cues[98].Translation);
        Assert.Equal(done.Cues[3].Source, done.Cues[3].Translation);
        Assert.Equal([4], done.Cues.Where(c => c.Flags.HasFlag(CueFlags.NeedsReview)).Select(c => c.Id));
        Assert.Equal("翻译26", done.Cues[25].Translation);
        Assert.Equal(StageStatus.Done, (await Manifest()).Stages[StageName.Translate].Status);
        Assert.Equal("其他项目/不删除", Assert.Single(handler.Objects).Key);
        Assert.Equal(4, Directory.GetFiles(Paths.DirectoryPath, "output-*.jsonl", SearchOption.AllDirectories).Length);
        var logs = (await File.ReadAllLinesAsync(Paths.Llm, Ct)).Select(s => JsonNode.Parse(s)!).ToArray();
        Assert.Equal(handler.Jobs.Sum(j => j.Input.Length), logs.Length);
        decimal price = settings.LlmPricing[settings.Translate.Model].EstimateBatch(new(100, 8, 2, 20));
        Assert.All(logs, row =>
        {
            Assert.Equal("batch", (string?)row["mode"]);
            Assert.Equal("global", (string?)row["location"]);
            Assert.Contains(handler.Jobs, j => j.Name == (string?)row["jobName"]);
            Assert.Equal((string?)row["result"] == "失败行" ? 0m : price, (decimal?)row["cost"]);
        });
        Assert.True((await BatchService(http).RunBatchAsync(Video, ct: Ct, logProgress: logProgress)).Skipped);
        Assert.Equal(2, output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Equal(2, handler.Jobs.Count);
    }

    [Fact]
    public async Task CurrentBudgetRejectsBeforeUploadAndCountsPriorSpendForRepair()
    {
        await WriteCues(4);
        await store.WriteBibleAsync(project, Bible, Ct);
        var handler = new BatchHandler { Output = (round, i, req) =>
        {
            var row = BatchHandler.Success(round, i, req);
            if (round == 1)
            {
                row["response"]!["candidates"]![0]!["finishReason"] = "MAX_TOKENS";
                row["response"]!["usageMetadata"]!["thoughtsTokenCount"] = 100_000;
            }
            return row;
        } };
        using var http = new HttpClient(handler);
        await Assert.ThrowsAsync<LlmBudgetException>(() => BatchService(http).RunBatchAsync(Video, budget: new(.001m), ct: Ct));
        Assert.Empty(handler.Sent);
        await BatchService(http).RunBatchAsync(Video, noWait: true, budget: new(1), ct: Ct);
        await Assert.ThrowsAsync<LlmBudgetException>(() => BatchService(http, BatchSettings with { MaxCostPerRun = 1 }).RunBatchAsync(Video, ct: Ct));
        Assert.Single(handler.Jobs);
        var resumed = await BatchService(http).RunBatchAsync(Video, budget: new(8), ct: Ct);
        Assert.NotNull(resumed.Cues);
        Assert.Equal(2, handler.Jobs.Count);
        Assert.Equal(8, (await File.ReadAllLinesAsync(Paths.Llm, Ct)).Length);
    }

    [Fact]
    public async Task ZeroBudgetCollectsFirstRoundAndUnlimitedResumeSubmitsOnlyMissingIds()
    {
        await BatchFixtureAsync();
        var handler = new BatchHandler { Output = (round, index, request) =>
            round == 1 && BatchHandler.Payload(request).Items[0].Id == 3
                ? BatchHandler.Prediction(request, [], "MAX_TOKENS") : BatchHandler.Success(round, index, request) };
        using var http = new HttpClient(handler);
        var service = BatchService(http);
        var first = await service.RunBatchAsync(Video, noWait: true, budget: new(2), ct: Ct);
        Assert.NotNull(first.Job);
        await Assert.ThrowsAsync<LlmBudgetException>(() => service.RunBatchAsync(Video, budget: LlmCostBudget.FromLimits(0, 0), ct: Ct));
        Assert.Single(handler.Jobs);
        string receipt = Journal();
        var saved = JsonNode.Parse(await File.ReadAllTextAsync(receipt, Ct))!.AsObject();
        Assert.True((bool)saved["rounds"]![0]!["collected"]!);
        Assert.Null(saved["rounds"]![1]!["job"]);
        Assert.False(saved.ContainsKey("limit"));
        // 模拟上一版落盘的零上限，同一份收据继续收尾。
        saved["limit"] = 0;
        await File.WriteAllTextAsync(receipt, saved.ToJsonString(), Ct);
        var result = await BatchService(http).RunBatchAsync(Video, ct: Ct);
        Assert.Equal(2, handler.Jobs.Count);
        Assert.Equal(first.Job.Name, handler.Jobs[0].Name);
        Assert.Equal(3, Assert.Single(BatchHandler.Payload(Assert.Single(handler.Jobs[1].Input)).Items).Id);
        Assert.All(result.Cues!, cue => Assert.Equal($"翻译{cue.Id}", cue.Translation));
        Assert.False(JsonNode.Parse(await File.ReadAllTextAsync(receipt, Ct))!.AsObject().ContainsKey("limit"));
        Assert.True((await BatchService(http).RunBatchAsync(Video, ct: Ct)).Skipped);
        Assert.Equal(2, handler.Jobs.Count);
    }

    [Fact]
    public async Task ResumedUpstreamSpendBlocksRepairAndIsCountedOncePerRun()
    {
        await WriteCues(2);
        await store.WriteBibleAsync(project, Bible, Ct);
        var handler = new BatchHandler { Output = (round, i, req) =>
        {
            var row = BatchHandler.Success(round, i, req);
            if (round == 1) row["response"]!["candidates"]![0]!["finishReason"] = "MAX_TOKENS";
            return row;
        } };
        using var http = new HttpClient(handler);
        var service = BatchService(http);
        var first = new LlmCostBudget(2);
        first.Settle(0, .1m);
        await service.RunBatchAsync(Video, true, budget: first, correlationPrefix: "first", ct: Ct);
        string receipt = Assert.Single(Directory.GetFiles(Path.Combine(Paths.DirectoryPath, "batch", "v2"), "translate-*.json"));
        var legacy = JsonNode.Parse(await File.ReadAllTextAsync(receipt, Ct))!.AsObject();
        Assert.True(legacy.Remove("upstreamSpendByRun"));
        await File.WriteAllTextAsync(receipt, legacy.ToJsonString(), Ct);
        var resumed = new LlmCostBudget(1);
        resumed.Settle(0, .9999m);
        await Assert.ThrowsAsync<LlmBudgetException>(() => service.RunBatchAsync(Video, budget: resumed, correlationPrefix: "resume", ct: Ct));
        Assert.Single(handler.Jobs);
        var retry = new LlmCostBudget(1.8m);
        retry.Settle(0, .9999m);
        retry.RecordBatchCosts(.8m, 0);
        Assert.NotNull((await service.RunBatchAsync(Video, budget: retry, correlationPrefix: "resume", ct: Ct)).Cues);
        Assert.Equal(2, handler.Jobs.Count);
        var saved = JsonNode.Parse(await File.ReadAllTextAsync(receipt, Ct))!;
        Assert.Equal(1.0999m, (decimal)saved["analysisCost"]!);
        Assert.Equal(.9999m, (decimal)saved["upstreamSpendByRun"]!["resume"]!);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task ForcedPipelineRetainsPaidTranslationAcrossExportFailureOrCancellation(bool batch, bool cancelAfterTranslate)
    {
        await WriteCues(2);
        await store.WriteBibleAsync(project, Bible, Ct);
        var config = BatchSettings;
        string audio = ProjectExtraction.InputHash(project, project.Options.AudioIndex);
        string vadHash = ProjectTranscription.VadHash(audio, new());
        var vad = new VadResult(0, SileroVad.FrameMs, [], []);
        await File.WriteAllBytesAsync(Paths.Audio, [1], Ct);
        await AtomicJson.WriteAsync(Paths.Vad, vad, SttJsonContext.Default.VadResult, Ct);
        await store.WriteTokensAsync(project, [], Ct);
        var split = ProjectSegmentation.Inputs([], vad, config.Anime, LlmSplitter.LoadPrompt(SplitFormat.Ids),
            project.Options.Split, SplitFormat.Ids, [], project.Media);
        foreach (var (stage, hash) in new[] { (StageName.Extract, audio), (StageName.Vad, vadHash),
            (StageName.Transcribe, ProjectTranscription.SttInputs(project, config, vadHash, new()).Hash),
            (StageName.Segment, ProjectSegmentation.InputHash(split)) })
            project.Stages[stage] = new(StageStatus.Done, DateTimeOffset.UtcNow, hash);
        await store.SaveAsync(project, Ct);
        var fake = new LlmSplitterTests.Fake(Answer);
        var cloud = new BatchHandler();
        using var http = new HttpClient(cloud);
        var options = new PipelineOptions(FromStage: StageName.Translate, Batch: batch, NoWait: batch);
        string output = Path.ChangeExtension(Video, ".ass");
        if (!cancelAfterTranslate) await File.WriteAllTextAsync(output, "手工文件", Ct);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        Task<PipelineResult> Run(CancellationToken token, IProgress<PipelineProgress>? progress = null)
        {
            var translation = new ProjectTranslation(store, config, fake)
                { BatchHttp = VertexBatchTests.Cloud(http), BatchDelay = (_, _) => Task.CompletedTask };
            var stages = new ProjectStages(store, config) { TranslationService = translation };
            return new PipelineRunner(config, new AnalyzedProject(stages)).RunAsync(Video, options, progress, token);
        }
        if (batch)
            Assert.Equal(PipelineOutcome.WaitingForCloud, (await Run(Ct)).Outcome);
        if (cancelAfterTranslate)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(cancel.Token, new CancelAfterTranslation(cancel)));
        else
        {
            var result = await Run(Ct);
            for (int poll = 0; result.Outcome == PipelineOutcome.WaitingForCloud && poll < 3; poll++) result = await Run(Ct);
            Assert.Equal(PipelineOutcome.Failed, result.Outcome);
            Assert.Contains("--overwrite", result.Error);
            File.Move(output, Path.Combine(directory.FullName, "保留.ass"));
        }
        int paid = batch ? cloud.Jobs.Count : fake.Requests.Count;
        if (batch) Assert.Equal(1, paid);
        else Assert.True(paid > 0);
        Assert.Equal(StageName.Export, (await Manifest()).ForcedRun?.NextStage);
        if (cancelAfterTranslate)
        {
            var original = await store.ReadCuesAsync(project, Ct);
            var edited = original.Select(c => c with { Translation = "另一个版本" }).ToArray();
            await store.WriteCuesAsync(project, edited, Ct);
            var conflict = await Run(Ct);
            Assert.Equal(PipelineOutcome.Failed, conflict.Outcome);
            Assert.Contains("字幕已变化", conflict.Error);
            Assert.False(File.Exists(output));
            await store.WriteCuesAsync(project, original, Ct);
        }
        Assert.Equal(PipelineOutcome.Completed, (await Run(Ct)).Outcome);
        Assert.Equal(paid, batch ? cloud.Jobs.Count : fake.Requests.Count);
        Assert.Null((await Manifest()).ForcedRun);
        Assert.True(File.Exists(output));
    }

    // 夹具从已分析的项目起步。检查点、翻译、文件写入均走真实项目服务。
    private sealed class AnalyzedProject(ProjectStages stages) : IPipelineStages
    {
        public IDisposable? LockRun(string video) => stages.LockRun(video);
        public Task<StageName[]> ApplicableStagesAsync(PipelineRun run, CancellationToken ct) => stages.ApplicableStagesAsync(run, ct);
        public Task<StageName?> PrepareAsync(PipelineRun run, CancellationToken ct) => stages.PrepareAsync(run, ct);
        public Task SaveCheckpointAsync(PipelineRun run, StageName? next, bool starting, CancellationToken ct) =>
            stages.SaveCheckpointAsync(run, next, starting, ct);
        public Task<StageOutcome> ExecuteAsync(StageName stage, PipelineRun run, bool force, StageReporter report, CancellationToken ct) =>
            stage < StageName.Translate ? Task.FromResult(new StageOutcome(Skipped: true)) : stages.ExecuteAsync(stage, run, force, report, ct);
    }

    private sealed class CancelAfterTranslation(CancellationTokenSource cancel) : IProgress<PipelineProgress>
    {
        public void Report(PipelineProgress value)
        {
            if (value.Stage == StageName.Translate && value.Event == PipelineEvent.Ended) cancel.Cancel();
        }
    }

    [Theory]
    [InlineData("JOB_STATE_FAILED")]
    [InlineData("JOB_STATE_CANCELLED")]
    public async Task TerminalFailurePreservesCuesAndDoesNotAutoSubmit(string state)
    {
        await WriteCues(4);
        await store.WriteBibleAsync(project, Bible, Ct);
        byte[] before = await File.ReadAllBytesAsync(Paths.Cues, Ct);
        var handler = new BatchHandler { FinalState = state };
        using var http = new HttpClient(handler);
        var service = BatchService(http);
        await service.RunBatchAsync(Video, noWait: true, ct: Ct);
        if (state == "JOB_STATE_CANCELLED")
        {
            var status = await service.ManageBatchAsync(Video, cancel: true, ct: Ct);
            Assert.Equal(state, Assert.Single(status).State);
        }
        var error = await Record.ExceptionAsync(() => service.RunBatchAsync(Video, ct: Ct));
        Assert.Contains(state, error!.Message);
        Assert.Single(handler.Jobs);
        Assert.Empty(handler.Objects);
        Assert.Equal(before, await File.ReadAllBytesAsync(Paths.Cues, Ct));
        Assert.Equal(StageStatus.Failed, (await Manifest()).Stages[StageName.Translate].Status);
    }

    [Fact]
    public async Task ForcePreservesRunningJobAndReplacesConfirmedFailure()
    {
        await WriteCues(4);
        await store.WriteBibleAsync(project, Bible, Ct);
        var handler = new BatchHandler { FinalState = "JOB_STATE_FAILED" };
        using var http = new HttpClient(handler);
        var service = BatchService(http);
        await service.RunBatchAsync(Video, noWait: true, ct: Ct);
        var pending = await service.RunBatchAsync(Video, noWait: true, force: true, ct: Ct);
        Assert.Equal("JOB_STATE_RUNNING", pending.Job?.State);
        Assert.Single(handler.Jobs);
        Assert.Equal("JOB_STATE_FAILED", Assert.Single(await service.ManageBatchAsync(Video, ct: Ct)).State);
        handler.FinalState = "JOB_STATE_SUCCEEDED";
        Assert.NotNull((await service.RunBatchAsync(Video, force: true, ct: Ct)).Cues);
        Assert.Equal(2, handler.Jobs.Count);
        Assert.Empty(handler.Objects);
    }

    [Fact]
    public async Task FailedJobArchivesAndBillsAlreadyExportedRows()
    {
        await WriteCues(4);
        await store.WriteBibleAsync(project, Bible, Ct);
        var handler = new BatchHandler { FinalState = "JOB_STATE_FAILED" };
        using var http = new HttpClient(handler);
        var service = BatchService(http);
        await service.RunBatchAsync(Video, noWait: true, ct: Ct);
        var job = Assert.Single(handler.Jobs);
        var prefix = GcsPath.Parse(job.Directory);
        job.Reported = 1;
        handler.Put(prefix.Child("predictions.jsonl").Name, BatchHandler.Success(1, 0, job.Input[0]).ToJsonString() + "\n");
        var error = await Record.ExceptionAsync(() => service.RunBatchAsync(Video, ct: Ct));
        Assert.Contains("JOB_STATE_FAILED", error!.Message);
        Assert.Single(Directory.GetFiles(Paths.DirectoryPath, "output-*.jsonl", SearchOption.AllDirectories));
        var log = JsonNode.Parse(Assert.Single(await File.ReadAllLinesAsync(Paths.Llm, Ct)))!;
        Assert.True((decimal?)log["cost"] > 0);
        Assert.Equal(job.Name, (string?)log["jobName"]);
        Assert.Empty(handler.Objects);
        Assert.All(await store.ReadCuesAsync(project, Ct), c => Assert.Null(c.Translation));
    }

    [Fact]
    public async Task LostCreateResponseReattachesAndCleanupRetryDoesNotDoubleBill()
    {
        await WriteCues(4);
        await store.WriteBibleAsync(project, Bible, Ct);
        var handler = new BatchHandler { LoseCreateResponse = true, FailOneDelete = true };
        using var http = new HttpClient(handler);
        await Assert.ThrowsAsync<HttpRequestException>(() => BatchService(http).RunBatchAsync(Video, ct: Ct));
        string journal = Journal();
        byte[] beforeAccounting = await File.ReadAllBytesAsync(journal, Ct);
        await Assert.ThrowsAsync<HttpRequestException>(() => BatchService(http).RunBatchAsync(Video, ct: Ct));
        Assert.NotEmpty(Directory.GetFiles(Paths.DirectoryPath, "output-*.jsonl", SearchOption.AllDirectories));
        // 模拟费用日志已经写入，而进程在确认收集进度前中断。
        await File.WriteAllBytesAsync(journal, beforeAccounting, Ct);
        var success = await BatchService(http).RunBatchAsync(Video, ct: Ct);
        Assert.NotNull(success.Cues);
        Assert.Single(handler.Jobs);
        Assert.Empty(handler.Objects);
        Assert.Equal(4, (await File.ReadAllLinesAsync(Paths.Llm, Ct)).Length);
    }

    [Fact]
    public async Task SwitchingModesReusesCompletedCuesAndForceStillSubmits()
    {
        await WriteCues(4);
        await store.WriteBibleAsync(project, Bible, Ct);
        var realtime = new BudgetModelHandler();
        using var syncHttp = new HttpClient(realtime);
        var sync = new ProjectTranslation(store, ArgonSettings, BudgetClient(syncHttp));
        Assert.Equal("译文1", (await sync.RunAsync(Video, ct: Ct)).Cues[0].Translation);
        var handler = new BatchHandler();
        using var http = new HttpClient(handler);
        var batch = BatchService(http);
        Assert.Equal("译文1", (await batch.RunBatchAsync(Video, ct: Ct)).Cues![0].Translation);
        Assert.Empty(handler.Sent);
        Assert.Equal("翻译1", (await batch.RunBatchAsync(Video, force: true, ct: Ct)).Cues![0].Translation);
        Assert.Equal("翻译1", (await sync.RunAsync(Video, ct: Ct)).Cues[0].Translation);
        Assert.Equal(4, realtime.TranslateCalls);
        Assert.Single(handler.Jobs);
    }

    [Fact]
    public async Task FixingCreatePermissionRetriesWithoutUploadingAgain()
    {
        await WriteCues(4);
        await store.WriteBibleAsync(project, Bible, Ct);
        var handler = new BatchHandler { DenyOneCreate = true };
        using var http = new HttpClient(handler);
        var denied = await Assert.ThrowsAsync<HttpRequestException>(() => BatchService(http).RunBatchAsync(Video, ct: Ct));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Contains("aiplatform.batchPredictionJobs.create", denied.Message);
        Assert.Empty(handler.Jobs);
        Assert.NotNull((await BatchService(http).RunBatchAsync(Video, ct: Ct)).Cues);
        Assert.Single(handler.Sent, s => s.Method == "POST" && s.Url.Contains("/upload/"));
        Assert.Single(handler.Jobs);
    }

    [Fact]
    public async Task MissingBucketAndUnsupportedProviderAreRejectedLocally()
    {
        var handler = new BatchHandler();
        using var http = new HttpClient(handler);
        var missing = await Assert.ThrowsAsync<ArgumentException>(() => BatchService(http, settings).RunBatchAsync(Video, ct: Ct));
        Assert.Contains("vertex.batchBucket", missing.Message);
        var unsupported = await Assert.ThrowsAsync<ArgumentException>(() => BatchService(http)
            .RunBatchAsync(Video, routeOverride: new(LlmProvider.OpenRouter, "test"), ct: Ct));
        Assert.Contains("Vertex", unsupported.Message);
        Assert.Empty(handler.Sent);
    }

    [Fact]
    public async Task StatusReportsSucceededWithoutCollectingOrChangingCues()
    {
        await WriteCues(4);
        await store.WriteBibleAsync(project, Bible, Ct);
        byte[] before = await File.ReadAllBytesAsync(Paths.Cues, Ct);
        var handler = new BatchHandler { PollsBeforeFinish = 1 };
        using var http = new HttpClient(handler);
        var service = BatchService(http);
        await service.RunBatchAsync(Video, noWait: true, ct: Ct);
        Assert.Equal("JOB_STATE_SUCCEEDED", Assert.Single(await service.ManageBatchAsync(Video, ct: Ct)).State);
        Assert.NotEmpty(handler.Objects);
        Assert.DoesNotContain(handler.Sent, s => s.Method == "DELETE");
        Assert.Equal(before, await File.ReadAllBytesAsync(Paths.Cues, Ct));
        Assert.NotNull((await service.RunBatchAsync(Video, ct: Ct)).Cues);
        Assert.Empty(handler.Objects);
    }

    [Fact]
    public async Task LocalPollingCancellationLeavesCloudJobCollectable()
    {
        await WriteCues(4);
        await store.WriteBibleAsync(project, Bible, Ct);
        var handler = new BatchHandler { PollsBeforeFinish = 2 };
        using var http = new HttpClient(handler);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var waiter = new ProjectTranslation(store, BatchSettings)
        {
            BatchHttp = VertexBatchTests.Cloud(http),
            BatchDelay = (_, token) => { stop.Cancel(); return Task.FromCanceled(token); }
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter.RunBatchAsync(Video, ct: stop.Token));
        Assert.True(Workspace.ProjectOverview.BatchPending(await Manifest()));
        Assert.Single(handler.Jobs);
        var resumed = await BatchService(http).RunBatchAsync(Video, ct: Ct);
        Assert.NotNull(resumed.Cues);
        Assert.Single(handler.Jobs);
        Assert.DoesNotContain(handler.Sent, r => r.Url.Contains(":cancel"));
    }

    [Fact]
    public async Task WaitingReleasesProjectLockForAnotherCancelCommand()
    {
        await WriteCues(4);
        await store.WriteBibleAsync(project, Bible, Ct);
        var handler = new BatchHandler { PollsBeforeFinish = 100 };
        using var http = new HttpClient(handler);
        int waits = 0;
        var waiter = new ProjectTranslation(store, BatchSettings)
        {
            BatchHttp = VertexBatchTests.Cloud(http), BatchDelay = async (_, token) =>
            {
                Assert.Equal(1, ++waits);
                await BatchService(http).ManageBatchAsync(Video, true, ct: token);
            }
        };
        var error = await Record.ExceptionAsync(() => waiter.RunBatchAsync(Video, ct: Ct));
        Assert.Contains("JOB_STATE_CANCELLED", error!.Message);
        Assert.Equal(1, waits);
        Assert.Single(handler.Jobs);
    }

    [Fact]
    public async Task ChangedInputsBlockSubmissionUntilOldJobIsCancelled()
    {
        var cues = await WriteCues(4);
        await store.WriteBibleAsync(project, Bible, Ct);
        var handler = new BatchHandler { PollsBeforeFinish = 30 };
        using var http = new HttpClient(handler);
        var service = BatchService(http);
        var prior = await service.RunBatchAsync(Video, noWait: true, ct: Ct);
        cues[0].Source += "改";
        await store.WriteCuesAsync(project, cues, Ct);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.RunBatchAsync(Video, noWait: true, ct: Ct));
        Assert.Contains("不会新建", error.Message);
        Assert.Single(handler.Jobs);
        Assert.Single(await service.ManageBatchAsync(Video, ct: Ct));
        Assert.Equal("JOB_STATE_CANCELLED", Assert.Single(await service.ManageBatchAsync(Video, true, prior.Job!.Name, ct: Ct)).State);
        var current = await service.RunBatchAsync(Video, noWait: true, ct: Ct);
        Assert.NotEqual(prior.Job.Name, current.Job!.Name);
        Assert.Equal(StageStatus.Running, (await Manifest()).Stages[StageName.Translate].Status);
    }
}
