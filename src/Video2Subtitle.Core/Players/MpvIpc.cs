using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Video2Subtitle.Core.Players;

internal sealed record MpvRequest([property: JsonPropertyName("command")] JsonArray Command,
    [property: JsonPropertyName("request_id")] long RequestId);

[JsonSerializable(typeof(MpvRequest))]
internal partial class MpvJson : JsonSerializerContext;

internal sealed class MpvCommandException(string? reason) : IOException(UiCulture.Format(Messages.MpvCommandFailed, reason))
{
    internal string? Reason { get; } = reason;
}

internal sealed class MpvIpc(Stream stream, TimeSpan timeout) : IAsyncDisposable
{
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> pending = new();
    private readonly SemaphoreSlim writer = new(1);
    private readonly CancellationTokenSource lifetime = new();
    private long sequence;
    private Task? reader;
    internal event Action<JsonElement>? Event;
    internal event Action? Disconnected;
    internal void Start() => reader = ReadAsync();

    internal static async Task<Stream> ConnectAsync(string name, CancellationToken ct)
    {
        var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        try { await pipe.ConnectAsync(ct); return pipe; }
        catch { pipe.Dispose(); throw; }
    }

    internal async Task<JsonElement> CommandAsync(JsonArray command, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        limit.CancelAfter(timeout);
        long id = Interlocked.Increment(ref sequence);
        var response = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = response;
        try
        {
            var json = JsonSerializer.Serialize(new MpvRequest(command, id), MpvJson.Default.MpvRequest);
            byte[] bytes = Encoding.UTF8.GetBytes(json + "\n");
            await writer.WaitAsync(limit.Token);
            try { await stream.WriteAsync(bytes, limit.Token); await stream.FlushAsync(limit.Token); }
            finally { writer.Release(); }
            return await response.Task.WaitAsync(limit.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 回复到了、管道随即关闭时，读取方先设好结果再取消 lifetime，但 WaitAsync 的续体是异步的，可能先看到取消。
            // 结果已在就照常返回（或抛出 mpv 报的错）。
            if (response.Task.IsCompleted) return await response.Task;
            if (lifetime.IsCancellationRequested) throw new IOException(Messages.TheMpvPipeClosed);
            throw new TimeoutException(Messages.TimedOutWaitingForMpv);
        }
        finally { pending.TryRemove(id, out _); }
    }

    private async Task ReadAsync()
    {
        try
        {
            using var input = new StreamReader(stream, Encoding.UTF8, false, 4096, true);
            while (await input.ReadLineAsync(lifetime.Token).ConfigureAwait(false) is { } line)
            {
                using var json = JsonDocument.Parse(line);
                var row = json.RootElement;
                if (row.TryGetProperty("event", out _)) { Event?.Invoke(row.Clone()); continue; }
                if (!row.TryGetProperty("request_id", out var id) || !id.TryGetInt64(out long key) ||
                    !pending.TryGetValue(key, out var request)) continue;
                string? error = row.TryGetProperty("error", out var reason) ? reason.GetString() : null;
                if (error != "success") request.TrySetException(new MpvCommandException(error));
                else request.TrySetResult(row.TryGetProperty("data", out var data) ? data.Clone() : default);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or JsonException) { }
        finally
        {
            try { Disconnected?.Invoke(); }
            finally { lifetime.Cancel(); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        lifetime.Cancel();
        await stream.DisposeAsync();
        if (reader != null) await reader;
        // 已在途的命令仍可能释放 writer 或检查取消状态。
    }
}
