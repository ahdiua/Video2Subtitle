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

    private readonly CliModelList claudeCodeList = new();

    partial void OnClaudePathChanged(string value)
    {
        claudeCodeList.Reset();
        ClaudeCodeStatus = "";
        foreach (var row in Routes) row.SetClaudeCodeModels(null);
        RefreshCliAvailability();
    }

    private ClaudeCodeSettings ReadClaudeCode(ClaudeCodeSettings current) => current with
    {
        ClaudePath = Optional(ClaudePath),
        TimeoutSeconds = ClaudeCodeTimeoutError == "" ? (int)ClaudeTimeoutSeconds : current.TimeoutSeconds,
        MaxConcurrency = ClaudeCodeConcurrencyError == "" ? (int)ClaudeMaxConcurrency : current.MaxConcurrency
    };

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task CheckClaudeCodeAsync(CancellationToken ct) => LoadCliModelsAsync(LlmProvider.ClaudeCode, true, ct);

    private async Task<string> FetchClaudeCodeAsync(AppSettings current, CancellationToken ct)
    {
        ClaudeCodeStatus = AppText.Get("ClaudeCodeChecking");
        var settings = current with { ClaudeCode = ReadClaudeCode(current.ClaudeCode) };
        var result = await SettingsChecks.ClaudeCodeStatusAsync(settings, ct);
        ct.ThrowIfCancellationRequested();
        ClaudeCodeStatus = result.Message;
        var catalog = result.LoggedIn == true ? await SettingsChecks.ClaudeCodeModelsAsync(settings, ct) : null;
        ct.ThrowIfCancellationRequested();
        foreach (var row in Routes) row.SetClaudeCodeModels(catalog);
        if (catalog == null) return result.Message;
        if (!catalog.Success) return catalog.Message;
        return catalog.Models.Any(id => id != "default") ? "" : AppText.Get("SettingsModelListUnavailable");
    }
}
