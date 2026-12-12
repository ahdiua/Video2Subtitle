using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Export;
using Video2Subtitle.Core.Models;
using System.Diagnostics;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Editing;
using Video2Subtitle.Core.Llm;

namespace Video2Subtitle.Core.Workspace;

public sealed class PipelineHost(WorkspaceSettings? workspace = null)
{
    internal Func<ProjectStore, AppSettings, ProjectTranslation> CreateTranslation { get; init; } = (store, settings) => new(store, settings);
    internal Func<ProjectStore, AppSettings, ProjectAnalysis> CreateAnalysis { get; init; } = (store, settings) => new(store, settings);
    internal Func<ProjectStore, AppSettings, RunPlan, PipelineRunner> CreateRunner { get; init; } =
        (store, settings, reviewed) => new(settings, new ProjectStages(store, settings) { Reviewed = reviewed });
    private readonly object gate = new();
    private CancellationTokenSource? cancellation;
    private Task<PipelineResult>? active;
    public Task<PipelineResult>? Active { get { lock (gate) return active; } }
    public event Action<bool>? RunningChanged;

    public Task<BibleTranslationResult?> TranslateBibleAsync(ProjectSession session, AppSettings settings, BibleDocument reviewed,
        bool all, Func<string, Task<bool>> confirm, IProgress<PipelineProgress> progress, CancellationToken ct) =>
        TranslateBibleAsync(session, settings, reviewed, all, null, confirm, progress, ct);

    public async Task<BibleTranslationResult?> TranslateBibleAsync(ProjectSession session, AppSettings settings, BibleDocument reviewed,
        bool all, string? hint, Func<string, Task<bool>> confirm, IProgress<PipelineProgress> progress, CancellationToken ct)
    {
        var service = CreateTranslation(session.Store!, settings);
        BibleTranslationResult? result = null;
        await RunExclusiveAsync(async token =>
        {
            var timer = Stopwatch.StartNew();
            string estimate = reviewed.Estimate is decimal amount ? UiCulture.Format(Messages.EstimatedCost, amount) : Messages.CostEstimateUnavailable;
            if (!all || await confirm(UiCulture.Format(Messages.RetranslateTheEntireVideoAndKeepManuallyEdited, estimate)))
                result = await Task.Run(() => service.TranslateBibleAsync(reviewed, all, hint, progress, token), token);
            return new(PipelineOutcome.Completed, new Dictionary<StageName, StageStatus>(), result?.Cost ?? 0, 0, timer.Elapsed, []);
        }, ct);
        return result;
    }

    public async Task<bool> ReanalyzeAsync(ProjectSession session, AppSettings settings, BibleDocument reviewed,
        Func<string, Task<bool>> confirm, IProgress<PipelineProgress> progress, CancellationToken ct)
    {
        var store = session.Store!;
        bool ran = false;
        await RunExclusiveAsync(async token =>
        {
            var timer = Stopwatch.StartNew();
            var budget = LlmCostBudget.FromLimits(null, settings.MaxCostPerRun);
            if (await confirm(Messages.AnalyzingAgainWillReplaceYourEditsToThe))
                await Task.Run(async () =>
                {
                    var file = ProjectStore.SourceFile(reviewed.Project.VideoPath);
                    var paths = store.GetPaths(reviewed.Project);
                    using var run = ProjectStore.Lock(paths, ".pipeline.lock");
                    using var manifest = ProjectStore.Lock(paths);
                    var p = await store.ReadSegmentedAsync(file, paths, token);
                    var cues = await store.ReadCuesAsync(p, token);
                    string hash = File.Exists(paths.Bible) ? await EditorStore.FileHashAsync(paths.Bible, token) : "";
                    if (p.Id != reviewed.Project.Id || p.Options != reviewed.Project.Options || hash != reviewed.FileHash ||
                        ProjectExport.CuesHash(cues) != reviewed.CuesHash) throw BibleStore.Conflict();
                    progress.Report(new(StageName.Analyze, PipelineEvent.Started, 0, 1, 0, Messages.AnalyzingVideoAgain));
                    if (p.UsedBible == null && reviewed.Used != null) p.UsedBible = reviewed.Used;
                    await CreateAnalysis(store, settings).RunLockedAsync(p, paths, cues, true, false, null, budget,
                        Guid.NewGuid().ToString("N"), null, reviewed.FileHash, token, progress);
                    progress.Report(new(StageName.Analyze, PipelineEvent.Ended, 1, 1, budget.KnownCost, Messages.AnalysisComplete));
                    ran = true;
                }, token);
            return new(PipelineOutcome.Completed, new Dictionary<StageName, StageStatus>(), budget.KnownCost, 0, timer.Elapsed, []);
        }, ct);
        return ran;
    }

    public async Task<RetranslationResult> RetranslateAsync(ProjectSession session, AppSettings settings, int[] ids,
        string? hint, IProgress<PipelineProgress> progress, string reviewedHash, CancellationToken ct)
    {
        var video = session.Video ?? throw new InvalidOperationException(Messages.OpenAVideoFirst);
        var service = CreateTranslation(session.Store!, settings);
        RetranslationResult? result = null;
        await RunAsync(async token =>
        {
            var timer = Stopwatch.StartNew();
            result = await service.RetranslateAsync(video, ids, hint, null, progress, reviewedHash, token);
            return new(PipelineOutcome.Completed, new Dictionary<StageName, StageStatus>(), result.Cost, 0, timer.Elapsed, []);
        }, ct);
        return result!;
    }

