using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Export;
using Video2Subtitle.Core.Models;
using System.Diagnostics;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Workspace;

public sealed class PipelineHost(WorkspaceSettings? workspace = null)
{
    internal Func<ProjectStore, AppSettings, ProjectTranslation> CreateTranslation { get; init; } = (store, settings) => new(store, settings);
    internal Func<ProjectStore, AppSettings, RunPlan, PipelineRunner> CreateRunner { get; init; } =
        (store, settings, reviewed) => new(settings, new ProjectStages(store, settings) { Reviewed = reviewed });
    private readonly object gate = new();
    private CancellationTokenSource? cancellation;
    private Task<PipelineResult>? active;
    public Task<PipelineResult>? Active { get { lock (gate) return active; } }
    public event Action<bool>? RunningChanged;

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
