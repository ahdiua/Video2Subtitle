using System.Text.Json;
using System.Text.Json.Nodes;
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
        try
        {
            await using var file = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var root = await JsonNode.ParseAsync(file, cancellationToken: ct) as JsonObject
                ?? throw new JsonException("设置必须为 JSON 对象");
            if (!root.ContainsKey("openRouterKeyRef") && root.ContainsKey("apiKeyRef"))
                root["openRouterKeyRef"] = root["apiKeyRef"]?.DeepClone();
            if (!root.ContainsKey("vertex"))
            {
                var vertex = new JsonObject();
                foreach (string key in new[] { "location", "projectId", "credentialsPath" })
                    if (root.ContainsKey(key)) vertex[key] = root[key]?.DeepClone();
                root["vertex"] = vertex;
            }
            return root.Deserialize(V2sJsonContext.Default.AppSettings)!;
        }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }
    }

    public Task SaveAsync(AppSettings settings, CancellationToken ct) =>
        AtomicJson.WriteAsync(FilePath, settings, V2sJsonContext.Default.AppSettings, ct);
}
