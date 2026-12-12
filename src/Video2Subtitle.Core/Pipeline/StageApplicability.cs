using Video2Subtitle.Core.Export;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Workspace;

namespace Video2Subtitle.Core.Pipeline;

internal static class StageApplicability
{
    private static readonly StageName[] AllStages = Enum.GetValues<StageName>();

    internal static StageName[] All => AllStages;

    internal static SubtitleLayout EffectiveLayout(ProjectOptions? project, AppSettings settings, ExportOptions? export)
    {
        var layout = export?.Layout ?? project?.Layout ?? settings.Layout;
        if (!Enum.IsDefined(layout)) throw new ArgumentException(Messages.UnknownSubtitleLayout);
        return layout;
    }

    internal static bool EffectiveProofread(AppSettings settings, PipelineOptions options) =>
        options.Proofread ?? settings.ProofreadSourceOnly;

    internal static bool TranslationDone(Project? project) =>
        project?.Stages.GetValueOrDefault(StageName.Translate)?.Status == StageStatus.Done;

    internal static bool IsApplicable(StageName stage, SubtitleLayout layout, bool waitingForBatch = false,
        bool proofread = true, bool translationDone = false, AnnotationMode annotations = AnnotationMode.Off)
    {
        if (stage == StageName.Annotate) return layout != SubtitleLayout.SourceOnly && annotations != AnnotationMode.Off;
        if (layout != SubtitleLayout.SourceOnly) return stage != StageName.Proofread;
        bool needProofread = proofread && !translationDone && !waitingForBatch;
        return stage switch
        {
            StageName.Analyze => needProofread,
            StageName.Translate => waitingForBatch,
            StageName.Proofread => needProofread,
            _ => true
        };
    }

    internal static StageName[] ApplicableStages(SubtitleLayout layout, bool waitingForBatch = false,
        bool proofread = true, bool translationDone = false, AnnotationMode annotations = AnnotationMode.Off) =>
        AllStages.Where(s => IsApplicable(s, layout, waitingForBatch, proofread, translationDone, annotations)).ToArray();

    internal static StageName[] ForProject(Project? project, AppSettings settings, PipelineOptions options,
        bool waitingForBatch = false, StageName? first = null) =>
        ApplicableStages(EffectiveLayout(project?.Options, settings, options.Export), waitingForBatch,
            EffectiveProofread(settings, options), first is not <= StageName.Segment && TranslationDone(project), options.Annotations);

    // 没有计划和设置布局时，按清单记录的布局判断；null 视为不是仅原文。
    internal static StageName[] ForManifest(Project? project, bool waitingForBatch = false, bool proofread = true) =>
        ApplicableStages(project?.Options.Layout ?? SubtitleLayout.TranslationAbove, waitingForBatch,
            proofread, TranslationDone(project));

    internal static void ValidateFromStage(StageName? fromStage, StageName[] applicable)
    {
        if (fromStage is not { } stage) return;
        if (!Enum.IsDefined(stage)) throw new ArgumentException(Messages.UnknownPipelineStage);
        if (!applicable.Contains(stage))
        {
            string format = stage is StageName.Proofread or StageName.Annotate ? Messages.StageNotNeeded : Messages.StageNotNeededForSourceOnly;
            throw new ArgumentException(UiCulture.Format(format, WorkspaceProgress.Name(stage)));
        }
    }

    internal static StageName? NextStage(StageName[] applicable, StageName current)
    {
        int index = Array.IndexOf(applicable, current);
        return index >= 0 && index + 1 < applicable.Length ? applicable[index + 1] : null;
    }
}
