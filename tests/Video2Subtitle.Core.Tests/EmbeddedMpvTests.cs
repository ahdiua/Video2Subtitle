using System.Collections.Concurrent;
using Video2Subtitle.Core.Players;
using Video2Subtitle.Core.Settings;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed class EmbeddedMpvTests : IDisposable
{
    private readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("v2s-embedded-");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    public void Dispose() => dir.Delete(true);

    private sealed class FakeClient : IMpvClient
    {
        internal readonly BlockingCollection<MpvEvent> Events = new();
        internal readonly List<string> Calls = [];
        internal readonly List<int> Threads = [];
        internal bool FailLoad, WaitForCancel, RejectGpuNext;
        internal int DestroyCount, WaitCount, WakeCount;
        internal Action? OnInit, OnDestroy, OnReload, OnWake;
        internal readonly ConcurrentQueue<double> WaitTimeouts = new();
        internal string? Preview, Sid;
        internal readonly TaskCompletionSource Loading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool playing;
        private void Record(string call)
        {
            Assert.Equal(0, DestroyCount);
            Threads.Add(Environment.CurrentManagedThreadId);
            Calls.Add(call);
        }

        public void Option(string name, string value)
        {
            Record($"option {name}={value}");
            if (RejectGpuNext && name == "vo" && value.Contains("gpu-next")) throw new IOException("没有此驱动");
        }
        public void Initialize() { Record("initialize"); OnInit?.Invoke(); }
        public void Observe(string name, MpvFormat format, ulong id) => Record($"observe {name} {format}");
        public void Command(params string[] args)
        {
            Record(string.Join(" ", args));
            switch (args[0])
            {
                case "loadfile":
                    Loading.TrySetResult();
                    if (WaitForCancel) break;
                    if (FailLoad)
                    {
                        Events.Add(new(MpvEventId.Log, Text: "测试解码器告警"));
                        Events.Add(new(MpvEventId.EndFile, Text: "decoding failed"));
                    }
                    else
                    {
                        Events.Add(new(MpvEventId.FileLoaded));
                        Events.Add(new(MpvEventId.PlaybackRestart));
                    }
                    break;
                case "sub-add": Preview = args[1]; break;
                case "sub-reload": OnReload?.Invoke(); break;
                case "cycle" when args[1] == "mute": Events.Add(new(MpvEventId.Property, "mute", 1)); break;
            }
        }
        public void Set(string name, string value)
        {
            Record($"set {name}={value}");
            if (name == "sid") Sid = value;
            if (name == "pause")
            {
                Events.Add(new(MpvEventId.Property, "pause", value == "yes" ? 1 : 0));
                if (playing && value == "yes") Stopped.TrySetResult();
                playing = value == "no";
            }
        }
        public string Get(string name)
        {
            Record("get " + name);
            return name switch
            {
                "track-list/count" => "3",
                "track-list/0/type" => "video",
                "track-list/1/type" or "track-list/2/type" => "sub",
                "track-list/1/external" => "no",
                "track-list/2/external" => "yes",
                "track-list/2/external-filename" => Preview!,
                "track-list/2/id" => "7",
                "sid" => Sid!,
                "video-out-params/w" => "320",
                _ => throw new InvalidOperationException(name)
            };
        }
        public MpvEvent Wait(double seconds)
        {
            Assert.Equal(0, DestroyCount);
            Assert.Equal(Threads[0], Environment.CurrentManagedThreadId);
            WaitTimeouts.Enqueue(seconds);
            Interlocked.Increment(ref WaitCount);
            return Events.TryTake(out var e, seconds < 0 ? Timeout.Infinite : (int)(seconds * 1000)) ? e : default;
        }
        public void Wakeup()
        {
            Assert.Equal(0, DestroyCount);
            Interlocked.Increment(ref WakeCount);
            OnWake?.Invoke();
            Events.Add(default);
        }
        public void Dispose() { Record("terminate_destroy"); OnDestroy?.Invoke(); DestroyCount++; Events.Dispose(); }
    }

    private string FileInProject(string name)
    {
        string path = Path.Combine(dir.FullName, name);
        File.WriteAllBytes(path, []);
        return path;
    }

    private static async Task Until(Func<bool> condition)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(TimeSpan.FromSeconds(3));
        while (!condition()) await Task.Delay(5, limit.Token);
    }

    [Fact]
    public async Task SameWidNewSessionConfiguresBeforeInitAndSelectsOnlyNewPreview()
    {
        var previous = "";
        foreach (var project in new[] { "一", "二" })
        {
            var fake = new FakeClient();
            string video = FileInProject(project + ".mkv"), preview = FileInProject(project + ".ass");
            await using var player = new EmbeddedMpvPlayer(() => fake, 42);
            int audioIndex = previous.Length == 0 ? 0 : 2;
            await player.StartAsync(video, preview, 1250, audioIndex, Ct);
            await player.SetAudioTrackAsync(1, Ct);
            Assert.Contains("set aid=2", fake.Calls);
            Assert.True(player.State.Connected && player.State.Paused);
            await player.ToggleMuteAsync(Ct);
            fake.Events.Add(new(MpvEventId.Property, "time-pos", 1.375), Ct);
            await Until(() => player.State is { Muted: true, PositionMs: 1375 });
            await player.ReloadAsync(Ct);
            await Task.WhenAll(player.DisposeAsync().AsTask(), player.DisposeAsync().AsTask());
            string[] options = ["wid=42", "config=no", "vo=gpu-next,gpu", "gpu-context=d3d11", "hwdec=auto-safe", "keep-open=yes",
                "idle=yes", "force-window=yes", "pause=yes", "sub-auto=no", "sid=no", "osc=no", "osd-level=0",
                "input-default-bindings=no", "input-vo-keyboard=no", "load-scripts=no", "ytdl=no",
                "save-position-on-quit=no", "start=1.25", $"aid={audioIndex + 1}"];
            Assert.Equal(options.Order(), fake.Calls.TakeWhile(c => c != "initialize").Select(c => c["option ".Length..]).Order());
            Assert.Contains("observe pause Flag", fake.Calls);
            Assert.Contains("observe time-pos Double", fake.Calls);
            Assert.Contains("observe mute Flag", fake.Calls);
            int load = fake.Calls.IndexOf($"loadfile {video} replace");
            int add = fake.Calls.IndexOf($"sub-add {preview} select");
            Assert.True(load >= 0 && add > load && fake.Calls.IndexOf("set sid=7") > add);
            Assert.DoesNotContain("get track-list/1/id", fake.Calls);
            Assert.Contains("sub-reload 7", fake.Calls);
            if (previous.Length > 0) Assert.DoesNotContain(fake.Calls, c => c.Contains(previous));
            previous = preview;
            Assert.Equal(1, fake.DestroyCount);
            Assert.Single(fake.Threads.Distinct());
            Assert.Equal("terminate_destroy", fake.Calls[^1]);
            await Assert.ThrowsAsync<IOException>(() => player.ToggleMuteAsync(Ct));
            Assert.False(player.State.Connected);
        }
    }

    [Fact]
    public async Task ObservedEndSendsOneNativePause()
    {
        var fake = new FakeClient();
        await using var player = new EmbeddedMpvPlayer(() => fake, 42);
        await player.StartAsync(FileInProject("film"), FileInProject("subs"), 0, Ct);
        await player.PlayAsync(1000, 1500, Ct);
        await Until(() => !player.State.Paused);
        fake.Events.Add(new(MpvEventId.Property, "time-pos", 1.50), Ct);
        fake.Events.Add(new(MpvEventId.Property, "time-pos", 1.55), Ct);
        await fake.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(2), Ct);
        await Until(() => player.State.PositionMs == 1550);
        Assert.True(player.State.Paused);
        await player.DisposeAsync();
        Assert.Equal(new[] { "set pause=yes", "set pause=no", "set pause=yes" },
            fake.Calls.Where(c => c.StartsWith("set pause")));
    }

    [Fact]
    public async Task OldIntervalCannotPauseNewPlayAndSeekEndsInterval()
    {
        var fake = new FakeClient();
        await using var player = new EmbeddedMpvPlayer(() => fake, 42);
        await player.StartAsync(FileInProject("film"), FileInProject("subs"), 0, Ct);
        await player.PlayAsync(1000, 1500, Ct);
        await Until(() => !player.State.Paused);
        var replacement = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Replace(PlayerState state)
        {
            if (state.PositionMs != 1500 || !state.Paused) return;
            player.Changed -= Replace;
            replacement.TrySetResult(player.PlayAsync(2000, 3000, Ct));
        }
        player.Changed += Replace;
        fake.Events.Add(new(MpvEventId.Property, "time-pos", 1.5), Ct);
        await replacement.Task.Unwrap().WaitAsync(TimeSpan.FromSeconds(3), Ct);
        await Until(() => !player.State.Paused);
        await player.SeekAsync(5000, Ct);
        await Until(() => player.State.Paused);
        fake.Events.Add(new(MpvEventId.Property, "time-pos", 5), Ct);
        await Until(() => player.State.PositionMs == 5000);
        await player.DisposeAsync();
        Assert.Equal(new[] { "set pause=yes", "seek 1 absolute+exact", "set pause=no",
            "set pause=yes", "seek 2 absolute+exact", "set pause=no", "set pause=yes", "seek 5 absolute+exact" },
            fake.Calls.Where(c => c.StartsWith("set pause") || c.StartsWith("seek ")));
    }

    [Fact]
    public async Task UnknownGpuNextFallsBackToGpuBeforeInitialization()
    {
        var fake = new FakeClient { RejectGpuNext = true };
        await using var player = new EmbeddedMpvPlayer(() => fake, 42);
        await player.StartAsync(FileInProject("film"), FileInProject("subs"), 0, Ct);
        await player.DisposeAsync();
        var beforeInit = fake.Calls.TakeWhile(c => c != "initialize").ToList();
        Assert.Contains("option vo=gpu", beforeInit);
        Assert.Contains("option gpu-context=d3d11", beforeInit);
    }

    [Fact]
    public void ApiCacheReusesNormalizedPathAndDoesNotCacheFailures()
    {
        int loads = 0;
        bool failNext = true;
        var cache = new MpvApiCache<object>(path =>
        {
            loads++;
            if (failNext)
            {
                failNext = false;
                throw new DllNotFoundException(path);
            }
            return new object();
        });
        string first = Path.Combine(dir.FullName, "libmpv-2.dll");
        string variant = Path.Combine(dir.FullName, ".", "LIBMPV-2.DLL");
        string other = Path.Combine(dir.FullName, "alt", "libmpv-2.dll");

        Assert.False(cache.TryGet(first, out _));
        Assert.Throws<DllNotFoundException>(() => cache.Acquire(first));
        Assert.False(cache.TryGet(first, out _));

        var loaded = cache.Acquire(first);
        Assert.Same(loaded, cache.Acquire(variant));
        Assert.True(cache.TryGet(variant, out var cached));
        Assert.Same(loaded, cached);
        Assert.Equal(2, loads);

        var second = cache.Acquire(other);
        Assert.NotSame(loaded, second);
        Assert.Equal(3, loads);
    }

    [Fact]
    public async Task LoadErrorsIncludeChineseReasonAndWarningTail()
    {
        var fake = new FakeClient { FailLoad = true };
        await using var player = new EmbeddedMpvPlayer(() => fake, 42);
        var missing = await Assert.ThrowsAsync<FileNotFoundException>(() => player.StartAsync(Path.Combine(dir.FullName, "丢失.mkv"), "", 0, Ct));
        Assert.Contains("找不到视频文件：丢失.mkv", missing.Message);
        var error = await Assert.ThrowsAsync<IOException>(() => player.StartAsync(FileInProject("bad.mkv"), "", 0, Ct));
        Assert.Contains("解码视频失败", error.Message);
        Assert.Contains("测试解码器告警", error.Message);
        await player.DisposeAsync();
        Assert.Equal(1, fake.DestroyCount);
    }

    [Fact]
    public async Task LibraryLostAfterProbeReportsUnavailableForExternalFallback()
    {
        await using var player = new EmbeddedMpvPlayer(() => throw new DllNotFoundException("测试 DLL 已移走"), 42);
        var error = await Assert.ThrowsAsync<EmbeddedPlayerUnavailableException>(() => player.StartAsync(FileInProject("film"), "", 0, Ct));
        var mode = PreviewMode.Select(PlayerMode.Embedded, new(null, null, error.Message));
        Assert.Equal(PlayerMode.External, mode.Mode);
        Assert.Contains("测试 DLL 已移走", mode.Message);
        Assert.Contains("设置", mode.Message);
    }

    [Fact]
    public async Task EndFileErrorAfterStartupDisconnectsWithWarning()
    {
        var fake = new FakeClient();
        await using var player = new EmbeddedMpvPlayer(() => fake, 42);
        var reason = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        player.Failed += message => reason.TrySetResult(message);
        await player.StartAsync(FileInProject("film"), FileInProject("subs"), 0, Ct);
        fake.Events.Add(new(MpvEventId.Log, Text: "读取测试帧失败"), Ct);
        fake.Events.Add(new(MpvEventId.EndFile, Text: "decoder error"), Ct);
        string message = await reason.Task.WaitAsync(TimeSpan.FromSeconds(2), Ct);
        await player.DisposeAsync();
        Assert.Contains("解码视频失败", message);
        Assert.Contains("读取测试帧失败", message);
        Assert.False(player.State.Connected);
        Assert.Equal(1, fake.DestroyCount);
    }

    [Fact]
    public async Task DisposeDuringLoadJoinsThreadAndTerminatesExactlyOnce()
    {
        var fake = new FakeClient { WaitForCancel = true };
        var player = new EmbeddedMpvPlayer(() => fake, 42);
        var start = player.StartAsync(FileInProject("opening.mkv"), "", 0, Ct);
        await fake.Loading.Task.WaitAsync(TimeSpan.FromSeconds(3), Ct);
        await Task.WhenAll(player.DisposeAsync().AsTask(), player.DisposeAsync().AsTask());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
        Assert.Single(fake.Threads.Distinct());
        Assert.Equal(1, fake.DestroyCount);
        Assert.Equal("terminate_destroy", fake.Calls[^1]);
    }

    [Fact]
    public async Task RetiredWindowsAreDestroyedIndependentlyInExitOrder()
    {
        int sequence = 0;
        var destroyed = new ConcurrentQueue<nint>();
        var secondDestroyed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var windows = new VideoSurfaceLifetime(() => ++sequence, wid =>
        {
            destroyed.Enqueue(wid);
            if (wid == 2) secondDestroyed.TrySetResult();
        });
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.False(await windows.ReleaseAsync(windows.Acquire(), first.Task, TimeSpan.Zero));
        Assert.False(await windows.ReleaseAsync(windows.Acquire(), second.Task, TimeSpan.Zero));
        Assert.Equal((nint)3, windows.Acquire());
        second.SetResult();
        await secondDestroyed.Task.WaitAsync(TimeSpan.FromSeconds(2), Ct);
        Assert.Equal(new nint[] { 2 }, destroyed.ToArray());
        first.SetResult();
        await windows.WaitForRetiredAsync();
        Assert.Equal(new nint[] { 2, 1 }, destroyed.ToArray());
    }

    [Fact]
    public async Task RetiredCleanupErrorIsReportedOnceAndLaterCloseCanFinish()
    {
        var destroyed = new List<nint>();
        var windows = new VideoSurfaceLifetime(() => 42, destroyed.Add);
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.False(await windows.ReleaseAsync(windows.Acquire(), cleanup.Task, TimeSpan.Zero));
        cleanup.SetException(new IOException("无法清理旧预览"));
        await Assert.ThrowsAsync<IOException>(windows.WaitForRetiredAsync);
        await windows.WaitForRetiredAsync();
        Assert.Equal(new nint[] { 42 }, destroyed);
    }

    [Fact]
    public void VersionAndExternalFallback()
    {
        var missing = new LibMpvInfo(null, null, "找不到 libmpv，请在设置里指定 DLL。");
        Assert.Equal(new Version(2, 5), LibMpv.CheckVersion(0x20005));
        Assert.Contains("需要主版本 2", Assert.Throws<NotSupportedException>(() => LibMpv.CheckVersion(0x10002)).Message);
        var fallback = PreviewMode.Select(PlayerMode.Embedded, missing);
        Assert.Equal(PlayerMode.External, fallback.Mode);
        Assert.Contains("已改用外部", fallback.Message);
        Assert.Contains("设置", fallback.Message);
        Assert.Equal(PlayerMode.Embedded, PreviewMode.Select(PlayerMode.Embedded, new("valid", new Version(2, 5), "")).Mode);
        Assert.Equal("", PreviewMode.Select(PlayerMode.External, missing).Message);
    }

    [Fact]
    public async Task BlockedInitializeTimesOutWhileWorkerStillOwnsWid()
    {
        using var resume = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeClient { OnInit = () => { entered.SetResult(); resume.Wait(); } };
        var player = new EmbeddedMpvPlayer(() => fake, 42) { StartupTimeout = TimeSpan.FromMilliseconds(150) };
        try
        {
            var start = player.StartAsync(FileInProject("film"), "", 0, Ct);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2), Ct);
            var error = await Assert.ThrowsAsync<TimeoutException>(() => start.WaitAsync(TimeSpan.FromSeconds(2), Ct));
            Assert.Contains("载入视频超时", error.Message);
            Assert.False(player.RequestStop().IsCompleted);
            Assert.Equal(0, fake.DestroyCount);
        }
        finally { resume.Set(); await player.DisposeAsync(); }
        Assert.DoesNotContain(fake.Calls, c => c.StartsWith("loadfile"));
        Assert.Equal(1, fake.DestroyCount);
    }

    [Fact]
    public async Task BlockedDestroyRetiresOldWidUntilExitAndNextSessionPlays()
    {
        int sequence = 100;
        var destroyed = new List<nint>();
        var windows = new VideoSurfaceLifetime(() => ++sequence, destroyed.Add);
        nint old = windows.Acquire();
        using var resume = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeClient { OnDestroy = () => { entered.SetResult(); resume.Wait(); } };
        var player = new EmbeddedMpvPlayer(() => fake, old);
        var limit = TimeSpan.FromMilliseconds(50);
        string film = FileInProject("film"), preview = FileInProject("subs");
        try
        {
            await player.StartAsync(film, preview, 0, Ct);
            var exit = player.RequestStop();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2), Ct);
            Assert.False(await windows.ReleaseAsync(old, exit, limit).WaitAsync(TimeSpan.FromSeconds(2), Ct));
            nint next = windows.Acquire();
            Assert.NotEqual(old, next);
            var other = new FakeClient();
            await using var replacement = new EmbeddedMpvPlayer(() => other, next);
            await replacement.StartAsync(film, preview, 0, Ct);
            Assert.True(replacement.State.Connected);
            Assert.True(await windows.ReleaseAsync(next, replacement.RequestStop(), TimeSpan.FromSeconds(2)));
            Assert.Equal(next, windows.Acquire());
            Assert.False(await VideoSurfaceLifetime.WaitForExitAsync(windows.WaitForRetiredAsync(), limit));
            Assert.Empty(destroyed);
        }
        finally { resume.Set(); await player.DisposeAsync(); await windows.WaitForRetiredAsync(); }
        Assert.Equal(new[] { old }, destroyed);
        windows.DisposeCurrent();
        Assert.Equal(2, destroyed.Count);
    }

    [Fact]
    public async Task StopReleasesCallersEvenWhenNativeCommandIsBlocked()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var fake = new FakeClient { OnReload = () => { entered.SetResult(); resume.Wait(); } };
        await using var player = new EmbeddedMpvPlayer(() => fake, 42);
        try
        {
            await player.StartAsync(FileInProject("film"), FileInProject("subs"), 0, Ct);
            var running = player.ReloadAsync(Ct);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2), Ct);
            var queued = player.PlayAsync(100, 600, Ct);
            Assert.False(player.RequestStop().IsCompleted);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(2), Ct));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(TimeSpan.FromSeconds(2), Ct));
        }
        finally { resume.Set(); }
    }

    [Fact]
    public async Task BlockedWakeupCannotHoldCallerOrOutliveNativeHandle()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var fake = new FakeClient { OnWake = () => { entered.SetResult(); resume.Wait(); } };
        await using var player = new EmbeddedMpvPlayer(() => fake, 42);
        await player.StartAsync(FileInProject("film"), FileInProject("subs"), 0, Ct);
        player.Changed += state => { if (!state.Connected) disconnected.TrySetResult(); };
        try
        {
            await Until(() => Volatile.Read(ref fake.WaitCount) >= 3);
            var call = Task.Run(() => player.ReloadAsync(Ct), Ct);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2), Ct);
            var exit = Task.Run(() => player.RequestStop(), Ct);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(TimeSpan.FromSeconds(2), Ct));
            fake.Events.Add(default, Ct);
            await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(2), Ct);
            Assert.False(exit.IsCompleted);
            Assert.Equal(0, fake.DestroyCount);
        }
        finally { resume.Set(); }
    }

    [Fact]
    public async Task WakeupInterruptsIdleWaitAndBurstDrainsBeforeNextWait()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var waitsAtCommand = new List<int>();
        var fake = new FakeClient();
        fake.OnReload = () =>
        {
            waitsAtCommand.Add(fake.WaitCount);
            if (entered.TrySetResult()) resume.Wait();
        };
        await using var player = new EmbeddedMpvPlayer(() => fake, 42);
        await player.StartAsync(FileInProject("film"), FileInProject("subs"), 0, Ct);
        try
        {
            await Until(() => Volatile.Read(ref fake.WaitCount) >= 3);
            var first = player.ReloadAsync(Ct);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2), Ct);
            Task[] burst = Enumerable.Range(0, 12).Select(_ => player.ReloadAsync(Ct)).ToArray();
            resume.Set();
            await Task.WhenAll(burst.Append(first)).WaitAsync(TimeSpan.FromSeconds(2), Ct);
            Assert.Equal(13, waitsAtCommand.Count);
            Assert.Single(waitsAtCommand.Distinct());
            Assert.All(fake.WaitTimeouts, timeout => Assert.True(timeout < 0));
            Assert.True(fake.WakeCount >= 1);
        }
        finally { resume.Set(); }
    }

    [Fact]
    public void PhysicalEdgesAndPopupOverlapAtFractionalDpi()
    {
        var video = VideoBounds.FromLayout(10, 20, 100, 50, 1.25);
        Assert.Equal(new VideoBounds(13, 25, 138, 88), video);
        Assert.True(video.SameSize(VideoBounds.FromLayout(14, 24, 100, 50, 1.25)));
        Assert.False(video.SameSize(VideoBounds.FromLayout(10, 20, 150, 50, 1.25)));
        Assert.False(video.SameSize(VideoBounds.FromLayout(10, 20, 100, 50, 1.5)));
        Assert.False(video.Intersects(VideoBounds.FromLayout(110, 20, 30, 10, 1.25)));
        Assert.True(video.Intersects(VideoBounds.FromLayout(109, 20, 30, 10, 1.25)));
        Assert.False(video.Intersects(VideoBounds.FromLayout(20, 30, 0, 5, 1.25)));
    }

    [Fact]
    public async Task OldSettingsDefaultToEmbeddedAndPersistExternalAndLibraryPath()
    {
        var store = new SettingsStore(Path.Combine(dir.FullName, "settings.json"));
        await File.WriteAllTextAsync(store.FilePath, "{}", Ct);
        var old = await store.LoadAsync(Ct);
        Assert.Equal(PlayerMode.Embedded, old.PlayerMode);
        Assert.Null(old.LibMpvPath);
        await store.SaveAsync(old with { PlayerMode = PlayerMode.External, LibMpvPath = "custom.dll" }, Ct);
        var saved = await store.LoadAsync(Ct);
        Assert.Equal(PlayerMode.External, saved.PlayerMode);
        Assert.Equal("custom.dll", saved.LibMpvPath);
    }
}
