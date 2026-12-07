using Video2Subtitle.Core.Settings;

internal static class CliSettings
{
    internal static async Task<AppSettings> LoadAsync(CancellationToken ct)
    {
        var settings = await new SettingsStore().LoadAsync(ct);
        NetworkProxy.Install(settings.Proxy);
        return settings;
    }
}
