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
                    new InlineProgress<TranscriptionProgress>(p =>
                    {
                        run.SttUnknownCostRequests = p.UnknownCostRequests;
                        report(p.Completed, p.Total, UiCulture.Format(Messages.TranscribingChunks, p.Completed, p.Total), p.TotalCost, PipelineSignal.Transcribing);
                    }),
                    options.Stt, ct);
                return new(stt.Skipped, OtherCost: stt.Cost);
            case StageName.Segment:
                var split = await new ProjectSegmentation(store, settings, Llm) { BatchProgress = Count, LogProgress = run.LogProgress }.RunAsync(video,
                    options.Preset, false, SplitFormat.Ids, force, ct, routeOverride: options.Split, budget: run.Budget, correlationPrefix: run.Correlation);
                return new(split.Skipped);
            case StageName.Analyze:
                var analysis = await new ProjectAnalysis(store, settings, Llm)
                {
                    PartProgress = Count, LogProgress = run.LogProgress, WebSearch = options.AnalyzeWebSearch
                }.RunAsync(video, force, budget: run.Budget, correlationPrefix: run.Correlation, ct: ct);
                return new(analysis.Skipped);
            case StageName.Translate:
                var service = TranslationService ?? new ProjectTranslation(store, settings, Llm)
                    { BatchProgress = Count, AnalyzeWebSearch = options.AnalyzeWebSearch };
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
            case StageName.Proofread:
                var proofread = await new ProjectProofreading(store, settings, Llm)
                    { BatchProgress = Count, AnalyzeWebSearch = options.AnalyzeWebSearch }.RunAsync(video,
                    force, budget: run.Budget, correlationPrefix: run.Correlation, progress: Log, ct: ct, logProgress: run.LogProgress);
                Translated(proofread.Cues, proofread.Skipped);
                return new(proofread.Skipped);
            case StageName.Annotate:
                var notes = await new ProjectAnnotations(store, settings, Llm).GenerateAsync(video, options, force,
                    run.Budget, run.Correlation, run.TranslatedCuesHash, Count, run.LogProgress, ct);
                Translated(notes.Cues, notes.Skipped);
                return new(notes.Skipped);
            case StageName.Export:
                var export = await new ProjectExport(store, settings) { ExpectedCuesHash = run.TranslatedCuesHash }
                    .RunAsync(video, options.Export ?? new(), force, ct);
                return new(export.Skipped, Files: export.Files) { Fonts = export.Fonts };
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

    public async Task<StageName[]> ApplicableStagesAsync(PipelineRun run, CancellationToken ct)
    {
        try { return (await new RunPlanner(store, settings).PlanAsync(run.Video, run.Options, ct)).Applicable; }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 由 PrepareAsync 在阶段生命周期内报告具体预检错误。
        }
        var source = ProjectStore.SourceFile(run.Video);
        var paths = store.GetPaths(source.FullName, source.Length);
        Project? project = null;
        bool waiting = false;
        if (File.Exists(paths.Manifest))
        {
            try
            {
                project = await store.ReadManifestAsync(paths, source.FullName, false, ct);
                waiting = await ProjectOverview.HasBatchAsync(paths, project, ct);
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                // 损坏或不匹配的清单交由 PrepareAsync 在阶段生命周期内报告。
            }
        }
        return StageApplicability.ForProject(project, settings, run.Options, waiting);
    }

    public async Task<StageName?> PrepareAsync(PipelineRun run, CancellationToken ct)
    {
        var options = run.Options;
        var source = ProjectStore.SourceFile(run.Video);
        var paths = store.GetPaths(source.FullName, source.Length);
        using var lease = ProjectStore.Lock(paths);
        var current = await new RunPlanner(store, settings).PlanAsync(run.Video, options, ct);
        if (!run.ApplicableStages.SequenceEqual(current.Applicable) || Reviewed != null && !Reviewed.SameWork(current))
            throw new InvalidOperationException(RunPlan.ChangedMessage);
        if (WorkspaceSettings.KeyErrorFor(settings, new(), current) is { Message.Length: > 0 } error)
            throw new InvalidOperationException(error.Message).WithFailure(error.Failure);

        // 先做本地能力与登录预检，避免先付费转写再发现 CLI 不可用。只检查本次要跑的路由。
        if (Llm == null && current.PlannedOptions is { } planned)
        {
            var routes = current.Stages.Where(ProjectRoutes.IsLlmStage).Select(s => ProjectRoutes.ForStage(planned, s)).ToArray();
            if (routes.Any(r => r.Provider == LlmProvider.Codex))
            {
                foreach (var route in routes.Where(r => r.Provider == LlmProvider.Codex)) route.ValidateCliRoute();
                SettingsLimits.ValidateCodex(settings.Codex);
                await CodexCli.CheckLoginAsync(settings, Process, ct);
            }
            if (routes.Any(r => r.Provider == LlmProvider.Antigravity))
                await AntigravityCli.SupportsTranslationAgentAsync(new ToolLocator(settings).Require("agy"), settings.Proxy, Process, ct);
        }
        if (current.WaitingForBatch) run.Mode = TranslationMode.Batch;
        var project = await store.OpenAsync(source, paths, ct);
        var updated = EffectiveOptions(project, options);
        bool changed = updated != project.Options;
        project.Options = updated;
        var first = PrepareCheckpoint(run, project, source, ref changed);
        if (changed) await store.SaveLockedAsync(project, ct);
        return first;
    }

    internal static ProjectOptions EffectiveOptions(Project project, PipelineOptions options) =>
        project.Options with
        {
            Preset = options.Preset ?? project.Options.Preset,
            SourceLanguage = options.SourceLanguage ?? project.Options.SourceLanguage,
            AudioIndex = options.AudioIndex ?? project.Options.AudioIndex,
            Layout = options.Export?.Layout ?? project.Options.Layout,
            Style = options.Export?.Style ?? project.Options.Style,
            ExportFormat = options.Export?.Format ?? project.Options.ExportFormat,
            TargetLanguage = options.TargetLanguage ?? project.Options.TargetLanguage,
            Annotations = options.Annotations,
            AnnotationsRight = options.AnnotationsRight,
            HideAnnotations = options.Export?.HideAnnotations ?? project.Options.HideAnnotations,
            SrtAnnotations = options.Export?.SrtAnnotations ?? project.Options.SrtAnnotations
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
                Export = output with { Layout = StageApplicability.EffectiveLayout(updated, settings, output), Style = ProjectExport.StylePreset(updated, settings, output),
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
            var applicable = run.ApplicableStages;
            first = checkpoint.NextStage;
            if (!applicable.Contains(first.Value))
                first = applicable.Where(s => s >= first.Value).Cast<StageName?>().FirstOrDefault();
            run.TranslatedCuesHash = checkpoint.TranslatedCuesHash;
            if (first.HasValue)
            {
                var state = project.Stages.GetValueOrDefault(first.Value);
                // 阶段已提交，但调用者可能还没来得及推进检查点。用执行前状态区分上一轮的 Done。
                // 已进入本轮缓存代的阶段正常续跑，之后的阶段仍强制执行。旧转写和断句检查点无代号，不认领历史缓存。
                bool resume = state is { InputHash: not null, Status: StageStatus.Running or StageStatus.Pending or StageStatus.Failed }
                    && first switch
                    {
                        StageName.Transcribe => project.TranscriptionCacheGeneration != Guid.Empty,
                        StageName.Segment => project.SegmentationCacheGeneration != Guid.Empty,
                        StageName.Translate => run.Mode != TranslationMode.Batch,
                        StageName.Proofread or StageName.Annotate => true,
                        _ => false
                    };
                if (checkpoint.Started && state != checkpoint.Before &&
                    (state?.Status == StageStatus.Done || resume || first == StageName.Translate &&
                        run.Mode == TranslationMode.Batch && state?.Status == StageStatus.Running))
                    first = StageApplicability.NextStage(applicable, first.Value);
            }
        }
        return first;
    }

    public async Task SaveCheckpointAsync(PipelineRun run, StageName? nextStage, bool starting, CancellationToken ct)
    {
        var source = ProjectStore.SourceFile(run.Video);
        var paths = store.GetPaths(source.FullName, source.Length);
        using var lease = await ProjectStore.LockAsync(paths, ct);
        var project = await store.OpenAsync(source, paths, ct);
        if (nextStage == null && project.ForcedRun == null) return;
        project.ForcedRun = nextStage.HasValue ? new(run.OptionsHash!, nextStage.Value, starting,
            starting ? project.Stages.GetValueOrDefault(nextStage.Value) : null,
            nextStage is StageName.Export or StageName.Annotate ? run.TranslatedCuesHash : null) : null;
        await store.SaveLockedAsync(project, ct);
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}

