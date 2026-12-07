using System.ComponentModel;
using System.Diagnostics;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Diagnostics;

public sealed record ToolStatus(string Name, string? Path, string? Version, string? Error);

public sealed record EnvironmentReport(IReadOnlyList<ToolStatus> Tools, bool IsApiKeySet)
{
    public string? OpenAiStatus { get; init; }
}

public static class EnvironmentProbe
{
    public static async Task<EnvironmentReport> CheckAsync(string? mpvPath, CancellationToken cancellationToken)
    {
        var settings = await new SettingsStore().LoadAsync(cancellationToken);
        if (mpvPath is not null)
            settings = settings with { MpvPath = mpvPath };
        var report = await CheckAsync(new ToolLocator(settings), new ProcessRunner(),
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OR_API")), cancellationToken);
        return report with { OpenAiStatus = Workspace.SettingsChecks.OpenAiEndpoint(settings.OpenAiCompatible) };
    }

    internal static async Task<EnvironmentReport> CheckAsync(ToolLocator locator, IProcessRunner runner,
        bool isApiKeySet, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var tools = await Task.WhenAll(new[] { "ffmpeg", "ffprobe", "mpv" }.Select(name =>
            ProbeToolAsync(name, locator, runner, cancellationToken)));
        return new(tools, isApiKeySet);
    }

    private static async Task<ToolStatus> ProbeToolAsync(string name, ToolLocator locator, IProcessRunner runner,
        CancellationToken cancellationToken)
    {
        string? path;
        try { path = locator.Find(name); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        { return new(name, null, null, Messages.InvalidToolPath); }
        if (!File.Exists(path))
            return new(name, path, null, Messages.ExecutableNotFound);
        try
        {
            if (name == "mpv" && ToolLocator.IsMpvNetConsole(path)) return new(name, path, null, ToolLocator.ConsolePathError);
            if (name == "mpv" && ToolLocator.IsMpvNet(path))
            {
                // 设置页检查不启动 GUI，也不会把参数转交给已有的 mpv.net 实例。
                var versionInfo = FileVersionInfo.GetVersionInfo(path).FileVersion;
                return string.IsNullOrWhiteSpace(versionInfo) ? new(name, path, null, Messages.UnrecognizedMpvNetFileVersion) :
                    new(name, path, versionInfo, null);
            }
            var request = new ProcessRequest(path, [name == "mpv" ? "--version" : "-version"])
            {
                Timeout = TimeSpan.FromSeconds(10)
            };
            var result = await runner.RunAsync(request, cancellationToken);
            if (result.ExitCode != 0)
                return new(name, path, null, UiCulture.Format(Messages.VersionCommandReturnedExitCode, result.ExitCode));
            var version = ParseVersion(name, result.StandardOutput) ?? ParseVersion(name, result.StandardError);
            return new(name, path, version, version is null ? Messages.UnrecognizedVersion : null);
        }
        catch (TimeoutException)
        {
            return new(name, path, null, Messages.VersionCheckTimedOut);
        }
        catch (IOException)
        {
            return new(name, path, null, Messages.CouldnTReadThePlayerOrToolFile);
        }
        catch (Win32Exception)
        {
            return new(name, path, null, Messages.CouldnTStartTheExecutable);
        }
    }

    private static string? ParseVersion(string name, string output)
    {
        using var reader = new StringReader(output);
        while (reader.ReadLine() is { } line)
        {
            var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 2 || !fields[0].Equals(name, StringComparison.OrdinalIgnoreCase))
                continue;
            if (fields[1].Equals("version", StringComparison.OrdinalIgnoreCase))
                return fields.ElementAtOrDefault(2);
            if (name == "mpv")
                return fields[1];
        }
        return null;
    }

}
