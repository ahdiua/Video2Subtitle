using System.Diagnostics;
using Video2Subtitle.Core.Export;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Pipeline;

public sealed record PipelineOptions(Preset? Preset = null, string? SourceLanguage = null, string? TargetLanguage = null,
    StageName? FromStage = null, bool Batch = false, bool Realtime = false, bool NoWait = false,
    decimal? MaxCost = null, ExportOptions? Export = null);
public enum PipelineEvent { Started, Progress, Ended }
public enum PipelineOutcome { Completed, WaitingForCloud, Failed }
public sealed record PipelineProgress(StageName Stage, PipelineEvent Event, int Completed, int Total, decimal TotalCost, string Message);
public sealed record PipelineResult(PipelineOutcome Outcome, IReadOnlyDictionary<StageName, StageStatus> Stages,
    decimal TotalCost, int UnknownCostRows, TimeSpan Elapsed, string[] OutputFiles, string? Error = null);

internal sealed record PipelineRun(string Video, PipelineOptions Options, TranslationMode Mode, LlmCostBudget Budget, string Correlation);
internal sealed record StageOutcome(bool Skipped = false, bool Waiting = false, decimal OtherCost = 0,
    string[]? Files = null);
internal interface IPipelineStages
{
    IDisposable? LockRun(string video);
    Task<bool> PrepareAsync(PipelineRun run, CancellationToken ct);
    Task<StageOutcome> ExecuteAsync(StageName stage, PipelineRun run, bool force, Action<int, int, string, decimal> report, CancellationToken ct);
    Task SaveBatchCheckpointAsync(PipelineRun run, bool waiting, CancellationToken ct);
}

public sealed class PipelineRunner
{
    private readonly AppSettings settings;
    private readonly IPipelineStages services;

    public PipelineRunner(ProjectStore store, AppSettings settings) : this(settings, new ProjectStages(store, settings)) { }
    internal PipelineRunner(AppSettings settings, IPipelineStages services) => (this.settings, this.services) = (settings, services);

    public async Task<PipelineResult> RunAsync(string video, PipelineOptions options,
        IProgress<PipelineProgress>? progress = null, CancellationToken ct = default)
    {
        var timer = Stopwatch.StartNew();
        var mode = settings.ResolveTranslationMode(options.Batch, options.Realtime);
        if (options.NoWait && mode != TranslationMode.Batch) throw new ArgumentException("--no-wait 需要批量翻译模式。");
        if (options.FromStage is { } from && !Enum.IsDefined(from)) throw new ArgumentException("未知流水线阶段。");
        var export = options.Export ?? new();
        ProjectExport.OutputFiles(video, export);
        AssStyle.Load(export.Style ?? settings.StylePreset);
        var budget = options.MaxCost.HasValue ? new LlmCostBudget(options.MaxCost.Value) : new LlmCostBudget();
        var run = new PipelineRun(video, options, mode, budget, Guid.NewGuid().ToString("N"));
        ct.ThrowIfCancellationRequested();
        using var lease = services.LockRun(video);
        var stages = Enum.GetValues<StageName>();
        var states = stages.ToDictionary(s => s, _ => StageStatus.Pending);
        decimal otherCost = 0;
        bool collecting = false;
        string[] files = [];
        foreach (var stage in stages)
        {
            ct.ThrowIfCancellationRequested();
            states[stage] = StageStatus.Running;
            int n = 0, m = 1;
            decimal currentCost = 0;
            var sync = new object();
            void Notify(PipelineEvent kind, string message) =>
                progress?.Report(new(stage, kind, n, m, otherCost + currentCost + budget.KnownCost, message));
            void Report(int completed, int total, string message, decimal cost)
            {
                lock (sync)
                {
                    n = Math.Max(n, completed);
                    m = Math.Max(m, total);
                    currentCost = Math.Max(currentCost, cost);
                    Notify(PipelineEvent.Progress, message);
                }
            }

            Notify(PipelineEvent.Started, "开始");
            try
            {
                if (stage == StageName.Extract) collecting = await services.PrepareAsync(run, ct);
                bool force = options.FromStage is { } first && stage >= first && (!collecting || stage > StageName.Translate);
                bool batchStage = stage == StageName.Translate && mode == TranslationMode.Batch;
                // 提交前落盘，即使在轮询中取消也能找回同一轮强制运行。
                if (batchStage && options.FromStage.HasValue && !collecting)
                    await services.SaveBatchCheckpointAsync(run, true, ct);
                var result = await services.ExecuteAsync(stage, run, force, Report, ct);
                if (batchStage && !result.Waiting)
                    await services.SaveBatchCheckpointAsync(run, false, CancellationToken.None);
                otherCost += result.OtherCost;
                currentCost = 0;
                if (result.Waiting)
                {
                    Notify(PipelineEvent.Ended, "等待云端任务");
                    return Result(PipelineOutcome.WaitingForCloud);
                }
                states[stage] = StageStatus.Done;
                n = m;
                Notify(PipelineEvent.Ended, result.Skipped ? "已复用，跳过" : "完成");
                if (result.Files != null) files = result.Files;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                Notify(PipelineEvent.Ended, "已取消，可续跑");
                throw;
            }
            catch (Exception ex)
            {
                states[stage] = StageStatus.Failed;
                Notify(PipelineEvent.Ended, $"失败：{ex.Message}");
                otherCost += currentCost;
                return Result(PipelineOutcome.Failed, ex.Message);
            }
        }
        return Result(PipelineOutcome.Completed);

        PipelineResult Result(PipelineOutcome outcome, string? error = null) =>
            new(outcome, states, otherCost + budget.KnownCost, budget.UnknownRows, timer.Elapsed, files, error);
    }
}
