using System.Text.Json;
using System.Text.RegularExpressions;
using Video2Subtitle.Core.Diagnostics;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Llm;

internal static partial class AntigravityCli
{
    internal static ProcessRequest Request(string executable, string workspace, IReadOnlyList<string> arguments,
        TimeSpan timeout, ProxySettings proxy) =>
        new(executable, arguments)
        {
            WorkingDirectory = workspace, Timeout = timeout, StandardInput = "",
            EnvironmentOverrides = EnvironmentOverrides(NetworkProxy.ProcessRoute(proxy))
        };

    private static Dictionary<string, string?> EnvironmentOverrides((ProxyMode Mode, Uri? Endpoint) route)
    {
        var environment = new Dictionary<string, string?> { ["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true" };
        if (route.Mode == ProxyMode.System) return environment;
        string? endpoint = route.Endpoint is { } uri ? FormattableString.Invariant($"{uri.Scheme}://{uri.Host}:{uri.Port}") : null;
        environment["HTTP_PROXY"] = endpoint;
        environment["HTTPS_PROXY"] = endpoint;
        environment["ALL_PROXY"] = route.Mode == ProxyMode.Socks5 ? endpoint : null;
        if (route.Mode == ProxyMode.None) environment["NO_PROXY"] = "*";
        return environment;
    }

    // 1.5.29 是验证过 finish 白名单的最低版本。更早版本仍可用旧请求，但不能省略工具权限设置。
    internal static async Task<bool> SupportsTranslationAgentAsync(string executable, ProxySettings proxy, IProcessRunner runner,
        CancellationToken ct)
    {
        var directory = Directory.CreateTempSubdirectory("v2s-agy-version-");
        try
        {
            Task<ProcessResult> Probe(string arg) => runner.RunAsync(
                Request(executable, directory.FullName, [arg], TimeSpan.FromSeconds(15), proxy), ct);
            var result = await Probe("--version");
            if (result.ExitCode == 0 && Version.TryParse(result.StandardOutput.Trim().TrimStart('v'), out var version) &&
                version >= new Version(1, 5, 29)) return true;
            var help = await Probe("--help");
            if (help.ExitCode != 0 || !(help.StandardOutput + help.StandardError).Contains("--settings", StringComparison.Ordinal))
                throw new InvalidOperationException(Messages.AntigravityUpdateRequired);
            return false;
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new InvalidOperationException(UiCulture.Format(Messages.AntigravityStartFailed, HttpRedactor.Empty.Summary(ex.Message)));
        }
        finally { RemoveTemporaryDirectory(directory); }
    }

    internal static void RemoveTemporaryDirectory(DirectoryInfo directory)
    {
        try { directory.Delete(recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static JsonElement Field(this JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var field) ? field : default;

    internal static string? Text(this JsonElement element, string name) =>
        element.Field(name) is { ValueKind: JsonValueKind.String } field ? field.GetString() : null;

    internal static string ErrorTail(string stderr)
    {
        string[] lines = stderr.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string tail = string.Join("\n", lines.TakeLast(4));
        return HttpRedactor.Empty.Summary(tail);
    }

    internal static bool IsLoginError(string error) => Includes(error,
        ["authentication required", "keyring", "not logged in", "not authenticated", "please sign in", "please sign-in",
            "login required", "sign-in required", "sign in required", "login is required"]);

    internal static bool IsQuotaError(string error) => Includes(error,
        ["quota", "rate limit", "429", "resource_exhausted", "exhausted", "limit reached", "too many requests"]);

    internal static bool IsNetworkError(string error) => Includes(error,
        ["proxyconnect", "dial tcp", "connectex", "connection refused", "connection reset", "i/o timeout", "tls handshake",
            "no such host"]) || Eof().IsMatch(error);

    [GeneratedRegex(@"\bEOF\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Eof();

    private static bool Includes(string error, string[] keywords) =>
        keywords.Any(keyword => error.Contains(keyword, StringComparison.OrdinalIgnoreCase));
}
