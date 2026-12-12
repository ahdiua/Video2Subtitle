using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Video2Subtitle.App.Services;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Workspace;

namespace Video2Subtitle.App.ViewModels;

public sealed partial class SettingsViewModel
{
    [ObservableProperty] public partial string AgyPath { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AntigravityTimeoutError))]
    public partial double AgyTimeoutSeconds { get; set; } = 900;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AntigravityConcurrencyError))]
    public partial double AgyMaxConcurrency { get; set; } = 2;
    [ObservableProperty] public partial bool AgyUseTranslationAgent { get; set; } = true;
    [ObservableProperty] public partial bool AgyDeleteConversations { get; set; } = true;
    [ObservableProperty] public partial string AntigravityStatus { get; private set; } = "";
    public string AntigravityTimeoutError => SettingsLimits.AntigravityTimeoutError(AgyTimeoutSeconds);
    public string AntigravityConcurrencyError => SettingsLimits.AntigravityConcurrencyError(AgyMaxConcurrency);

    private readonly CliModelList antigravityList = new();

    partial void OnAgyPathChanged(string value)
    {
        antigravityList.Reset();
        AntigravityStatus = "";
        foreach (var row in Routes) row.SetAntigravityModels(null);
        RefreshCliAvailability();
    }

    private AntigravitySettings ReadAntigravity(AntigravitySettings current) => current with
    {
        AgyPath = Optional(AgyPath),
        TimeoutSeconds = AntigravityTimeoutError == "" ? (int)AgyTimeoutSeconds : current.TimeoutSeconds,
        MaxConcurrency = AntigravityConcurrencyError == "" ? (int)AgyMaxConcurrency : current.MaxConcurrency,
        UseTranslationAgent = AgyUseTranslationAgent,
        DeleteConversations = AgyDeleteConversations
    };

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task CheckAntigravityAsync(CancellationToken ct) => LoadCliModelsAsync(LlmProvider.Antigravity, true, ct);

    private async Task<string> FetchAntigravityAsync(AppSettings current, CancellationToken ct)
    {
        AntigravityStatus = AppText.Get("AntigravityChecking");
        var settings = current with { Antigravity = ReadAntigravity(current.Antigravity) };
        var result = await SettingsChecks.AntigravityUsageAsync(settings, ct);
        ct.ThrowIfCancellationRequested();
        AntigravityStatus = result.Message;
        var catalog = result.LoggedIn == true ? await SettingsChecks.AntigravityModelsAsync(settings, ct) : null;
        ct.ThrowIfCancellationRequested();
        foreach (var row in Routes) row.SetAntigravityModels(catalog);
        if (catalog == null) return result.Message;
        if (!catalog.Success) return catalog.Message;
        return catalog.Models.Length > 0 ? "" : AppText.Get("SettingsModelListUnavailable");
    }
}
