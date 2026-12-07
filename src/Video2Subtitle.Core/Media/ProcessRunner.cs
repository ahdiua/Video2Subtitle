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
}

public sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError);

public interface IProcessRunner
{
    Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken ct);
}

public sealed class ProcessRunner : IProcessRunner
{
    public async Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (request.Timeout is { } limit)
            timeout.CancelAfter(limit);

        var info = new ProcessStartInfo(request.FileName)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = request.StandardInput != null,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        if (request.StandardInput != null) info.StandardInputEncoding = new UTF8Encoding(false);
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

        void KillTree()
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { /* 进程已退出。 */ }
        }

        async Task<string> DrainAsync(StreamReader reader, bool collect, Action<string>? callback)
        {
            var buffer = collect ? new StringBuilder() : null;
            try
            {
                while (await reader.ReadLineAsync(timeout.Token) is { } line)
                {
                    buffer?.AppendLine(line);
                    callback?.Invoke(line);
                }
            }
            catch
            {
                KillTree();
                throw;
            }
            return buffer?.ToString() ?? "";
        }

        async Task<string> ReadOutputAsync()
        {
            if (request.StdoutHandler is null)
                return await DrainAsync(process.StandardOutput, request.CollectOutput, request.OnOutput);
            try
            {
                var stream = process.StandardOutput.BaseStream;
                await request.StdoutHandler(stream, timeout.Token);
                await stream.CopyToAsync(Stream.Null, timeout.Token);
                return "";
            }
            catch
            {
                KillTree();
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

        using var registration = timeout.Token.Register(KillTree);
        var stderr = DrainAsync(process.StandardError, request.CollectError, request.OnError);
        var stdout = ReadOutputAsync();
        try
        {
            // 等待被取消的进程真正退出，再让调用方清理临时文件。
            await Task.WhenAll(process.WaitForExitAsync(), stdout, stderr, WriteInputAsync());
            timeout.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            throw new TimeoutException(Messages.ExternalToolTimedOut);
        }
        return new(process.ExitCode, await stdout, await stderr);
    }
}
