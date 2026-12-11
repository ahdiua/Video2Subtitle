namespace Video2Subtitle.Core.Players;

public sealed record PlayerState(bool Connected, long PositionMs, bool Paused, bool Muted = false);

public interface IPreviewPlayer : IAsyncDisposable
{
    PlayerState State { get; }
    event Action<PlayerState>? Changed;
    event Action<string>? Failed;
    Task StartAsync(string video, string preview, long startMs, int audioIndex, CancellationToken ct);
    Task SetAudioTrackAsync(int audioIndex, CancellationToken ct);
    Task SeekAsync(long ms, CancellationToken ct);
    Task PlayAsync(long start, long end, CancellationToken ct);
    Task CancelIntervalAsync(CancellationToken ct);
    Task PauseAsync(CancellationToken ct);
    Task TogglePauseAsync(CancellationToken ct);
    Task ToggleMuteAsync(CancellationToken ct);
    Task ReloadAsync(CancellationToken ct);
    Task RequestStop();
}

public abstract class PreviewPlayer : IPreviewPlayer
{
    protected readonly object sync = new();
    protected readonly CancellationTokenSource lifetime = new();
    private long? stopAt;
    private readonly SemaphoreSlim playback = new(1);
    private long intervalGeneration;
    private bool endPausePending;
    private PlayerState state = new(false, 0, true);
    public PlayerState State { get { lock (sync) return state; } }
    public event Action<PlayerState>? Changed;
    public event Action<string>? Failed;
    public Task StartAsync(string video, string preview, long startMs, CancellationToken ct) =>
        StartAsync(video, preview, startMs, 0, ct);
    public abstract Task StartAsync(string video, string preview, long startMs, int audioIndex, CancellationToken ct);
    public abstract Task SetAudioTrackAsync(int audioIndex, CancellationToken ct);
    protected static string AudioId(int audioIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(audioIndex);
        return ((long)audioIndex + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
    public abstract Task ReloadAsync(CancellationToken ct);
    public abstract Task RequestStop();
    public abstract ValueTask DisposeAsync();
    protected abstract Task SetPauseAsync(bool paused, CancellationToken ct);
    protected abstract Task SeekCoreAsync(long ms, CancellationToken ct);
    protected abstract Task CycleAsync(string property, CancellationToken ct);
    protected static decimal Seconds(long ms) => Math.Max(0, ms) / 1000m;
    protected void ReportFailure(string reason) => Failed?.Invoke(reason);

    protected static bool IsPreview(string filename, string preview)
    {
        if (!Path.IsPathFullyQualified(filename) && Uri.TryCreate(filename, UriKind.Absolute, out var uri))
        {
            if (!uri.IsFile) return false;
            filename = uri.LocalPath;
        }
        return Path.GetFullPath(filename).Equals(Path.GetFullPath(preview), StringComparison.OrdinalIgnoreCase);
    }

    public Task SeekAsync(long ms, CancellationToken ct) => SeekOrEndIntervalAsync(ms, ct);
    public Task CancelIntervalAsync(CancellationToken ct) => SeekOrEndIntervalAsync(null, ct);

    private async Task SeekOrEndIntervalAsync(long? ms, CancellationToken ct)
    {
        await playback.WaitAsync(ct);
        try
        {
            bool interval;
            lock (sync) interval = stopAt.HasValue || endPausePending;
            if (interval) await SetPauseAsync(true, ct);
            EndInterval();
            if (ms.HasValue) await SeekCoreAsync(ms.Value, ct);
        }
        finally { playback.Release(); }
    }
    public async Task TogglePauseAsync(CancellationToken ct)
    {
        await playback.WaitAsync(ct);
        try { await CycleAsync("pause", ct); }
        finally { playback.Release(); }
    }

    public async Task PlayAsync(long start, long end, CancellationToken ct)
    {
        await playback.WaitAsync(ct);
        try
        {
            EndInterval();
            await SetPauseAsync(true, ct);
            await SeekCoreAsync(start, ct);
            lock (sync) stopAt = end;
            await SetPauseAsync(false, ct);
        }
        finally { playback.Release(); }
    }

    public Task ToggleMuteAsync(CancellationToken ct) => CycleAsync("mute", ct);

    public async Task PauseAsync(CancellationToken ct)
    {
        await playback.WaitAsync(ct);
        try
        {
            EndInterval();
            await SetPauseAsync(true, ct);
        }
        finally { playback.Release(); }
    }

    protected void EndInterval()
    {
        lock (sync) { intervalGeneration++; stopAt = null; endPausePending = false; }
    }

    protected void Publish(Func<PlayerState, PlayerState> update)
    {
        PlayerState next;
        lock (sync)
        {
            bool wasConnected = state.Connected;
            next = state = update(state);
            if (!wasConnected && !next.Connected) return;
        }
        Changed?.Invoke(next);
    }

    protected void ReportPosition(long ms)
    {
        bool pause = false;
        long generation = 0;
        Publish(s =>
        {
            if (!s.Paused && stopAt is long end && ms >= end)
            {
                stopAt = null;
                endPausePending = true;
                generation = intervalGeneration;
                pause = true;
            }
            return s with { PositionMs = ms, Paused = s.Paused || pause };
        });
        if (pause) _ = PauseAtEndAsync(generation);
    }

    private async Task PauseAtEndAsync(long generation)
    {
        try
        {
            await playback.WaitAsync(lifetime.Token);
            try
            {
                lock (sync) if (generation != intervalGeneration || !endPausePending) return;
                await SetPauseAsync(true, lifetime.Token);
                lock (sync) endPausePending = false;
            }
            finally { playback.Release(); }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or TimeoutException or ObjectDisposedException)
        {
            if (State.Connected && !lifetime.IsCancellationRequested)
            {
                Publish(s => s with { Paused = false });
                Failed?.Invoke(UiCulture.Format(Messages.CouldnTPauseAtTheEndOfThe, ex.Message));
            }
        }
    }
}
