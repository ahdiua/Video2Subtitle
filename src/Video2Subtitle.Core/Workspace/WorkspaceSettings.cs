using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Workspace;

// 编辑和通知由 UI 线程串行发起。磁盘写入即使与关窗冲刷重叠，也按最新快照提交。
public sealed class WorkspaceSettings(SettingsStore? store, AppSettings initial)
{
    internal Func<AppSettings, CancellationToken, Task> WriteSnapshot { get; init; } = (value, ct) => store!.SaveAsync(value, ct);
    public bool IsClosing { get; private set; }
    public event Action<bool>? ClosingChanged;
    public event Action? FlushRequested;
    public Func<CancellationToken, Task>? FlushEditor { get; set; }
    public void SetClosing(bool closing)
    {
        if (IsClosing == closing) return;
        IsClosing = closing;
        if (closing) debounce?.Cancel();
        ClosingChanged?.Invoke(closing);
    }

    public string RunErrorFor(ProjectOptions options, RunPlan plan) =>
        CheckRun(options, plan).Message;

    internal (string Message, PipelineFailure Failure) CheckRun(ProjectOptions options, RunPlan plan) =>
        RunError.Length > 0 ? (RunError, PipelineFailure.None) : KeyErrorFor(Current, options, plan);

    internal static (string Message, PipelineFailure Failure) KeyErrorFor(AppSettings settings, ProjectOptions options, RunPlan plan)
    {
        options = plan.PlannedOptions ?? options;
        foreach (var stage in plan.Stages)
        {
            var route = ProjectRoutes.IsLlmStage(stage) ? ProjectRoutes.ForStage(options, stage) : null;
            var provider = stage == StageName.Transcribe ? LlmProvider.OpenRouter : route?.Provider;
            if (provider == LlmProvider.OpenRouter && !SettingsChecks.HasKey(settings.OpenRouterKeyRef))
                return (UiCulture.Format(Messages.OpenRouterKeyUnavailable, SettingsChecks.Key(settings.OpenRouterKeyRef)), PipelineFailure.OpenRouterKey);
            if (provider == LlmProvider.AiStudio && !SettingsChecks.HasKey(settings.AiStudio.ApiKey))
                return (UiCulture.Format(Messages.AiStudioKeyUnavailable, SettingsChecks.Key(settings.AiStudio.ApiKey)), PipelineFailure.AiStudioKey);
            if (provider == LlmProvider.OpenAiCompatible)
            {
                var endpoint = settings.OpenAiCompatible;
                if (endpoint.Identity == null)
                    return (endpoint.BaseUrlError ?? Messages.EnterTheBaseUrlForTheOpenAICompatibleEndpoint, PipelineFailure.None);
                try { endpoint.CheckIdentity(route!); _ = endpoint.Token(); }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                { return (ex.Message, PipelineErrors.Classify(ex)); }
            }
            if (provider == LlmProvider.Antigravity && !File.Exists(new ToolLocator(settings).Find("agy")))
                return (Messages.AntigravityNotFound, PipelineFailure.None);
            if (provider == LlmProvider.Codex && !Llm.CodexCli.Usable(new ToolLocator(settings).Find("codex"), out string codexError))
                return (codexError, PipelineFailure.None);
            if (provider == LlmProvider.ClaudeCode && !Llm.ClaudeCodeCli.Usable(new ToolLocator(settings).Find("claude"), out string problem))
                return (problem, PipelineFailure.None);
        }
        return ("", PipelineFailure.None);
    }

    private readonly SemaphoreSlim writer = new(1);
    private CancellationTokenSource? debounce;
    private AppSettings saved = initial;
    public AppSettings Current { get; private set; } = initial;
    public bool HasPendingSave => store != null && (saved != Current || writer.CurrentCount == 0);
    public string RunError { get; private set; } = "";
    public event Action? Changed;
    public event Action<Exception>? SaveFailed;

    public void Update(AppSettings value, string runError = "")
    {
        if (IsClosing) return;
        bool hadError = RunError.Length > 0;
        RunError = runError;
        if (Current == value)
        {
            // 草稿可能只有校验提示变化，通知界面即可。
            if (hadError || runError.Length > 0) Changed?.Invoke();
            return;
        }
        Current = value;
        debounce?.Cancel();
        if (store != null)
        {
            debounce = new();
            _ = SaveLaterAsync(debounce);
        }
        Changed?.Invoke();
    }

    private async Task SaveLaterAsync(CancellationTokenSource delay)
    {
        try
        {
            await Task.Delay(500, delay.Token);
            await SaveLatestAsync(delay.Token);
        }
        catch (OperationCanceledException) when (delay.IsCancellationRequested) { }
        catch (Exception ex) { SaveFailed?.Invoke(ex); }
        finally
        {
            if (ReferenceEquals(debounce, delay)) debounce = null;
            delay.Dispose();
        }
    }

    public async Task FlushAsync(CancellationToken ct)
    {
        FlushRequested?.Invoke();
        try
        {
            if (FlushEditor != null) await FlushEditor(ct);
            await SaveLatestAsync(ct);
        }
        catch
        {
            SetClosing(false);
            throw;
        }
    }

    private async Task SaveLatestAsync(CancellationToken ct)
    {
        if (store == null) return;
        await writer.WaitAsync(ct);
        try
        {
            while (saved != Current)
            {
                var snapshot = Current;
                await WriteSnapshot(snapshot, ct);
                saved = snapshot;
            }
        }
        finally { writer.Release(); }
    }
}
