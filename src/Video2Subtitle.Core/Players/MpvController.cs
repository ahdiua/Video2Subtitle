using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Players;

public sealed record PlayerState(bool Connected, long PositionMs, bool Paused);

public sealed class MpvController(AppSettings settings) : IAsyncDisposable
{
    private static long sequence;
    private static readonly ConcurrentDictionary<string, bool> profiles = new(StringComparer.OrdinalIgnoreCase);
    internal IProcessRunner Runner { get; init; } = new ProcessRunner();
    internal Func<string, CancellationToken, Task<Stream>> ConnectPipe { get; init; } = MpvIpc.ConnectAsync;
    internal TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(8);
    private readonly CancellationTokenSource lifetime = new();
    private readonly object sync = new();
    private Task<ProcessResult>? process;
    private Task? closing;
    private int started;
    private MpvIpc? ipc;
    private int track;
    private bool disconnected;
    private string stderrTail = "";
    private long? stopAt;
    private readonly SemaphoreSlim playback = new(1);
    private long intervalGeneration;
    private bool endPausePending;
    private PlayerState state = new(false, 0, true);
    public PlayerState State { get { lock (sync) return state; } }
    public event Action<PlayerState>? Changed;
    public event Action<string>? Failed;

    internal static string[] Arguments(string video, string pipe, string preview, long start, bool profile) =>
        [@"--input-ipc-server=\\.\pipe\" + pipe, "--sub-file=" + preview, "--sub-auto=no",
        "--start=" + Seconds(start).ToString(CultureInfo.InvariantCulture), "--save-position-on-quit=no",
        "--force-window=yes", "--keep-open=yes", .. (profile ? new[] { "--profile=upscale-off" } : []), "--", video];

    private static decimal Seconds(long ms) => Math.Max(0, ms) / 1000m;

