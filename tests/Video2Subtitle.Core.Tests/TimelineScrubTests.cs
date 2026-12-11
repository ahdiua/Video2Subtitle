using System.Diagnostics;
using System.Threading.Channels;
using Video2Subtitle.Core.Players;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed class TimelineScrubTests
{
    private sealed class Player(bool connected, bool paused) : PreviewPlayer
    {
        public readonly Channel<(string Action, long Time)> Calls = Channel.CreateUnbounded<(string, long)>();
        public void Open() => Publish(_ => new(connected, 0, paused));
        protected override Task SetPauseAsync(bool value, CancellationToken ct)
        {
            Calls.Writer.TryWrite(("pause", Stopwatch.GetTimestamp()));
            Publish(s => s with { Paused = value });
            return Task.CompletedTask;
        }
        protected override Task SeekCoreAsync(long ms, CancellationToken ct)
        {
            Calls.Writer.TryWrite(($"seek {ms}", Stopwatch.GetTimestamp()));
            return Task.CompletedTask;
        }
        public override Task StartAsync(string video, string preview, long startMs, int audioIndex, CancellationToken ct) => throw new NotSupportedException();
        public override Task SetAudioTrackAsync(int audioIndex, CancellationToken ct) => throw new NotSupportedException();
        public override Task ReloadAsync(CancellationToken ct) => throw new NotSupportedException();
        protected override Task CycleAsync(string property, CancellationToken ct) => throw new NotSupportedException();
        public override Task RequestStop() => Task.CompletedTask;
        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task PausesBeforeSeekAndDeliversLatestPositionOnRelease()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        await using var player = new Player(true, false);
        player.Open();
        var scrub = new TimelineScrub();
        var run = scrub.RunAsync(player, limit.Token);
        scrub.Move(10);
        Assert.Equal("pause", (await player.Calls.Reader.ReadAsync(limit.Token)).Action);
        var first = await player.Calls.Reader.ReadAsync(limit.Token);
        Assert.Equal("seek 10", first.Action);
        scrub.Move(20);
        scrub.Move(30);
        scrub.Finish();
        await run;
        var last = await player.Calls.Reader.ReadAsync(limit.Token);
        Assert.Equal("seek 30", last.Action);
        Assert.True(Stopwatch.GetElapsedTime(first.Time, last.Time) >= TimeSpan.FromMilliseconds(65));
        Assert.False(player.Calls.Reader.TryRead(out _));
    }

    [Fact]
    public async Task SkipsDisconnectedPlayerAndCancelsPendingSeek()
    {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await using var offline = new Player(false, false);
        offline.Open();
        await new TimelineScrub().RunAsync(offline, source.Token);
        Assert.False(offline.Calls.Reader.TryRead(out _));
        await using var player = new Player(true, true);
        player.Open();
        var scrub = new TimelineScrub();
        var run = scrub.RunAsync(player, source.Token);
        scrub.Move(10);
        Assert.Equal("seek 10", (await player.Calls.Reader.ReadAsync(source.Token)).Action);
        source.Cancel();
        scrub.Move(20);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.False(player.Calls.Reader.TryRead(out _));
    }
}
