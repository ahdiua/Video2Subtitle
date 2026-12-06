using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Players;

public sealed class MpvController(AppSettings settings) : PreviewPlayer
{
    private static long sequence;
    private static readonly ConcurrentDictionary<string, bool> profiles = new(StringComparer.OrdinalIgnoreCase);
    internal IProcessRunner Runner { get; init; } = new ProcessRunner();
    internal Func<string, CancellationToken, Task<Stream>> ConnectPipe { get; init; } = MpvIpc.ConnectAsync;
    internal TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(8);
    private Task<ProcessResult>? process;
    private Task? closing;
    private int started;
    private MpvIpc? ipc;
    private int track;
    private bool disconnected;
    private string stderrTail = "";

    internal static string[] Arguments(string video, string pipe, string preview, long start, bool profile, bool mpvNet = false) =>
        [.. (mpvNet ? new[] { "--process-instance=multi" } : []), @"--input-ipc-server=\\.\pipe\" + pipe,
        mpvNet ? "--sub-files-append=" + Path.GetFullPath(preview) : "--sub-file=" + preview, "--sub-auto=no",
        "--start=" + Seconds(start).ToString(CultureInfo.InvariantCulture), "--save-position-on-quit=no",
        "--force-window=yes", "--keep-open=yes", .. (profile ? new[] { "--profile=upscale-off" } : []), "--",
        mpvNet ? Path.GetFullPath(video) : video];

    public override async Task StartAsync(string video, string preview, long startMs, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref started, 1) != 0) throw new InvalidOperationException("此播放器会话已启动。");
        var path = new ToolLocator(settings).Find("mpv");
        if (!File.Exists(path)) throw new FileNotFoundException("找不到播放器，请在设置中指定 mpv.exe 或 mpvnet.exe。");
        if (ToolLocator.IsMpvNetConsole(path)) throw new ArgumentException(ToolLocator.ConsolePathError);
        bool mpvNet = ToolLocator.IsMpvNet(path);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        startup.CancelAfter(Timeout);
        try
        {
            Publish(s => s with { PositionMs = startMs });
            bool profile = false;
            if (!mpvNet && settings.MpvDisableUpscale && !profiles.TryGetValue(path, out profile))
            {
                var help = await Runner.RunAsync(new(path, ["--profile=help"]), startup.Token);
                profile = (help.StandardOutput + "\n" + help.StandardError).Split('\n')
                    .Any(line => line.Trim().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() == "upscale-off");
                profiles[path] = profile;
            }
            string pipe = $"v2s-mpv-{Environment.ProcessId}-{Interlocked.Increment(ref sequence)}";
            process = Runner.RunAsync(new(path, Arguments(video, pipe, preview, startMs, profile, mpvNet))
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
            await Command(new("observe_property", 3, "mute"), startup.Token);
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
            if (mpvNet && settings.MpvDisableUpscale)
            {
                var list = await Command(new("get_property", "profile-list"), startup.Token);
                if (list.ValueKind == JsonValueKind.Array && list.EnumerateArray().Any(p =>
                    p.TryGetProperty("name", out var name) && name.GetString() == "upscale-off"))
                    await Command(new("apply-profile", "upscale-off"), startup.Token);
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


    private Task<JsonElement> Command(JsonArray args, CancellationToken ct) =>
        (ipc ?? throw new IOException("mpv 未连接。")).CommandAsync(args, ct);

    public override Task ReloadAsync(CancellationToken ct) => Command(new("sub-reload", track), ct);
    protected override Task SetPauseAsync(bool paused, CancellationToken ct) => Command(new("set_property", "pause", paused), ct);
    protected override Task SeekCoreAsync(long ms, CancellationToken ct) => Command(new("seek", Seconds(ms), "absolute+exact"), ct);
    protected override Task CycleAsync(string property, CancellationToken ct) => Command(new("cycle", property), ct);

    private void OnEvent(JsonElement row)
    {
        string? kind = row.GetProperty("event").GetString();
        if (kind == "shutdown") { OnDisconnected(); return; }
        if (kind == "end-file") { EndInterval(); Publish(s => s with { Paused = true }); return; }
        if (kind != "property-change" || !row.TryGetProperty("data", out var value)) return;
        if (row.GetProperty("name").GetString() == "pause" && value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            Publish(s => s with { Paused = value.GetBoolean() });
        else if (row.GetProperty("name").GetString() == "mute" && value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            Publish(s => s with { Muted = value.GetBoolean() });
        else if (row.GetProperty("name").GetString() == "time-pos" && value.ValueKind == JsonValueKind.Number)
            ReportPosition((long)Math.Round(value.GetDouble() * 1000));
    }

    private void OnDisconnected() => Publish(s =>
    {
        disconnected = true;
        EndInterval();
        return s with { Connected = false, Paused = true };
    });

    public override ValueTask DisposeAsync()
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
