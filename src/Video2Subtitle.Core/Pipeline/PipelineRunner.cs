using System.Diagnostics;
using Video2Subtitle.Core.Export;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Pipeline;

public sealed record PipelineOptions(Preset? Preset = null, string? SourceLanguage = null, string? TargetLanguage = null,
    StageName? FromStage = null, bool Batch = false, bool Realtime = false, bool NoWait = false,
    decimal? MaxCost = null, ExportOptions? Export = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? AudioIndex { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SttRoute? Stt { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public LlmRoute? Split { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool FullContext { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? Proofread { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public AnnotationMode Annotations { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public LlmRoute? AnnotationRoute { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool AnnotationsRight { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? AnalyzeWebSearch { get; init; }
}
public enum PipelineEvent { Started, Progress, Ended, Log }
public enum PipelineSignal { None, Transcribing, CloudProcessing, WaitingForCloud, Canceled, Failed }
internal delegate void StageReporter(int completed, int total, string message, decimal cost, PipelineSignal signal = PipelineSignal.None);
public enum PipelineOutcome { Completed, WaitingForCloud, Failed }
public sealed record PipelineProgress(StageName Stage, PipelineEvent Event, int Completed, int Total, decimal TotalCost, string Message,
    PipelineSignal Signal = PipelineSignal.None);
public sealed record PipelineResult(PipelineOutcome Outcome, IReadOnlyDictionary<StageName, StageStatus> Stages,
    decimal TotalCost, int UnknownCostRows, TimeSpan Elapsed, string[] OutputFiles, string? Error = null,
    PipelineFailure Failure = PipelineFailure.None)
{
    public string? CorrelationId { get; init; }
    public IReadOnlyList<AssFontUsage> Fonts { get; init; } = [];
}

internal sealed record PipelineRun(string Video, PipelineOptions Options, TranslationMode Mode, LlmCostBudget Budget, string Correlation)
{
    public TranslationMode Mode { get; set; } = Mode;
    internal StageName[] ApplicableStages { get; set; } = StageApplicability.All;
    internal IProgress<PipelineProgress>? LogProgress { get; init; }
    internal string? TranslatedCuesHash { get; set; }
    internal int SttUnknownCostRequests { get; set; }
    internal string? OptionsHash { get; set; }
}
internal sealed record StageOutcome(bool Skipped = false, bool Waiting = false, decimal OtherCost = 0,
    string[]? Files = null)
{
    internal IReadOnlyList<AssFontUsage> Fonts { get; init; } = [];
}
internal interface IPipelineStages
{
    IDisposable? LockRun(string video);
    Task<StageName[]> ApplicableStagesAsync(PipelineRun run, CancellationToken ct);
    Task<StageName?> PrepareAsync(PipelineRun run, CancellationToken ct);
    Task<StageOutcome> ExecuteAsync(StageName stage, PipelineRun run, bool force, StageReporter report, CancellationToken ct);
    Task SaveCheckpointAsync(PipelineRun run, StageName? nextStage, bool starting, CancellationToken ct);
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
        var mode = settings.SelectTranslationMode(options.Batch, options.Realtime, options.FullContext);
        if (options.NoWait && mode != TranslationMode.Batch) throw new ArgumentException(Messages.NoWaitRequiresBatchTranslation);
        if (options.FromStage is { } from && !Enum.IsDefined(from)) throw new ArgumentException(Messages.UnknownPipelineStage);
        var export = options.Export ?? new();
        ProjectExport.OutputFiles(video, export);
        if (export.Style is { } preset) AssStyle.Load(preset);
        var budget = LlmCostBudget.FromLimits(options.MaxCost, settings.MaxCostPerRun);
        var run = new PipelineRun(video, options, mode, budget, Guid.NewGuid().ToString("N")) { LogProgress = progress };
        ct.ThrowIfCancellationRequested();
        using var lease = services.LockRun(video);
        var stages = await services.ApplicableStagesAsync(run, ct);
        StageApplicability.ValidateFromStage(options.FromStage, stages);
        run.ApplicableStages = stages;
        var states = stages.ToDictionary(s => s, _ => StageStatus.Pending);
        decimal otherCost = 0;
        StageName? firstForced = null;
        string[] files = [];
        IReadOnlyList<AssFontUsage> fonts = [];
        foreach (var stage in stages)
        {
            ct.ThrowIfCancellationRequested();
            states[stage] = StageStatus.Running;
            int n = 0, m = 1;
            decimal currentCost = 0;
            var sync = new object();
            void Notify(PipelineEvent kind, string message, PipelineSignal signal = PipelineSignal.None)
            {
                if (stage == StageName.Transcribe && kind == PipelineEvent.Ended && run.SttUnknownCostRequests > 0)
                    message += UiCulture.Format(Messages.SttUnknownCostRequests, run.SttUnknownCostRequests);
                progress?.Report(new(stage, kind, n, m, otherCost + currentCost + budget.KnownCost, message, signal));
            }
            void Report(int completed, int total, string message, decimal cost, PipelineSignal signal)
            {
                lock (sync)
                {
                    n = Math.Max(n, completed);
                    m = Math.Max(m, total);
                    currentCost = Math.Max(currentCost, cost);
                    Notify(PipelineEvent.Progress, message, signal);
                }
            }

            Notify(PipelineEvent.Started, Messages.Start);
            try
            {
                if (stage == stages[0]) firstForced = await services.PrepareAsync(run, ct);
                bool force = firstForced is { } first && stage >= first;
                if (force) await services.SaveCheckpointAsync(run, stage, true, ct);
                var result = await services.ExecuteAsync(stage, run, force, Report, ct);
                // 等待中的 Translate 仍须正常收集；已经发起过的强制工作无需再次发起。
                if (stage == StageName.Export || options.FromStage.HasValue && (force || stage == StageName.Translate && !result.Waiting))
                    await services.SaveCheckpointAsync(run, StageApplicability.NextStage(stages, stage), false, CancellationToken.None);
                otherCost += result.OtherCost;
                currentCost = 0;
                if (result.Waiting)
                {
                    Notify(PipelineEvent.Ended, Messages.WaitingForCloudJob, PipelineSignal.WaitingForCloud);
                    return Result(PipelineOutcome.WaitingForCloud);
                }
                states[stage] = StageStatus.Done;
                n = m;
                Notify(PipelineEvent.Ended, result.Skipped ? Messages.ReusedExistingResults : Messages.StageCompleted);
                if (result.Files != null) (files, fonts) = (result.Files, result.Fonts);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                Notify(PipelineEvent.Ended, Messages.CanceledReadyToResume, PipelineSignal.Canceled);
                throw;
            }
            catch (Exception ex)
            {
                states[stage] = StageStatus.Failed;
                if (stage == StageName.Annotate && ex is not Editing.EditorConflictException)
                {
                    ct.ThrowIfCancellationRequested();
                    Notify(PipelineEvent.Ended, Messages.AnnotationFailed, PipelineSignal.Failed);
                    continue;
                }
                Notify(PipelineEvent.Ended, UiCulture.Format(Messages.Failed, ex.Message), PipelineSignal.Failed);
                otherCost += currentCost;
                string reason = ex is TranslationIncompleteException { InnerException: { } cause }
                    ? $"{ex.Message} {cause.Message}" : ex.Message;
                return Result(PipelineOutcome.Failed, reason, PipelineErrors.Classify(ex));
            }
        }
        return Result(PipelineOutcome.Completed);

        PipelineResult Result(PipelineOutcome outcome, string? error = null, PipelineFailure failure = PipelineFailure.None) =>
            new(outcome, states, otherCost + budget.KnownCost, budget.UnknownRows + run.SttUnknownCostRequests, timer.Elapsed, files, error, failure)
                { CorrelationId = run.Correlation, Fonts = fonts };
    }
}
