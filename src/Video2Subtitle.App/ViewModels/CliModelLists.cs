using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Workspace;

namespace Video2Subtitle.App.ViewModels;

public sealed partial class SettingsViewModel
{
    // 菜单与卡片在 UI 线程共用同一次检查。只有非空的实际目录才算成功。
    internal Task<string> EnsureModelListAsync(LlmRouteRow row, CancellationToken ct) =>
        row.Provider is { } provider && provider.UsesSubscription()
            ? LoadCliModelsAsync(provider, false, ct) : Task.FromResult("");

    private Task<string> LoadCliModelsAsync(LlmProvider provider, bool refresh, CancellationToken ct)
    {
        if (service == null || !Routes.Any(r => r.Provider == provider)) return Task.FromResult("");
        var settings = service.Current;
        return provider switch
        {
            LlmProvider.Antigravity => antigravityList.LoadAsync(settings, refresh, FetchAntigravityAsync, s => AntigravityStatus = s, ct),
            LlmProvider.ClaudeCode => claudeCodeList.LoadAsync(settings, refresh, FetchClaudeCodeAsync, s => ClaudeCodeStatus = s, ct),
            LlmProvider.Codex => codexList.LoadAsync(settings, refresh, FetchCodexAsync, s => CodexStatus = s, ct),
            _ => Task.FromResult("")
        };
    }

    private sealed class CliModelList
    {
        private readonly SemaphoreSlim gate = new(1);
        private CancellationTokenSource? source;
        private Task<string>? pending;
        private ProxySettings? proxy;
        private bool loaded;

        public void Reset()
        {
            loaded = false;
            pending = null;
            source?.Cancel();
            source = null;
        }

        public Task<string> LoadAsync(AppSettings settings, bool refresh, Func<AppSettings, CancellationToken, Task<string>> fetch,
            Action<string> setStatus, CancellationToken ct)
        {
            if (pending is { IsCompleted: false } && source is { IsCancellationRequested: false } && proxy == settings.Proxy)
                return pending;
            if (!refresh && loaded) return Task.FromResult("");
            Reset();
            proxy = settings.Proxy;
            source = CancellationTokenSource.CreateLinkedTokenSource(ct);
            return pending = RunAsync(source);

            async Task<string> RunAsync(CancellationTokenSource request)
            {
                try
                {
                    // 修改路径或代理后，等待上一个进程完全退出。
                    await gate.WaitAsync(request.Token);
                    try
                    {
                        string error = await fetch(settings, request.Token);
                        request.Token.ThrowIfCancellationRequested();
                        loaded = error.Length == 0;
                        return error.ReplaceLineEndings(" ");
                    }
                    finally { gate.Release(); }
                }
                catch (OperationCanceledException) when (request.IsCancellationRequested)
                {
                    if (source == request) setStatus("");
                    return "";
                }
                catch (Exception ex)
                {
                    if (source != request) return "";
                    string error = SettingsChecks.Redact(ex.Message, settings).ReplaceLineEndings(" ");
                    setStatus(error);
                    return error;
                }
                finally
                {
                    if (source == request) source = null;
                    request.Dispose();
                }
            }
        }
    }
}
