using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Video2Subtitle.Core.Asr;
using Video2Subtitle.Core.Audio;
using Video2Subtitle.Core.Export;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Segmentation;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Workspace;

namespace Video2Subtitle.Core.Pipeline;

internal sealed class ProjectStages(ProjectStore store, AppSettings settings) : IPipelineStages
{
    internal RunPlan? Reviewed { get; init; }
    internal IProcessRunner Process { get; init; } = new ProcessRunner();
    internal ITranscriber? Transcriber { get; init; }
    internal ILlmClient? Llm { get; init; }
    internal ProjectTranslation? TranslationService { get; init; }
    public IDisposable LockRun(string video)
    {
        var source = ProjectStore.SourceFile(video);
        return ProjectStore.Lock(store.GetPaths(source.FullName, source.Length), ".pipeline.lock");
    }

    public async Task<StageOutcome> ExecuteAsync(StageName stage, PipelineRun run, bool force,
        StageReporter report, CancellationToken ct)
    {
        string video = run.Video;
        var options = run.Options;
        void Count(int n, int m) => report(n, m, UiCulture.Format(Messages.Completed, n, m), 0);
        void Log(string message) => report(0, 0, message, 0);

        switch (stage)
        {
            case StageName.Extract:
                var extractor = new AudioExtractor(new(settings), Process);
                var extraction = await new ProjectExtraction(store, extractor).ExtractAsync(video, null, force,
                    new InlineProgress<double>(p => Count((int)(100 * p), 100)), ct);
                return new(extraction.Skipped);
            case StageName.Vad:
                return new(await Transcription().RunVadAsync(video, force, ct));
            case StageName.Transcribe:
                var stt = await Transcription(run.Budget.Limit != 0).RunSttAsync(video, force,
                    new InlineProgress<TranscriptionProgress>(p => report(p.Completed, p.Total, UiCulture.Format(Messages.TranscribingChunks, p.Completed, p.Total), p.TotalCost, PipelineSignal.Transcribing)), ct);
                return new(stt.Skipped, OtherCost: stt.Cost);
            case StageName.Segment:
                var split = await new ProjectSegmentation(store, settings, Llm) { BatchProgress = Count, LogProgress = run.LogProgress }.RunAsync(video,
                    options.Preset, false, SplitFormat.Ids, force, ct, budget: run.Budget, correlationPrefix: run.Correlation);
                return new(split.Skipped);
            case StageName.Analyze:
                var analysis = await new ProjectAnalysis(store, settings, Llm) { PartProgress = Count, LogProgress = run.LogProgress }.RunAsync(video,
                    force, budget: run.Budget, correlationPrefix: run.Correlation, ct: ct);
                return new(analysis.Skipped);
            case StageName.Translate:
                var service = TranslationService ?? new ProjectTranslation(store, settings, Llm) { BatchProgress = Count };
                if (run.Mode == TranslationMode.Batch)
                {
                    var file = ProjectStore.SourceFile(video);
                    string log = store.GetPaths(file.FullName, file.Length).Llm;
                    string prefix = run.Correlation + "/batch";
                    try
                    {
                        var batch = await service.RunBatchCoreAsync(video, options.NoWait, force, false, null, run.Budget,
                            prefix, Log, m => report(0, 0, m, 0, PipelineSignal.CloudProcessing), ct, run.LogProgress);
                        if (batch.Cues != null) Translated(batch.Cues, batch.Skipped);
                        return new(batch.Skipped, Waiting: batch.Cues == null);
                    }
                    finally
                    {
                        var (known, unknown) = await LlmCostBudget.ReadCostsAsync(log, prefix, batchOnly: true, CancellationToken.None);
                        run.Budget.RecordBatchCosts(known, unknown);
                    }
                }
                var translation = await service.RunOnlineAsync(video, run.Mode == TranslationMode.FullContext, force, budget: run.Budget, correlationPrefix: run.Correlation,
                    progress: Log, ct: ct, logProgress: run.LogProgress);
                Translated(translation.Cues, translation.Skipped);
                return new(translation.Skipped);
            case StageName.Export:
                var export = await new ProjectExport(store, settings) { ExpectedCuesHash = run.TranslatedCuesHash }
                    .RunAsync(video, options.Export ?? new(), force, ct);
                return new(export.Skipped, Files: export.Files);
            default:
                throw new ArgumentOutOfRangeException(nameof(stage));
        }

        void Translated(Cue[] cues, bool skipped)
        {
            if (!skipped || run.TranslatedCuesHash == null) run.TranslatedCuesHash = ProjectExport.CuesHash(cues);
        }
    }

    private ProjectTranscription Transcription(bool allowPaidRequests = true)
    {
        var tools = new ToolLocator(settings);
        return new(store, new AudioExtractor(tools, Process), new SileroVad(tools, Process), Transcriber ?? new OpenRouterTranscriber(settings), settings)
            { AllowPaidRequests = allowPaidRequests };
    }

