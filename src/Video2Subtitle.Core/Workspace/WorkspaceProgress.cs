using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Pipeline;

namespace Video2Subtitle.Core.Workspace;

public enum WorkspaceStageState { Pending, Running, Done, Failed, Stopped, Stale }
public sealed record StageDisplay(WorkspaceStageState State, double Progress, string Detail, string CostText);

public static class WorkspaceProgress
{
    public static string Name(StageName stage) => stage switch
    {
        StageName.Extract => "抽音", StageName.Vad => "人声检测", StageName.Transcribe => "转写",
        StageName.Segment => "断句", StageName.Analyze => "全片分析", StageName.Translate => "翻译",
        StageName.Export => "导出", _ => throw new ArgumentOutOfRangeException(nameof(stage))
    };

    public static string Cost(decimal amount) => amount is > 0 and < .01m ?
        FormattableString.Invariant($"${amount:0.00##}") : FormattableString.Invariant($"${amount:F2}");

    public static string RunCost(decimal amount) => $"本次 {Cost(amount)}";

    public static StageDisplay Map(PipelineProgress value, TimeSpan? cloudWait = null)
    {
        var state = value.Event != PipelineEvent.Ended ? WorkspaceStageState.Running : value.Message switch
        {
            "已取消，可续跑" => WorkspaceStageState.Stopped,
            "等待云端任务" => WorkspaceStageState.Running,
            _ when value.Message.StartsWith("失败") => WorkspaceStageState.Failed,
            _ => WorkspaceStageState.Done
        };
        string text = value.Message;
        double fraction = double.NaN;
        if (state == WorkspaceStageState.Done) fraction = 1;
        else if (state == WorkspaceStageState.Stopped) text = "已停止";
        else if (cloudWait.HasValue && state == WorkspaceStageState.Running)
            text = $"云端处理中 · 已等待 {(int)cloudWait.Value.TotalMinutes} 分钟";
        else if (value.Event == PipelineEvent.Progress && value.Total > 0 &&
            (value.Completed > 0 || value.Message.StartsWith("转写 ")))
        {
            fraction = Math.Clamp((double)value.Completed / value.Total, 0, 1);
            text = value.Stage switch
            {
                StageName.Transcribe => $"{value.Completed} / {value.Total} 块",
                StageName.Translate or StageName.Segment => $"{value.Completed} / {value.Total} 批",
                StageName.Analyze => $"{value.Completed} / {value.Total} 段",
                StageName.Extract => $"{fraction:P0}",
                _ => text
            };
        }
        return new(state, fraction, text, Cost(value.TotalCost));
    }
}
