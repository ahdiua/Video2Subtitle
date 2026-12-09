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

    internal static bool IsApplicable(StageName stage, SubtitleLayout layout, bool waitingForBatch = false) =>
        layout != SubtitleLayout.SourceOnly || stage switch
        {
            StageName.Analyze => false,
            StageName.Translate => waitingForBatch,
            _ => true
        };

    internal static StageName[] ApplicableStages(SubtitleLayout layout, bool waitingForBatch = false) =>
        AllStages.Where(s => IsApplicable(s, layout, waitingForBatch)).ToArray();

    internal static StageName[] ForProject(Project? project, AppSettings settings, PipelineOptions options, bool waitingForBatch = false) =>
        ApplicableStages(EffectiveLayout(project?.Options, settings, options.Export), waitingForBatch);

    // 没有计划和设置时，按清单记录的布局判断；null 视为不是仅原文。
    internal static StageName[] ForManifest(Project? project, bool waitingForBatch = false) =>
        ApplicableStages(project?.Options.Layout ?? SubtitleLayout.TranslationAbove, waitingForBatch);

    internal static void ValidateFromStage(StageName? fromStage, StageName[] applicable)
    {
        if (fromStage is not { } stage) return;
        if (!Enum.IsDefined(stage)) throw new ArgumentException(Messages.UnknownPipelineStage);
        if (!applicable.Contains(stage))
            throw new ArgumentException(UiCulture.Format(Messages.StageNotNeededForSourceOnly, WorkspaceProgress.Name(stage)));
    }

    internal static StageName? NextStage(StageName[] applicable, StageName current)
    {
        int index = Array.IndexOf(applicable, current);
        return index >= 0 && index + 1 < applicable.Length ? applicable[index + 1] : null;
    }
}
