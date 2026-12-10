using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Video2Subtitle.App.Services;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Workspace;

namespace Video2Subtitle.App.ViewModels;

public sealed partial class SettingsViewModel
{
    [ObservableProperty] public partial string ClaudePath { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ClaudeCodeTimeoutError))]
    public partial double ClaudeTimeoutSeconds { get; set; } = 900;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ClaudeCodeConcurrencyError))]
    public partial double ClaudeMaxConcurrency { get; set; } = 2;
    /// <summary>多行：登录状态与订阅档；本次运行发过请求后，另有各额度窗口的占用和重置时间。</summary>
    [ObservableProperty] public partial string ClaudeCodeStatus { get; private set; } = "";
    public string ClaudeCodeTimeoutError => SettingsLimits.AntigravityTimeoutError(ClaudeTimeoutSeconds);
    public string ClaudeCodeConcurrencyError => SettingsLimits.AntigravityConcurrencyError(ClaudeMaxConcurrency);

    private readonly SemaphoreSlim claudeCodeCheckGate = new(1);
    private CancellationTokenSource? claudeCodeCheck;

    partial void OnClaudePathChanged(string value)
    {
        claudeCodeCheck?.Cancel();
        claudeCodeCheck = null;
        ClaudeCodeStatus = "";
        RefreshCliAvailability();
    }

    /// <summary>重新查本机有没有 agy、claude（只查文件），更新各用途下拉框里这两项能否选。进入设置页和改路径时调用。</summary>
    internal void RefreshCliAvailability()
    {
        if (service == null) return;
        var settings = service.Current with
        {
            Antigravity = ReadAntigravity(service.Current.Antigravity), ClaudeCode = ReadClaudeCode(service.Current.ClaudeCode)
        };
        bool antigravity = SettingsChecks.AntigravityInstalled(settings), claudeCode = SettingsChecks.ClaudeCodeInstalled(settings);
        foreach (var row in Routes) (row.AntigravityAvailable, row.ClaudeCodeAvailable) = (antigravity, claudeCode);
    }

    private ClaudeCodeSettings ReadClaudeCode(ClaudeCodeSettings current) => current with
    {
        ClaudePath = Optional(ClaudePath),
        TimeoutSeconds = ClaudeCodeTimeoutError == "" ? (int)ClaudeTimeoutSeconds : current.TimeoutSeconds,
        MaxConcurrency = ClaudeCodeConcurrencyError == "" ? (int)ClaudeMaxConcurrency : current.MaxConcurrency
    };

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task CheckClaudeCodeAsync(CancellationToken ct)
    {
        if (service == null || !ClaudeCodeUse.IsUsed) return;
        claudeCodeCheck?.Cancel();
        using var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        claudeCodeCheck = source;
        ClaudeCodeStatus = AppText.Get("ClaudeCodeChecking");
        try
        {
            await claudeCodeCheckGate.WaitAsync(source.Token);
            try
            {
                var settings = service.Current with { ClaudeCode = ReadClaudeCode(service.Current.ClaudeCode) };
                var result = await SettingsChecks.ClaudeCodeStatusAsync(settings, source.Token);
                if (ReferenceEquals(claudeCodeCheck, source)) ClaudeCodeStatus = result.Message;
            }
            finally { claudeCodeCheckGate.Release(); }
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            if (ReferenceEquals(claudeCodeCheck, source)) ClaudeCodeStatus = "";
        }
        finally { if (ReferenceEquals(claudeCodeCheck, source)) claudeCodeCheck = null; }
    }
}
