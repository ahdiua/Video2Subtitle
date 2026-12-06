using System.Net;
using System.Text.Json.Nodes;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Projects;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed partial class ProjectTranslationTests
{
    [Theory]
    [InlineData("payload")]
    [InlineData("label")]
    public async Task ForeignOutputCannotClaimLocalRequest(string wrong)
    {
        await BatchFixtureAsync();
        var h = new BatchHandler { Output = (round, i, req) =>
        {
            var row = BatchHandler.Success(round, i, req);
            if (i == 0 && wrong == "payload") row["request"]!["contents"]![0]!["parts"]![0]!["text"] = """{"items":[{"id":99}]}""";
            if (i == 0 && wrong == "label") row["request"]!["labels"]!["v2s_key"] = "another-run";
            return row;
        } };
        using var http = new HttpClient(h);
        var error = await Record.ExceptionAsync(() => BatchService(http).RunBatchAsync(Video, ct: Ct));
        Assert.Contains("载荷", error?.Message ?? "");
        Assert.Single(h.Jobs);
        Assert.DoesNotContain(h.Sent, s => s.Method == "DELETE");
        var state = JsonNode.Parse(await File.ReadAllTextAsync(Journal(), Ct))!;
        string run = (string)state["runId"]!;
        Assert.All(h.Jobs[0].Input, r => Assert.Contains(run[..8], (string?)r["labels"]!["v2s_key"]));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("missing-shard")]
    [InlineData("regression")]
    [InlineData("never")]
    public async Task FailedPollCannotEraseEarlierEvidence(string scenario)
    {
        await BatchFixtureAsync();
        var h = new BatchHandler { FinalState = "JOB_STATE_FAILED", PollsBeforeFinish = 2 };
        h.ChangeStatus = (j, json) =>
        {
            if (scenario == "never") json.Remove("completionStats");
            else if (j.State == "JOB_STATE_RUNNING") json["completionStats"]!["successfulCount"] = j.Polls;
            else if (scenario == "missing") json.Remove("completionStats");
            if (j.State == "JOB_STATE_FAILED") json.Remove("outputInfo");
        };
        using var http = new HttpClient(h);
        var svc = BatchService(http);
        await svc.RunBatchAsync(Video, noWait: true, ct: Ct);
        await svc.ManageBatchAsync(Video, ct: Ct);
        var j = h.Jobs.Single();
        if (scenario != "never") h.Put(GcsPath.Parse(j.Directory).Child("predictions.jsonl").Name,
            BatchHandler.Success(1, 0, j.Input[0]).ToJsonString());
        var error = await Record.ExceptionAsync(() => BatchService(http).RunBatchAsync(Video, ct: Ct));
        if (scenario == "missing")
        {
            Assert.Contains("JOB_STATE_FAILED", error?.Message ?? "");
            Assert.True(File.Exists(Paths.Llm));
            Assert.Single(await File.ReadAllLinesAsync(Paths.Llm, Ct));
        }
        else
        {
            Assert.Contains("统计", error?.Message ?? "");
            Assert.DoesNotContain(h.Sent, s => s.Method == "DELETE");
            Assert.False((bool)JsonNode.Parse(await File.ReadAllTextAsync(Journal(), Ct))!["rounds"]![0]!["collected"]!);
            if (scenario == "regression")
            {
                h.ChangeStatus = (_, json) => json.Remove("completionStats");
                var stillPaused = await Record.ExceptionAsync(() => BatchService(http).RunBatchAsync(Video, ct: Ct));
                Assert.Contains("统计", stillPaused?.Message ?? "");
                Assert.DoesNotContain(h.Sent, s => s.Method == "DELETE");
                h.ChangeStatus = (_, json) => json["completionStats"]!["successfulCount"] = 1;
                var recovered = await Record.ExceptionAsync(() => BatchService(http).RunBatchAsync(Video, ct: Ct));
                Assert.Contains("JOB_STATE_FAILED", recovered?.Message ?? "");
                Assert.Single(await File.ReadAllLinesAsync(Paths.Llm, Ct));
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InputRetriesNeverOverwriteOrSubmitAReplacement(bool uploadLost)
    {
        await BatchFixtureAsync();
        var h = new BatchHandler { LoseUploadResponse = uploadLost, DenyOneCreate = !uploadLost };
        using var http = new HttpClient(h);
        var svc = BatchService(http);
        await Assert.ThrowsAsync<HttpRequestException>(() => svc.RunBatchAsync(Video, noWait: true, ct: Ct));
        string input = h.Objects.Keys.Single();
        string replacement = h.Objects[input].Replace("32768", "32767", StringComparison.Ordinal);
        Assert.NotEqual(h.Objects[input], replacement);
        h.Put(input, replacement); // 长度不变，仍是合法 JSONL。
        int creates = h.Sent.Count(s => s.Method == "POST" && s.Url.EndsWith("batchPredictionJobs"));
        var error = await Record.ExceptionAsync(() => svc.RunBatchAsync(Video, noWait: true, ct: Ct));
        Assert.NotNull(error);
        Assert.Empty(h.Jobs);
        Assert.Equal(replacement, h.Objects[input]);
        Assert.Equal(creates, h.Sent.Count(s => s.Method == "POST" && s.Url.EndsWith("batchPredictionJobs")));
        Assert.All(h.Sent.Where(s => s.Url.Contains("/upload/")), s => Assert.Contains("ifGenerationMatch=0", s.Url));
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("partial")]
    [InlineData("missing")]
    [InlineData("uncommitted")]
    public async Task OnlyVerifiableCompletedLegacyReceiptsAreReusable(string condition)
    {
        await BatchFixtureAsync();
        var h = new BatchHandler();
        using var http = new HttpClient(h);
        var svc = BatchService(http);
        await svc.RunBatchAsync(Video, ct: Ct);
        string path = Journal();
        var state = JsonNode.Parse(await File.ReadAllTextAsync(path, Ct))!.AsObject();
        if (condition == "uncommitted") state["committed"] = false;
        if (condition == "partial") state["rounds"]![0]!["job"]!["state"] = "JOB_STATE_PARTIALLY_SUCCEEDED";
        if (condition is "complete" or "missing-shard")
            state["rounds"]![0]!["objects"] = new JsonArray("prediction/part-a.jsonl", "prediction/part-b.jsonl");
        string old = await InstallLegacyJournal(path, state);
        string input = Path.Combine(Path.ChangeExtension(old, null)!, "round-1", "input.jsonl");
        string newLabels = await File.ReadAllTextAsync(input, Ct);
        await File.WriteAllTextAsync(input, newLabels.Replace($"r1-{state["runId"]}-", "r1-", StringComparison.Ordinal), Ct);
        if (condition == "missing") File.Delete(Path.Combine(Path.ChangeExtension(old, null)!, "round-1", "input.jsonl"));
        if (condition is "complete" or "missing-shard")
        {
            var dir = Path.Combine(Path.ChangeExtension(old, null)!, "round-1");
            var shards = Directory.GetFiles(dir, "output-*.jsonl");
            File.Move(shards[0], Path.Combine(dir, "output-00000.jsonl"));
            if (condition == "complete") File.Move(shards[1], Path.Combine(dir, "output-00001.jsonl"));
            else File.Delete(shards[1]);
        }
        var bytes = await File.ReadAllBytesAsync(old, Ct);
        int sent = h.Sent.Count;
        if (condition == "complete")
        {
            var strict = BatchSettings with { Anime = BatchSettings.Anime with { CpsWarningThreshold = .5 } };
            var result = await BatchService(http, strict).RunBatchAsync(Video, ct: Ct);
            Assert.All(result.Cues!, c => Assert.True(c.Flags.HasFlag(CueFlags.TooFast)));
        }
        else
        {
            var error = await Record.ExceptionAsync(() => svc.RunBatchAsync(Video, ct: Ct));
            Assert.Contains("--force", error?.Message ?? "");
        }
        var resume = await Record.ExceptionAsync(() => svc.ResumeMissingBatchAsync(Video, ct: Ct));
        Assert.Contains("1e.3", resume?.Message ?? "");
        Assert.Equal(bytes, await File.ReadAllBytesAsync(old, Ct));
        Assert.Equal(sent, h.Sent.Count);
    }

    [Fact]
    public async Task ExplicitLegacyStatusAndCancelOnlyOperateOnNamedCloudJob()
    {
        await BatchFixtureAsync();
        var h = new BatchHandler { PollsBeforeFinish = 100, DenyList = true };
        using var http = new HttpClient(h);
        var service = BatchService(http);
        var pending = await service.RunBatchAsync(Video, noWait: true, ct: Ct);
        string journal = Journal();
        var old = await InstallLegacyJournal(journal, JsonNode.Parse(await File.ReadAllTextAsync(journal, Ct))!.AsObject());
        var before = await File.ReadAllBytesAsync(old, Ct);
        var manifest = await File.ReadAllBytesAsync(Paths.Manifest, Ct);
        var job = pending.Job!.Name;
        Assert.Empty(await service.ManageBatchAsync(Video, cancel: true, ct: Ct));
        Assert.Equal("JOB_STATE_RUNNING", Assert.Single(await service.ManageBatchAsync(Video, jobName: job, ct: Ct)).State);
        Assert.Equal("JOB_STATE_CANCELLED", Assert.Single(await service.ManageBatchAsync(Video, true, job, ct: Ct)).State);
        Assert.Equal(before, await File.ReadAllBytesAsync(old, Ct));
        Assert.Equal(manifest, await File.ReadAllBytesAsync(Paths.Manifest, Ct));
        Assert.DoesNotContain(h.Sent, s => s.Method == "DELETE" || s.Url.Contains("?filter="));
        Assert.Single(h.Jobs);
    }

    [Fact]
    public async Task TerminalMissingStatsAfterOnlyRunningZeroCannotClean()
    {
        await BatchFixtureAsync();
        var h = new BatchHandler { FinalState = "JOB_STATE_CANCELLED", ChangeStatus = (j, json) =>
        {
            if (j.State == "JOB_STATE_CANCELLED") json.Remove("completionStats");
        } };
        using var http = new HttpClient(h);
        var service = BatchService(http);
        var error = await Record.ExceptionAsync(() => service.RunBatchAsync(Video, ct: Ct));
        Assert.Contains("统计", error?.Message ?? "");
        Assert.DoesNotContain(h.Sent, s => s.Method == "DELETE");
        Assert.Single(h.Jobs);
    }

    [Fact]
    public async Task WrongSizeWithMatchingGenerationStopsBeforeCreate()
    {
        await BatchFixtureAsync();
        var h = new BatchHandler { MetadataSize = 1 };
        using var http = new HttpClient(h);
        var error = await Record.ExceptionAsync(() => BatchService(http).RunBatchAsync(Video, noWait: true, ct: Ct));
        Assert.Contains("大小", error?.Message ?? "");
        Assert.Empty(h.Jobs);
        Assert.DoesNotContain(h.Sent, s => s.Method == "POST" && s.Url.EndsWith("batchPredictionJobs"));
    }

    [Fact]
    public async Task EditedAfterRepairUploadIsExcludedBeforeCreate()
    {
        await BatchFixtureAsync();
        var h = new BatchHandler { Output = (round, i, req) => round == 1 && i < 2
            ? new JsonObject { ["request"] = req.DeepClone(), ["status"] = "失败" } : BatchHandler.Success(round, i, req) };
        h.Uploaded = async (name, ct) =>
        {
            if (!name.EndsWith("/r2/input.jsonl", StringComparison.Ordinal)) return;
            h.Uploaded = null;
            var disk = await store.ReadCuesAsync(project, ct);
            disk[0].Flags |= CueFlags.Edited;
            disk[0].Translation = "补充轮上传时保存";
            await store.WriteCuesAsync(project, disk, ct);
        };
        using var http = new HttpClient(h);
        var result = await BatchService(http).RunBatchAsync(Video, ct: Ct);
        Assert.Equal(2, h.Jobs.Count);
        Assert.Equal(2, Assert.Single(BatchHandler.Payload(Assert.Single(h.Jobs[1].Input)).Items).Id);
        Assert.Equal("补充轮上传时保存", result.Cues![0].Translation);
    }

    [Fact]
    public async Task EditingDuringCollectionExcludesCueFromPaidRepair()
    {
        await BatchFixtureAsync();
        var h = new BatchHandler { Output = (round, i, req) => round == 1 && i < 2
            ? new JsonObject { ["request"] = req.DeepClone(), ["status"] = "失败" } : BatchHandler.Success(round, i, req) };
        using var http = new HttpClient(h);
        h.Downloading = async token =>
        {
            h.Downloading = null;
            var disk = await store.ReadCuesAsync(project, token);
            disk[0].Flags |= CueFlags.Edited;
            disk[0].Translation = "人工已保存";
            disk[0].Source += "订正";
            disk[0].StartMs += 10;
            await store.WriteCuesAsync(project, disk, token);
        };
        var svc = BatchService(http);
        var done = await svc.RunBatchAsync(Video, ct: Ct);
        Assert.Equal(2, h.Jobs.Count);
        Assert.Equal(new[]{2}, h.Jobs[1].Input.SelectMany(r => BatchHandler.Payload(r).Items.Select(l => l.Id)));
        Assert.Equal("人工已保存", Assert.Single(BatchHandler.Payload(h.Jobs[1].Input[0]).Edited).Zh);
        Assert.Equal("人工已保存", done.Cues![0].Translation);
        Assert.True(done.Cues[0].Flags.HasFlag(CueFlags.Edited));
    }

    [Fact]
    public async Task AbandonedSecondRoundReplacementCannotStartAThirdPaidJob()
    {
        await BatchFixtureAsync();
        var h = new BatchHandler { Output = (_, _, req) => BatchHandler.Payload(req).Items[0].Id == 2
            ? new JsonObject { ["request"] = req.DeepClone(), ["status"] = "缺项" } : BatchHandler.Success(1, 0, req) };
        h.AfterExport = _ => { h.AfterExport = null; h.InterruptBeforeCreate = true; };
        using var http = new HttpClient(h);
        var svc = BatchService(http);
        await Assert.ThrowsAsync<HttpRequestException>(() => svc.RunBatchAsync(Video, ct: Ct));
        var round = JsonNode.Parse(await File.ReadAllTextAsync(Journal(), Ct))!["rounds"]![1]!;
        await svc.AbandonBatchAsync(Video, (string)round["display"]!, true, ct: Ct);
        var result = await svc.RunBatchAsync(Video, ct: Ct);
        Assert.Equal(2, h.Jobs.Count);
        Assert.EndsWith("-r2", (string?)h.Jobs[1].Body["displayName"]);
        Assert.True(result.Cues![1].Flags.HasFlag(CueFlags.NeedsReview));
        await svc.RunBatchAsync(Video, ct: Ct);
        Assert.Equal(2, h.Jobs.Count);
        h.Output = BatchHandler.Success;
        var explicitRetry = await svc.ResumeMissingBatchAsync(Video, ct: Ct);
        Assert.Equal(3, h.Jobs.Count);
        Assert.Equal("翻译2", explicitRetry.Cues![1].Translation);
    }

    [Fact]
    public async Task ResumeWithoutHistoryNeverCallsAnalysisOrBatch()
    {
        await WriteCues(4);
        var h = new BatchHandler();
        using var http = new HttpClient(h);
        var analysis = new VertexGeminiClient(BatchSettings, new(false, Paths), http, (_, _, _) =>
            Task.FromResult(new LlmEndpoint(new("https://example.invalid/offline-analysis"), "offline-access")));
        var svc = new ProjectTranslation(store, BatchSettings, analysis) { BatchHttp = VertexBatchTests.Cloud(http) };
        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.ResumeMissingBatchAsync(Video, ct: Ct));
        Assert.Equal(0, h.AnalysisCalls);
        Assert.Empty(h.Jobs);
        Assert.Empty(h.Sent);
        Assert.False(File.Exists(Paths.Bible));
    }
}
