using System.IO.Pipes;
using Video2Subtitle.Core.Players;

namespace Video2Subtitle.Core.Tests;

// 沙箱禁止按名打开客户端时，用两条本地匿名管道承载相同的双向协议。
internal sealed class FakeMpvPipe(string name) : IDisposable
{
    private readonly NamedPipeServerStream server = new(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
    private readonly TaskCompletionSource<Stream> fallback = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal async Task<Stream> ConnectAsync(string pipeName, CancellationToken ct)
    {
        if (pipeName != name) throw new InvalidOperationException("客户端连接了其他管道。");
        try { return await MpvIpc.ConnectAsync(name, ct); }
        catch (UnauthorizedAccessException) when (Environment.GetEnvironmentVariable("V2S_REQUIRE_NAMED_PIPE") != "1")
        {
            var toServer = new AnonymousPipeServerStream(PipeDirection.Out);
            var toClient = new AnonymousPipeServerStream(PipeDirection.Out);
            fallback.SetResult(new Duplex(new AnonymousPipeClientStream(PipeDirection.In, toServer.ClientSafePipeHandle), toClient));
            return new Duplex(new AnonymousPipeClientStream(PipeDirection.In, toClient.ClientSafePipeHandle), toServer);
        }
    }

    internal async Task<Stream> AcceptAsync(CancellationToken ct)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var native = server.WaitForConnectionAsync(wait.Token);
        if (await Task.WhenAny(native, fallback.Task) == native) { await native; return server; }
        wait.Cancel();
        try { await native; } catch (OperationCanceledException) { }
        return await fallback.Task;
    }
    public void Dispose() => server.Dispose();

    private sealed class Duplex(Stream input, Stream output) : Stream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => input.ReadAsync(buffer, ct);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => output.WriteAsync(buffer, ct);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => output.WriteAsync(buffer, offset, count, ct);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => input.ReadAsync(buffer, offset, count, ct);
        protected override void Dispose(bool disposing) { output.Dispose(); input.Dispose(); base.Dispose(disposing); }
        public override void Flush() => output.Flush();
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => input.Read(buffer, offset, count);
        public override void Write(byte[] buffer, int offset, int count) => output.Write(buffer, offset, count);
    }
}
