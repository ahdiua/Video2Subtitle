using Video2Subtitle.Core.Export;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Segmentation;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Workspace;

internal enum InputChange { Upstream, Forced, TargetLanguage, SourceLanguage, AudioTrack, Preset }

public sealed record RunPlan(StageName[] Stages, bool WaitingForBatch, bool ResumeExtract = false)
{
    internal static string ChangedMessage => Messages.ProjectContentChangedConfirmTheProcessingStepsAgain;
    internal bool SameWork(RunPlan other) => Stages.SequenceEqual(other.Stages) && Applicable.SequenceEqual(other.Applicable) &&
        PaidReruns.SequenceEqual(other.PaidReruns) &&
        SubscriptionReruns.SequenceEqual(other.SubscriptionReruns) &&
        WaitingForBatch == other.WaitingForBatch && PlannedOptions == other.PlannedOptions && Change == other.Change && GlossaryChanged == other.GlossaryChanged &&
        ReplacedEditCount == other.ReplacedEditCount &&
        MissingIds.SequenceEqual(other.MissingIds);

    public StageName[] Applicable { get; init; } = StageApplicability.All;
    internal ProjectOptions? PlannedOptions { get; init; }
    internal InputChange Change { get; init; }
    internal bool GlossaryChanged { get; init; }
    public string RerunReason { get; init; } = "";
    internal string? CuesHash { get; init; }
    public StageName[] PaidReruns { get; init; } = [];
    public StageName[] SubscriptionReruns { get; init; } = [];
    public int[] MissingIds { get; init; } = [];
    public int ReplacedEditCount { get; init; }
    public StageName? First => Stages.Length == 0 ? null : Stages[0];
    public string StartText => First switch
    {
        StageName.Extract => ResumeExtract ? Messages.ResumeAudioExtraction : Messages.StartProcessing,
        StageName.Export or null => Messages.ExportAgain,
        StageName.Translate when WaitingForBatch => Messages.CollectBatchResults,
        StageName.Translate when MissingIds.Length > 0 => UiCulture.Format(Messages.MissingCuesToTranslate, MissingIds.Length),
        { } stage => UiCulture.Format(Messages.ResumeAt, WorkspaceProgress.Name(stage))
    };
}

public sealed class RunPlanner(ProjectStore store, AppSettings settings)
{
    // 各阶段成功写回时都会使后续阶段失效。第一个未命中之后不再读取旧产物。
    public async Task<RunPlan> PlanAsync(string video, PipelineOptions options, CancellationToken ct)
    {
        var plan = await PlanStagesAsync(video, options, ct);
        if (!plan.Stages.Contains(StageName.Segment)) return plan;
        var file = ProjectStore.SourceFile(video);
        var paths = store.GetPaths(file.FullName, file.Length);
        if (!File.Exists(paths.Cues) || !File.Exists(paths.Manifest)) return plan;
        var project = await store.ReadManifestAsync(paths, file.FullName, false, ct);
        var changed = project.EditorChangedIds.ToHashSet();
        // 同时验证待合并的字幕，避免转写付费后才发现损坏。
        var previous = await ProjectSegmentation.ReadMergeSourceAsync(paths, ct);
        changed.UnionWith(previous.Where(c => c.Flags.HasFlag(CueFlags.Edited) || c.Annotation?.Manual == true).Select(c => c.Id));
        return changed.Count == 0 ? plan : plan with { ReplacedEditCount = changed.Count,
            RerunReason = UiCulture.Format(Messages.RunningSegmentationAgainWillReplaceManualEditsIn, plan.RerunReason, changed.Count) };
    }

