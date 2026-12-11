using System.Globalization;

namespace Video2Subtitle.Core.Players;

public sealed class EmbeddedPlayerUnavailableException(string reason, Exception inner) : IOException(reason, inner);

public sealed class EmbeddedMpvPlayer : PreviewPlayer
{
    private readonly Func<IMpvClient> create;
    private readonly nint wid;
    private readonly bool headless;
    private readonly Queue<Work> commands = new();
    private sealed record Work(Action<IMpvClient> Run, CancellationToken Token, TaskCompletionSource Done);
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? worker;
    private IMpvClient? wakeClient;
    private Task lastWakeup = Task.CompletedTask;
    private Work? running;
    internal TimeSpan StartupTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public nint WindowId => wid;
    private bool closed;
    private int track;
    private string logTail = "";

    public EmbeddedMpvPlayer(string libraryPath, nint wid) : this(() => new MpvNativeClient(libraryPath), wid) { }

    internal EmbeddedMpvPlayer(Func<IMpvClient> create, nint wid, bool headless = false)
    {
        if (wid == 0 && !headless) throw new ArgumentException(Messages.EmbeddedPreviewRequiresAVideoHostWindow, nameof(wid));
        (this.create, this.wid, this.headless) = (create, wid, headless);
    }

    private static string Sec(long ms) => Seconds(ms).ToString(CultureInfo.InvariantCulture);

    public override async Task StartAsync(string video, string preview, long startMs, int audioIndex, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!File.Exists(video)) throw new FileNotFoundException(UiCulture.Format(Messages.VideoFileNotFound, Path.GetFileName(video)), video);
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (worker != null) throw new InvalidOperationException(Messages.ThisPlayerSessionHasAlreadyStarted);
            worker = Task.Factory.StartNew(() => Run(video, preview, startMs, audioIndex), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        try { await ready.Task.WaitAsync(StartupTimeout, ct).ConfigureAwait(false); }
        catch (TimeoutException ex)
        {
            _ = RequestStop();
            throw new TimeoutException(UiCulture.Format(Messages.LibMpvLoadTimeout, Volatile.Read(ref logTail)), ex);
        }
        catch (OperationCanceledException)
        {
            _ = RequestStop();
            throw;
        }
    }

    private void Configure(IMpvClient client, long startMs, int audioIndex)
    {
        client.Option("config", "no");
        if (headless) { client.Option("vo", "null"); client.Option("ao", "null"); }
        else
        {
            client.Option("wid", wid.ToInt64().ToString(CultureInfo.InvariantCulture));
            // 某些精简构建在解析列表时便拒绝未编译的驱动。
            try { client.Option("vo", "gpu-next,gpu"); }
            catch (IOException) { client.Option("vo", "gpu"); }
            // 固定使用 Direct3D 11，避免自动探测回退到其它渲染上下文掩盖问题或触发异常后端。
            client.Option("gpu-context", "d3d11");
        }
        client.Option("hwdec", "auto-safe");
        client.Option("keep-open", "yes");
        client.Option("idle", "yes");
        client.Option("force-window", "yes");
        client.Option("pause", "yes");
        client.Option("sub-auto", "no");
        client.Option("aid", AudioId(audioIndex));
        client.Option("sid", "no");
        client.Option("osc", "no");
        client.Option("osd-level", "0");
        client.Option("input-default-bindings", "no");
        client.Option("input-vo-keyboard", "no");
        client.Option("load-scripts", "no");
        client.Option("ytdl", "no");
        client.Option("save-position-on-quit", "no");
        client.Option("start", Sec(startMs));
        client.Initialize();
        lifetime.Token.ThrowIfCancellationRequested();
        client.Observe("time-pos", MpvFormat.Double, 1);
        client.Observe("pause", MpvFormat.Flag, 2);
        client.Observe("mute", MpvFormat.Flag, 3);
    }


    private void SelectPreview(IMpvClient client, string preview)
    {
        client.Command("sub-add", preview, "select");
        int count = int.Parse(client.Get("track-list/count"), CultureInfo.InvariantCulture);
        for (int i = 0; i < count; i++)
        {
            string prefix = $"track-list/{i}/";
            if (client.Get(prefix + "type") != "sub" || client.Get(prefix + "external") != "yes" ||
                !IsPreview(client.Get(prefix + "external-filename"), preview)) continue;
            string id = client.Get(prefix + "id");
            client.Set("sid", id);
            if (client.Get("sid") != id) break;
            track = int.Parse(id, CultureInfo.InvariantCulture);
            return;
        }
        throw new IOException(Messages.CouldnTSelectThePreviewASSSubtitleTrack);
    }

