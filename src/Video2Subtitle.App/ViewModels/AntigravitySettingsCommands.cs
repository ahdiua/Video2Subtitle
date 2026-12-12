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

    private readonly SemaphoreSlim antigravityCheckGate = new(1);
    private CancellationTokenSource? antigravityCheck;

    partial void OnAgyPathChanged(string value)
    {
        antigravityCheck?.Cancel();
        antigravityCheck = null;
        AntigravityStatus = "";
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
    private async Task CheckAntigravityAsync(CancellationToken ct)
    {
        if (service == null || !AntigravityUse.IsUsed) return;
        antigravityCheck?.Cancel();
        using var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        antigravityCheck = source;
        AntigravityStatus = AppText.Get("AntigravityChecking");
        try
        {
            await antigravityCheckGate.WaitAsync(source.Token);
            try
            {
                var settings = service.Current with { Antigravity = ReadAntigravity(service.Current.Antigravity) };
                var result = await SettingsChecks.AntigravityUsageAsync(settings, source.Token);
                if (ReferenceEquals(antigravityCheck, source)) AntigravityStatus = result.Message;
            }
            finally { antigravityCheckGate.Release(); }
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            if (ReferenceEquals(antigravityCheck, source)) AntigravityStatus = "";
        }
        finally { if (ReferenceEquals(antigravityCheck, source)) antigravityCheck = null; }
    }
}
