using Video2Subtitle.Core.Diagnostics;
using Xunit;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Tests;

public sealed class EnvironmentProbeTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("v2s-probe-");
    private string DefaultMpv => Path.Combine(directory.FullName, "AnimeJaNai", "mpv.exe");

    [Fact]
    public async Task FindsToolsOnPathAndReadsVersionFromEitherStream()
    {
        var ffmpeg = CreatePathTool("ffmpeg");
        var ffprobe = CreatePathTool("ffprobe");
        var mpv = CreatePathTool("mpv");
        Task<ProcessResult> Run(string path, string argument, CancellationToken token)
        {
            Assert.True(token.CanBeCanceled);
            Assert.Equal(path == mpv ? "--version" : "-version", argument);
            if (path == ffmpeg)
                return Task.FromResult(new ProcessResult(0, "ffmpeg version n9.0 Copyright\nconfiguration: ...", ""));
            if (path == ffprobe)
                return Task.FromResult(new ProcessResult(0, "", "banner\r\nffprobe version 9.0-12"));
            return Task.FromResult(new ProcessResult(0, "mpv v0.41.0 Copyright", ""));
        }

        var report = await CheckAsync(null, DefaultMpv, _ => $"\"{directory.FullName}\"", Run,
            TestContext.Current.CancellationToken);

        Assert.Equal(new ToolStatus("ffmpeg", ffmpeg, "n9.0", null), report.Tools[0]);
        Assert.Equal(new ToolStatus("ffprobe", ffprobe, "9.0-12", null), report.Tools[1]);
        Assert.Equal(new ToolStatus("mpv", mpv, "v0.41.0", null), report.Tools[2]);
    }

    [Fact]
    public async Task MpvUsesExplicitPathThenDefaultThenPath()
    {
        CreatePathTool("mpv");
        Directory.CreateDirectory(Path.GetDirectoryName(DefaultMpv)!);
        File.WriteAllText(DefaultMpv, "");
        var custom = Path.Combine(directory.FullName, "my player.exe");
        File.WriteAllText(custom, "");

        async Task<ToolStatus> CheckMpv(string? requested)
        {
            var report = await CheckAsync(requested, DefaultMpv, _ => directory.FullName,
                (_, _, _) => Task.FromResult(new ProcessResult(0, "mpv v1.0", "")), TestContext.Current.CancellationToken);
            return Assert.Single(report.Tools, tool => tool.Name == "mpv");
        }

        Assert.Equal(custom, (await CheckMpv(custom)).Path);
        Assert.Equal(DefaultMpv, (await CheckMpv(null)).Path);
        var missing = custom + ".missing";
        Assert.Equal(new ToolStatus("mpv", missing, null, "未找到可执行文件"), await CheckMpv(missing));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("  ", false)]
    [InlineData("present", true)]
    public async Task ReportsMissingToolsAndOnlyApiKeyPresence(string? environmentValue, bool expected)
    {
        var report = await CheckAsync(null, DefaultMpv, name => name == "OR_API" ? environmentValue : null,
            (_, _, _) => throw new InvalidOperationException(), TestContext.Current.CancellationToken);
        Assert.Equal(expected, report.IsApiKeySet);
        Assert.Equal(3, report.Tools.Count);
        Assert.All(report.Tools, tool => Assert.Equal("未找到可执行文件", tool.Error));
    }

    [Theory]
    [InlineData(3, "ffmpeg version 9.0", "版本命令退出码 3")]
    [InlineData(0, "ffmpeg version", "未识别版本")]
    [InlineData(0, "unknown banner", "未识别版本")]
    public async Task ReportsFailedOrUnrecognizedVersion(int exitCode, string stdout, string expected)
    {
        var path = CreatePathTool("ffmpeg");
        var report = await CheckAsync(null, DefaultMpv, _ => directory.FullName,
            (_, _, _) => Task.FromResult(new ProcessResult(exitCode, stdout, "")), TestContext.Current.CancellationToken);
        Assert.Equal(new ToolStatus("ffmpeg", path, null, expected), report.Tools[0]);
    }

    [Fact]
    public async Task PropagatesCallerCancellationToTheRunner()
    {
        CreatePathTool("ffprobe");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Task<ProcessResult> Cancel(string path, string argument, CancellationToken token)
        {
            cancellation.Cancel();
            return Task.FromCanceled<ProcessResult>(token);
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CheckAsync(null, DefaultMpv, _ => directory.FullName, Cancel, cancellation.Token));
    }

    private static Task<EnvironmentReport> CheckAsync(string? mpvPath, string defaultMpv,
        Func<string, string?> variable, Func<string, string, CancellationToken, Task<ProcessResult>> run, CancellationToken ct)
    {
        var locator = new ToolLocator(new AppSettings { MpvPath = mpvPath }, defaultMpv, variable("PATH"));
        return EnvironmentProbe.CheckAsync(locator, new FakeRunner(run), !string.IsNullOrWhiteSpace(variable("OR_API")), ct);
    }

    private sealed class FakeRunner(Func<string, string, CancellationToken, Task<ProcessResult>> run) : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken ct)
        {
            Assert.Equal(TimeSpan.FromSeconds(10), request.Timeout);
            return run(request.FileName, Assert.Single(request.ArgumentList), ct);
        }
    }

    private string CreatePathTool(string name)
    {
        var path = Path.Combine(directory.FullName, OperatingSystem.IsWindows() ? name + ".exe" : name);
        File.WriteAllText(path, "");
        return path;
    }

    public void Dispose() => directory.Delete(recursive: true);
}
