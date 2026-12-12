using System.Diagnostics;
using System.Text;

namespace Video2Subtitle.Core.Media;

public sealed record ProcessRequest(string FileName, IReadOnlyList<string> ArgumentList)
{
    public string? StandardInput { get; init; }
    public string? WorkingDirectory { get; init; }
    public IReadOnlyDictionary<string, string?>? EnvironmentOverrides { get; init; }
    public Action<string>? OnOutput { get; init; }
    public Func<Stream, CancellationToken, Task>? StdoutHandler { get; init; }
    public Action<string>? OnError { get; init; }
    public bool CollectOutput { get; init; } = true;
    public bool CollectError { get; init; } = true;
    public TimeSpan? Timeout { get; init; }
    // 仅用于请求和响应交替的 stdio 协议，回调完成时由 runner 关闭输入并排空余下的输出。
    internal Func<StreamReader, StreamWriter, CancellationToken, Task>? Dialog { get; init; }
    internal TimeSpan? CancelDrain { get; init; }
}

public sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError);

public interface IProcessRunner
{
    Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken ct);
}

public sealed class ProcessRunner : IProcessRunner
{
    // 终止后给系统回收进程和管道的时间，正常运行仍等到 EOF。
    private static readonly TimeSpan StopWait = TimeSpan.FromSeconds(5);
    internal Action<Process> KillProcessTree { get; init; } = static process => process.Kill(entireProcessTree: true);

    public async Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (request.Timeout is { } limit)
            timeout.CancelAfter(limit);

        if (request.Dialog != null && (request.StandardInput != null || request.StdoutHandler != null || request.OnOutput != null))
            throw new ArgumentException(nameof(ProcessRequest.Dialog));
        var info = new ProcessStartInfo(request.FileName)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = request.StandardInput != null || request.Dialog != null,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        if (info.RedirectStandardInput) info.StandardInputEncoding = new UTF8Encoding(false);
        if (request.WorkingDirectory != null) info.WorkingDirectory = request.WorkingDirectory;
        foreach (var argument in request.ArgumentList)
            info.ArgumentList.Add(argument);
        if (request.EnvironmentOverrides != null)
            foreach (var (name, value) in request.EnvironmentOverrides)
                if (value == null) info.Environment.Remove(name);
                else info.Environment[name] = value;
        info.Environment.Remove("OR_API");
        timeout.Token.ThrowIfCancellationRequested();
        using var process = Process.Start(info)!;
        using var output = process.StandardOutput;
        using var error = process.StandardError;
        using var drain = request.CancelDrain.HasValue && request.StdoutHandler == null ? new CancellationTokenSource() : null;

        void KillTree()
        {
            try { KillProcessTree(process); }
            catch (Exception) { /* 取消回调不能覆盖原来的取消、超时或读取异常。 */ }
        }

        void Stop()
        {
            KillTree();
            if (drain != null) drain.CancelAfter(request.CancelDrain!.Value);
        }

        async Task<string> DrainAsync(StreamReader reader, bool collect, Action<string>? callback, CancellationToken token)
        {
            var buffer = collect ? new StringBuilder() : null;
            try
            {
                while (await reader.ReadLineAsync(token) is { } line)
                {
                    token.ThrowIfCancellationRequested();
                    buffer?.AppendLine(line);
                    callback?.Invoke(line);
                }
            }
            catch
            {
                if (!timeout.IsCancellationRequested) KillTree();
                throw;
            }
            return buffer?.ToString() ?? "";
        }

        async Task<string> ReadOutputAsync()
        {
            if (request.Dialog == null && request.StdoutHandler == null)
                return await DrainAsync(output, request.CollectOutput, request.OnOutput, drain?.Token ?? timeout.Token);
            try
            {
                if (request.Dialog is { } dialog)
                {
                    using (var writer = process.StandardInput)
                    {
                        writer.NewLine = "\n";
                        writer.AutoFlush = true;
                        await dialog(output, writer, timeout.Token);
                    }
                    return await DrainAsync(output, false, null, timeout.Token);
                }
                var stream = output.BaseStream;
                await request.StdoutHandler!(stream, timeout.Token);
                await stream.CopyToAsync(Stream.Null, timeout.Token);
                return "";
            }
            catch
            {
                if (!timeout.IsCancellationRequested) KillTree();
                throw;
            }
        }

        async Task WriteInputAsync()
        {
            if (request.StandardInput is not { } input) return;
            // 直接写字节，关闭 stdin 发送 EOF，即使输入为空也不会写 BOM。
            using var stream = process.StandardInput.BaseStream;
            try { await stream.WriteAsync(Encoding.UTF8.GetBytes(input), timeout.Token); }
            catch (IOException) { /* 子进程提前关闭 stdin 时，仍通过退出码和输出报告原因。 */ }
        }

        using var registration = timeout.Token.Register(Stop);
        var stderr = DrainAsync(error, request.CollectError, request.OnError, timeout.Token);
        var stdout = ReadOutputAsync();
        var completion = Task.WhenAll(process.WaitForExitAsync(), stdout, stderr, WriteInputAsync());
        try
        {
            await completion.WaitAsync(timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
        }
        catch (Exception) when (timeout.IsCancellationRequested)
        {
            // stdin 使用已取消的 token。按需让文本 stdout 保持可读，以处理终止前已写出的行。
            try { await completion.WaitAsync(StopWait); }
            catch (TimeoutException) when (!completion.IsCompleted)
            {
                // 作用域结束时关闭输出管道。若底层读取稍后才退出，也观察其异常。
                _ = completion.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            catch (Exception) { /* 保留调用方的取消或超时。 */ }
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException(Messages.ExternalToolTimedOut);
        }
        return new(process.ExitCode, await stdout, await stderr);
    }
}