    public Task<PipelineResult> RunAsync(ProjectSession session, AppSettings settings, PipelineOptions options,
        RunPlan reviewed, IProgress<PipelineProgress> progress, CancellationToken ct)
    {
        var recorded = session.Project?.Options ?? new();
        if ((workspace?.CheckRun(recorded, reviewed) ?? WorkspaceSettings.KeyErrorFor(settings, recorded, reviewed))
            is { Message.Length: > 0 } error)
            throw new InvalidOperationException(error.Message).WithFailure(error.Failure);
        var video = session.Video ?? throw new InvalidOperationException(Messages.OpenAVideoFirst);
        if (reviewed.First is null or StageName.Export)
        {
            var exporter = new ProjectExport(session.Store!, settings);
            return RunAsync(async token =>
            {
                var timer = Stopwatch.StartNew();
                progress.Report(new(StageName.Export, PipelineEvent.Started, 0, 1, 0, Messages.Start));
                var result = await exporter.ReexportAsync(video, options, reviewed, token);
                progress.Report(new(StageName.Export, PipelineEvent.Ended, 1, 1, 0, Messages.StageCompleted));
                return new(PipelineOutcome.Completed, new Dictionary<StageName, StageStatus> { [StageName.Export] = StageStatus.Done },
                    0, 0, timer.Elapsed, result.Files);
            }, ct);
        }
        var runner = CreateRunner(session.Store!, settings, reviewed);
        return RunAsync(token => runner.RunAsync(video, options, progress, token), ct);
    }

    public Task<PipelineResult> ExportEditorAsync(ProjectSession session, AppSettings settings, ExportOptions options,
        string fileHash, Func<string, Task<bool>> confirmOverwrite, CancellationToken ct)
    {
        string video = session.Video ?? throw new InvalidOperationException(Messages.OpenAVideoFirst);
        var exporter = new ProjectExport(session.Store!, settings);
        return RunExclusiveAsync(async token =>
        {
            var timer = Stopwatch.StartNew();
            IReadOnlyDictionary<string, string> confirmed = new Dictionary<string, string>();
            ExportResult result;
            while (true)
            {
                try
                {
                    result = await Task.Run(() => exporter.ExportEditorAsync(video, options, fileHash, confirmed, token), token);
                    break;
                }
                catch (ExportConfirmationRequired ex)
                {
                    if (!await confirmOverwrite(ex.Message)) throw new OperationCanceledException(Messages.ExportCanceled2);
                    confirmed = ex.Conflicts;
                }
            }
            return new(PipelineOutcome.Completed, new Dictionary<StageName, StageStatus> { [StageName.Export] = StageStatus.Done },
                0, 0, timer.Elapsed, result.Files);
        }, ct);
    }

    internal Task<PipelineResult> RunAsync(Func<CancellationToken, Task<PipelineResult>> run, CancellationToken ct) =>
        RunExclusiveAsync(token => Task.Run(() => run(token), token), ct);

    private async Task<PipelineResult> RunExclusiveAsync(Func<CancellationToken, Task<PipelineResult>> run, CancellationToken ct)
    {
        var completion = new TaskCompletionSource<PipelineResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (gate)
        {
            if (workspace?.IsClosing == true) throw new InvalidOperationException(Messages.TheWindowIsClosing);
            if (active != null) throw new InvalidOperationException(Messages.AnotherProjectIsAlreadyBeingProcessed);
            cancellation = source;
            active = completion.Task;
        }
        try
        {
            RunningChanged?.Invoke(true);
            var result = await run(source.Token);
            completion.SetResult(result);
            return result;
        }
        catch (OperationCanceledException) { completion.TrySetCanceled(); throw; }
        catch (Exception ex)
        {
            completion.TrySetException(ex);
            _ = completion.Task.Exception;
            throw;
        }
        finally
        {
            lock (gate) { active = null; cancellation = null; }
            RunningChanged?.Invoke(false);
        }
    }

    public async Task<SubtitleAnnotation?> SuggestAnnotationAsync(ProjectStore store, AppSettings settings,
        Project project, Cue[] cues, int id, string? focus, PipelineOptions options, CancellationToken ct)
    {
        SubtitleAnnotation? suggestion = null;
        await RunAsync(async token =>
        {
            var timer = Stopwatch.StartNew();
            var budget = LlmCostBudget.FromLimits(options.MaxCost, settings.MaxCostPerRun);
            suggestion = await new ProjectAnnotations(store, settings).SuggestAsync(project, cues, id, focus, options, token, budget);
            return new(PipelineOutcome.Completed, new Dictionary<StageName, StageStatus> { [StageName.Annotate] = StageStatus.Done },
                budget.KnownCost, budget.UnknownRows, timer.Elapsed, []);
        }, ct);
        return suggestion;
    }

    public void Cancel() { lock (gate) cancellation?.Cancel(); }
}