    private async Task<RunPlan> PlanStagesAsync(string video, PipelineOptions options, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var budget = LlmCostBudget.FromLimits(options.MaxCost, settings.MaxCostPerRun);
        var mode = settings.SelectTranslationMode(options.Batch, options.Realtime, options.FullContext);
        Project? p = null;
        ProjectOptions? saved = null, updated = null;
        var file = ProjectStore.SourceFile(video);
        var paths = store.GetPaths(file.FullName, file.Length);
        bool waiting = false, resumeExtract = false;
        LlmRoute? collectionRoute = null;
        var output = options.Export ?? new();
        StageName[] applicable;
        if (!File.Exists(paths.Manifest))
        {
            applicable = StageApplicability.ForProject(null, settings, options);
            StageApplicability.ValidateFromStage(options.FromStage, applicable);
            AssStyle.Load(output.Style ?? settings.NewProjectStyle ?? settings.StylePreset);
            return From(StageName.Extract);
        }
        p = await store.ReadManifestAsync(paths, file.FullName, false, ct);
        AssStyle.Load(ProjectExport.StylePreset(p.Options, settings, output));
        updated = ProjectStages.EffectiveOptions(p, options);
        var batch = await ProjectOverview.ReadBatchCollectionAsync(paths, p, ct);
        waiting = batch.Waiting;
        if (waiting)
        {
            mode = TranslationMode.Batch;
            collectionRoute = batch.ReceiptRoute ?? updated.Translate;
        }
        applicable = StageApplicability.ForProject(p, settings, options, waiting);
        StageApplicability.ValidateFromStage(options.FromStage, applicable);
        if (p.VideoMtimeUtc != file.LastWriteTimeUtc || p.VideoSize != file.Length) return From(StageName.Extract);
        resumeExtract = p.Stages.GetValueOrDefault(StageName.Extract) is { Status: not StageStatus.Done, InputHash: not null };
        saved = p.Options;
        bool changed = updated != p.Options;
        p.Options = updated;
        var run = new PipelineRun(video, options, mode, new LlmCostBudget(), "") { ApplicableStages = applicable };
        var force = new ProjectStages(store, settings).PrepareCheckpoint(run, p, file, ref changed);

        string audio = ProjectExtraction.InputHash(p, updated.AudioIndex);
        if (force == StageName.Extract || !ProjectExtraction.IsCurrent(p, new(paths.Audio), audio)) return From(StageName.Extract);
        string vadHash = ProjectTranscription.VadHash(audio, new());
        if (force == StageName.Vad || await ProjectTranscription.ReadVadCacheAsync(p, paths, vadHash, ct) is not { } vad) return From(StageName.Vad);
        var (_, sttHash) = ProjectTranscription.SttInputs(p, settings, vadHash, new());
        if (force == StageName.Transcribe || await ProjectTranscription.ReadTokenCacheAsync(p, paths, store, sttHash, ct) is not { } tokens)
            return From(StageName.Transcribe);

        var preset = updated.Preset;
        var timing = preset == Preset.Anime ? settings.Anime : settings.Lecture;
        var stage = p.Stages.GetValueOrDefault(StageName.Segment);
        if (force == StageName.Segment || stage?.Status != StageStatus.Done || !File.Exists(paths.Cues)) return From(StageName.Segment);
        var groups = ProjectSegmentation.Groups(tokens, timing);
        var split = ProjectSegmentation.Inputs(tokens, vad, timing, LlmSplitter.LoadPrompt(SplitFormat.Ids),
            updated.Split, SplitFormat.Ids, groups, p.Media);
        if (!ProjectSegmentation.IsCurrent(stage, paths, ProjectSegmentation.InputHash(split), split, preset, timing))
            return From(StageName.Segment);

        var cues = await store.ReadCuesAsync(p, ct);
        FilmBible? reference = null;
        bool needAnalyze = applicable.Contains(StageName.Analyze);
        bool needTranslate = applicable.Contains(StageName.Translate);
        bool needProofread = applicable.Contains(StageName.Proofread);
        if (needAnalyze)
        {
            if (force == StageName.Analyze || !File.Exists(paths.Bible)) return From(StageName.Analyze);
            var bible = reference = await store.ReadBibleAsync(p, ct);
            var (_, _, analysis) = ProjectAnalysis.Inputs(updated.TargetLanguage, cues, updated.Analyze);
            if (needTranslate)
            {
                bool changedBible = p.UsedBible != null && Editing.BibleStore.Digest(p.UsedBible.Bible) != Editing.BibleStore.Digest(bible);
                var route = ProjectRoutes.Request(settings, StageName.Translate, collectionRoute);
                RunPlan BibleHint(RunPlan result) => changedBible ? result with
                {
                    GlossaryChanged = true,
                    RerunReason = UiCulture.Format(Messages.GlossaryChangedHint, result.RerunReason),
                    PaidReruns = p.UsedBible != null && !route.Provider.UsesSubscription()
                        ? result.PaidReruns.Append(StageName.Translate).Distinct().ToArray() : result.PaidReruns,
                    SubscriptionReruns = p.UsedBible != null && route.Provider.UsesSubscription()
                        ? result.SubscriptionReruns.Append(StageName.Translate).Distinct().ToArray() : result.SubscriptionReruns
                } : result;
                if (!ProjectAnalysis.InspectExisting(p, bible, ref analysis, out var manual))
                {
                    if (manual && p.UsedBible == null) changedBible = true;
                    // 旧版清单可能尚未采纳人工参考；实际 Analyze 在这种情况下只做本地收尾。
                    return BibleHint(From(manual ? StageName.Translate : StageName.Analyze));
                }

                if (force == StageName.Translate || waiting || !await ProjectTranslation.MatchesInputsAsync(p, paths, cues, bible, updated.Translate, timing,
                    mode == TranslationMode.Batch, ct))
                    return BibleHint(From(StageName.Translate));

                int[] missing = cues.Where(ProjectTranslation.IsMissing).Select(c => c.Id).ToArray();
                if (missing.Length > 0)
                    return From(StageName.Translate, true) with { MissingIds = missing, RerunReason = UiCulture.Format(Messages.MissingCuesToTranslate, missing.Length) };
            }
            else if (!ProjectAnalysis.InspectExisting(p, bible, ref analysis, out var manual) && !manual)
            {
                return From(StageName.Analyze);
            }
        }
        else if (needTranslate)
        {
            if (force == StageName.Translate || waiting) return From(StageName.Translate);
        }

        if (needProofread)
        {
            string segmentHash = stage!.InputHash ?? "";
            if (force == StageName.Proofread || !ProjectProofreading.IsCurrent(p, segmentHash))
                return From(StageName.Proofread);
        }

        if (applicable.Contains(StageName.Annotate) && (force == StageName.Annotate ||
            !new ProjectAnnotations(store, settings).Current(p, cues, reference, options)))
            return From(StageName.Annotate);

        var export = ProjectExport.Inputs(p, settings, output, ProjectExport.CuesHash(cues));
        if (force == StageName.Export || !(await ProjectExport.InspectOutputsAsync(p, export, ProjectExport.InputHash(export), store.IgnorePathCase, ct)).Current)
            return From(StageName.Export) with { CuesHash = export.CuesHash };
        return new([], false) { Applicable = applicable, CuesHash = export.CuesHash, PlannedOptions = updated };

        RunPlan From(StageName first, bool fill = false)
        {
            if (waiting && first < StageName.Translate)
                throw new InvalidOperationException(Messages.CollectOrCancelTheExistingBatchJobFirst);
            applicable = StageApplicability.ForProject(p, settings, options, waiting, first);
            var stages = applicable.Where(s => s >= first).ToArray();
            var recorded = updated ?? new ProjectOptions();
            var planned = ProjectRoutes.Planned(recorded, settings, options, stages, collectionRoute);
            if (stages.Contains(StageName.Translate) && !fill)
                settings.ResolveTranslationMode(mode == TranslationMode.Batch, mode == TranslationMode.Realtime, planned.Translate,
                    mode == TranslationMode.FullContext);
            foreach (var stage in stages.Where(ProjectRoutes.IsLlmStage))
            {
                if (waiting && stage == StageName.Translate) continue;
                settings.OpenAiCompatible.CheckRoute(ProjectRoutes.ForStage(planned, stage), budget.IsLimited);
            }
            var reruns = stages.Where(s => s is >= StageName.Transcribe and <= StageName.Annotate &&
                p?.Stages.GetValueOrDefault(s)?.Status == StageStatus.Done).ToArray();
            bool UsesSubscription(StageName s) => s != StageName.Transcribe &&
                ProjectRoutes.ForStage(planned, s).Provider.UsesSubscription();
            var change = saved?.TargetLanguage != updated?.TargetLanguage ? InputChange.TargetLanguage :
                saved?.SourceLanguage != updated?.SourceLanguage ? InputChange.SourceLanguage :
                saved?.AudioIndex != updated?.AudioIndex ? InputChange.AudioTrack :
                saved?.Preset != updated?.Preset ? InputChange.Preset :
                options.FromStage.HasValue ? InputChange.Forced : InputChange.Upstream;
            return new(stages, waiting, resumeExtract)
            {
                Applicable = applicable,
                PlannedOptions = planned,
                Change = change,
                RerunReason = change switch
                {
                    InputChange.TargetLanguage => Messages.TargetLanguageChanged,
                    InputChange.SourceLanguage => Messages.SourceLanguageChanged,
                    InputChange.AudioTrack => Messages.AudioTrackChanged,
                    InputChange.Preset => Messages.PresetChanged,
                    InputChange.Forced => UiCulture.Format(Messages.RerunFromRequestedStage, WorkspaceProgress.Name(options.FromStage!.Value)),
                    _ => UiCulture.Format(Messages.UpstreamChanged, WorkspaceProgress.Name(first))
                },
                PaidReruns = reruns.Where(s => !UsesSubscription(s)).ToArray(),
                SubscriptionReruns = reruns.Where(UsesSubscription).ToArray()
            };
        }
    }
}
