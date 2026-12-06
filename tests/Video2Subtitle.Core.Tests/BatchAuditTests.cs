using System.Net;
using System.Text.Json.Nodes;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Translation;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed partial class ProjectTranslationTests
{
    private async Task BatchFixtureAsync()
    {
        await WriteCues(4);
        await store.WriteBibleAsync(project, Bible, Ct);
    }
    private string Journal() => Directory.GetFiles(Path.Combine(Paths.DirectoryPath, "batch"), "translate-*.json",
        SearchOption.AllDirectories).Single();

    [Theory]
    [InlineData("contents")]
    [InlineData("no-label")]
    [InlineData("null-field")]
    [InlineData("split-parts")]
    public async Task EchoedUserTextMatchesWithoutEnvelope(string kind)
    {
        await BatchFixtureAsync();
        var handler = new BatchHandler { Output = (round, index, req) =>
        {
            var row = BatchHandler.Success(round, index, req);
            var echo = row["request"]!.AsObject();
            echo.Remove("labels");
            if (kind == "contents") row["request"] = new JsonObject { ["contents"] = echo["contents"]!.DeepClone() };
            if (kind == "null-field") echo["contents"]![0]!["parts"]![0]!["fileData"] = null;
            if (kind == "split-parts")
            {
                string user = (string)echo["contents"]![0]!["parts"]![0]!["text"]!;
                echo["contents"]![0]!["parts"] = new JsonArray(new JsonObject { ["text"] = user[..8] }, new JsonObject { ["text"] = user[8..] });
            }
            return row;
        } };
        using var http = new HttpClient(handler);
        var result = await BatchService(http).RunBatchAsync(Video, ct: Ct);
        Assert.Single(handler.Jobs);
        Assert.All(result.Cues!, c => Assert.Equal($"翻译{c.Id}", c.Translation));
    }

    [Fact]
    public async Task CpsChangeOnlyRecalculatesLocalFlags()
    {
        await BatchFixtureAsync();
        var handler = new BatchHandler();
        using var http = new HttpClient(handler);
        var first = await BatchService(http).RunBatchAsync(Video, ct: Ct);
        Assert.All(first.Cues!, c => Assert.False(c.Flags.HasFlag(CueFlags.TooFast)));
        var strict = BatchSettings with { Anime = BatchSettings.Anime with { CpsWarningThreshold = .5 } };
        var result = await BatchService(http, strict).RunBatchAsync(Video, ct: Ct);
        Assert.Single(handler.Jobs);
        Assert.All(result.Cues!, c => Assert.True(c.Flags.HasFlag(CueFlags.TooFast)));
    }

    [Fact]
    public async Task EmptyFailedResponseAndUnknownUsageCannotEraseKnownSpend()
    {
        await BatchFixtureAsync();
        var handler = new BatchHandler { Output = (round, i, req) =>
        {
            if (round == 1 && i == 0) return new JsonObject { ["request"] = req.DeepClone(), ["status"] = "error", ["response"] = new JsonObject() };
            var row = BatchHandler.Success(round, i, req);
            if (i == 1) row["response"]!.AsObject().Remove("usageMetadata");
            else row["response"]!["usageMetadata"]!["thoughtsTokenCount"] = 200_000;
            return row;
        } };
        using var http = new HttpClient(handler);
        await Assert.ThrowsAsync<LlmBudgetException>(() => BatchService(http).RunBatchAsync(Video, budget: new(1), ct: Ct));
        Assert.Single(handler.Jobs);
        var round = JsonNode.Parse(await File.ReadAllTextAsync(Journal(), Ct))!["rounds"]![0]!;
        Assert.True((decimal)round["knownCost"]! > 1);
        Assert.Equal(1, (int)round["unknownCostRows"]!);
        var rows = (await File.ReadAllLinesAsync(Paths.Llm, Ct)).Select(s => JsonNode.Parse(s)!);
        Assert.Equal(0m, (decimal?)Assert.Single(rows, r => (string?)r["result"] == "失败行")["cost"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepeatedOutputIsDeduplicatedAndConflictsRepairOneRequest(bool conflict)
    {
        await BatchFixtureAsync();
        var h = new BatchHandler();
        h.AfterExport = job =>
        {
            if (h.Jobs.Count != 1) return;
            var row = BatchHandler.Success(1, 0, job.Input[0]);
            if (conflict) row["response"]!["candidates"]![0]!["finishReason"] = "SAFETY";
            else
            {
                row.Remove("status"); // 同一成功结果的空状态可以省略，处理时间也不参与指纹。
                row["processed_time"] = "2026-12-06T01:00:00Z";
                row["request"] = new JsonObject { ["contents"] = job.Input[0]["contents"]!.DeepClone() };
            }
            h.Put(GcsPath.Parse(job.Directory).Child("predictions-9.jsonl").Name, row.ToJsonString());
        };
        using var http = new HttpClient(h);
        await BatchService(http).RunBatchAsync(Video, ct: Ct);
        Assert.Equal(conflict ? 2 : 1, h.Jobs.Count);
        if (conflict) Assert.Equal(1, Assert.Single(BatchHandler.Payload(Assert.Single(h.Jobs[1].Input)).Items).Id);
        var logs = (await File.ReadAllLinesAsync(Paths.Llm, Ct)).Select(line => JsonNode.Parse(line)!).ToArray();
        Assert.Equal(conflict ? 6 : 4, logs.Length);
        Assert.Equal(conflict ? 2 : 0, logs.Count(r => r["result"]?.ToString().Contains("冲突") == true));
    }

    [Fact]
    public async Task UnconfirmedCreateWithoutListExplainsAbandonPath()
    {
        await BatchFixtureAsync();
        var h = new BatchHandler { InterruptBeforeCreate = true, DenyList = true };
        using var http = new HttpClient(h);
        var service = BatchService(http);
        await Assert.ThrowsAsync<HttpRequestException>(() => service.RunBatchAsync(Video, ct: Ct));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => service.RunBatchAsync(Video, ct: Ct));
        Assert.Contains("batch abandon", error.Message);
        Assert.Contains("控制台", error.Message);
        Assert.Empty(h.Jobs);
        string display = (string)JsonNode.Parse(await File.ReadAllTextAsync(Journal(), Ct))!["rounds"]![0]!["display"]!;
        await Assert.ThrowsAsync<ArgumentException>(() => service.AbandonBatchAsync(Video, display, false, ct: Ct));
        Assert.NotEmpty(h.Objects);
        await service.AbandonBatchAsync(Video, display, true, ct: Ct);
        Assert.Empty(h.Objects);
        Assert.Contains(h.Sent, s => s.Method == "DELETE" && s.Url.Contains("ifGenerationMatch="));
        Assert.NotNull((await service.RunBatchAsync(Video, ct: Ct)).Cues);
        Assert.Single(h.Jobs);
    }

    [Fact]
    public async Task FailedRepairOffersMissingOnlyContinuation()
    {
        await BatchFixtureAsync();
        var h = new BatchHandler { Output = (round, i, req) =>
        {
            if (round == 1 && i == 1) return new JsonObject { ["request"] = req.DeepClone(), ["status"] = "失败" };
            var row = BatchHandler.Success(round, i, req);
            if (round == 1 && i == 0) row["response"]!["usageMetadata"]!["thoughtsTokenCount"] = 50_000;
            return row;
        } };
        h.AfterExport = _ => h.FinalState = "JOB_STATE_FAILED";
        using var http = new HttpClient(h);
        var service = BatchService(http);
        var failure = await Record.ExceptionAsync(() => service.RunBatchAsync(Video, ct: Ct));
        Assert.Contains("--resume-missing", failure!.Message);
        Assert.Equal(2, h.Jobs.Count);
        var firstCost = (await File.ReadAllLinesAsync(Paths.Llm, Ct)).Sum(s => (decimal?)JsonNode.Parse(s)!["cost"] ?? 0);
        h.AfterExport = null;
        h.FinalState = "JOB_STATE_SUCCEEDED";
        await Assert.ThrowsAsync<LlmBudgetException>(() => service.ResumeMissingBatchAsync(Video, budget: new(firstCost + .001m), ct: Ct));
        Assert.Equal(2, h.Jobs.Count);
        var result = await service.ResumeMissingBatchAsync(Video, budget: new(1), ct: Ct);
        Assert.Equal(3, h.Jobs.Count);
        Assert.Equal(2, Assert.Single(BatchHandler.Payload(Assert.Single(h.Jobs[2].Input)).Items).Id);
        Assert.All(result.Cues!, c => Assert.Equal($"翻译{c.Id}", c.Translation));
        var latest = Directory.GetFiles(Path.Combine(Paths.DirectoryPath, "batch"), "translate-*.json", SearchOption.AllDirectories)
            .Select(p => JsonNode.Parse(File.ReadAllText(p))!).Single(j => (bool)j["committed"]!);
        Assert.Equal(firstCost, (decimal)latest["priorKnownCost"]!);
    }

    [Fact]
    public async Task PreviouslyCommittedPlaceholdersCanBeRetriedAlone()
    {
        await BatchFixtureAsync();
        var h = new BatchHandler { Output = (round, i, req) => round <= 2 && BatchHandler.Payload(req).Items[0].Id == 3 ?
            new JsonObject { ["request"] = req.DeepClone(), ["status"] = "拒答" } : BatchHandler.Success(round, i, req) };
        using var http = new HttpClient(h);
        var service = BatchService(http);
        var initial = await service.RunBatchAsync(Video, ct: Ct);
        Assert.Equal(initial.Cues![2].Source, initial.Cues[2].Translation);
        var result = await service.ResumeMissingBatchAsync(Video, ct: Ct);
        Assert.Equal(3, h.Jobs.Count);
        Assert.Equal(3, Assert.Single(BatchHandler.Payload(Assert.Single(h.Jobs[^1].Input)).Items).Id);
        Assert.Equal("翻译3", result.Cues![2].Translation);
    }

    [Fact]
    public async Task OldNullTotalRecoversKnownCostsAndUnknownReserveFromJournal()
    {
        var run = new TranslationBatchRun { RunId = Guid.NewGuid().ToString("N"), Hash = "old", Bucket = "gs://test-bucket",
            Location = "global", Route = BatchSettings.Translate, Price = new(4, 20, .20m) };
        var round = new TranslationBatchRound { Number = 1, Display = "test", InputUri = "in", OutputUri = "out",
            Job = new("job1", "JOB_STATE_FAILED", 2, 1), Collected = true, Cleaned = true, Estimate = .9m };
        run.Rounds.Add(round);
        await File.WriteAllLinesAsync(Paths.Llm, [
            """{"jobName":"job1","batchEntry":"a","result":"完成","usage":{"input":100,"output":8,"thoughts":2,"cached":20},"cost":0.000262}""",
            """{"jobName":"job1","batchEntry":"b","result":"完成","cost":null}""",
            """{"jobName":"job1","batchEntry":"c","result":"失败行","cost":null}"""
        ], Ct);
        await BatchReceiptCompatibility.RestoreCostsAsync(run, Paths.Llm, Ct);
        Assert.Equal(.000264m, round.KnownSpend);
        Assert.Equal(1, round.UnknownCostRows);
        Assert.Equal(.3m, round.UnknownReserve);
    }

    [Fact]
    public async Task CleanupRequiresOutputDirectoryKnownProductAndMatchingGeneration()
    {
        await BatchFixtureAsync();
        var h = new BatchHandler();
        h.AfterExport = j =>
        {
            var dir = GcsPath.Parse(j.Directory);
            h.Put(dir.Child("notes.jsonl").Name, "不是任务输出");
            h.Put(GcsPath.Parse((string)j.Body["outputConfig"]!["gcsDestination"]!["outputUriPrefix"]!).Child("other/predictions.jsonl").Name,"外部");
        };
        h.BeforeDelete = name =>
        {
            if (name.EndsWith("predictions-0.jsonl")) h.Put(name, "新代次");
        };
        using var http = new HttpClient(h);
        await BatchService(http).RunBatchAsync(Video, ct: Ct);
        Assert.Equal(3, h.Objects.Count);
        Assert.Contains("新代次", h.Objects.Values);
        Assert.All(h.Sent.Where(s => s.Method == "DELETE"), s => Assert.Contains("ifGenerationMatch=", s.Url));
    }

    [Fact]
    public async Task MissingShardPausesCollectionAndResumesWithoutRepair()
    {
        await BatchFixtureAsync();
        var h = new BatchHandler();
        string name = "", contents = "";
        h.AfterExport = j =>
        {
            name = GcsPath.Parse(j.Directory).Child("predictions-1.jsonl").Name;
            contents = h.Objects[name];
            h.Objects.Remove(name);
        };
        using var http = new HttpClient(h);
        var service = BatchService(http);
        var error = await Record.ExceptionAsync(() => service.RunBatchAsync(Video, ct: Ct));
        Assert.Contains("缺口", error!.Message);
        Assert.Single(h.Jobs);
        Assert.DoesNotContain(h.Sent, s => s.Method == "DELETE");
        Assert.False((bool)JsonNode.Parse(await File.ReadAllTextAsync(Journal(), Ct))!["rounds"]![0]!["collected"]!);
        h.Put(name, contents);
        Assert.NotNull((await service.RunBatchAsync(Video, ct: Ct)).Cues);
        Assert.Single(h.Jobs);
        Assert.Equal(4, (await File.ReadAllLinesAsync(Paths.Llm, Ct)).Length);
    }

    [Fact]
    public async Task CachedInputIsNotDiscountedTwice()
    {
        await BatchFixtureAsync();
        using var http = new HttpClient(new BatchHandler());
        await BatchService(http).RunBatchAsync(Video, ct: Ct);
        var rows = await File.ReadAllLinesAsync(Paths.Llm, Ct);
        decimal expected = (80 * 4m * .5m + 20 * .20m + 10 * 20m * .5m) / 1_000_000m;
        Assert.All(rows, s => Assert.Equal(expected, (decimal?)JsonNode.Parse(s)!["cost"]));
    }

    [Theory]
    [InlineData("global","aiplatform.googleapis.com")]
    [InlineData("us","aiplatform.us.rep.googleapis.com")]
    [InlineData("eu","aiplatform.eu.rep.googleapis.com")]
    [InlineData("us-central1","us-central1-aiplatform.googleapis.com")]
    public async Task BatchUsesVertexRegionalHost(string location, string expected)
    {
        await BatchFixtureAsync();
        var h = new BatchHandler();
        using var http = new HttpClient(h);
        await BatchService(http, BatchSettings with { Vertex = BatchSettings.Vertex with { BatchLocation = location } })
            .RunBatchAsync(Video, ct: Ct);
        Assert.All(h.Sent.Where(s => !s.Url.Contains("storage.googleapis")), s => Assert.Equal(expected, new Uri(s.Url).Host));
    }

    [Fact]
    public async Task LegacyActiveRunPreventsNewSubmissionForChangedInput()
    {
        await BatchFixtureAsync();
        var h = new BatchHandler();
        using var http = new HttpClient(h);
        var service = BatchService(http);
        await service.RunBatchAsync(Video, noWait: true, ct: Ct);
        var journal = Journal();
        var old = JsonNode.Parse(await File.ReadAllTextAsync(journal, Ct))!.AsObject();
        old.Remove("formatVersion");
        old.Remove("cloudHash");
        await InstallLegacyJournal(journal, old);
        var cues = await store.ReadCuesAsync(project, Ct);
        cues[0].Source += "改";
        await store.WriteCuesAsync(project, cues, Ct);
        var error = await Record.ExceptionAsync(() => service.RunBatchAsync(Video, noWait: true, force: true, ct: Ct));
        Assert.Contains("1e.3", error!.Message);
        Assert.Single(h.Jobs);
    }

    private async Task<string> InstallLegacyJournal(string journal, JsonObject old)
    {
        foreach (string key in new[] { "cloudHash", "writeHash", "formatVersion", "priorKnownCost", "priorUnknownReserve", "priorUnknownRows" })
            old.Remove(key);
        foreach (var r in old["rounds"]!.AsArray())
        {
            foreach (string key in new[] { "knownCost", "unknownCostRows", "requestCount", "inputGeneration", "products", "abandoned" })
                r!.AsObject().Remove(key);
            r!["job"]?.AsObject().Remove("outputDirectory");
            r["job"]?.AsObject().Remove("hasCompletionStats");
        }
        // 旧 hash 不等于新版云端身份。用归档中的真实请求重新识别，而非从旧摘要反推选项。
        old["hash"] = "batch-" + new string('a', 64);
        string dest = Path.Combine(Paths.DirectoryPath, "batch", $"translate-{old["hash"]}-{old["runId"]}.json");
        Directory.Move(Path.ChangeExtension(journal, null)!, Path.ChangeExtension(dest, null)!);
        File.Delete(journal);
        await File.WriteAllTextAsync(dest, old.ToJsonString(), Ct);
        return dest;
    }

    [Fact]
    public async Task MatchingLegacyJobReattachesByNameWithoutListOrNewCreate()
    {
        await BatchFixtureAsync();
        var h = new BatchHandler { DenyList = true };
        using var http = new HttpClient(h);
        await BatchService(http).RunBatchAsync(Video, noWait: true, ct: Ct);
        var journal = Journal();
        await InstallLegacyJournal(journal, JsonNode.Parse(await File.ReadAllTextAsync(journal, Ct))!.AsObject());
        var strict = BatchSettings with { Anime = BatchSettings.Anime with { CpsWarningThreshold = .5 } };
        var notes = new List<string>();
        var result = await BatchService(http, strict).RunBatchAsync(Video, progress: notes.Add, ct: Ct);
        Assert.Contains(notes, n => n.Contains("1e.3"));
        Assert.Single(h.Jobs);
        Assert.DoesNotContain(h.Sent, s => s.Url.Contains("?filter="));
        Assert.All(result.Cues!, c => Assert.True(c.Flags.HasFlag(CueFlags.TooFast)));
        Assert.EndsWith("input.jsonl", Assert.Single(h.Objects).Key);
    }

    [Fact]
    public async Task LegacyPartialSuccessNeedsExplicitContinuationBeforeSubmitting()
    {
        await BatchFixtureAsync();
        var h = new BatchHandler { DenyList = true, Output = (round, i, req) =>
            round == 1 && i == 3 ? new JsonObject { ["request"] = req.DeepClone(), ["status"] = "失败" } :
                BatchHandler.Success(round, i, req) };
        using var http = new HttpClient(h);
        var service = BatchService(http);
        await service.RunBatchAsync(Video, noWait: true, ct: Ct);
        string journal = Journal();
        await InstallLegacyJournal(journal, JsonNode.Parse(await File.ReadAllTextAsync(journal, Ct))!.AsObject());
        var error = await Record.ExceptionAsync(() => service.RunBatchAsync(Video, force: true, ct: Ct));
        Assert.Contains("--resume-missing", error!.Message);
        Assert.Single(h.Jobs);
        var result = await service.ResumeMissingBatchAsync(Video, ct: Ct);
        Assert.Equal(2, h.Jobs.Count);
        Assert.Equal(4, Assert.Single(BatchHandler.Payload(Assert.Single(h.Jobs[1].Input)).Items).Id);
        Assert.All(result.Cues!, c => Assert.Equal($"翻译{c.Id}", c.Translation));
    }

    [Fact]
    public async Task LegacyLedgerReconstructsFingerprintEvenWhenShardNumberChanges()
    {
        await BatchFixtureAsync();
        var h = new BatchHandler { DenyList = true };
        using var http = new HttpClient(h);
        var service = BatchService(http);
        await service.RunBatchAsync(Video, noWait: true, ct: Ct);
        var job = Assert.Single(h.Jobs);
        string journal = Journal();
        var state = JsonNode.Parse(await File.ReadAllTextAsync(journal, Ct))!.AsObject();
        string old = await InstallLegacyJournal(journal, state);
        await File.WriteAllTextAsync(Path.Combine(Path.ChangeExtension(old, null)!, "round-1", "output-00007.jsonl"),
            BatchHandler.Success(1, 0, job.Input[0]).ToJsonString() + "\n", Ct);
        await File.WriteAllTextAsync(Paths.Llm, new JsonObject { ["jobName"] = job.Name,
            ["batchEntry"] = $"{state["runId"]}/1/7/1", ["cost"] = .000262m }.ToJsonString() + "\n", Ct);
        Assert.NotNull((await service.RunBatchAsync(Video, ct: Ct)).Cues);
        Assert.Single(h.Jobs);
        Assert.Equal(4, (await File.ReadAllLinesAsync(Paths.Llm, Ct)).Length);
    }

    [Fact]
    public async Task ForeignIdsCannotAttachAnAnswerToADifferentRequest()
    {
        await BatchFixtureAsync();
        var h = new BatchHandler { Output = (round, index, req) => round == 1 && index == 0 ?
            BatchHandler.Prediction(req, new JsonArray(new JsonObject { ["id"] = 1, ["zh"] = "不可信" },
                new JsonObject { ["id"] = 2, ["zh"] = "别批" })) : BatchHandler.Success(round, index, req) };
        using var http = new HttpClient(h);
        var result = await BatchService(http).RunBatchAsync(Video, ct: Ct);
        Assert.Equal(2, h.Jobs.Count);
        Assert.Equal(1, Assert.Single(BatchHandler.Payload(Assert.Single(h.Jobs[1].Input)).Items).Id);
        Assert.Equal("翻译1", result.Cues![0].Translation);
    }
}
