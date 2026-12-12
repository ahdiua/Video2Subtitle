using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Llm;

internal static class CodexCli
{
    internal static bool Usable([NotNullWhen(true)] string? path, out string error)
    {
        error = !File.Exists(path) ? Messages.CodexNotFound
            : Path.GetExtension(path).ToLowerInvariant() is ".cmd" or ".bat" or ".ps1" ? Messages.CodexScriptUnsupported : "";
        return error.Length == 0;
    }

    internal static ProcessRequest Request(string executable, string workspace, IReadOnlyList<string> args,
        ProxySettings proxy, int seconds = 30) => new(executable, args)
    {
        WorkingDirectory = workspace, Timeout = TimeSpan.FromSeconds(seconds), StandardInput = "",
        EnvironmentOverrides = EnvironmentOverrides(NetworkProxy.ProcessRoute(proxy), Environment.GetEnvironmentVariables().Keys.Cast<string>())
    };

    internal static Dictionary<string, string?> EnvironmentOverrides((ProxyMode Mode, Uri? Endpoint) route, IEnumerable<string> keys)
    {
        var env = new Dictionary<string, string?>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (string key in keys)
        {
            if (key.StartsWith("OPENAI_", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("CODEX_", StringComparison.OrdinalIgnoreCase) && !key.Equals("CODEX_HOME", StringComparison.OrdinalIgnoreCase) ||
                key is "GEMINI_API_KEY" or "ANTHROPIC_API_KEY" or "GOOGLE_APPLICATION_CREDENTIALS")
                env[key] = null;
        }
        if (route.Mode == ProxyMode.System) return env;
        string? endpoint = route.Endpoint?.GetLeftPart(UriPartial.Authority);
        foreach (string name in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY" })
        {
            string? value = name == "NO_PROXY" ? (route.Mode == ProxyMode.None ? "*" : null) : endpoint;
            env[name] = env[name.ToLowerInvariant()] = value;
        }
        return env;
    }

    // 每批在获得并发名额后再检查，不能依赖上次登录结果。不要对用户的登录存储强制执行 forced_login_method。
    internal static async Task<string> CheckLoginAsync(AppSettings settings, IProcessRunner runner, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string? executable = new ToolLocator(settings).Find("codex");
        if (!Usable(executable, out string error)) throw new InvalidOperationException(error);
        var dir = Directory.CreateTempSubdirectory("v2s-codex-login-");
        try
        {
            var result = await runner.RunAsync(Request(executable, dir.FullName, ["login", "status"], settings.Proxy), ct);
            ct.ThrowIfCancellationRequested();
            string[] lines = (result.StandardOutput + "\n" + result.StandardError)
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (result.ExitCode != 0 || !lines.Any(s => s is "Logged in using ChatGPT" or "Logged in with ChatGPT") ||
                lines.Any(s => s.Contains("API key", StringComparison.OrdinalIgnoreCase)))
                throw LoginRequired();
            return executable;
        }
        catch (Win32Exception) { throw new InvalidOperationException(Messages.CodexStartFailed); }
        finally { AntigravityCli.RemoveTemporaryDirectory(dir); }
    }

    internal static InvalidOperationException LoginRequired() =>
        new InvalidOperationException(Messages.CodexLoginRequired).WithFailure(PipelineFailure.CodexLogin);

    internal static List<string> Arguments(LlmRoute route, string system, string schema, bool search)
    {
        // 文件名按 TOML 基本字符串编码，路径包含空格、引号或反斜杠时仍是一个参数。
        string path = JsonEncodedText.Encode(system).ToString();
        List<string> args = ["-a", "never", "exec", "--ignore-user-config", "--ephemeral", "--skip-git-repo-check",
            "--sandbox", "read-only", "--json", "--output-schema", schema, "-m", route.Model,
            "-c", "model_provider=\"openai\"", "-c", $"model_instructions_file=\"{path}\"",
            "-c", search ? "web_search=\"live\"" : "web_search=\"disabled\"",
            "-c", "project_doc_max_bytes=0", "-c", "skills.include_instructions=false", "-c", "skills.bundled.enabled=false"];
        if (route.ThinkingLevel is { } level) args.AddRange(["-c", $"model_reasoning_effort=\"{level.ToLowerInvariant()}\""]);
        foreach (string feature in new[] { "shell_tool", "apps", "hooks", "plugins", "multi_agent", "image_generation", "view_image" })
            args.AddRange(["--disable", feature]);
        args.Add("-");
        return args;
    }
}