    private void Run(string video, string preview, long startMs, int audioIndex)
    {
        IMpvClient? client = null;
        bool initialized = false;
        Exception? failure = null;
        try
        {
            client = create();
            Configure(client, startMs, audioIndex);
            initialized = true;
            if (lifetime.IsCancellationRequested) return;
            Publish(s => s with { PositionMs = startMs });
            client.Command("loadfile", video, "replace");
            while (!lifetime.IsCancellationRequested)
            {
                DrainCommands(client);
                var e = WaitForEvent(client);
                if (lifetime.IsCancellationRequested) break;
                switch (e.Id)
                {
                    case MpvEventId.Log:
                        logTail += "\n" + e.Text;
                        if (logTail.Length > 4096) logTail = logTail[^4096..];
                        break;
                    case MpvEventId.FileLoaded:
                        SelectPreview(client, preview);
                        break;
                    case MpvEventId.PlaybackRestart when !ready.Task.IsCompleted && track != 0:
                        if (!int.TryParse(client.Get("video-out-params/w"), out int width) || width <= 0)
                            throw new IOException(Messages.CouldnTDecodeVideoFrames);
                        Publish(s => s with { Connected = true });
                        ready.TrySetResult();
                        break;
                    case MpvEventId.EndFile:
                        if (e.Text != null || !ready.Task.IsCompleted) throw new IOException(UiCulture.Format(Messages.VideoLoadFailed, e.Text ?? Messages.VideoEnded));
                        EndInterval();
                        Publish(s => s with { Paused = true });
                        break;
                    case MpvEventId.Shutdown: throw new IOException(Messages.LibmpvClosed);
                    case MpvEventId.QueueOverflow: throw new IOException(Messages.LibmpvEventQueueOverflow);
                    case MpvEventId.Property:
                        if (e.Name == "time-pos") ReportPosition((long)Math.Round(e.Value * 1000));
                        else if (e.Name == "pause") Publish(s => s with { Paused = e.Value != 0 });
                        else if (e.Name == "mute") Publish(s => s with { Muted = e.Value != 0 });
                        break;
                }
            }
        }
        catch (Exception ex) when (!initialized)
        {
            failure = new EmbeddedPlayerUnavailableException(UiCulture.Format(Messages.EmbeddedPlayerInitializationFailedSelectACompatibleLibmpv, ex.Message), ex);
        }
        catch (Exception ex) { failure = new IOException(UiCulture.Format(Messages.LibmpvPlaybackFailed, ex.Message, logTail), ex); }
        finally
        {
            Task wakeup;
            lock (sync)
            {
                closed = true;
                wakeup = lastWakeup;
                CancelCommands();
            }
            try
            {
                if (failure != null)
                {
                    if (!ready.TrySetException(failure) && !lifetime.IsCancellationRequested) ReportFailure(failure.Message);
                }
                else ready.TrySetCanceled();
                Publish(s => s with { Connected = false, Paused = true });
            }
            finally
            {
                // 原生唤醒也持有句柄，先在工作线程等它返回，再销毁 mpv 实例。
                try { wakeup.GetAwaiter().GetResult(); }
                finally { client?.Dispose(); }
            }
        }
    }

    private MpvEvent WaitForEvent(IMpvClient client)
    {
        lock (sync)
        {
            // 排空后入队的命令直接进入下一轮；登记后入队则由 mpv_wakeup 唤醒。
            if (closed || commands.Count != 0) return default;
            wakeClient = client;
        }
        try { return client.Wait(-1); }
        finally { lock (sync) wakeClient = null; }
    }

    // 持锁调用。一次等待只需唤醒一次；即使 libmpv 内部锁被卡住也不阻塞 UI 或命令队列锁。
    private void WakeWaitingClient()
    {
        if (wakeClient is not { } target) return;
        wakeClient = null;
        lastWakeup = lastWakeup.ContinueWith(_ => target.Wakeup(), CancellationToken.None,
            TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private void DrainCommands(IMpvClient client)
    {
        while (true)
        {
            Work? item;
            lock (sync)
            {
                if (closed || !commands.TryDequeue(out item)) return;
                running = item;
            }
            try
            {
                item.Token.ThrowIfCancellationRequested();
                item.Run(client);
                item.Done.TrySetResult();
            }
            catch (OperationCanceledException) { item.Done.TrySetCanceled(item.Token); }
            catch (Exception ex) { item.Done.TrySetException(ex); }
            finally { lock (sync) running = null; }
        }
    }

    private void CancelCommands()
    {
        running?.Done.TrySetCanceled();
        while (commands.TryDequeue(out var item)) item.Done.TrySetCanceled();
    }

    private Task Send(Action<IMpvClient> run, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (sync)
        {
            if (closed || worker == null) throw new IOException(Messages.PlayerDisconnected);
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            commands.Enqueue(new(run, ct, done));
            WakeWaitingClient();
            return done.Task;
        }
    }

    protected override Task CycleAsync(string property, CancellationToken ct) => Send(c => c.Command("cycle", property), ct);
    protected override Task SetPauseAsync(bool paused, CancellationToken ct) => Send(c => c.Set("pause", paused ? "yes" : "no"), ct);
    protected override Task SeekCoreAsync(long ms, CancellationToken ct) => Send(c => c.Command("seek", Sec(ms), "absolute+exact"), ct);
    public override Task SetAudioTrackAsync(int audioIndex, CancellationToken ct) =>
        Send(c => c.Set("aid", AudioId(audioIndex)), ct);
    public override Task ReloadAsync(CancellationToken ct) =>
        Send(c => c.Command("sub-reload", track.ToString(CultureInfo.InvariantCulture)), ct);

    // 立即解除托管等待。返回的任务表示工作线程已真正退出，可用于安排 HWND 回收。
    public override Task RequestStop()
    {
        lock (sync)
        {
            if (!closed)
            {
                closed = true;
                lifetime.Cancel();
                ready.TrySetCanceled();
                CancelCommands();
                WakeWaitingClient();
            }
            return worker ?? Task.CompletedTask;
        }
    }

    public override ValueTask DisposeAsync() => new(RequestStop());
}
