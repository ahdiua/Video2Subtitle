using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Projects;

internal static class ProjectRoutes
{
    internal static bool IsLlmStage(StageName stage) => stage is >= StageName.Segment and <= StageName.Annotate;

    internal static LlmRoute ForStage(ProjectOptions options, StageName stage) => stage switch
    {
        StageName.Segment => options.Split,
        StageName.Analyze => options.Analyze,
        StageName.Translate => options.Translate,
        StageName.Proofread => options.Proofread ?? options.Translate,
        StageName.Annotate => options.Annotate ?? options.Analyze,
        _ => throw new ArgumentOutOfRangeException(nameof(stage))
    };

    internal static SttRoute SpeechRequest(AppSettings settings, SttRoute? routeOverride) => routeOverride ?? settings.Stt;

    internal static LlmRoute Request(AppSettings settings, StageName stage, LlmRoute? routeOverride = null) =>
        routeOverride ?? stage switch
        {
            StageName.Segment => settings.Split,
            StageName.Analyze => settings.Analyze,
            StageName.Translate => settings.Translate,
            StageName.Proofread => settings.Translate,
            StageName.Annotate => settings.Analyze,
            _ => throw new ArgumentOutOfRangeException(nameof(stage))
        };

    internal static ProjectOptions Record(ProjectOptions options, StageName stage, LlmRoute route) => stage switch
    {
        StageName.Segment => options with { Split = route },
        StageName.Analyze => options with { Analyze = route },
        StageName.Translate => options with { Translate = route },
        StageName.Proofread => options with { Proofread = route },
        StageName.Annotate => options with { Annotate = route },
        _ => throw new ArgumentOutOfRangeException(nameof(stage))
    };

    internal static ProjectOptions Planned(ProjectOptions recorded, AppSettings settings, PipelineOptions options,
        StageName[] stages, LlmRoute? collectionRoute)
    {
        var planned = recorded;
        if (stages.Contains(StageName.Transcribe)) planned = planned with { Stt = SpeechRequest(settings, options.Stt) };
        foreach (var stage in stages.Where(IsLlmStage))
        {
            var routeOverride = stage switch
            {
                StageName.Segment => options.Split,
                StageName.Translate => collectionRoute,
                StageName.Annotate => settings.OpenAiCompatible.Bind(options.AnnotationRoute ?? settings.Analyze),
                _ => null
            };
            planned = Record(planned, stage, Request(settings, stage, routeOverride));
        }
        return planned;
    }
}
