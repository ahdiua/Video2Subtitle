using System.ComponentModel;
using System.Text.Json;
using Video2Subtitle.Core.Diagnostics;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Workspace;

public sealed record AntigravityQuota(string Group, string Window, double RemainingFraction, DateTimeOffset ResetTime);
public sealed record AntigravityUsageStatus(bool Found, bool? LoggedIn, string Message, AntigravityQuota[] Quotas);

public static partial class SettingsChecks
{
    public static bool UsesAntigravity(AppSettings settings) => settings.Translate.Provider == LlmProvider.Antigravity ||
        settings.Analyze.Provider == LlmProvider.Antigravity || settings.Split.Provider == LlmProvider.Antigravity;

    /// <summary>本机有没有 agy（只查文件，不启动）。设置的路径失效时也看自动查找的位置。</summary>
    public static bool AntigravityInstalled(AppSettings settings) => AntigravityInstalled(settings, PlayerLocations.SystemLocations);

    internal static bool AntigravityInstalled(AppSettings settings, PlayerLocations locations)
    {
        var locator = new ToolLocator(settings, locations);
        return File.Exists(locator.Find("agy")) || locator.InstalledCandidates("agy").Any();
    }

    public static Task<AntigravityUsageStatus> AntigravityUsageAsync(AppSettings settings, CancellationToken ct) =>
        AntigravityUsageAsync(settings, new ProcessRunner(), ct);

    internal static async Task<AntigravityUsageStatus> AntigravityUsageAsync(AppSettings settings, IProcessRunner runner, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string? path = new ToolLocator(settings).Find("agy");
        if (!File.Exists(path)) return new(false, null, Messages.AntigravityNotFound, []);
        try
        {
            var output = await RunAntigravityCheckAsync(path, ["usage", "--json"], settings.Proxy, runner, ct);
            string reason = output.StandardError;
            try
            {
                using var document = JsonDocument.Parse(output.StandardOutput);
                var result = document.RootElement;
                if (output.ExitCode == 0 && result.Text("status") == "SUCCESS" &&
                    result.Field("command").Field("data").Field("groups") is { ValueKind: JsonValueKind.Array } groups)
                {
                    var quotas = ReadAntigravityQuotas(groups);
                    var lines = quotas.Select(q => UiCulture.Format(Messages.AntigravityQuotaRemaining, q.Group,
                        q.Window == "weekly" ? Messages.AntigravityWeeklyWindow : Messages.AntigravityFiveHourWindow,
                        q.RemainingFraction, q.ResetTime.ToLocalTime()));
                    string message = UiCulture.Format(Messages.AntigravityLoggedIn, path);
                    return new(true, true, message + "\n" + (quotas.Length == 0 ? Messages.AntigravityNoQuotaData : string.Join("\n", lines)), quotas);
                }
                reason = result.Text("error") ?? (reason.Length == 0 ? Messages.AntigravityInvalidUsage : reason);
            }
            catch (JsonException) when (reason.Length > 0) { /* 失败时只有 stderr 也能用来判断登录状态。 */ }
            if (!AntigravityCli.IsQuotaError(reason) && !AntigravityCli.IsNetworkError(reason) && AntigravityCli.IsLoginError(reason))
                return new(true, false, UiCulture.Format(Messages.AntigravityFoundNotLoggedIn, path, Messages.AntigravityLoginRequired), []);
            return UsageFailed(path, AntigravityCli.ErrorTail(reason));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException or Win32Exception or JsonException or ArgumentException)
        {
            ct.ThrowIfCancellationRequested();
            return UsageFailed(path, ex is JsonException ? Messages.AntigravityInvalidUsage : HttpRedactor.Empty.Summary(ex.Message));
        }
    }

    private static AntigravityUsageStatus UsageFailed(string path, string reason) =>
        new(true, null, UiCulture.Format(Messages.AntigravityUsageFailed, path, reason), []);