    public async Task StartAsync(string video, string preview, long startMs, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref started, 1) != 0) throw new InvalidOperationException("此播放器会话已启动。");
        var path = new ToolLocator(settings).Find("mpv");
        if (!File.Exists(path) || Path.GetFileNameWithoutExtension(path).Equals("mpvnet", StringComparison.OrdinalIgnoreCase))
            throw new FileNotFoundException("找不到 mpv，请在设置里指定 mpv.exe 路径。");
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        startup.CancelAfter(Timeout);
        try
        {
            lock (sync) state = state with { PositionMs = startMs };
            bool profile = false;
            if (settings.MpvDisableUpscale && !profiles.TryGetValue(path, out profile))
            {
                var help = await Runner.RunAsync(new(path, ["--profile=help"]), startup.Token);
                profile = (help.StandardOutput + "\n" + help.StandardError).Split('\n')
                    .Any(line => line.Trim().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() == "upscale-off");
                profiles[path] = profile;
            }
            string pipe = $"v2s-mpv-{Environment.ProcessId}-{Interlocked.Increment(ref sequence)}";
            process = Runner.RunAsync(new(path, Arguments(video, pipe, preview, startMs, profile))
            {
                CollectOutput = false, CollectError = false, OnError = line =>
                {
                    lock (sync)
                    {
                        stderrTail = stderrTail + "\n" + line;
                        if (stderrTail.Length > 4096) stderrTail = stderrTail[^4096..];
                    }
                }
            }, lifetime.Token);
            var connect = ConnectPipe(pipe, startup.Token);
            if (await Task.WhenAny(process, connect) == process)
            {
                startup.Cancel();
                try { (await connect).Dispose(); } catch (OperationCanceledException) { }
                throw ExitError(await process);
            }
            ipc = new(await connect, Timeout);
            ipc.Event += OnEvent;
            ipc.Disconnected += OnDisconnected;
            ipc.Start();
            await Command(new("observe_property", 1, "time-pos"), startup.Token);
            await Command(new("observe_property", 2, "pause"), startup.Token);
            while (true)
            {
                JsonElement tracks = default;
                try { tracks = await Command(new("get_property", "track-list"), startup.Token); }
                catch (MpvCommandException ex) when (ex.Reason == "property unavailable") { /* 媒体尚未加载。 */ }
                if (tracks.ValueKind == JsonValueKind.Array)
                    foreach (var item in tracks.EnumerateArray())
                        if (item.TryGetProperty("type", out var type) && type.GetString() == "sub" &&
                            item.TryGetProperty("external-filename", out var name) && name.GetString() is { Length: > 0 } file &&
                            IsPreview(file, preview))
                            track = item.GetProperty("id").GetInt32();
                if (track != 0) break;
                await Task.Delay(50, startup.Token);
            }
            await Command(new("set_property", "sid", track), startup.Token);
            Publish(s => disconnected ? throw new IOException("mpv 在启动期间已关闭。") : s with { Connected = true });
        }
        catch (Exception ex)
        {
            await DisposeAsync();
            ct.ThrowIfCancellationRequested();
            if (process?.IsCompletedSuccessfully == true && process.Result.ExitCode != 0) throw ExitError(process.Result);
            if (ex is OperationCanceledException) throw new TimeoutException("连接 mpv 或等待预览字幕轨超时。", ex);
            throw;
        }
    }

    private IOException ExitError(ProcessResult result)
    {
        lock (sync) return new($"mpv 已提前退出（{result.ExitCode}）：{(stderrTail.Length == 0 ? result.StandardError : stderrTail).Trim()}");
    }

    private static bool IsPreview(string filename, string preview)
    {
        if (!Path.IsPathFullyQualified(filename) && Uri.TryCreate(filename, UriKind.Absolute, out var uri))
        {
            if (!uri.IsFile) return false;
            filename = uri.LocalPath;
        }
        return Path.GetFullPath(filename).Equals(Path.GetFullPath(preview), StringComparison.OrdinalIgnoreCase);
    }

    private Task<JsonElement> Command(JsonArray args, CancellationToken ct) =>
        (ipc ?? throw new IOException("mpv 未连接。")).CommandAsync(args, ct);

    public Task ReloadAsync(CancellationToken ct) => Command(new("sub-reload", track), ct);
    public async Task SeekAsync(long ms, CancellationToken ct)
    {
        await playback.WaitAsync(ct);
        try
        {
            bool interval;
            lock (sync) interval = stopAt.HasValue || endPausePending;
            if (interval) await Command(new("set_property", "pause", true), ct);
            lock (sync) { stopAt = null; endPausePending = false; intervalGeneration++; }
            await Command(new("seek", Seconds(ms), "absolute+exact"), ct);
        }
        finally { playback.Release(); }
    }
    public async Task TogglePauseAsync(CancellationToken ct)
    {
        await playback.WaitAsync(ct);
        try { await Command(new("cycle", "pause"), ct); }
        finally { playback.Release(); }
    }

    public async Task PlayAsync(long start, long end, CancellationToken ct)
    {
        await playback.WaitAsync(ct);
        try
        {
            lock (sync) { intervalGeneration++; stopAt = null; endPausePending = false; }
            await Command(new("set_property", "pause", true), ct);
            await Command(new("seek", Seconds(start), "absolute+exact"), ct);
            lock (sync) stopAt = end;
            await Command(new("set_property", "pause", false), ct);
        }
        finally { playback.Release(); }
    }

    private void Publish(Func<PlayerState, PlayerState> update)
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

    private void OnEvent(JsonElement row)
    {
        string? kind = row.GetProperty("event").GetString();
        if (kind == "shutdown") { OnDisconnected(); return; }
        if (kind == "end-file") { lock (sync) stopAt = null; Publish(s => s with { Paused = true }); return; }
        if (kind != "property-change" || !row.TryGetProperty("data", out var value)) return;
        if (row.GetProperty("name").GetString() == "pause" && value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            Publish(s => s with { Paused = value.GetBoolean() });
        else if (row.GetProperty("name").GetString() == "time-pos" && value.ValueKind == JsonValueKind.Number)
        {
            long ms = (long)Math.Round(value.GetDouble() * 1000);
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
    }

    private async Task PauseAtEndAsync(long generation)
    {
        try
        {
            await playback.WaitAsync(lifetime.Token);
            try
            {
                lock (sync) if (generation != intervalGeneration || !endPausePending) return;
                await Command(new("set_property", "pause", true), lifetime.Token);
                lock (sync) endPausePending = false;
            }
            finally { playback.Release(); }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or TimeoutException or ObjectDisposedException)
        {
            if (ipc != null && State.Connected && !lifetime.IsCancellationRequested)
            {
                Publish(s => s with { Paused = false });
                Failed?.Invoke($"未能在字幕末尾暂停：{ex.Message}");
            }
        }
    }

    private void OnDisconnected() => Publish(s =>
    {
        disconnected = true;
        stopAt = null;
        return s with { Connected = false, Paused = true };
    });

    public ValueTask DisposeAsync()
    {
        lock (sync) return new(closing ??= CloseAsync());
    }

    private async Task CloseAsync()
    {
        var pipe = Interlocked.Exchange(ref ipc, null);
        try
        {
            if (pipe != null)
            {
                using var quit = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try { await pipe.CommandAsync(new("quit"), quit.Token); }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or TimeoutException or ObjectDisposedException) { }
                await pipe.DisposeAsync();
            }
            if (process != null)
            {
                try { await process.WaitAsync(TimeSpan.FromMilliseconds(500)); }
                catch (TimeoutException) { }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            }
        }
        finally
        {
            lifetime.Cancel();
            try { if (process != null) await process; }
            catch (OperationCanceledException) { }
            finally { lifetime.Dispose(); }
        }
    }
}
