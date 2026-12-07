using Video2Subtitle.Core.Export;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Segmentation;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Workspace;

internal enum InputChange { Upstream, TargetLanguage, SourceLanguage, AudioTrack, Preset }

public sealed record RunPlan(StageName[] Stages, bool WaitingForBatch, bool ResumeExtract = false)
{
    internal static string ChangedMessage => Messages.ProjectContentChangedConfirmTheProcessingStepsAgain;
    internal bool SameWork(RunPlan other) => Stages.SequenceEqual(other.Stages) && PaidReruns.SequenceEqual(other.PaidReruns) &&
        SubscriptionReruns.SequenceEqual(other.SubscriptionReruns) &&
        WaitingForBatch == other.WaitingForBatch && PlannedOptions == other.PlannedOptions && Change == other.Change && GlossaryChanged == other.GlossaryChanged &&
        ReplacedEditCount == other.ReplacedEditCount &&
        MissingIds.SequenceEqual(other.MissingIds);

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
    public async Task<Project> ApplySettingsModelsAsync(string video, PipelineOptions options, RunPlan reviewed, CancellationToken ct)
    {
        var file = ProjectStore.SourceFile(video);
        var paths = store.GetPaths(file.FullName, file.Length);
        using var run = ProjectStore.Lock(paths, ".pipeline.lock");
        using var lease = ProjectStore.Lock(paths);
        var next = await PlanAsync(video, options with { UseSettingsModels = true }, ct);
        if (!reviewed.SameWork(next)) throw new InvalidOperationException(RunPlan.ChangedMessage);
        var project = await store.OpenAsync(file, paths, ct);
        project.Options = ProjectStages.EffectiveOptions(project, new() { UseSettingsModels = true }, settings);
        await store.SaveLockedAsync(project, ct);
        return project;
    }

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
        try { changed.UnionWith((await store.ReadCuesAsync(project, ct)).Where(c => c.Flags.HasFlag(CueFlags.Edited)).Select(c => c.Id)); }
        catch (System.Text.Json.JsonException) { /* 损坏的产物仍允许重新断句。 */ }
        return changed.Count == 0 ? plan : plan with { ReplacedEditCount = changed.Count,
            RerunReason = UiCulture.Format(Messages.RunningSegmentationAgainWillReplaceManualEditsIn, plan.RerunReason, changed.Count) };
    }

    private async Task<RunPlan> PlanStagesAsync(string video, PipelineOptions options, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var budget = LlmCostBudget.FromLimits(options.MaxCost, settings.MaxCostPerRun);
        var mode = settings.SelectTranslationMode(options.Batch, options.Realtime, options.FullContext);
        var route = settings.Translate;
        Project? p = null;
        ProjectOptions? saved = null, updated = null;
        var file = ProjectStore.SourceFile(video);
        var paths = store.GetPaths(file.FullName, file.Length);
        bool waiting = false, resumeExtract = false;
        if (!File.Exists(paths.Manifest)) return From(StageName.Extract);
        p = await store.ReadManifestAsync(paths, file.FullName, false, ct);
        updated = ProjectStages.EffectiveOptions(p, options, settings);
        route = updated.Translate;
        foreach (var pinned in new[] { updated.Split, updated.Analyze, updated.Translate })
            settings.OpenAiCompatible.CheckIdentity(pinned);
        if (p.VideoMtimeUtc != file.LastWriteTimeUtc || p.VideoSize != file.Length) return From(StageName.Extract);
        resumeExtract = p.Stages.GetValueOrDefault(StageName.Extract) is { Status: not StageStatus.Done, InputHash: not null };
        waiting = mode == TranslationMode.Batch && await ProjectOverview.HasBatchAsync(paths, p, ct);
        saved = p.Options;
        bool changed = updated != p.Options;
        p.Options = updated;
        var run = new PipelineRun(video, options, mode, new LlmCostBudget(), "");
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
        if (force == StageName.Analyze || !File.Exists(paths.Bible)) return From(StageName.Analyze);
        var bible = await store.ReadBibleAsync(p, ct);
        var (_, _, analysis) = ProjectAnalysis.Inputs(updated.TargetLanguage, cues, updated.Analyze);
        bool changedBible = p.UsedBible != null && Editing.BibleStore.Digest(p.UsedBible.Bible) != Editing.BibleStore.Digest(bible);
        RunPlan BibleHint(RunPlan result) => changedBible ? result with
        {
            GlossaryChanged = true,
            RerunReason = UiCulture.Format(Messages.GlossaryChangedHint, result.RerunReason),
            PaidReruns = p.UsedBible != null && route.Provider != LlmProvider.Antigravity
                ? result.PaidReruns.Append(StageName.Translate).Distinct().ToArray() : result.PaidReruns,
            SubscriptionReruns = p.UsedBible != null && route.Provider == LlmProvider.Antigravity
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

        var export = ProjectExport.Inputs(p, settings, options.Export ?? new(), ProjectExport.CuesHash(cues));
        if (force == StageName.Export || !(await ProjectExport.InspectOutputsAsync(p, export, ProjectExport.InputHash(export), ct)).Current)
            return From(StageName.Export) with { CuesHash = export.CuesHash };
        return new([], false) { CuesHash = export.CuesHash, PlannedOptions = updated };

        RunPlan From(StageName first, bool fill = false)
        {
            if (first <= StageName.Translate && !fill) settings.ResolveTranslationMode(options.Batch, options.Realtime, route, options.FullContext);
            var stages = Enum.GetValues<StageName>().Where(s => s >= first).ToArray();
            foreach (var stage in stages)
                settings.OpenAiCompatible.CheckRoute(PlannedRoute(stage), budget.IsLimited);
            var reruns = stages.Where(s => s is >= StageName.Transcribe and <= StageName.Translate &&
                p?.Stages.GetValueOrDefault(s)?.Status == StageStatus.Done).ToArray();
            bool UsesSubscription(StageName s) => PlannedRoute(s)?.Provider == LlmProvider.Antigravity;
            var change = saved?.TargetLanguage != updated?.TargetLanguage ? InputChange.TargetLanguage :
                saved?.SourceLanguage != updated?.SourceLanguage ? InputChange.SourceLanguage :
                saved?.AudioIndex != updated?.AudioIndex ? InputChange.AudioTrack :
                saved?.Preset != updated?.Preset ? InputChange.Preset : InputChange.Upstream;
            return new(stages, waiting, resumeExtract)
            {
                PlannedOptions = updated,
                Change = change,
                RerunReason = change switch
                {
                    InputChange.TargetLanguage => Messages.TargetLanguageChanged,
                    InputChange.SourceLanguage => Messages.SourceLanguageChanged,
                    InputChange.AudioTrack => Messages.AudioTrackChanged,
                    InputChange.Preset => Messages.PresetChanged,
                    _ => UiCulture.Format(Messages.UpstreamChanged, WorkspaceProgress.Name(first))
                },
                PaidReruns = reruns.Where(s => !UsesSubscription(s)).ToArray(),
                SubscriptionReruns = reruns.Where(UsesSubscription).ToArray()
            };
        }

        LlmRoute? PlannedRoute(StageName stage) => stage switch
        {
            StageName.Segment => updated?.Split ?? options.Split ?? settings.Split,
            StageName.Analyze => updated?.Analyze ?? settings.Analyze,
            StageName.Translate => route,
            _ => null
        };
    }
}
