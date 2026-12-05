using System.ComponentModel;
using System.Diagnostics;

namespace Video2Subtitle.Core.Diagnostics;

public sealed record ToolStatus(string Name, string? Path, string? Version, string? Error);

public sealed record EnvironmentReport(IReadOnlyList<ToolStatus> Tools, bool IsApiKeySet);

public static class EnvironmentProbe
{
    public static Task<EnvironmentReport> CheckAsync(string? mpvPath, CancellationToken cancellationToken)
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var defaultMpv = Path.Combine(localAppData, "Programs", "mpv-AnimeJaNai", "mpv.exe");
        return CheckAsync(mpvPath, defaultMpv, Environment.GetEnvironmentVariable, RunVersionAsync, cancellationToken);
    }

    internal static async Task<EnvironmentReport> CheckAsync(
        string? mpvPath, string defaultMpv, Func<string, string?> getVariable,
        Func<string, string, CancellationToken, Task<VersionOutput>> runVersion, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var directories = (getVariable("PATH") ?? "").Split(Path.PathSeparator,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string? FindOnPath(string name)
        {
            var fileName = OperatingSystem.IsWindows() ? name + ".exe" : name;
            return directories.Select(dir => Path.Combine(dir.Trim('"'), fileName)).FirstOrDefault(File.Exists);
        }

        mpvPath ??= File.Exists(defaultMpv) ? defaultMpv : FindOnPath("mpv");
        var tools = await Task.WhenAll(
            ProbeToolAsync("ffmpeg", FindOnPath("ffmpeg"), "-version", runVersion, cancellationToken),
            ProbeToolAsync("ffprobe", FindOnPath("ffprobe"), "-version", runVersion, cancellationToken),
            ProbeToolAsync("mpv", mpvPath, "--version", runVersion, cancellationToken));
        return new(tools, !string.IsNullOrWhiteSpace(getVariable("OR_API")));
    }

    private static async Task<ToolStatus> ProbeToolAsync(string name, string? path, string argument,
        Func<string, string, CancellationToken, Task<VersionOutput>> runVersion, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
            return new(name, path, null, "未找到可执行文件");

        path = Path.GetFullPath(path);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var result = await runVersion(path, argument, timeout.Token);
            if (result.ExitCode != 0)
                return new(name, path, null, $"版本命令退出码 {result.ExitCode}");
            var version = ParseVersion(name, result.StandardOutput) ?? ParseVersion(name, result.StandardError);
            return new(name, path, version, version is null ? "未识别版本" : null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            return new(name, path, null, "版本检测超时");
        }
        catch (Win32Exception)
        {
            return new(name, path, null, "无法启动可执行文件");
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

    internal sealed record VersionOutput(int ExitCode, string StandardOutput, string StandardError);

    private static async Task<VersionOutput> RunVersionAsync(string path, string argument, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add(argument);
        startInfo.Environment.Remove("OR_API");
        cancellationToken.ThrowIfCancellationRequested();
        using var process = Process.Start(startInfo)!;
        using var registration = cancellationToken.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { /* 进程已退出。 */ }
        });
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(cancellationToken));
        cancellationToken.ThrowIfCancellationRequested();
        return new(process.ExitCode, await stdout, await stderr);
    }
}
