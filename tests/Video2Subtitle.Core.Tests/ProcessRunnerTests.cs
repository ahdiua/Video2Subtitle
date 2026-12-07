using System.Diagnostics;
using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using Video2Subtitle.Core.Media;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed class ProcessRunnerTests
{
    [Fact, Trait("Category", "Local")]
    public async Task KillingFailureDoesNotEscapeCancellationOrBlockExit()
    {
        var ct = TestContext.Current.CancellationToken;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var childId = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var killCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new ProcessRunner
        {
            KillProcessTree = _ =>
            {
                killCalled.TrySetResult();
                throw new Win32Exception(5);
            }
        };
        var task = runner.RunAsync(new("pwsh", ["-NoProfile", "-NonInteractive", "-Command",
            "[Console]::WriteLine($PID); Start-Sleep -Seconds 12"])
        {
            OnOutput = line => childId.TrySetResult(int.Parse(line))
        }, stop.Token);
        using var child = Process.GetProcessById(await childId.Task.WaitAsync(TimeSpan.FromSeconds(20), ct));
        try
        {
            stop.Cancel();
            await killCalled.Task.WaitAsync(TimeSpan.FromSeconds(8), ct);
            var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(8), ct));
            Assert.Equal(stop.Token, canceled.CancellationToken);
            Assert.False(child.HasExited);
        }
        finally
        {
            if (!child.HasExited) child.Kill();
            await child.WaitForExitAsync(ct);
        }
    }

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
    public async Task WritesUtf8StdinWithoutBomClosesItAndAppliesEnvironmentAndWorkingDirectory()
    {
        var shell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(shell)) Assert.Skip("本机缺少 Windows PowerShell");
        var directory = Directory.CreateTempSubdirectory("v2s-process-");
        const string input = "{\"sentence\":\"月が出た。月亮出来了。\"}\n";
        try
        {
            const string script = """
                $buffer = [IO.MemoryStream]::new()
                [Console]::OpenStandardInput().CopyTo($buffer)
                [Console]::WriteLine([Convert]::ToBase64String($buffer.ToArray()))
                [Console]::WriteLine($env:V2S_PROCESS_SAMPLE)
                [Console]::WriteLine([Environment]::CurrentDirectory)
                """;
            var request = new ProcessRequest(shell, ["-NoProfile", "-NonInteractive", "-Command", script])
            {
                StandardInput = input, WorkingDirectory = directory.FullName,
                EnvironmentOverrides = new Dictionary<string, string?> { ["V2S_PROCESS_SAMPLE"] = "override" }
            };
            var output = await new ProcessRunner().RunAsync(request, TestContext.Current.CancellationToken);
            Assert.Equal(0, output.ExitCode);
            string[] lines = output.StandardOutput.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal([Convert.ToBase64String(Encoding.UTF8.GetBytes(input)), "override", directory.FullName], lines);
        }
        finally { directory.Delete(); }
    }

    [Fact, Trait("Category", "Local")]
    public async Task StreamsMegabyteStdinWhileChildFillsBothOutputPipesFirst()
    {
        var shell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(shell)) Assert.Skip("本机缺少 Windows PowerShell");
        string input = string.Concat(Enumerable.Repeat("月が出た。\n", 65536));
        byte[] expected = Encoding.UTF8.GetBytes(input);
        const string script = """
            $outLine = 'o' * 65536
            $errLine = 'e' * 65536
            for ($i = 0; $i -lt 16; $i++) {
                [Console]::Out.WriteLine($outLine)
                [Console]::Error.WriteLine($errLine)
            }
            $buffer = [IO.MemoryStream]::new()
            [Console]::OpenStandardInput().CopyTo($buffer)
            $hash = [Security.Cryptography.SHA256]::Create()
            [Console]::Out.WriteLine($buffer.Length)
            [Console]::Out.WriteLine([Convert]::ToBase64String($hash.ComputeHash($buffer.ToArray())))
            """;
        var request = new ProcessRequest(shell, ["-NoProfile", "-NonInteractive", "-Command", script]) { StandardInput = input };
        var result = await new ProcessRunner().RunAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(0, result.ExitCode);
        string[] stdout = result.StandardOutput.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        string[] stderr = result.StandardError.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(18, stdout.Length);
        Assert.Equal(16, stderr.Length);
        Assert.All(stdout[..16], line => Assert.Equal(new string('o', 65536), line));
        Assert.All(stderr, line => Assert.Equal(new string('e', 65536), line));
        Assert.Equal(expected.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), stdout[16]);
        Assert.Equal(Convert.ToBase64String(SHA256.HashData(expected)), stdout[17]);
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
