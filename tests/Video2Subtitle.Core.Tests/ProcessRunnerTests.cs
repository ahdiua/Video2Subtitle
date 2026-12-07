using System.Diagnostics;
using Video2Subtitle.Core.Media;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed class ProcessRunnerTests
{
    [Fact]
    public async Task DrainsBothPipesWithoutCollectingAndExcludesApiKey()
    {
        var shell = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh";
        string[] args = OperatingSystem.IsWindows()
            ? ["/d", "/c", "if defined OR_API exit /b 99\r\n"]
            : ["-c", "test -z \"$OR_API\" || exit 99"];
        var runner = new ProcessRunner();
        var ct = TestContext.Current.CancellationToken;
        var check = await runner.RunAsync(new(shell, args), ct);
        Assert.Equal(0, check.ExitCode);

        args = OperatingSystem.IsWindows()
            ? ["/d", "/c", "(echo output)&(echo error 1>&2)&exit /b 7"]
            : ["-c", "echo output; echo error >&2; exit 7"];
        var output = new List<string>();
        var error = new List<string>();
        var result = await runner.RunAsync(new(shell, args)
        {
            OnOutput = output.Add, OnError = error.Add, CollectOutput = false, CollectError = false
        }, ct);
        Assert.Equal(new ProcessResult(7, "", ""), result);
        Assert.Equal("output", Assert.Single(output).Trim());
        Assert.Equal("error", Assert.Single(error).Trim());
    }

    [Fact, Trait("Category", "Local")]
    public async Task PassesBinaryStdoutWithoutDecodingAndDrainsStderr()
    {
        var shell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(shell)) Assert.Skip("本机缺少 Windows PowerShell");
        using var bytes = new MemoryStream();
        var request = new ProcessRequest(shell, ["-NoProfile", "-NonInteractive", "-Command",
            "[Console]::Error.WriteLine('stderr'); [Console]::OpenStandardOutput().Write([byte[]](0,255,13,10,0),0,5)"])
        {
            StdoutHandler = (stream, ct) => stream.CopyToAsync(bytes, ct),
            OnOutput = _ => throw new InvalidOperationException("二进制模式调用了文本回调")
        };
        var result = await new ProcessRunner().RunAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(new byte[] { 0, 255, 13, 10, 0 }, bytes.ToArray());
        Assert.Equal("", result.StandardOutput);
        Assert.Equal("stderr", result.StandardError.Trim());
        Assert.Equal(0, result.ExitCode);
    }

    [Theory, Trait("Category", "Local")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task StopsChildTreeOnCancellationOrTimeout(bool timeout, bool binary)
    {
        var shell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(shell))
            Assert.Skip("本机缺少 Windows PowerShell");
        var ct = TestContext.Current.CancellationToken;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var child = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        const string script = """
            $process = Start-Process -FilePath (Join-Path $PSHOME 'powershell.exe') -WindowStyle Hidden -PassThru -ArgumentList '-NoProfile -Command Start-Sleep -Seconds 60'
            $process.Id
            Start-Sleep -Seconds 60
            """;
        var running = new ProcessRunner().RunAsync(new ProcessRequest(shell, ["-NoProfile", "-NonInteractive", "-Command", script])
        {
            // CI 上 Windows PowerShell 冷启动可能超过 4 秒，超时太短会在打印子进程 ID 前就杀掉进程树
            Timeout = TimeSpan.FromSeconds(timeout ? 15 : 50),
            OnOutput = line => child.TrySetResult(int.Parse(line)),
            StdoutHandler = binary ? async (stream, token) =>
            {
                using var reader = new StreamReader(stream, leaveOpen: true);
                child.TrySetResult(int.Parse((await reader.ReadLineAsync(token))!));
                await reader.ReadToEndAsync(token);
            } : null
        }, cancellation.Token);
        if (await Task.WhenAny(child.Task, running).WaitAsync(TimeSpan.FromSeconds(45), ct) != child.Task)
            Assert.Fail($"打印子进程 ID 前进程已结束：{running.Exception?.GetBaseException().Message}");
        int childId = await child.Task;
        using var descendant = Process.GetProcessById(childId);
        if (timeout)
            await Assert.ThrowsAsync<TimeoutException>(() => running);
        else
        {
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        }
        Assert.True(descendant.HasExited);
    }
}