    private static AntigravityQuota[] ReadAntigravityQuotas(JsonElement groups)
    {
        List<AntigravityQuota> quotas = [];
        foreach (var group in groups.EnumerateArray())
        {
            if (group.Text("name") is not { Length: > 0 } name ||
                group.Field("buckets") is not { ValueKind: JsonValueKind.Array } buckets) continue;
            foreach (var bucket in buckets.EnumerateArray())
            {
                string? window = bucket.Text("window");
                if (window is not ("weekly" or "5h") ||
                    bucket.Field("remaining_fraction") is not { ValueKind: JsonValueKind.Number } remaining ||
                    !remaining.TryGetDouble(out var fraction) || fraction is < 0 or > 1 ||
                    bucket.Field("reset_time") is not { ValueKind: JsonValueKind.String } reset ||
                    !reset.TryGetDateTimeOffset(out var time)) continue;
                quotas.Add(new(HttpRedactor.Empty.Redact(name), window, fraction, time));
            }
        }
        return quotas.ToArray();
    }

    public static string[] AntigravityModelCandidates(ModelListStatus? catalog) =>
        catalog is { Success: true, Models.Length: > 0 }
            ? catalog.Models.Select(WithoutEffort).Distinct(StringComparer.Ordinal).ToArray()
            : [AntigravitySettings.DefaultModel, "gemini-4-neon", "gemini-4-carbon"];

    // 仅菜单把强度交给独立的下拉框。原始目录和手填路由仍允许带强度的 ID。
    private static string WithoutEffort(string model)
    {
        int dash = model.LastIndexOf('-');
        return dash > 0 && model[(dash + 1)..].ToLowerInvariant() is "none" or "low" or "medium" or "high" or "xhigh" or "max"
            ? model[..dash] : model;
    }

    public static Task<ModelListStatus> AntigravityModelsAsync(AppSettings settings, CancellationToken ct) =>
        AntigravityModelsAsync(settings, new ProcessRunner(), ct);

    internal static async Task<ModelListStatus> AntigravityModelsAsync(AppSettings settings, IProcessRunner runner, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string? path = new ToolLocator(settings).Find("agy");
        if (!File.Exists(path)) return new(false, Messages.AntigravityNotFound, []);
        try
        {
            var output = await RunAntigravityCheckAsync(path, ["models"], settings.Proxy, runner, ct);
            if (output.ExitCode != 0)
            {
                if (!AntigravityCli.IsQuotaError(output.StandardError) && !AntigravityCli.IsNetworkError(output.StandardError) &&
                    AntigravityCli.IsLoginError(output.StandardError)) return new(false, Messages.AntigravityLoginRequired, []);
                return new(false, UiCulture.Format(Messages.AntigravityModelsFailed, AntigravityCli.ErrorTail(output.StandardError)), []);
            }
            string[] models = output.StandardOutput.Split('\n')
                .Select(line => line.Split('\t', 2, StringSplitOptions.TrimEntries))
                .Where(fields => fields.Length == 2 && fields[0].Length > 0 && !fields[0].Contains(':') && fields[1].Length > 0)
                .Select(fields => fields[0]).Distinct(StringComparer.Ordinal).ToArray();
            return new(true, UiCulture.Format(Messages.ConnectedModelsAvailable, models.Length), models);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException or Win32Exception or ArgumentException)
        {
            ct.ThrowIfCancellationRequested();
            return new(false, UiCulture.Format(Messages.AntigravityModelsFailed, HttpRedactor.Empty.Summary(ex.Message)), []);
        }
    }

    private static async Task<ProcessResult> RunAntigravityCheckAsync(string executable, string[] arguments, ProxySettings proxy,
        IProcessRunner runner, CancellationToken ct)
    {
        var directory = Directory.CreateTempSubdirectory("v2s-agy-check-");
        try
        {
            var request = AntigravityCli.Request(executable, directory.FullName, arguments, TimeSpan.FromSeconds(30), proxy);
            var result = await runner.RunAsync(request, ct);
            ct.ThrowIfCancellationRequested();
            return result;
        }
        finally { AntigravityCli.RemoveTemporaryDirectory(directory); }
    }
}
