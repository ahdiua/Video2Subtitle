using Video2Subtitle.Core.Llm;

namespace Video2Subtitle.Core.Pipeline;

public enum PipelineFailure
{
    None, ProjectBusy, Budget, OpenRouterKey, AiStudioKey, CompatibleKey, AntigravityLogin, AntigravityModelSelection,
    ClaudeCodeLogin, ClaudeCodeModelSelection, CodexLogin, CodexModelSelection
}

public static class PipelineErrors
{
    /// <summary>订阅 CLI 报的模型选择错误要原样显示，里面列着可用的模型名，不能截断成摘要。</summary>
    public static bool ShowsFullMessage(PipelineFailure failure) =>
        failure is PipelineFailure.AntigravityModelSelection or PipelineFailure.ClaudeCodeModelSelection or PipelineFailure.CodexModelSelection;

    // 保留原异常类型，现有 CLI 和调用方仍能按 IOException 等类型处理。
    internal static T WithFailure<T>(this T error, PipelineFailure failure) where T : Exception
    {
        error.Data[typeof(PipelineFailure)] = failure;
        return error;
    }

    public static PipelineFailure Classify(Exception error)
    {
        for (Exception? e = error; e != null; e = e.InnerException)
        {
            if (e is LlmBudgetException) return PipelineFailure.Budget;
            if (e.Data[typeof(PipelineFailure)] is PipelineFailure failure) return failure;
        }
        return PipelineFailure.None;
    }
}
