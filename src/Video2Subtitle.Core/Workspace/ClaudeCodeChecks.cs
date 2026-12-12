using System.ComponentModel;
using System.Text.Json;
using Video2Subtitle.Core.Diagnostics;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Workspace;

public sealed record ClaudeCodeStatus(bool Found, bool? LoggedIn, string Message);

public static partial class SettingsChecks
{
    // stream-json 的初始化控制请求：返回模型列表和账户信息，不调用模型、不耗额度
    internal const string ClaudeCodeInitializeRequest = """{"type":"control_request","request_id":"v2s-init","request":{"subtype":"initialize"}}""";

    public static bool UsesClaudeCode(AppSettings settings) => settings.Translate.Provider == LlmProvider.ClaudeCode ||
        settings.Analyze.Provider == LlmProvider.ClaudeCode || settings.Split.Provider == LlmProvider.ClaudeCode;

    /// <summary>
    /// 本机有没有可用的 claude（只查文件，不启动）。设置页据此决定能否选 Claude Code。
    /// 设置的路径失效时也看自动查找的位置，免得选不了 Claude Code、也就打不开改路径的卡片。
    /// </summary>
    public static bool ClaudeCodeInstalled(AppSettings settings) => ClaudeCodeInstalled(settings, PlayerLocations.SystemLocations);

    internal static bool ClaudeCodeInstalled(AppSettings settings, PlayerLocations locations)
    {
        var locator = new ToolLocator(settings, locations);
        return ClaudeCodeCli.Usable(locator.Find("claude"), out _) || locator.InstalledCandidates("claude").Any(path => ClaudeCodeCli.Usable(path, out _));
    }

    public static Task<ClaudeCodeStatus> ClaudeCodeStatusAsync(AppSettings settings, CancellationToken ct) =>
        ClaudeCodeStatusAsync(settings, new ProcessRunner(), ct);

    internal static async Task<ClaudeCodeStatus> ClaudeCodeStatusAsync(AppSettings settings, IProcessRunner runner, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string? path = new ToolLocator(settings).Find("claude");
        if (!ClaudeCodeCli.Usable(path, out string problem)) return new(false, null, problem);
        try
        {
            var auth = await ClaudeCodeCli.ReadAuthAsync(path, settings.Proxy, runner, ct);
            if (!auth.LoggedIn) return new(true, false, UiCulture.Format(Messages.ClaudeCodeFoundNotLoggedIn, path, Messages.ClaudeCodeLoginRequired));
            if (!auth.IsSubscription)
                return new(true, false, UiCulture.Format(Messages.ClaudeCodeFoundNotLoggedIn, path,
                    UiCulture.Format(Messages.ClaudeCodeNotSubscription, auth.Method)));
            string plan = auth.Plan is { Length: > 0 } name ? char.ToUpperInvariant(name[0]) + name[1..] : "?";
            string message = UiCulture.Format(Messages.ClaudeCodeLoggedIn, path, plan);
            if (ClaudeCodeClient.LastQuota is { Length: > 0 } quota)
                message += "\n" + UiCulture.Format(Messages.ClaudeCodeLastQuota, string.Join(Messages.ListSeparator, quota.Select(DescribeQuota)));
            return new(true, true, message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException or Win32Exception or JsonException or ArgumentException)
        {
            ct.ThrowIfCancellationRequested();
            return new(true, null, UiCulture.Format(Messages.ClaudeCodeStatusFailed, path, HttpRedactor.Empty.Summary(ex.Message)));
        }
    }

    /// <summary>「5 小时额度已用 27%，12-11 05:00 重置」</summary>
    public static string DescribeQuota(SubscriptionQuota quota) => UiCulture.Format(Messages.ClaudeCodeQuotaUsed,
        ClaudeCodeClient.WindowName(quota.Window, shortName: false), quota.Utilization, quota.ResetsAt.ToLocalTime());

    // 「default」随账号订阅变化，记进路由后看不出实际模型，不放进候选
    public static string[] ClaudeCodeModelCandidates(ModelListStatus? catalog) =>
        catalog is { Success: true } && catalog.Models.Where(id => id != "default").ToArray() is { Length: > 0 } listed ? listed :
        ["opus", ClaudeCodeSettings.DefaultModel, "haiku", "fable",
            "claude-opus-5-5", "claude-sonnet-5-5", "claude-haiku-5-5", "claude-fable-5-2"];

    public static Task<ModelListStatus> ClaudeCodeModelsAsync(AppSettings settings, CancellationToken ct) =>
        ClaudeCodeModelsAsync(settings, new ProcessRunner(), ct);

    internal static async Task<ModelListStatus> ClaudeCodeModelsAsync(AppSettings settings, IProcessRunner runner, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string? path = new ToolLocator(settings).Find("claude");
        if (!ClaudeCodeCli.Usable(path, out string problem)) return new(false, problem, []);
        DirectoryInfo? directory = null;
        try
        {
            directory = Directory.CreateTempSubdirectory("v2s-claude-check-");
            var request = ClaudeCodeCli.Request(path, directory.FullName, [.. ClaudeCodeCli.BaseArguments, "--tools", ""],
                TimeSpan.FromSeconds(30), settings.Proxy) with { StandardInput = ClaudeCodeInitializeRequest + "\n" };
            var result = await runner.RunAsync(request, ct);
            ct.ThrowIfCancellationRequested();
            foreach (string line in result.StandardOutput.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                if (ReadClaudeCodeModels(line) is { } models)
                    return new(true, UiCulture.Format(Messages.ConnectedModelsAvailable, models.Length), models);
            }
            string detail = result.StandardError.Length > 0 ? result.StandardError : result.StandardOutput;
            if (ClaudeCodeCli.IsLoginError(detail)) return new(false, Messages.ClaudeCodeLoginRequired, []);
            return new(false, UiCulture.Format(Messages.ClaudeCodeModelsFailed, AntigravityCli.ErrorTail(detail)), []);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException or Win32Exception or ArgumentException)
        {
            ct.ThrowIfCancellationRequested();
            return new(false, UiCulture.Format(Messages.ClaudeCodeModelsFailed, HttpRedactor.Empty.Summary(ex.Message)), []);
        }
        finally { if (directory != null) AntigravityCli.RemoveTemporaryDirectory(directory); }
    }

    private static string[]? ReadClaudeCodeModels(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var response = document.RootElement.Field("response");
            if (document.RootElement.Text("type") != "control_response" || response.Text("subtype") != "success" ||
                response.Field("response").Field("models") is not { ValueKind: JsonValueKind.Array } models) return null;
            return models.EnumerateArray().Select(model => model.Text("value")?.Trim()).OfType<string>()
                .Where(id => id.Length > 0 && !id.Contains(':')).Distinct(StringComparer.Ordinal).ToArray();
        }
        catch (JsonException) { return null; }
    }
}
