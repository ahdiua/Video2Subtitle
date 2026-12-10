using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Llm;

/// <summary>claude auth status 的结果。订阅登录（claude.ai 或 setup-token 的 OAuth 令牌）才允许使用。</summary>
internal sealed record ClaudeCodeAuth(bool LoggedIn, string Method, string? Plan, string? ApiProvider)
{
    internal bool IsSubscription => LoggedIn && ApiProvider is null or "firstParty" &&
        (Method.Equals("claude.ai", StringComparison.OrdinalIgnoreCase) || Method.Contains("oauth", StringComparison.OrdinalIgnoreCase));
}

internal static class ClaudeCodeCli
{
    // 公共参数：不存会话；不加载用户和项目的设置（否则会跑用户的钩子、注入全局 CLAUDE.md、加载插件）；
    // 只用命令行给的 MCP（即没有）；关掉斜杠命令；需要确认的操作一律拒绝。
    internal static readonly string[] BaseArguments =
    [
        "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose", "--no-session-persistence",
        "--setting-sources", "", "--strict-mcp-config", "--disable-slash-commands", "--permission-mode", "dontAsk"
    ];

    // 外层环境的这些变量不传给 claude：ANTHROPIC_* 会改用 API key 或别的端点（-p 下 ANTHROPIC_API_KEY 总是优先于订阅登录），
    // CLAUDECODE、CLAUDE_PID、CLAUDE_CODE_* 是外层 Claude Code 会话的标记和覆盖项。
    // 保留无头环境登录用的 CLAUDE_CODE_OAUTH_TOKEN 和 Windows 上的 Git Bash 路径。
    private static readonly string[] KeptVariables = ["CLAUDE_CODE_OAUTH_TOKEN", "CLAUDE_CODE_GIT_BASH_PATH"];

    /// <summary>找到的 claude 能否使用；不能时 error 为原因。</summary>
    // npm 版在 Windows 上只有 claude.cmd 等脚本，经 cmd.exe 转发会改写含引号的参数（如 --json-schema），不支持
    internal static bool Usable([NotNullWhen(true)] string? path, out string error)
    {
        error = !File.Exists(path) ? Messages.ClaudeCodeNotFound
            : Path.GetExtension(path).ToLowerInvariant() is ".cmd" or ".bat" or ".ps1" ? Messages.ClaudeCodeScriptUnsupported : "";
        return error.Length == 0;
    }

    internal static ProcessRequest Request(string executable, string workspace, IReadOnlyList<string> arguments, TimeSpan timeout,
        ProxySettings proxy, IEnumerable<string>? inherited = null, int? maxOutputTokens = null) =>
        new(executable, arguments)
        {
            WorkingDirectory = workspace, Timeout = timeout, StandardInput = "",
            EnvironmentOverrides = EnvironmentOverrides(NetworkProxy.ProcessRoute(proxy),
                inherited ?? Environment.GetEnvironmentVariables().Keys.Cast<string>(), maxOutputTokens)
        };

    internal static Dictionary<string, string?> EnvironmentOverrides((ProxyMode Mode, Uri? Endpoint) route, IEnumerable<string> inherited,
        int? maxOutputTokens = null)
    {
        if (route.Mode == ProxyMode.Socks5) throw new ArgumentException(Messages.ClaudeCodeSocksUnsupported);
        var environment = new Dictionary<string, string?>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (string name in inherited)
            if (IsSessionVariable(name)) environment[name] = null;
        environment["DISABLE_AUTOUPDATER"] = "1";
        if (maxOutputTokens is int tokens) environment["CLAUDE_CODE_MAX_OUTPUT_TOKENS"] = tokens.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (route.Mode == ProxyMode.System) return environment;
        // claude 先读小写的 https_proxy，Unix 上大小写是两个变量，要一起设
        string? endpoint = route.Endpoint is { } uri ? FormattableString.Invariant($"{uri.Scheme}://{uri.Host}:{uri.Port}") : null;
        foreach (string name in new[] { "HTTPS_PROXY", "https_proxy", "HTTP_PROXY", "http_proxy" }) environment[name] = endpoint;
        if (route.Mode == ProxyMode.None)
            foreach (string name in new[] { "NO_PROXY", "no_proxy" }) environment[name] = "*";
        return environment;
    }

    private static bool IsSessionVariable(string name) =>
        name.Equals("CLAUDECODE", StringComparison.OrdinalIgnoreCase) || name.Equals("CLAUDE_PID", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("ANTHROPIC_", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("CLAUDE_CODE_", StringComparison.OrdinalIgnoreCase) && !KeptVariables.Contains(name, StringComparer.OrdinalIgnoreCase);

    internal static async Task<ClaudeCodeAuth> ReadAuthAsync(string executable, ProxySettings proxy, IProcessRunner runner, CancellationToken ct)
    {
        var directory = Directory.CreateTempSubdirectory("v2s-claude-check-");
        try
        {
            var result = await runner.RunAsync(Request(executable, directory.FullName, ["auth", "status", "--json"], TimeSpan.FromSeconds(30), proxy), ct);
            ct.ThrowIfCancellationRequested();
            // 未登录时退出码为 1，stdout 仍是 JSON
            using var document = JsonDocument.Parse(result.StandardOutput);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new JsonException();
            return new(root.Field("loggedIn").ValueKind == JsonValueKind.True, root.Text("authMethod") ?? "none",
                root.Text("subscriptionType"), root.Text("apiProvider"));
        }
        finally { AntigravityCli.RemoveTemporaryDirectory(directory); }
    }

    internal static bool IsLoginError(string text) => Includes(text,
        ["not logged in", "please run /login", "invalid api key", "oauth token has expired", "oauth token revoked", "no_credential",
            "authentication_error", "authentication failed"]);

    internal static bool IsNetworkError(string text) => Includes(text,
        ["connection error", "econnrefused", "econnreset", "etimedout", "enotfound", "eai_again", "fetch failed", "socket hang up",
            "unable to connect", "network error"]);

    private static bool Includes(string text, string[] keywords) =>
        keywords.Any(keyword => text.Contains(keyword, StringComparison.OrdinalIgnoreCase));
}
