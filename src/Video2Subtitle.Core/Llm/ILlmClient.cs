using System.Text.Json.Serialization.Metadata;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Llm;

public interface ILlmClient
{
    /// <summary>向下传递请求预算，按请求计费的后端在发送及每次重试时使用同一份额度。</summary>
    Task<LlmResult<T>> GenerateJsonAsync<T>(LlmRequest request, LlmSchema schema, JsonTypeInfo<T> type, CancellationToken ct);
}

public enum LlmPurpose { Split, Analyze, Translate, Proofread, Judge, Ping, Annotate }

public sealed record LlmRequest(LlmRoute Route, string System, string User, int MaxOutputTokens, LlmPurpose Purpose,
    string? CorrelationId = null)
{
    public LlmCostBudget? Budget { get; init; }
    public bool WebSearch { get; init; }
    internal Action<LlmAttempt, bool, string?>? CallObserver { get; init; }
    // 发送前通知诊断调用方，换区重试时使用新的实际目标。
    public Action<Uri>? ReportEndpoint { get; init; }
}

/// <summary>Input 包含 Cached，Output 与 Thoughts 分开计数。</summary>
public sealed record LlmUsage(long Input, long Output, long Thoughts, long Cached);
public sealed record LlmResult<T>(T Value, string RawText, LlmUsage Usage, decimal? Cost, TimeSpan Latency,
    string Model, string? ModelVersion, string? FinishReason, int Attempts)
{
    public string? Location { get; init; }
    public string? ActualServiceTier { get; init; }
    public StructuredOutputMode? StructuredOutput { get; init; }
    public string[] AdjustedParameters { get; init; } = [];
    public TimeSpan RetryWait { get; init; }
    public ConversationCleanup? ConversationCleanup { get; init; }
    public int? SearchQueries { get; init; }
    public SubscriptionQuota[]? Quota { get; init; }
}

public enum ConversationCleanup { Deleted, Failed, Disabled, NoId }

public sealed class LlmFormatException(string rawText) : Exception(Messages.TheModelOutputDoesNotMatchTheRequested)
{
    public string RawText { get; } = rawText;
}

public sealed class LlmTruncatedException() : Exception(Messages.TheModelReachedTheOutputTokenLimit);
public sealed class LlmBlockedException(string reason) : Exception(UiCulture.Format(Messages.TheModelDeclinedToGenerateContent, reason))
{
    public string Reason { get; } = reason;
}

public sealed class LlmRouter : ILlmClient
{
    private readonly VertexGeminiClient vertex;
    private readonly OpenRouterChatClient openRouter;
    private readonly AiStudioGeminiClient aiStudio;
    private readonly OpenAiCompatibleClient compatible;
    private readonly AntigravityClient antigravity;
    private readonly ClaudeCodeClient claudeCode;
    private readonly CodexClient codex;

    public LlmRouter(AppSettings settings, ProjectPaths? project = null, HttpClient? http = null, LlmCostBudget? budget = null)
        : this(settings, project, http, budget, new Media.ProcessRunner()) { }

    internal LlmRouter(AppSettings settings, ProjectPaths? project, HttpClient? http, LlmCostBudget? budget, Media.IProcessRunner process,
        string? agyDataDirectory = null)
    {
        var log = new LlmCallLog(settings.LogLlmBodies, project);
        vertex = new(settings, log, http) { Budget = budget };
        openRouter = new(settings, log, http) { Budget = budget };
        aiStudio = new(settings, log, http) { Budget = budget };
        compatible = new(settings, log, http) { Budget = budget };
        antigravity = agyDataDirectory == null ? new(settings, log, process) : new(settings, log, process) { AgyDataDirectory = agyDataDirectory };
        claudeCode = new(settings, log, process);
        codex = new(settings, log, process);
    }

    public Task<LlmResult<T>> GenerateJsonAsync<T>(LlmRequest request, LlmSchema schema, JsonTypeInfo<T> type, CancellationToken ct)
    {
        ILlmClient client = request.Route.Provider switch
        {
            LlmProvider.Vertex => vertex,
            LlmProvider.OpenRouter => openRouter,
            LlmProvider.AiStudio => aiStudio,
            LlmProvider.OpenAiCompatible => compatible,
            LlmProvider.Antigravity => antigravity,
            LlmProvider.ClaudeCode => claudeCode,
            LlmProvider.Codex => codex,
            _ => throw new ArgumentOutOfRangeException(nameof(request), Messages.UnknownLanguageModelProvider)
        };
        return client.GenerateJsonAsync(request, schema, type, ct);
    }
}