internal sealed record ForcedRunInputs(PipelineOptions Options, long VideoSize, long VideoMtime);

// 保持 StageName 插入 Proofread 之前已有阶段的整数编码，确保旧强制运行检查点哈希不变。
internal sealed class ForcedRunStageConverter : JsonConverter<StageName>
{
    public override StageName Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.GetInt32() switch
        {
            0 => StageName.Extract,
            1 => StageName.Vad,
            2 => StageName.Transcribe,
            3 => StageName.Segment,
            4 => StageName.Analyze,
            5 => StageName.Translate,
            6 => StageName.Export,
            7 => StageName.Proofread,
            8 => StageName.Annotate,
            var value => (StageName)value
        };

    public override void Write(Utf8JsonWriter writer, StageName value, JsonSerializerOptions options) =>
        writer.WriteNumberValue(value switch
        {
            StageName.Extract => 0,
            StageName.Vad => 1,
            StageName.Transcribe => 2,
            StageName.Segment => 3,
            StageName.Analyze => 4,
            StageName.Translate => 5,
            StageName.Export => 6,
            StageName.Proofread => 7,
            StageName.Annotate => 8,
            _ => (int)value
        });
}

[JsonSourceGenerationOptions(Converters = [typeof(ForcedRunStageConverter)])]
[JsonSerializable(typeof(ForcedRunInputs))]
internal partial class PipelineJson : JsonSerializerContext;
