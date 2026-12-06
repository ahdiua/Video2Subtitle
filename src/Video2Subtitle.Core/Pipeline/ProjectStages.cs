using Video2Subtitle.Core.Asr;
using Video2Subtitle.Core.Audio;
using Video2Subtitle.Core.Export;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Segmentation;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Pipeline;

internal sealed class ProjectStages(ProjectStore store, AppSettings settings) : IPipelineStages
{
    public IDisposable LockRun(string video)
    {
        var source = ProjectStore.SourceFile(video);
        return ProjectStore.Lock(store.GetPaths(source.FullName, source.Length), ".pipeline.lock");
    }

    public async Task<StageOutcome> ExecuteAsync(StageName stage, PipelineRun run, bool force,
        Action<int, int, string, decimal> report, CancellationToken ct)
    {
        string video = run.Video;
        var options = run.Options;
        void Count(int n, int m) => report(n, m, $"已完成 {n}/{m}", 0);
        void Log(string message) => report(0, 0, message, 0);

        switch (stage)
        {
            case StageName.Extract:
                var extractor = new AudioExtractor(new(settings), new ProcessRunner());
                var extraction = await new ProjectExtraction(store, extractor).ExtractAsync(video, null, force,
                    new InlineProgress<double>(p => Count((int)(100 * p), 100)), ct);
                return new(extraction.Skipped);
            case StageName.Vad:
                return new(await Transcription().RunVadAsync(video, force, ct));
            case StageName.Transcribe:
                var stt = await Transcription().RunSttAsync(video, force,
                    new InlineProgress<TranscriptionProgress>(p => report(p.Completed, p.Total, $"转写 {p.Completed}/{p.Total} 块", p.TotalCost)), ct);
                return new(stt.Skipped, OtherCost: stt.Cost);
            case StageName.Segment:
                var split = await new ProjectSegmentation(store, settings) { BatchProgress = Count }.RunAsync(video,
                    options.Preset, false, SplitFormat.Ids, force, ct, budget: run.Budget, correlationPrefix: run.Correlation);
                return new(split.Skipped);
            case StageName.Analyze:
                var analysis = await new ProjectAnalysis(store, settings) { PartProgress = Count }.RunAsync(video,
                    force, budget: run.Budget, correlationPrefix: run.Correlation, ct: ct);
                return new(analysis.Skipped);
            case StageName.Translate:
                var service = new ProjectTranslation(store, settings) { BatchProgress = Count };
                if (run.Mode == TranslationMode.Batch)
                {
                    var file = ProjectStore.SourceFile(video);
                    string log = store.GetPaths(file.FullName, file.Length).Llm;
                    string prefix = run.Correlation + "/batch";
                    try
                    {
                        var batch = await service.RunBatchAsync(video, options.NoWait, force, budget: run.Budget,
                            correlationPrefix: prefix, progress: Log, ct: ct);
                        return new(batch.Skipped, Waiting: batch.Cues == null);
                    }
                    finally
                    {
                        var (known, unknown) = await LlmCostBudget.ReadCostsAsync(log, prefix, batchOnly: true, CancellationToken.None);
                        run.Budget.RecordBatchCosts(known, unknown);
                    }
                }
                var translation = await service.RunAsync(video, force, budget: run.Budget, correlationPrefix: run.Correlation,
                    progress: Log, ct: ct);
                return new(translation.Skipped);
            case StageName.Export:
                var export = await new ProjectExport(store, settings).RunAsync(video, options.Export ?? new(), force, ct);
                return new(export.Skipped, Files: export.Files);
            default:
                throw new ArgumentOutOfRangeException(nameof(stage));
        }
    }

    private ProjectTranscription Transcription()
    {
        var tools = new ToolLocator(settings);
        var process = new ProcessRunner();
        return new(store, new AudioExtractor(tools, process), new SileroVad(tools, process), new OpenRouterTranscriber(settings), settings);
    }

    public async Task<bool> PrepareAsync(PipelineRun run, CancellationToken ct)
    {
        var options = run.Options;
        var source = ProjectStore.SourceFile(run.Video);
        var paths = store.GetPaths(source.FullName, source.Length);
        using var lease = ProjectStore.Lock(paths);
        var project = await store.OpenAsync(source, paths, ct);
        var updated = project.Options with
        {
            Preset = options.Preset ?? project.Options.Preset,
            SourceLanguage = options.SourceLanguage ?? project.Options.SourceLanguage,
            TargetLanguage = options.TargetLanguage ?? project.Options.TargetLanguage
        };
        bool collecting = run.Mode == TranslationMode.Batch && options.FromStage.HasValue && updated == project.Options &&
            project.PendingPipelineBatchFrom == options.FromStage && project.Stages.GetValueOrDefault(StageName.Translate)?.Status == StageStatus.Running;
        if (updated == project.Options) return collecting;
        project.Options = updated;
        project.PendingPipelineBatchFrom = null;
        await store.SaveLockedAsync(project, ct);
        return false;
    }

    public async Task SaveBatchCheckpointAsync(PipelineRun run, bool waiting, CancellationToken ct)
    {
        var source = ProjectStore.SourceFile(run.Video);
        var paths = store.GetPaths(source.FullName, source.Length);
        using var lease = await ProjectStore.LockAsync(paths, ct);
        var project = await ProjectStore.ReadSegmentedAsync(source, paths, ct);
        StageName? checkpoint = waiting ? run.Options.FromStage : null;
        if (project.PendingPipelineBatchFrom == checkpoint) return;
        project.PendingPipelineBatchFrom = checkpoint;
        await store.SaveLockedAsync(project, ct);
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
