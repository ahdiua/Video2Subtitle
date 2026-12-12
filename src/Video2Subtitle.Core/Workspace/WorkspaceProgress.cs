using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Pipeline;

namespace Video2Subtitle.Core.Workspace;

public enum WorkspaceStageState { Pending, Running, Done, Failed, Stopped, Stale }
public sealed record StageDisplay(WorkspaceStageState State, double Progress, string Detail, string CostText);

public static class WorkspaceProgress
{
    public static string Name(StageName stage) => stage switch
    {
        StageName.Extract => Messages.StageExtract, StageName.Vad => Messages.StageVad, StageName.Transcribe => Messages.StageTranscribe,
        StageName.Segment => Messages.Segment, StageName.Analyze => Messages.Analyze, StageName.Translate => Messages.Translate,
        StageName.Proofread => Messages.StageProofread, StageName.Export => Messages.Export,
        StageName.Annotate => Messages.StageAnnotate,
        _ => throw new ArgumentOutOfRangeException(nameof(stage))
    };

    public static string Cost(decimal amount) => amount is > 0 and < .01m ?
        FormattableString.Invariant($"${amount:0.00##}") : FormattableString.Invariant($"${amount:F2}");

    public static string RunCost(decimal amount) => UiCulture.Format(Messages.RunCost, Cost(amount));

    public static StageDisplay? Map(PipelineProgress value, TimeSpan? cloudWait = null)
    {
        if (value.Event == PipelineEvent.Log) return null;
        var state = value.Event != PipelineEvent.Ended ? WorkspaceStageState.Running : value.Signal switch
        {
            PipelineSignal.Canceled => WorkspaceStageState.Stopped,
            PipelineSignal.WaitingForCloud => WorkspaceStageState.Running,
            PipelineSignal.Failed => WorkspaceStageState.Failed,
            _ => WorkspaceStageState.Done
        };
        string text = value.Message;
        double fraction = double.NaN;
        if (state == WorkspaceStageState.Done) fraction = 1;
        else if (state == WorkspaceStageState.Stopped) text = Messages.Stopped;
        else if (cloudWait.HasValue && state == WorkspaceStageState.Running)
            text = UiCulture.Format(Messages.ProcessingInTheCloudMinutesElapsed, (int)cloudWait.Value.TotalMinutes);
        else if (value.Event == PipelineEvent.Progress && value.Total > 0 &&
            (value.Completed > 0 || value.Signal == PipelineSignal.Transcribing))
        {
            fraction = Math.Clamp((double)value.Completed / value.Total, 0, 1);
            text = value.Stage switch
            {
                StageName.Transcribe => UiCulture.Format(Messages.Chunks, value.Completed, value.Total),
                StageName.Translate or StageName.Segment or StageName.Proofread or StageName.Annotate => UiCulture.Format(Messages.BatchProgress, value.Completed, value.Total),
                StageName.Analyze => UiCulture.Format(Messages.Segments, value.Completed, value.Total),
                StageName.Extract => fraction.ToString("P0", System.Globalization.CultureInfo.CurrentUICulture),
                _ => text
            };
        }
        return new(state, fraction, text, Cost(value.TotalCost));
    }
}
