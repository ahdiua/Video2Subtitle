using System.Diagnostics;
using System.Threading.Channels;

namespace Video2Subtitle.Core.Players;

/// <summary>拖动定位只保留最新请求。松手时排完最后的位置，取消时中断等待。</summary>
public sealed class TimelineScrub
{
    private readonly Channel<long> positions = Channel.CreateBounded<long>(new BoundedChannelOptions(1)
    {
        SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest
    });

    public void Move(long positionMs) => positions.Writer.TryWrite(positionMs);
    public void Finish() => positions.Writer.TryComplete();

    public async Task RunAsync(IPreviewPlayer player, CancellationToken ct)
    {
        if (!player.State.Connected) return;
        if (!player.State.Paused) await player.PauseAsync(ct);
        long last = 0;
        while (await positions.Reader.WaitToReadAsync(ct))
        {
            if (last != 0)
            {
                var remaining = TimeSpan.FromMilliseconds(80) - Stopwatch.GetElapsedTime(last);
                if (remaining > TimeSpan.Zero) await Task.Delay(remaining, ct);
            }
            ct.ThrowIfCancellationRequested();
            if (!player.State.Connected) return;
            if (!positions.Reader.TryRead(out long position)) continue;
            last = Stopwatch.GetTimestamp();
            await player.SeekAsync(position, ct);
        }
    }
}