    public async Task<StageName?> PrepareAsync(PipelineRun run, CancellationToken ct)
    {
        var options = run.Options;
        var source = ProjectStore.SourceFile(run.Video);
        var paths = store.GetPaths(source.FullName, source.Length);
        using var lease = ProjectStore.Lock(paths);
        var project = await store.OpenAsync(source, paths, ct);
        var updated = EffectiveOptions(project, options, settings);
        // 以锁内清单中的路由校验。已完成的翻译无需满足新执行方式的供应商条件。
        bool invalidKey = !SettingsChecks.ValidReference(settings.OpenRouterKeyRef) || !SettingsChecks.ValidReference(settings.AiStudio.ApiKey);
        LlmRoute[] routes = [updated.Translate, updated.Analyze, updated.Split];
        bool compatible = routes.Any(r => r.Provider == LlmProvider.OpenAiCompatible);
        bool agyMissing = routes.Any(r => r.Provider == LlmProvider.Antigravity) && !File.Exists(new ToolLocator(settings).Find("agy"));
        if (Reviewed != null || invalidKey || compatible || agyMissing || run.Mode == TranslationMode.Batch && updated.Translate.Provider != LlmProvider.Vertex)
        {
            var current = await new RunPlanner(store, settings).PlanAsync(run.Video, options, ct);
            if (Reviewed != null && !Reviewed.SameWork(current)) throw new InvalidOperationException(RunPlan.ChangedMessage);
            if (agyMissing && current.Stages.Any(stage => WorkspaceSettings.StageProvider(updated, stage) == LlmProvider.Antigravity))
                throw new InvalidOperationException(Messages.AntigravityNotFound);
            if ((Reviewed != null || invalidKey) && WorkspaceSettings.KeyErrorFor(settings, updated, current) is { Message.Length: > 0 } error)
                throw new InvalidOperationException(error.Message).WithFailure(error.Failure);
        }
        bool changed = updated != project.Options;
        project.Options = updated;
        var first = PrepareCheckpoint(run, project, source, ref changed);
        if (changed) await store.SaveLockedAsync(project, ct);
        return first;
    }

    internal static ProjectOptions EffectiveOptions(Project project, PipelineOptions options, AppSettings settings) =>
        project.Options with
        {
            Preset = options.Preset ?? project.Options.Preset,
            SourceLanguage = options.SourceLanguage ?? project.Options.SourceLanguage,
            AudioIndex = options.AudioIndex ?? project.Options.AudioIndex,
            Stt = options.Stt ?? (options.UseSettingsModels ? settings.Stt : project.Options.Stt),
            Split = options.Split ?? (options.UseSettingsModels ? settings.Split : project.Options.Split),
            Analyze = options.UseSettingsModels ? settings.Analyze : project.Options.Analyze,
            Translate = options.UseSettingsModels ? settings.Translate : project.Options.Translate,
            Layout = options.Export?.Layout ?? project.Options.Layout,
            ExportFormat = options.Export?.Format ?? project.Options.ExportFormat,
            TargetLanguage = options.TargetLanguage ?? project.Options.TargetLanguage
        };

    internal StageName? PrepareCheckpoint(PipelineRun run, Project project, FileInfo source, ref bool changed)
    {
        var options = run.Options;
        var updated = project.Options;
        StageName? first = options.FromStage;
        if (first.HasValue)
        {
            var output = options.Export ?? new();
            var effective = options with
            {
                Preset = updated.Preset, SourceLanguage = updated.SourceLanguage, TargetLanguage = updated.TargetLanguage,
                Batch = run.Mode == TranslationMode.Batch, Realtime = run.Mode == TranslationMode.Realtime,
                FullContext = run.Mode == TranslationMode.FullContext,
                Export = output with { Layout = output.Layout ?? settings.Layout, Style = output.Style ?? settings.StylePreset,
                    Out = ProjectExport.OutputFiles(source.FullName, output)[0] }
            };
            var inputs = new ForcedRunInputs(effective, project.VideoSize, project.VideoMtimeUtc.UtcTicks);
            run.OptionsHash = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(inputs, PipelineJson.Default.ForcedRunInputs)));
            var checkpoint = project.ForcedRun;
            if (checkpoint?.OptionsHash != run.OptionsHash)
            {
                bool legacyWaiting = !changed && checkpoint == null && run.Mode == TranslationMode.Batch &&
                    project.PendingPipelineBatchFrom == first && project.Stages.GetValueOrDefault(StageName.Translate)?.Status == StageStatus.Running;
                checkpoint = new(run.OptionsHash, legacyWaiting ? StageName.Export : first.Value);
                project.ForcedRun = checkpoint;
                project.PendingPipelineBatchFrom = null;
                changed = true;
            }
            first = checkpoint.NextStage;
            run.TranslatedCuesHash = checkpoint.TranslatedCuesHash;
            var state = project.Stages.GetValueOrDefault(checkpoint.NextStage);
            // 阶段已提交，但调用者可能还没来得及推进检查点。用执行前状态区分上一轮的 Done。
            // 全片上下文一旦进入本次强制翻译，已另开缓存目录；让 Translate 正常续跑，仍强制 Export。
            bool resumeChain = first == StageName.Translate && run.Mode == TranslationMode.FullContext &&
                state is { InputHash: not null, Status: StageStatus.Running or StageStatus.Pending or StageStatus.Failed };
            if (checkpoint.Started && state != checkpoint.Before &&
                (state?.Status == StageStatus.Done || resumeChain || first == StageName.Translate &&
                    run.Mode == TranslationMode.Batch && state?.Status == StageStatus.Running))
                first = first == StageName.Export ? null : first + 1;
        }
        return first;
    }

    public async Task SaveCheckpointAsync(PipelineRun run, StageName? nextStage, bool starting, CancellationToken ct)
    {
        var source = ProjectStore.SourceFile(run.Video);
        var paths = store.GetPaths(source.FullName, source.Length);
        using var lease = await ProjectStore.LockAsync(paths, ct);
        var project = await store.OpenAsync(source, paths, ct);
        project.ForcedRun = nextStage.HasValue ? new(run.OptionsHash!, nextStage.Value, starting,
            starting ? project.Stages.GetValueOrDefault(nextStage.Value) : null,
            nextStage == StageName.Export ? run.TranslatedCuesHash : null) : null;
        await store.SaveLockedAsync(project, ct);
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}

internal sealed record ForcedRunInputs(PipelineOptions Options, long VideoSize, long VideoMtime);

[JsonSerializable(typeof(ForcedRunInputs))]
internal partial class PipelineJson : JsonSerializerContext;
