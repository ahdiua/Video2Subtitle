using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Workspace;

public sealed record CodexModel(string Id, string[] Efforts);
public sealed record CodexStatus(bool LoggedIn, string Message, CodexModel[] Models, SubscriptionQuota[] Quotas);

public static partial class SettingsChecks
{
    public static bool UsesCodex(AppSettings settings) => settings.Translate.Provider == LlmProvider.Codex ||
        settings.Analyze.Provider == LlmProvider.Codex || settings.Split.Provider == LlmProvider.Codex;

    public static bool CodexInstalled(AppSettings settings)
    {
        var locator = new ToolLocator(settings);
        return CodexCli.Usable(locator.Find("codex"), out _) || locator.InstalledCandidates("codex").Any(path => CodexCli.Usable(path, out _));
    }

    public static Task<CodexStatus> CodexStatusAsync(AppSettings settings, CancellationToken ct) =>
        CodexStatusAsync(settings, new ProcessRunner(), ct);

    internal static async Task<CodexStatus> CodexStatusAsync(AppSettings settings, IProcessRunner runner, CancellationToken ct)
    {
        string executable;
        try { executable = await CodexCli.CheckLoginAsync(settings, runner, ct); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException or InvalidOperationException or ArgumentException)
        {
            ct.ThrowIfCancellationRequested();
            return new(false, ex is InvalidOperationException or ArgumentException ? ex.Message : Messages.CodexStatusFailed, [], []);
        }

        List<CodexModel> models = [];
        List<SubscriptionQuota> quotas = [];
        var directory = Directory.CreateTempSubdirectory("v2s-codex-status-");
        try
        {
            // 只查元数据，不创建 thread 或 turn，也不读取用户资料。
            var request = CodexCli.Request(executable, directory.FullName,
                ["app-server", "-c", "model_provider=\"openai\"", "--disable", "hooks", "--disable", "plugins", "--disable", "apps"],
                settings.Proxy) with
            {
                StandardInput = null, CollectError = false,
                Dialog = (reader, writer, token) => ReadCatalogAsync(reader, writer, models, quotas, token)
            };
            await runner.RunAsync(request, ct);
            ct.ThrowIfCancellationRequested();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException or Win32Exception or JsonException)
        {
            ct.ThrowIfCancellationRequested();
            // 某些版本只有模型列表，仍显示已取得的部分，不影响手动填写模型。
        }
        finally { AntigravityCli.RemoveTemporaryDirectory(directory); }
        List<string> lines = [Messages.CodexLoggedIn];
        lines.Add(models.Count == 0 ? Messages.CodexModelsUnavailable : UiCulture.Format(Messages.ConnectedModelsAvailable, models.Count));
        lines.AddRange(quotas.Select(DescribeQuota));
        return new(true, string.Join(Environment.NewLine, lines), models.ToArray(), quotas.ToArray());
    }

    internal static async Task ReadCatalogAsync(StreamReader reader, StreamWriter writer, List<CodexModel> models,
        List<SubscriptionQuota> quotas, CancellationToken ct)
    {
        int id = 0;
        async Task<JsonElement> CallAsync(string method, JsonObject args)
        {
            var message = new JsonObject { ["id"] = ++id, ["method"] = method, ["params"] = args };
            await writer.WriteLineAsync(message.ToJsonString().AsMemory(), ct);
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.Field("id") is { ValueKind: JsonValueKind.Number } key && key.TryGetInt32(out int n) && n == id &&
                    root.Field("method").ValueKind == JsonValueKind.Undefined)
                    return root.Field("result").Clone();
            }
            throw new EndOfStreamException();
        }

        var hello = await CallAsync("initialize", new JsonObject
        {
            ["clientInfo"] = new JsonObject { ["name"] = "video2subtitle", ["title"] = "Video2Subtitle", ["version"] = "1.0" }
        });
        if (hello.ValueKind != JsonValueKind.Object) return;
        await writer.WriteLineAsync("""{"method":"initialized","params":{}}""".AsMemory(), ct);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            var result = await CallAsync("model/list", new JsonObject { ["limit"] = 100, ["includeHidden"] = false, ["cursor"] = cursor });
            if (result.Field("data") is not { ValueKind: JsonValueKind.Array } data) break;
            foreach (var model in data.EnumerateArray())
            {
                string? name = model.Text("model") ?? model.Text("id");
                if (string.IsNullOrWhiteSpace(name) || model.Field("hidden").ValueKind == JsonValueKind.True ||
                    models.Any(m => m.Id == name)) continue;
                var levels = model.Field("supportedReasoningEfforts");
                string[] efforts = levels.ValueKind == JsonValueKind.Array
                    ? levels.EnumerateArray().Select(e => e.Text("reasoningEffort")?.ToUpperInvariant()).OfType<string>()
                        .Where(CodexSettings.Efforts.Contains).Distinct().ToArray() : [];
                models.Add(new(name, efforts));
            }
            cursor = result.Text("nextCursor");
        } while (!string.IsNullOrEmpty(cursor) && cursors.Add(cursor));

        var limits = (await CallAsync("account/rateLimits/read", new JsonObject())).Field("rateLimits");
        foreach (string key in new[] { "primary", "secondary" })
        {
            var item = limits.Field(key);
            if (item.Field("windowDurationMins") is not { ValueKind: JsonValueKind.Number } duration || !duration.TryGetInt32(out int minutes) ||
                item.Field("usedPercent") is not { ValueKind: JsonValueKind.Number } used || !used.TryGetDouble(out double percent) ||
                item.Field("resetsAt") is not { ValueKind: JsonValueKind.Number } reset || !reset.TryGetInt64(out long seconds) ||
                minutes <= 0 || seconds is < 0 or > 253402300799) continue;
            string name = minutes switch { 300 => "five_hour", 10080 => "seven_day", _ => FormattableString.Invariant($"{minutes} min") };
            quotas.Add(new(name, Math.Clamp(percent / 100, 0, 1), DateTimeOffset.FromUnixTimeSeconds(seconds)));
        }
    }
}
