using Video2Subtitle.Core.Serialization;

namespace Video2Subtitle.Core.Settings;

public sealed class SettingsStore(string? filePath = null)
{
    internal static string AppDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Video2Subtitle");
    public string FilePath { get; } = filePath ?? Path.Combine(AppDirectory, "settings.json");

    public async Task<AppSettings> LoadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try { return await AtomicJson.ReadAsync(FilePath, V2sJsonContext.Default.AppSettings, ct); }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }
    }

    public Task SaveAsync(AppSettings settings, CancellationToken ct) =>
        AtomicJson.WriteAsync(FilePath, settings, V2sJsonContext.Default.AppSettings, ct);
}
