using Video2Subtitle.Core.Models;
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
        RunError.Length > 0 ? RunError : KeyErrorFor(Current, options, plan);

    internal static string KeyErrorFor(AppSettings settings, ProjectOptions options, RunPlan plan)
    {
        foreach (var stage in plan.Stages)
        {
            var provider = stage switch
            {
                StageName.Transcribe => LlmProvider.OpenRouter, StageName.Segment => options.Split.Provider,
                StageName.Analyze => options.Analyze.Provider, StageName.Translate => options.Translate.Provider,
                _ => (LlmProvider?)null
            };
            if (provider == LlmProvider.OpenRouter && !SettingsChecks.HasKey(settings.OpenRouterKeyRef))
                return "OpenRouter 密钥不可用。" + SettingsChecks.Key(settings.OpenRouterKeyRef);
            if (provider == LlmProvider.AiStudio && !SettingsChecks.HasKey(settings.AiStudio.ApiKey))
                return "AI Studio 密钥不可用。" + SettingsChecks.Key(settings.AiStudio.ApiKey);
            if (provider == LlmProvider.OpenAiCompatible && settings.OpenAiCompatible.Identity == null)
                return settings.OpenAiCompatible.BaseUrlError ?? "请填写 OpenAI 兼容端点的 BaseUrl。";
        }
        return "";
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
        if (Current == value && RunError == runError) return;
        RunError = runError;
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
