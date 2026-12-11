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
    private readonly CancellationTokenSource processLifetime = new();
    private readonly object terminationSync = new();
    private bool terminationIssued;
    private Task? opening, closing;
    private MpvIpc? ipc;
    private int track;
    private bool disconnected;
    private string stderrTail = "";

    internal static string[] Arguments(string video, string pipe, string preview, long start, bool profile, bool mpvNet = false, int audioIndex = 0) =>
        [.. (mpvNet ? new[] { "--process-instance=multi" } : []), @"--input-ipc-server=\\.\pipe\" + pipe,
        mpvNet ? "--sub-files-append=" + Path.GetFullPath(preview) : "--sub-file=" + preview, "--sub-auto=no",
        "--aid=" + AudioId(audioIndex), "--start=" + Seconds(start).ToString(CultureInfo.InvariantCulture), "--save-position-on-quit=no",
        "--force-window=yes", "--keep-open=yes", .. (profile ? new[] { "--profile=upscale-off" } : []), "--",
        mpvNet ? Path.GetFullPath(video) : video];

    public override async Task StartAsync(string video, string preview, long startMs, int audioIndex, CancellationToken ct)
    {
        Task start;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(closing != null, this);
            if (opening != null) throw new InvalidOperationException(Messages.ThisPlayerSessionHasAlreadyStarted);
            start = opening = Task.Run(() => OpenAsync(video, preview, startMs, audioIndex, ct), ct);
        }
        try { await start.ConfigureAwait(false); }
        catch (Exception ex)
        {
            bool stopped;
            lock (sync) stopped = closing != null;
            await RequestStop().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (process?.IsCompletedSuccessfully == true && process.Result.ExitCode != 0) throw ExitError(process.Result);
            if (ex is OperationCanceledException && !stopped) throw new TimeoutException(Messages.TimedOutConnectingToMpvOrWaitingFor, ex);
            throw;
        }
    }

    private async Task OpenAsync(string video, string preview, long startMs, int audioIndex, CancellationToken ct)
    {
        var path = new ToolLocator(settings).Find("mpv");
        if (!File.Exists(path)) throw new FileNotFoundException(Messages.PlayerNotFoundSelectMpvExeOrMpvnet);
        if (ToolLocator.IsMpvNetConsole(path)) throw new ArgumentException(ToolLocator.ConsolePathError);
        bool mpvNet = ToolLocator.IsMpvNet(path);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token, processLifetime.Token);
        startup.CancelAfter(Timeout);
        startup.Token.ThrowIfCancellationRequested();
        Publish(s => s with { PositionMs = startMs });
        bool profile = false;
        if (!mpvNet && settings.MpvDisableUpscale && !profiles.TryGetValue(path, out profile))
        {
            var help = await Runner.RunAsync(new(path, ["--profile=help"]), startup.Token);
            profile = (help.StandardOutput + "\n" + help.StandardError).Split('\n')
                .Any(line => line.Trim().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() == "upscale-off");
            profiles[path] = profile;
        }
        startup.Token.ThrowIfCancellationRequested();
        string pipe = $"v2s-mpv-{Environment.ProcessId}-{Interlocked.Increment(ref sequence)}";
        process = Runner.RunAsync(new(path, Arguments(video, pipe, preview, startMs, profile, mpvNet, audioIndex))
        {
            CollectOutput = false, CollectError = false, OnError = line =>
            {
                lock (sync)
                {
                    stderrTail = stderrTail + "\n" + line;
                    if (stderrTail.Length > 4096) stderrTail = stderrTail[^4096..];
                }
            }
        }, processLifetime.Token);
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
        Publish(s => disconnected ? throw new IOException(Messages.MpvClosedDuringStartup) : s with { Connected = true });
    }

    private IOException ExitError(ProcessResult result)
    {
        lock (sync) return new(UiCulture.Format(Messages.MpvExitedEarly, result.ExitCode, (stderrTail.Length == 0 ? result.StandardError : stderrTail).Trim()));
    }


    private async Task<JsonElement> Command(JsonArray args, CancellationToken ct)
    {
        using var command = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        command.Token.ThrowIfCancellationRequested();
        return await (ipc ?? throw new IOException(Messages.MpvIsDisconnected)).CommandAsync(args, command.Token).ConfigureAwait(false);
    }

    public override Task SetAudioTrackAsync(int audioIndex, CancellationToken ct) =>
        Command(new("set_property", "aid", AudioId(audioIndex)), ct);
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

    // 与编辑器操作锁无关。即使有命令仍在等待 IPC，也可以并行发送 quit。
    public override Task RequestStop()
    {
        lock (sync) return closing ??= Task.Run(CloseAsync);
    }

    internal void TerminateProcessTree()
    {
        lock (terminationSync)
        {
            if (terminationIssued) return;
            terminationIssued = true;
            // ProcessRunner 在本会话自己的 Process 对象上注册了 Kill(entireProcessTree: true)。
            processLifetime.Cancel();
        }
    }

    public override ValueTask DisposeAsync() => new(RequestStop());

    private async Task CloseAsync()
    {
        using (processLifetime)
        using (lifetime)
        {
            lifetime.Cancel();
            // 启动任务交回管道和进程后再接管资源，启动错误由原调用者接收。
            if (opening != null) await opening.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await using var pipe = Interlocked.Exchange(ref ipc, null);
            try
            {
                if (pipe == null) return;
                using var quit = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try { await pipe.CommandAsync(new("quit"), quit.Token); }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or TimeoutException or ObjectDisposedException) { }
                if (process != null) await Task.WhenAny(process, Task.Delay(TimeSpan.FromMilliseconds(500)));
            }
            finally
            {
                try { TerminateProcessTree(); }
                finally
                {
                    try { if (process != null) await process; }
                    catch (OperationCanceledException) when (processLifetime.IsCancellationRequested) { }
                }
            }
        }
    }
}
