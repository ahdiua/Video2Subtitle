using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Video2Subtitle.App.Services;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Workspace;

namespace Video2Subtitle.App.ViewModels;

public sealed partial class SettingsViewModel
{
    [ObservableProperty] public partial string CodexPath { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CodexTimeoutError))]
    public partial double CodexTimeoutSeconds { get; set; } = 900;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CodexConcurrencyError))]
    public partial double CodexMaxConcurrency { get; set; } = 1;
    [ObservableProperty] public partial string CodexStatus { get; private set; } = "";
    public string CodexTimeoutError => SettingsLimits.AntigravityTimeoutError(CodexTimeoutSeconds);
    public string CodexConcurrencyError => SettingsLimits.AntigravityConcurrencyError(CodexMaxConcurrency);

    private readonly CliModelList codexList = new();
    internal Func<AppSettings, CancellationToken, Task<CodexStatus>> ReadCodexStatusAsync { get; init; } = SettingsChecks.CodexStatusAsync;

    partial void OnCodexPathChanged(string value)
    {
        codexList.Reset();
        CodexStatus = "";
        foreach (var row in Routes) row.SetCodexModels([]);
        RefreshCliAvailability();
    }

    private CodexSettings ReadCodex(CodexSettings current) => current with
    {
        CodexPath = Optional(CodexPath),
        TimeoutSeconds = CodexTimeoutError == "" ? (int)CodexTimeoutSeconds : current.TimeoutSeconds,
        MaxConcurrency = CodexConcurrencyError == "" ? (int)CodexMaxConcurrency : current.MaxConcurrency
    };

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task CheckCodexAsync(CancellationToken ct) => LoadCliModelsAsync(LlmProvider.Codex, true, ct);

    private async Task<string> FetchCodexAsync(AppSettings current, CancellationToken ct)
    {
        CodexStatus = AppText.Get("CodexChecking");
        var settings = current with { Codex = ReadCodex(current.Codex) };
        var result = await ReadCodexStatusAsync(settings, ct);
        ct.ThrowIfCancellationRequested();
        CodexStatus = result.Message;
        foreach (var row in Routes) row.SetCodexModels(result.Models);
        if (result.Models.Length > 0) return "";
        return result.LoggedIn ? AppText.Get("SettingsModelListUnavailable") : result.Message;
    }
}
