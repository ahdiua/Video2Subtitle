using System.Text.Json;
using System.Text.Json.Nodes;
using Video2Subtitle.Core.Export;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Workspace;

namespace Video2Subtitle.Core.Settings;

public sealed class SettingsStore(string? filePath = null)
{
    // Linux：$XDG_DATA_HOME 或 ~/.local/share；macOS：~/Library/Application Support。
    // DoNotVerify：Unix 上目录还不存在时 GetFolderPath 默认返回空串，路径会退化成当前目录下的相对路径。
    public static string AppDirectory => Path.Combine(
        Environment.GetEnvironmentVariable("LOCALAPPDATA") is { } path && Path.IsPathFullyQualified(path)
            ? path : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
        "Video2Subtitle");
    public string FilePath { get; } = filePath ?? Path.Combine(AppDirectory, "settings.json");

    public async Task<AppSettings> LoadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            await using var file = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var root = await JsonNode.ParseAsync(file, cancellationToken: ct) as JsonObject
                ?? throw new JsonException(Messages.SettingsMustBeAJSONObject);
            if (!root.ContainsKey("openRouterKeyRef") && root.ContainsKey("apiKeyRef"))
                root["openRouterKeyRef"] = root["apiKeyRef"]?.DeepClone();
            if (!root.ContainsKey("vertex"))
            {
                var vertex = new JsonObject();
                foreach (string key in new[] { "location", "projectId", "credentialsPath" })
                    if (root.ContainsKey(key)) vertex[key] = root[key]?.DeepClone();
                root["vertex"] = vertex;
            }
            // 旧版和手写设置沿用旧模型默认值，其余缺项继承当前默认值。
            var existingDefaults = new AppSettings { Translate = LlmRoute.AnalysisDefault, Analyze = LlmRoute.AnalysisDefault,
                Split = LlmRoute.SplitDefault };
            var defaults = JsonSerializer.SerializeToNode(existingDefaults, V2sJsonContext.Default.AppSettings)!.AsObject();
            FillMissing(root, defaults);
            // 单独读取代理。手改成未知模式或错误的 JSON 类型时，仍能打开设置页修复。
            ProxySettings proxy;
            // 显式写了代理却缺少模式时不能退回跟随系统：系统可能直连。
            try
            {
                proxy = root["proxy"] is JsonObject configured && configured.Any(p => p.Key.Equals("mode", StringComparison.OrdinalIgnoreCase))
                    ? configured.Deserialize(V2sJsonContext.Default.ProxySettings) ?? ProxySettings.Invalid
                    : ProxySettings.Invalid;
            }
            catch (JsonException) { proxy = ProxySettings.Invalid; }
            root.Remove("proxy");
            foreach (string preset in new[] { "anime", "lecture" })
                if (root[preset] is JsonObject options) FillMissing(options, defaults[preset]!.AsObject());
            if (root["vertex"] is not JsonObject configuredVertex) throw new JsonException(Messages.VertexSettingsMustBeAJSONObject);
            FillMissing(configuredVertex, defaults["vertex"]!.AsObject());
            if (root["aiStudio"] is not JsonObject aiStudio) throw new JsonException(Messages.AIStudioSettingsMustBeAJSONObject);
            FillMissing(aiStudio, defaults["aiStudio"]!.AsObject());
            if (root["openAiCompatible"] is not JsonObject compatible) throw new JsonException(Messages.OpenAICompatibleSettingsMustBeAJSONObject);
            FillMissing(compatible, defaults["openAiCompatible"]!.AsObject());
            if (root["antigravity"] is not JsonObject antigravity) throw new JsonException(Messages.AntigravitySettingsMustBeObject);
            FillMissing(antigravity, defaults["antigravity"]!.AsObject());
            if (root["claudeCode"] is not JsonObject claudeCode) throw new JsonException(Messages.ClaudeCodeSettingsMustBeObject);
            FillMissing(claudeCode, defaults["claudeCode"]!.AsObject());
            if (root["codex"] is not JsonObject codex) throw new JsonException(Messages.CodexSettingsMustBeObject);
            FillMissing(codex, defaults["codex"]!.AsObject());
            if (root["llmPricing"] is JsonObject prices)
                foreach (var (_, value) in prices)
                    if (value is JsonObject price)
                    {
                        price["batchMultiplier"] ??= .5m;
                        price["flexMultiplier"] ??= .5m;
                        price["priorityMultiplier"] ??= 2m;
                    }
            if (root["newProjectStyle"] is not JsonValue style || !style.TryGetValue<string>(out var id) || !AssStyle.PresetIds.Contains(id))
                root.Remove("newProjectStyle");
            var settings = root.Deserialize(V2sJsonContext.Default.AppSettings)!;
            settings.Translate.ValidateServiceTier();
            settings.Analyze.ValidateServiceTier();
            settings.Split.ValidateServiceTier();
            return settings with { Proxy = proxy };
        }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }
    }

    public Task SaveAsync(AppSettings settings, CancellationToken ct)
    {
        settings = settings with { Proxy = settings.Proxy.Normalize(),
            NewProjectStyle = settings.NewProjectStyle is { } id && AssStyle.PresetIds.Contains(id) ? id : null };
        bool antigravity = SettingsChecks.UsesAntigravity(settings), claudeCode = SettingsChecks.UsesClaudeCode(settings);
        if (antigravity) SettingsLimits.ValidateAntigravity(settings.Antigravity);
        if (claudeCode) SettingsLimits.ValidateClaudeCode(settings.ClaudeCode);
        bool codex = SettingsChecks.UsesCodex(settings);
        if (codex) SettingsLimits.ValidateCodex(settings.Codex);
        if (antigravity || claudeCode || codex) settings = ApplyCliRoutes(settings);
        settings.OpenAiCompatible.Validate(settings.Translate.Provider == LlmProvider.OpenAiCompatible ||
            settings.Analyze.Provider == LlmProvider.OpenAiCompatible || settings.Split.Provider == LlmProvider.OpenAiCompatible);
        return AtomicJson.WriteAsync(FilePath, settings, V2sJsonContext.Default.AppSettings, ct);
    }

    private static AppSettings ApplyCliRoutes(AppSettings settings) => settings with
    {
        Translate = settings.Translate.ValidateCliRoute(),
        Analyze = settings.Analyze.ValidateCliRoute(),
        Split = settings.Split.ValidateCliRoute()
    };

    private static void FillMissing(JsonObject target, JsonObject defaults)
    {
        foreach (var (key, value) in defaults)
            if (!target.ContainsKey(key)) target[key] = value?.DeepClone();
    }
}
