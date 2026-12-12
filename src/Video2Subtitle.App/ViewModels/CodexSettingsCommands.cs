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

    private readonly SemaphoreSlim codexCheckGate = new(1);
    private CancellationTokenSource? codexCheck;

    partial void OnCodexPathChanged(string value)
    {
        codexCheck?.Cancel();
        codexCheck = null;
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
    private async Task CheckCodexAsync(CancellationToken ct)
    {
        if (service == null || !CodexUse.IsUsed) return;
        codexCheck?.Cancel();
        using var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        codexCheck = source;
        CodexStatus = AppText.Get("CodexChecking");
        try
        {
            await codexCheckGate.WaitAsync(source.Token);
            try
            {
                var settings = service.Current with { Codex = ReadCodex(service.Current.Codex) };
                var result = await SettingsChecks.CodexStatusAsync(settings, source.Token);
                if (!ReferenceEquals(codexCheck, source)) return;
                CodexStatus = result.Message;
                foreach (var row in Routes) row.SetCodexModels(result.Models);
            }
            finally { codexCheckGate.Release(); }
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            if (ReferenceEquals(codexCheck, source)) CodexStatus = "";
        }
        finally { if (ReferenceEquals(codexCheck, source)) codexCheck = null; }
    }
}
