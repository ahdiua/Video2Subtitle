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
            string estimate = reviewed.Estimate is decimal amount ? $"预计费用 ${amount:0.####}" : "无法估算";
            if (!all || await confirm($"将重译全片并保留人工译文。{estimate}。"))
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
            var budget = settings.MaxCostPerRun > 0 ? new LlmCostBudget(settings.MaxCostPerRun) : new LlmCostBudget();
            if (await confirm("重新分析会覆盖当前概要、人物和术语的手工改动，并产生模型费用。"))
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
                    progress.Report(new(StageName.Analyze, PipelineEvent.Started, 0, 1, 0, "正在重新分析全片"));
                    if (p.UsedBible == null && reviewed.Used != null) p.UsedBible = reviewed.Used;
                    await CreateAnalysis(store, settings).RunLockedAsync(p, paths, cues, true, false, null, budget,
                        Guid.NewGuid().ToString("N"), null, reviewed.FileHash, token);
                    progress.Report(new(StageName.Analyze, PipelineEvent.Ended, 1, 1, budget.KnownCost, "全片分析完成"));
                    ran = true;
                }, token);
            return new(PipelineOutcome.Completed, new Dictionary<StageName, StageStatus>(), budget.KnownCost, 0, timer.Elapsed, []);
        }, ct);
        return ran;
    }

    public async Task<RetranslationResult> RetranslateAsync(ProjectSession session, AppSettings settings, int[] ids,
        string? hint, IProgress<PipelineProgress> progress, string reviewedHash, CancellationToken ct)
    {
        var video = session.Video ?? throw new InvalidOperationException("请先打开视频。");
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
        var error = workspace?.RunErrorFor(session.Project?.Options ?? new(), reviewed);
        if (!string.IsNullOrEmpty(error)) throw new InvalidOperationException(error);
        var video = session.Video ?? throw new InvalidOperationException("请先打开视频。");
        if (reviewed.First is null or StageName.Export)
        {
            var exporter = new ProjectExport(session.Store!, settings);
            return RunAsync(async token =>
            {
                var timer = Stopwatch.StartNew();
                progress.Report(new(StageName.Export, PipelineEvent.Started, 0, 1, 0, "开始"));
                var result = await exporter.ReexportAsync(video, options, reviewed, token);
                progress.Report(new(StageName.Export, PipelineEvent.Ended, 1, 1, 0, "完成"));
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
        string video = session.Video ?? throw new InvalidOperationException("请先打开视频。");
        var exporter = new ProjectExport(session.Store!, settings);
        return RunExclusiveAsync(async token =>
        {
            var timer = Stopwatch.StartNew();
            Task<ExportResult> Export(ExportOptions choice) =>
                Task.Run(() => exporter.ExportEditorAsync(video, choice, fileHash, token), token);
            ExportResult result;
            try { result = await Export(options); }
            catch (InvalidOperationException ex) when (!options.Overwrite && ProjectExport.RequiresOverwrite(ex))
            {
                if (!await confirmOverwrite(ex.Message)) throw new OperationCanceledException("已取消导出。");
                result = await Export(options with { Overwrite = true });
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
            if (workspace?.IsClosing == true) throw new InvalidOperationException("窗口正在关闭。");
            if (active != null) throw new InvalidOperationException("已有项目正在处理。");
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

    public void Cancel() { lock (gate) cancellation?.Cancel(); }
}
