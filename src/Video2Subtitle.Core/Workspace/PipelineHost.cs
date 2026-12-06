using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Export;
using Video2Subtitle.Core.Models;
using System.Diagnostics;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Workspace;

public sealed class PipelineHost(WorkspaceSettings? workspace = null)
{
    internal Func<ProjectStore, AppSettings, RunPlan, PipelineRunner> CreateRunner { get; init; } =
        (store, settings, reviewed) => new(settings, new ProjectStages(store, settings) { Reviewed = reviewed });
    private readonly object gate = new();
    private CancellationTokenSource? cancellation;
    private Task<PipelineResult>? active;
    public Task<PipelineResult>? Active { get { lock (gate) return active; } }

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

    internal async Task<PipelineResult> RunAsync(Func<CancellationToken, Task<PipelineResult>> run, CancellationToken ct)
    {
        Task<PipelineResult> task;
        using var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (gate)
        {
            if (workspace?.IsClosing == true) throw new InvalidOperationException("窗口正在关闭。");
            if (active != null) throw new InvalidOperationException("已有项目正在处理。");
            cancellation = source;
            task = active = Task.Run(() => run(source.Token), source.Token);
        }
        try { return await task; }
        finally { lock (gate) { active = null; cancellation = null; } }
    }

    public void Cancel() { lock (gate) cancellation?.Cancel(); }
}
