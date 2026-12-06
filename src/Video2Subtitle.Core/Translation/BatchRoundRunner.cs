using System.Net;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Serialization;

namespace Video2Subtitle.Core.Translation;

internal enum BatchAdvance { Ready, Waiting, Recheck }

internal sealed class BatchJobException(VertexBatchStatus job) : Exception(
    $"Vertex batch 任务 {job.Name} 已结束（{job.State}）。{job.Error} 可用 --batch --resume-missing 只续译缺项，--force 全量重译。");

internal sealed class BatchRoundRunner(string stateFile, TranslationBatchRun run, VertexBatchClient jobs, GcsClient gcs,
    ProjectPaths paths, LlmCostBudget budget)
{
    private Task SaveAsync() => AtomicJson.WriteAsync(stateFile, run, BatchTranslationData.Json.TranslationBatchRun, CancellationToken.None);

    // 每次最多推进一个云端轮次。已收集的首轮单独交还给项目层，重新加锁、读 cues 后才准备补充轮。
    internal async Task<BatchAdvance> AdvanceAsync(Cue[] cues, Func<CancellationToken, Task<Cue[]>> readCues, string system,
        string correlation, bool noWait, Action<string>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var round = run.Rounds.LastOrDefault();
        if (round == null || round.Cleaned)
        {
            if (round?.Job is { Successful: false } failed) throw new BatchJobException(failed);
            if (round?.Number == 2 || cues.All(c => Translator.HasEditedTranslation(c) || run.Accepted.ContainsKey(c.Id)))
                return BatchAdvance.Ready;
            round = await PrepareAsync(cues, system, ct);
        }
        if (round.Job == null)
        {
            round.Job = await SubmitOrRecoverAsync(round, cues, readCues, ct);
            if (round.Job == null) return BatchAdvance.Recheck;
            await SaveAsync();
            progress?.Invoke($"第 {round.Number} 轮任务 {round.Job.Name}，预计费用 {round.Estimate?.ToString("$0.######") ?? "未知"}。");
            if (noWait) return BatchAdvance.Waiting;
        }
        if (!round.Collected) await RefreshAsync(jobs, stateFile, run, round, ct);
        progress?.Invoke(Describe(round));
        if (round.Job.StatsRegressed) throw new BatchOutputGapException("轮询统计计数回退，保留此前观察值并暂停清理和续译。");
        if (!round.Job.Terminal) return BatchAdvance.Waiting;
        await new BatchOutputCollector(gcs, paths).CollectAsync(stateFile, run, round, correlation, ct);
        if (!round.Job.Successful) throw new BatchJobException(round.Job);
        return round.Number == 2 || cues.All(c => Translator.HasEditedTranslation(c) || run.Accepted.ContainsKey(c.Id))
            ? BatchAdvance.Ready : BatchAdvance.Recheck;
    }

    private async Task<TranslationBatchRound> PrepareAsync(Cue[] cues, string system, CancellationToken ct)
    {
        int number = run.Rounds.LastOrDefault()?.Number + 1 ?? run.ReplacementRound ?? 1;
        var root = run.RoundRoot(number);
        var round = new TranslationBatchRound { Number = number, Display = $"v2s-{run.RunId}-r{number}",
            InputUri = root.Child("input.jsonl").ToString(), OutputUri = root.Child("output").ToString() };
        var (count, estimate) = await BatchTranslationData.WriteInputAsync(InputFile(round), BatchTranslationData.Requests(cues, system, run.Route, number, run.Accepted, run.RunId, run.KanaCandidates),
            run.Price, run.Location != "global", ct);
        round.RequestCount = count;
        round.Estimate = estimate;
        round.InputBytes = new FileInfo(InputFile(round)).Length;
        run.Rounds.Add(round);
        await SaveAsync();
        return round;
    }

    private string InputFile(TranslationBatchRound round) => Path.Combine(BatchTranslationData.RoundDir(stateFile, round), "input.jsonl");

    private async Task<VertexBatchStatus?> SubmitOrRecoverAsync(TranslationBatchRound round, Cue[] cues,
        Func<CancellationToken, Task<Cue[]>> readCues, CancellationToken ct)
    {
        if (round.Creating)
            return await jobs.FindAsync(round.Display, run.Location, ct) ??
                throw new IOException(VertexBatchClient.AbandonHint(round.Display));
        HashSet<int>? repairIds = null;
        if (round.Number == 2)
        {
            repairIds = [];
            await foreach (var line in File.ReadLinesAsync(InputFile(round), ct))
                repairIds.UnionWith(BatchTranslationData.ReadUserBatch(line).Items.Select(i => i.Id));
        }
        async Task<bool> DiscardObsoleteInputAsync()
        {
            if (repairIds == null || !(await LatestAsync(cues, readCues, ct)).Any(c =>
                Translator.HasEditedTranslation(c) && repairIds.Contains(c.Id))) return false;
            // 尚未写创建意图，没有云端任务。只撤回自己的上传，下一步按刚保存的字幕重建同一轮。
            if (round.InputGeneration != null) await gcs.DeleteAsync(GcsPath.Parse(round.InputUri), round.InputGeneration, ct);
            run.Rounds.Remove(round);
            await SaveAsync();
            return true;
        }

        if (await DiscardObsoleteInputAsync()) return null;
        CheckBudget(round);
        long bytes = new FileInfo(InputFile(round)).Length;
        round.InputBytes ??= bytes;
        if (round.InputBytes != bytes) throw new InvalidDataException("本地 batch 输入大小已变化，未提交。");
        if (!round.Uploaded)
        {
            try { round.InputGeneration = await gcs.UploadAsync(GcsPath.Parse(round.InputUri), InputFile(round), ct); }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.PreconditionFailed)
            { throw new IOException("上传路径已有对象，未覆盖或提交。请取消未提交轮次，再用 --resume-missing 续译到新路径。", ex); }
            round.Uploaded = true;
            await SaveAsync();
        }
        await gcs.VerifyInputAsync(GcsPath.Parse(round.InputUri), round.InputGeneration, bytes, ct);
        if (await DiscardObsoleteInputAsync()) return null;
        round.Submitted = DateTimeOffset.UtcNow;
        round.Creating = true;
        await SaveAsync();
        try
        {
            return await jobs.CreateAsync(round.Display, run.Route.Model, run.Location, round.InputUri, round.OutputUri, ct);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden
            or HttpStatusCode.Unauthorized or HttpStatusCode.NotFound or HttpStatusCode.TooManyRequests)
        {
            round.Creating = false; // 明确未创建，可以在权限或配额恢复后再次提交。
            await SaveAsync();
            throw;
        }
    }

    private void CheckBudget(TranslationBatchRound next)
    {
        if (!budget.IsLimited) return;
        decimal limit = budget.Limit;
        if (run.Price == null || run.Price.Input <= 0 || run.Price.Output <= 0 || run.Price.RegionalMultiplier <= 0 ||
            run.Price.BatchMultiplier <= 0 || next.Estimate == null) throw new LlmBudgetException("缺少有效的 batch 单价，无法校验预算。");
        decimal prior = run.AnalysisCost + run.PriorKnownCost + run.PriorUnknownReserve +
            run.Rounds.Where(r => r.Number < next.Number).Sum(r => r.KnownSpend + r.UnknownReserve);
        if (run.PriorUnknownRows > 0 && run.PriorUnknownReserve == 0 ||
            run.Rounds.Any(r => r.Number < next.Number && r.UnknownCostRows > 0 && r.UnknownReserve == 0))
            throw new LlmBudgetException("既有批次存在未知费用且缺少预估，无法校验续译预算，未提交。");
        if (prior + next.Estimate > limit || limit == 0)
            throw new LlmBudgetException($"第 {next.Number} 轮预计费用 ${next.Estimate:F6}，含此前费用将超过预算 ${limit}，未提交。");
    }

    internal static async Task RefreshAsync(VertexBatchClient jobs, string path, TranslationBatchRun run, TranslationBatchRound round,
        CancellationToken ct)
    {
        round.Job = await jobs.GetAsync(round.Job!, run.Location, ct);
        await AtomicJson.WriteAsync(path, run, BatchTranslationData.Json.TranslationBatchRun, CancellationToken.None);
    }

    private static async Task<Cue[]> LatestAsync(Cue[] original, Func<CancellationToken, Task<Cue[]>> readCues, CancellationToken ct)
    {
        var latest = await readCues(ct);
        if (original.Length != latest.Length || original.Zip(latest).Any(p =>
            p.First.Id != p.Second.Id || !Translator.HasEditedTranslation(p.Second) &&
            (Translator.HasEditedTranslation(p.First) || (p.First.Source, p.First.StartMs, p.First.EndMs) !=
                (p.Second.Source, p.Second.StartMs, p.Second.EndMs))))
            throw new InvalidOperationException("字幕输入在收集期间发生变化，补充轮未提交。");
        return latest;
    }

    internal static string Describe(TranslationBatchRound r) =>
        $"{r.Job!.State}  成功 {r.Job.Succeeded}  失败 {r.Job.Failed}  已等待 {DateTimeOffset.UtcNow - r.Submitted:d\\.hh\\:mm\\:ss}  {r.Job.Name}" +
        (r.Job.StatsRegressed ? "  统计计数回退，已暂停收集。" : r.Job.Terminal && !r.Collected && !r.Job.HasCompletionStats ? "  缺少可核对的完成统计。" : "") +
        (r.Job.Error == null ? "" : $"  {r.Job.Error}");
}
