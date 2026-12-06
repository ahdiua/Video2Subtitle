using System.Net;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Serialization;

namespace Video2Subtitle.Core.Translation;

internal sealed class BatchJobException(VertexBatchStatus job) : Exception(
    $"Vertex batch 任务 {job.Name} 已结束（{job.State}）。{job.Error} 可用 --batch --resume-missing 只续译缺项，--force 全量重译。");

internal sealed class BatchRoundRunner(string stateFile, TranslationBatchRun run, VertexBatchClient jobs, GcsClient gcs, ProjectPaths paths)
{
    private Task SaveAsync() => AtomicJson.WriteAsync(stateFile, run, BatchTranslationData.Json.TranslationBatchRun, CancellationToken.None);

    // 返回 true 表示两轮处理已结束，可以提交 cues；等待发生在项目锁之外。
    internal async Task<bool> AdvanceAsync(Cue[] cues, string system, string correlation, bool noWait, Action<string>? progress,
        CancellationToken ct)
    {
        var round = run.Rounds.LastOrDefault();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (round == null || round.Cleaned)
            {
                if (round?.Job is { Successful: false } failed) throw new BatchJobException(failed);
                if (round?.Number == 2 || cues.All(c => Translator.HasEditedTranslation(c) || run.Accepted.ContainsKey(c.Id))) return true;
                if (run.FormatVersion == 0)
                    throw new InvalidOperationException("已读取 1e.3 状态。旧任务不会自动新建轮次；已收集的缺项可用 --batch --resume-missing 续译。");
                round = await PrepareAsync(cues, system, ct);
            }
            if (round.Job == null)
            {
                round.Job = await SubmitOrRecoverAsync(round, ct);
                await SaveAsync();
                progress?.Invoke($"第 {round.Number} 轮任务 {round.Job.Name}，预计费用 {round.Estimate?.ToString("$0.######") ?? "未知"}。");
                if (noWait) return false;
            }
            if (!round.Collected)
            {
                round.Job = await jobs.GetAsync(round.Job.Name, run.Location, ct);
                await SaveAsync();
            }
            progress?.Invoke(Describe(round));
            if (!round.Job.Terminal) return false;
            await new BatchOutputCollector(gcs, paths).CollectAsync(stateFile, run, round, correlation, ct);
        }
    }

    private async Task<TranslationBatchRound> PrepareAsync(Cue[] cues, string system, CancellationToken ct)
    {
        int number = run.Rounds.Count + 1;
        var root = run.RoundRoot(number);
        var round = new TranslationBatchRound { Number = number, Display = $"v2s-{run.RunId}-r{number}",
            InputUri = root.Child("input.jsonl").ToString(), OutputUri = root.Child("output").ToString() };
        var (count, estimate) = await BatchTranslationData.WriteInputAsync(InputFile(round), BatchTranslationData.Requests(cues, system, run.Route, number, run.Accepted),
            run.Price, run.Location != "global", ct);
        round.RequestCount = count;
        round.Estimate = estimate;
        run.Rounds.Add(round);
        await SaveAsync();
        return round;
    }

    private string InputFile(TranslationBatchRound round) => Path.Combine(BatchTranslationData.RoundDir(stateFile, round), "input.jsonl");

    private async Task<VertexBatchStatus> SubmitOrRecoverAsync(TranslationBatchRound round, CancellationToken ct)
    {
        if (round.Creating)
            return await jobs.FindAsync(round.Display, run.Location, ct) ??
                throw new IOException(VertexBatchClient.AbandonHint(round.Display));
        if (run.FormatVersion == 0)
            throw new InvalidOperationException($"1e.3 任务 {round.Display} 尚未确认提交，新版不会自动创建；请使用原 CLI 继续或通过 batch cancel 取消未提交的轮次。");

        CheckBudget(round);
        if (!round.Uploaded)
        {
            round.InputGeneration = await gcs.UploadAsync(GcsPath.Parse(round.InputUri), InputFile(round), ct);
            round.Uploaded = true;
        }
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
        if (run.Limit is not decimal limit) return;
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

    internal static string Describe(TranslationBatchRound r) =>
        $"{r.Job!.State}  成功 {r.Job.Succeeded}  失败 {r.Job.Failed}  已等待 {DateTimeOffset.UtcNow - r.Submitted:d\\.hh\\:mm\\:ss}  {r.Job.Name}" +
        (r.Job.Error == null ? "" : $"  {r.Job.Error}");
}
