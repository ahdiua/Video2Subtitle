using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Workspace;

namespace Video2Subtitle.App.ViewModels;

public sealed partial class SettingsViewModel
{
    public IReadOnlyList<EndpointPreset> OpenAiPresets => OpenAiEndpointSettings.Presets;
    public string[] OpenAiFormats { get; } = [AppText.Get("Auto"), AppText.Get("JsonSchema"), AppText.Get("JSONObject"), AppText.Get("PromptOnly")];
    [ObservableProperty] public partial string OpenAiBaseUrl { get; set; } = "";
    [ObservableProperty] public partial string OpenAiKeyRef { get; set; } = "";
    [ObservableProperty] public partial string OpenAiKeyStatus { get; set; } = "";
    [ObservableProperty] public partial int OpenAiFormatIndex { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(OpenAiTimeoutError))]
    public partial double OpenAiTimeoutSeconds { get; set; } = 600;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(OpenAiConcurrencyError))]
    public partial double OpenAiMaxConcurrency { get; set; } = 1;
    public string OpenAiTimeoutError => SettingsLimits.OpenAiTimeoutError(OpenAiTimeoutSeconds);
    public string OpenAiConcurrencyError => SettingsLimits.OpenAiConcurrencyError(OpenAiMaxConcurrency);
    [ObservableProperty] public partial string OpenAiEndpointStatus { get; set; } = "";
    [ObservableProperty] public partial string OpenAiEndpointError { get; set; } = "";
    [ObservableProperty] public partial string OpenAiConnectionStatus { get; set; } = "";
    private int modelListVersion;
    private bool syncingEndpointFields;
    private string? displayedEndpoint;

    private void UpdateEndpointStatus(OpenAiEndpointSettings endpoint)
    {
        OpenAiEndpointStatus = SettingsChecks.OpenAiEndpoint(endpoint);
        OpenAiKeyStatus = SettingsChecks.OpenAiKey(endpoint);
    }

    private void DisplayModels(string[] models)
    {
        foreach (var row in Routes) row.EndpointModels = models;
    }

    [RelayCommand] private void FillOpenAiPreset(EndpointPreset? preset) { if (preset != null) OpenAiBaseUrl = preset.BaseUrl; }
    [RelayCommand] private void UseEnvOpenAiKey()
    {
        if (displayedEndpoint == null) { OpenAiKeyStatus = AppText.Get("EnterAValidEndpointURLFirst"); return; }
        OpenAiKeyRef = "env:OPENAI_API_KEY";
    }
    [RelayCommand] private void SaveOpenAiKey(string? key)
    {
        if (displayedEndpoint == null) { OpenAiKeyStatus = AppText.Get("EnterAValidEndpointURLFirst"); return; }
        if (string.IsNullOrWhiteSpace(key)) { OpenAiKeyStatus = AppText.Get("EnterTheAPIKeyInThePasswordBox"); return; }
        OpenAiKeyRef = SecretRef.Protect(key).Reference!;
    }

    [RelayCommand]
    private async Task FetchOpenAiModelsAsync(CancellationToken ct)
    {
        if (service == null || tester == null) return;
        int version = ++modelListVersion;
        if (OpenAiEndpointError.Length > 0) { OpenAiConnectionStatus = OpenAiEndpointError; return; }
        OpenAiConnectionStatus = AppText.Get("FetchingModelList");
        var result = await tester.OpenAiModelsAsync(service.Current.OpenAiCompatible, ct);
        if (version != modelListVersion) return;
        DisplayModels(result.Models);
        OpenAiConnectionStatus = result.Message;
    }

    private void RouteChanged(LlmRouteRow row, string? property)
    {
        if (syncingEndpointFields || row.ChangingProvider || service == null) return;
        syncingEndpointFields = true;
        try
        {
            switch (property)
            {
                case nameof(row.Model):
                case nameof(row.ProviderIndex):
                    LoadPrices(row, service.Current.OpenAiCompatible);
                    break;
                case nameof(row.InputPrice):
                case nameof(row.OutputPrice):
                case nameof(row.CachedInputPrice):
                    foreach (var other in Routes.Where(r => r != row && r.IsOpenAiCompatible && r.Model.Trim() == row.Model.Trim()))
                        (other.InputPrice, other.OutputPrice, other.CachedInputPrice) = (row.InputPrice, row.OutputPrice, row.CachedInputPrice);
                    break;
                case nameof(row.ThinkingIndex):
                case nameof(row.ServiceTierIndex):
                    break;
                default: return;
            }
        }
        finally { syncingEndpointFields = false; }
        SaveFields();
    }

    private void LoadPrices(LlmRouteRow row, OpenAiEndpointSettings settings)
    {
        var rates = row.IsOpenAiCompatible && displayedEndpoint != null
            ? settings.PricesByEndpoint.GetValueOrDefault(displayedEndpoint)?.GetValueOrDefault(row.Model.Trim()) : null;
        row.InputPrice = rates?.Input?.ToString(CultureInfo.InvariantCulture) ?? "";
        row.OutputPrice = rates?.Output?.ToString(CultureInfo.InvariantCulture) ?? "";
        row.CachedInputPrice = rates?.CachedInput?.ToString(CultureInfo.InvariantCulture) ?? "";
    }

    private OpenAiEndpointSettings ReadEndpoint(OpenAiEndpointSettings current)
    {
        OpenAiEndpointSettings endpoint;
        try { endpoint = current.BaseUrl == OpenAiBaseUrl ? current : current with { BaseUrl = OpenAiBaseUrl }; }
        catch (ArgumentException)
        {
            SelectEndpoint(null);
            OpenAiEndpointStatus = "";
            throw;
        }
        SelectEndpoint(endpoint);
        if (OpenAiTimeoutError.Length != 0) throw new ArgumentException(AppText.Format("RequestTimeout", OpenAiTimeoutError));
        if (OpenAiConcurrencyError.Length != 0) throw new ArgumentException(AppText.Format("MaximumConcurrency", OpenAiConcurrencyError));
        endpoint = endpoint with { StructuredOutput = (StructuredOutputMode)OpenAiFormatIndex,
            TimeoutSeconds = (int)OpenAiTimeoutSeconds, MaxConcurrency = (int)OpenAiMaxConcurrency };
        endpoint.Validate(Routes.Any(r => r.IsOpenAiCompatible));
        if (displayedEndpoint == null) return endpoint;
        if (OpenAiKeyRef != (endpoint.CurrentKey.Reference ?? ""))
            endpoint = endpoint.WithKey(SettingsChecks.KeyReference(OpenAiKeyRef));
        var prices = new Dictionary<string, ModelTokenRates>(current.PricesByEndpoint.GetValueOrDefault(displayedEndpoint) ?? []);
        foreach (var row in Routes.Where(r => r.IsOpenAiCompatible && !string.IsNullOrWhiteSpace(r.Model)))
        {
            var rates = new ModelTokenRates(Price(row.InputPrice), Price(row.OutputPrice), Price(row.CachedInputPrice));
            if (rates == new ModelTokenRates()) prices.Remove(row.Model.Trim());
            else prices[row.Model.Trim()] = rates;
        }
        var groups = new Dictionary<string, Dictionary<string, ModelTokenRates>>(current.PricesByEndpoint);
        if (prices.Count == 0) groups.Remove(displayedEndpoint);
        else groups[displayedEndpoint] = prices;
        return endpoint with { PricesByEndpoint = groups };

        void SelectEndpoint(OpenAiEndpointSettings? selected)
        {
            string? id = selected?.Identity;
            if (displayedEndpoint == id) return;
            displayedEndpoint = id;
            syncingEndpointFields = true;
            try
            {
                OpenAiKeyRef = selected?.CurrentKey.Reference ?? "";
                OpenAiKeyStatus = selected == null ? AppText.Get("EnterAValidEndpointURLFirst") : SettingsChecks.OpenAiKey(selected);
                foreach (var row in Routes) LoadPrices(row, current);
            }
            finally { syncingEndpointFields = false; }
        }

        static decimal? Price(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            if (decimal.TryParse(text.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal value)) return value;
            throw new ArgumentException(AppText.Get("EnterANonnegativePriceInDollarsPerMillion"));
        }
    }
}
