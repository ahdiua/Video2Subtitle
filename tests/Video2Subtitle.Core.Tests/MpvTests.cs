using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Video2Subtitle.Core.Editing;
using Video2Subtitle.Core.Export;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Players;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Settings;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed class MpvTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("v2s-player-");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    public void Dispose() => directory.Delete(true);
    private static StreamWriter Writer(Stream stream) => new(stream, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
    private static async Task<JsonObject> Read(StreamReader reader, CancellationToken ct) =>
        JsonNode.Parse(await reader.ReadLineAsync(ct) ?? throw new EndOfStreamException())!.AsObject();
    private static string Reply(JsonObject request, JsonNode? data = null) => new JsonObject
        { ["request_id"] = request["request_id"]!.DeepClone(), ["error"] = "success", ["data"] = data }.ToJsonString();

    // 回复刚到管道就关了（用户在操作后立即关掉 mpv）：已收到的回复不能被当成「管道已关闭」
    [Fact]
    public async Task ReplyFollowedByImmediateCloseStillCompletesCommand()
    {
        for (int i = 0; i < 50; i++)
        {
            await using var ipc = new MpvIpc(new ReplyThenCloseStream(), TimeSpan.FromSeconds(5));
            ipc.Start();
            var data = await ipc.CommandAsync(new JsonArray("cycle", "pause"), Ct);
            Assert.Equal(JsonValueKind.True, data.ValueKind);
        }
    }

    // 收到一条命令后，把回复和 EOF 一起交给读取方
    private sealed class ReplyThenCloseStream : Stream
    {
        private readonly System.Threading.Channels.Channel<byte[]> incoming =
            System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
        private byte[] current = [];
        private int offset;
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().Wait();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            using var request = JsonDocument.Parse(data);
            var reply = new JsonObject { ["request_id"] = request.RootElement.GetProperty("request_id").GetInt64(),
                ["error"] = "success", ["data"] = true };
            incoming.Writer.TryWrite(Encoding.UTF8.GetBytes(reply.ToJsonString() + "\n"));
            incoming.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct = default)
        {
            while (offset == current.Length)
            {
                if (!await incoming.Reader.WaitToReadAsync(ct)) return 0;
                if (incoming.Reader.TryRead(out var next)) { current = next; offset = 0; }
            }
            int count = Math.Min(destination.Length, current.Length - offset);
            current.AsMemory(offset, count).CopyTo(destination);
            offset += count;
            return count;
        }
    }

    [Fact]
    public async Task PipeMatchesReversedRepliesEventsTimeoutAndDisconnect()
    {
        string name = $"v2s-test-{Guid.NewGuid():N}";
        using var endpoint = new FakeMpvPipe(name);
        var accept = endpoint.AcceptAsync(Ct);
        await using var ipc = new MpvIpc(await endpoint.ConnectAsync(name, Ct), TimeSpan.FromMilliseconds(500));
        using var server = await accept;
        var eventSeen = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        ipc.Event += e => eventSeen.TrySetResult(e.GetProperty("event").GetString()!);
        ipc.Start();
        using var input = new StreamReader(server, leaveOpen: true);
        var output = Writer(server);
        var first = ipc.CommandAsync(new("get_property", "pause"), Ct);
        var a = await Read(input, Ct);
        var second = ipc.CommandAsync(new("get_property", "sid"), Ct);
        var b = await Read(input, Ct);
        await output.WriteLineAsync(Reply(b, 17));
        await output.WriteLineAsync("""{"event":"file-loaded"}""");
        await output.WriteLineAsync(Reply(a, true));
        Assert.True((await first).GetBoolean());
        Assert.Equal(17, (await second).GetInt32());
        Assert.Equal("file-loaded", await eventSeen.Task.WaitAsync(Ct));
        var late = ipc.CommandAsync(new("late"), Ct);
        var outdated = await Read(input, Ct);
        await Assert.ThrowsAsync<TimeoutException>(() => late);
        await output.WriteLineAsync(Reply(outdated));
        var abandoned = ipc.CommandAsync(new("pending"), Ct);
        await Read(input, Ct);
        server.Close();
        await Assert.ThrowsAnyAsync<IOException>(() => abandoned);
    }

    private sealed class FakeProcess(bool profile, string preview) : IProcessRunner
    {
        public int Probes;
        public List<string[]> Launches { get; } = [];
        public List<string> Executables { get; } = [];
        public FakeMpvPipe? Endpoint;
        public ConcurrentQueue<string> Commands { get; } = new();
        public TaskCompletionSource Paused { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool CloseOnToggle;
        public TaskCompletionSource? PauseEntered, ReleasePause;
        public TaskCompletionSource? HungSeek, AllowExit;
        public TaskCompletionSource TreeTermination { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken ct)
        {
            if (request.ArgumentList.Contains("--profile=help"))
            {
                Probes++;
                return new(0, profile ? "Available profiles:\n  upscale-off\n" : "  my-upscale-off", "");
            }
            using var killTree = ct.Register(() => TreeTermination.TrySetResult());
            var args = request.ArgumentList.ToArray();
            Launches.Add(args);
            Executables.Add(request.FileName);
            string pipe = args.Single(a => a.StartsWith("--input-ipc-server=")).Split('\\')[^1];
            using var endpoint = Endpoint = new FakeMpvPipe(pipe);
            using var server = await endpoint.AcceptAsync(ct);
            using var input = new StreamReader(server, leaveOpen: true);
            using var output = Writer(server);
            bool playing = false;
            bool loaded = false;
            while (true)
            {
                var req = await Read(input, ct);
                var command = req["command"]!.AsArray();
                Commands.Enqueue(command.ToJsonString());
                JsonNode? data = null;
                string? op = (string?)command[0];
                if (op == "get_property" && (string?)command[1] == "profile-list")
                    data = new JsonArray(new JsonObject { ["name"] = profile ? "upscale-off" : "upscale-off-extra" });
                else if (op == "get_property")
                {
                    if (!loaded)
                    {
                        loaded = true;
                        await output.WriteLineAsync(new JsonObject { ["request_id"] = req["request_id"]!.DeepClone(),
                            ["error"] = "property unavailable" }.ToJsonString());
                        continue;
                    }
                    data = new JsonArray(new JsonObject { ["type"] = "sub", ["id"] = 3 },
                        new JsonObject { ["type"] = "sub", ["id"] = 4, ["external-filename"] = "other.ass" },
                        new JsonObject { ["type"] = "sub", ["id"] = 9, ["external-filename"] = preview });
                }
                if (op == "seek" && HungSeek != null)
                {
                    HungSeek.TrySetResult();
                    // 模拟播放器挂在 seek，后续的 quit 也无人读取。终止请求与退出确认可以分开。
                    try { await Task.Delay(System.Threading.Timeout.Infinite, ct); }
                    finally { if (AllowExit != null) await AllowExit.Task; }
                }
                if (op == "set_property" && (string?)command[1] == "pause" && PauseEntered?.TrySetResult() == true)
                    await ReleasePause!.Task.WaitAsync(ct);
                await output.WriteLineAsync(Reply(req, data));
                if (op == "quit") break;
                if (op == "cycle" && (string?)command[1] == "mute")
                    await output.WriteLineAsync("""{"event":"property-change","name":"mute","data":true}""");
                if (op == "cycle" && CloseOnToggle)
                {
                    await output.WriteLineAsync("""{"event":"end-file","reason":"quit"}""");
                    await output.WriteLineAsync("""{"event":"shutdown"}""");
                    break;
                }
                if (op != "set_property" || (string?)command[1] != "pause") continue;
                bool pause = (bool)command[2]!;
                await output.WriteLineAsync(new JsonObject { ["event"] = "property-change", ["name"] = "pause", ["data"] = pause }.ToJsonString());
                if (playing && pause) Paused.TrySetResult();
                if (!pause)
                {
                    playing = true;
                    await output.WriteLineAsync("""{"event":"property-change","name":"time-pos","data":1.45}""");
                    if (PauseEntered == null) await output.WriteLineAsync("""{"event":"property-change","name":"time-pos","data":2.05}""");
                }
            }
            return new(0, "", "");
        }
    }

    [Fact]
    public async Task SelectionDuringDelayedIntervalPlayPausesAtLatestSelectedRow()
    {
        string path = Path.Combine(directory.FullName, "fake.exe");
        await File.WriteAllBytesAsync(path, [], Ct);
        var fake = new FakeProcess(false,"preview.ass") { PauseEntered = new(TaskCreationOptions.RunContinuationsAsynchronously),
            ReleasePause = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var player = new MpvController(new() {MpvPath=path,MpvDisableUpscale=false})
            { Runner=fake, ConnectPipe=(n,ct)=>fake.Endpoint!.ConnectAsync(n,ct) };
        await player.StartAsync("fixture.mkv","preview.ass",0,Ct);
        var play = player.PlayAsync(1000,2000,Ct);
        await fake.PauseEntered.Task.WaitAsync(TimeSpan.FromSeconds(3),Ct);
        var select = player.SeekAsync(5000,Ct);
        var latest = player.SeekAsync(6000,Ct);
        fake.ReleasePause.SetResult();
        await Task.WhenAll(play,select,latest);
        var actions = fake.Commands.Select(x => JsonNode.Parse(x)!.AsArray())
            .Where(c => (string?)c[0] == "seek" || (string?)c[0] == "set_property" && (string?)c[1] == "pause").ToArray();
        string[] expected = ["""["set_property","pause",true]""","""["seek",1,"absolute+exact"]""","""["set_property","pause",false]""",
            """["set_property","pause",true]""","""["seek",5,"absolute+exact"]""","""["seek",6,"absolute+exact"]"""];
        Assert.Equal(expected.Length, actions.Length);
        for (int i = 0; i < expected.Length; i++) Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected[i]), actions[i]), actions[i].ToString());
    }

    [Fact]
    public async Task UserClosesPlayerAndShutdownClearsConnection()
    {
        string path = Path.Combine(directory.FullName, "fake.exe");
        await File.WriteAllBytesAsync(path, [], Ct);
        var fake = new FakeProcess(false, "preview.ass") { CloseOnToggle = true };
        await using var player = new MpvController(new() { MpvPath = path, MpvDisableUpscale = false })
            { Runner = fake, ConnectPipe = (n, ct) => fake.Endpoint!.ConnectAsync(n, ct) };
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.Changed += s => { if (!s.Connected) closed.TrySetResult(); };
        await player.StartAsync("fixture.mkv", "preview.ass", 0, Ct);
        await player.TogglePauseAsync(Ct);
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(2), Ct);
        Assert.False(player.State.Connected);
        Assert.True(player.State.Paused);
        Assert.Equal(0, fake.Probes);
    }

    [Theory]
    [InlineData("mpv.exe", false, true)]
    [InlineData("mpvnet.exe", true, true)]
    [InlineData("mpv.exe", false, false)]
    public async Task WindowCloseWithUnansweredSeekTerminatesOnlyOwnedProcessTree(string executable, bool gateStaysBlocked, bool confirmExit)
    {
        string path = Path.Combine(directory.FullName, executable);
        await File.WriteAllBytesAsync(path, [], Ct);
        var settings = new AppSettings { MpvPath = path, MpvDisableUpscale = false };
        var fake = new FakeProcess(false, "preview.ass")
        {
            HungSeek = new(TaskCreationOptions.RunContinuationsAsynchronously),
            AllowExit = new(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        await using var player = new MpvController(settings)
            { Runner = fake, ConnectPipe = (name, ct) => fake.Endpoint!.ConnectAsync(name, ct) };
        var other = new FakeProcess(false, "other.ass");
        await using var independent = new MpvController(settings)
            { Runner = other, ConnectPipe = (name, ct) => other.Endpoint!.ConnectAsync(name, ct) };
        await independent.StartAsync("other.mkv", "other.ass", 0, Ct);
        await player.StartAsync("film.mkv", "preview.ass", 0, Ct);

        using var gate = new SemaphoreSlim(1);
        var unlock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task SeekUnderGateAsync()
        {
            await gate.WaitAsync(Ct);
            try { await player.SeekAsync(1250, Ct); }
            finally
            {
                if (gateStaysBlocked) await unlock.Task;
                gate.Release();
            }
        }
        async Task CloseUnderGateAsync()
        {
            await gate.WaitAsync(Ct);
            try { await player.DisposeAsync(); }
            finally { gate.Release(); }
        }

        var seek = SeekUnderGateAsync();
        var release = Task.CompletedTask;
        try
        {
            await fake.HungSeek.Task.WaitAsync(TimeSpan.FromSeconds(2), Ct);
            // 短预算先触发窗口超时分支，长预算则验证正常关闭中的 quit 超时兜底。
            var budget = gateStaysBlocked || !confirmExit ? TimeSpan.FromSeconds(1) : VideoSurfaceLifetime.ShutdownTimeout;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            deadline.CancelAfter(budget + TimeSpan.FromMilliseconds(400));
            var window = PreviewShutdown.CloseWindowAsync(player, () => release = CloseUnderGateAsync(), budget);
            await fake.TreeTermination.Task.WaitAsync(deadline.Token);
            Assert.False(window.IsCompleted);
            if (confirmExit) fake.AllowExit.SetResult();
            Assert.Equal(!gateStaysBlocked && confirmExit, await window.WaitAsync(deadline.Token));
            Assert.Equal(confirmExit, player.RequestStop().IsCompletedSuccessfully);
            Assert.False(other.TreeTermination.Task.IsCompleted);
            await independent.ReloadAsync(Ct);
            Assert.True(independent.State.Connected);
        }
        finally
        {
            fake.AllowExit.TrySetResult();
            unlock.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => seek.WaitAsync(TimeSpan.FromSeconds(2), Ct));
            await release.WaitAsync(TimeSpan.FromSeconds(2), Ct);
        }
    }

    [Theory]
    [InlineData(0, "--aid=1")]
    [InlineData(2, "--aid=3")]
    public void ArgumentsSelectProjectAudioTrack(int audioIndex, string expected)
    {
        Assert.Contains(expected, MpvController.Arguments("video", "pipe", "preview", 0, false, audioIndex: audioIndex));
    }

    private sealed class StartupProcess(bool exit) : IProcessRunner
    {
        public async Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken ct)
        {
            if (!exit) await Task.Delay(System.Threading.Timeout.Infinite, ct);
            request.OnError?.Invoke("测试配置无法载入");
            return new(3, "", "");
        }
    }

    [Fact]
    public async Task StopDuringPipeConnectionJoinsStartupAndCancelsOwnedRunner()
    {
        string path = Path.Combine(directory.FullName, "fake.exe");
        await File.WriteAllBytesAsync(path, [], Ct);
        var connecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeProcess(false, "preview.ass");
        await using var player = new MpvController(new() { MpvPath = path, MpvDisableUpscale = false })
        {
            Runner = fake,
            ConnectPipe = async (_, ct) =>
            {
                connecting.SetResult();
                await Task.Delay(System.Threading.Timeout.Infinite, ct);
                return Stream.Null;
            }
        };
        var start = player.StartAsync("film.mkv", "preview.ass", 0, Ct);
        await connecting.Task.WaitAsync(TimeSpan.FromSeconds(2), Ct);
        Task stop = player.RequestStop();
        Assert.Same(stop, player.RequestStop());
        await stop.WaitAsync(VideoSurfaceLifetime.ShutdownTimeout, Ct);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
        Assert.True(fake.TreeTermination.Task.IsCompletedSuccessfully);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => player.StartAsync("next.mkv", "preview.ass", 0, Ct));
        Assert.Single(fake.Launches);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartupReportsEarlyStderrOrPipeTimeout(bool exit)
    {
        string path = Path.Combine(directory.FullName, "stub.exe");
        await File.WriteAllBytesAsync(path, [], Ct);
        await using var player = new MpvController(new() { MpvPath = path, MpvDisableUpscale = false })
        {
            Runner = new StartupProcess(exit), Timeout = TimeSpan.FromMilliseconds(150),
            ConnectPipe = async (_, ct) => { await Task.Delay(System.Threading.Timeout.Infinite, ct); return Stream.Null; }
        };
        var error = await Record.ExceptionAsync(() => player.StartAsync("video", "temp.ass", 0, Ct));
        Assert.Contains(exit ? "测试配置无法载入" : "超时", error!.Message);
        Assert.False(player.State.Connected);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LaunchUsesOwnPipeExternalSidAndPausesAtEnd(bool profile)
    {
        string exe = Path.Combine(directory.FullName, "fake mpv.exe"), preview = Path.Combine(directory.FullName, "preview file.ass");
        await File.WriteAllBytesAsync(exe, [], Ct);
        var fake = new FakeProcess(profile, preview);
        for (int i = 0; i < 2; i++)
        {
            await using var player = new MpvController(new() { MpvPath = exe, MpvDisableUpscale = true })
                { Runner = fake, ConnectPipe = (name, ct) => fake.Endpoint!.ConnectAsync(name, ct) };
            await player.StartAsync("some video.mkv", preview, 1250, Ct);
            await player.SetAudioTrackAsync(2, Ct);
            Assert.True(player.State.Connected);
            var muted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            player.Changed += state => { if (state.Muted) muted.TrySetResult(); };
            await player.ToggleMuteAsync(Ct);
            await muted.Task.WaitAsync(TimeSpan.FromSeconds(2), Ct);
            await player.ReloadAsync(Ct);
            if (i == 0)
            {
                await player.PlayAsync(1000, 2000, Ct);
                await fake.Paused.Task.WaitAsync(TimeSpan.FromSeconds(3), Ct);
                Assert.Equal(2050, player.State.PositionMs);
            }
        }
        Assert.Equal(1, fake.Probes);
        var args = fake.Launches[0];
        Assert.Contains("--sub-file=" + preview, args);
        Assert.Contains("--sub-auto=no", args);
        Assert.Contains("--start=1.25", args);
        Assert.Contains("--keep-open=yes", args);
        Assert.Contains("some video.mkv", args);
        Assert.Equal(profile, args.Contains("--profile=upscale-off"));
        Assert.NotEqual(fake.Launches[0][0], fake.Launches[1][0]);
        Assert.Contains("""["observe_property",1,"time-pos"]""", fake.Commands);
        Assert.Contains("""["observe_property",2,"pause"]""", fake.Commands);
        Assert.Contains("""["observe_property",3,"mute"]""", fake.Commands);
        Assert.Contains("""["set_property","sid",9]""", fake.Commands);
        Assert.Contains("""["set_property","aid","3"]""", fake.Commands);
        Assert.Contains("""["sub-reload",9]""", fake.Commands);
        Assert.Contains("""["quit"]""", fake.Commands);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task MpvNetOwnsNewInstanceAndUsesItsIpcProfiles(bool disableUpscale, bool hasProfile)
    {
        string exe = Path.Combine(directory.FullName, "mpvnet.exe");
        string preview = Path.Combine(directory.FullName, "本轮; preview.ass");
        string video = Path.Combine(directory.FullName, "测试 video.mkv");
        await File.WriteAllBytesAsync(exe, [], Ct);
        var fake = new FakeProcess(hasProfile, preview);
        await using (var player = new MpvController(new() { MpvPath = exe, MpvDisableUpscale = disableUpscale })
            { Runner = fake, ConnectPipe = (name, ct) => fake.Endpoint!.ConnectAsync(name, ct) })
        {
            await player.StartAsync(video, preview, 1250, Ct);
            Assert.True(player.State.Connected);
        }
        Assert.Equal(exe, Assert.Single(fake.Executables));
        var args = Assert.Single(fake.Launches);
        Assert.Contains("--process-instance=multi", args);
        Assert.Contains(args, a => a.StartsWith(@"--input-ipc-server=\\.\pipe\v2s-mpv-"));
        Assert.Contains("--sub-files-append=" + preview, args);
        Assert.Contains("--sub-auto=no", args);
        Assert.Contains("--start=1.25", args);
        Assert.Equal(video, args[^1]);
        Assert.Equal(0, fake.Probes);
        Assert.Equal(disableUpscale, fake.Commands.Contains("""["get_property","profile-list"]"""));
        Assert.Equal(disableUpscale && hasProfile, fake.Commands.Contains("""["apply-profile","upscale-off"]"""));
        Assert.Contains("""["set_property","sid",9]""", fake.Commands);
        Assert.Contains("""["quit"]""", fake.Commands);
    }

    [Fact]
    public async Task MpvNetConsolePathSuggestsGuiExecutableWithoutLaunch()
    {
        string path = Path.Combine(directory.FullName, "mpvnet.com");
        await File.WriteAllBytesAsync(path, [], Ct);
        var fake = new FakeProcess(false, "preview.ass");
        await using var player = new MpvController(new() { MpvPath = path }) { Runner = fake };
        var error = await Assert.ThrowsAsync<ArgumentException>(() => player.StartAsync("film", "preview.ass", 0, Ct));
        Assert.Contains("mpvnet.exe", error.Message);
        Assert.Equal(0, fake.Probes);
        Assert.Empty(fake.Launches);
    }

    [Fact]
    public async Task PreviewDebouncesAndUsesExportStyleLayoutAndLatestCues()
    {
        var paths = new ProjectPaths(directory.FullName);
        int reloads = 0;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var subs = new PreviewSubtitles(paths, _ => { reloads++; done.TrySetResult(); return Task.CompletedTask; });
        var p = new Project { Id = "film", VideoPath = Path.Combine(directory.FullName, "film.mkv") };
        var cue = new Cue { Id = 10, Source = "原文", StartMs = 100, EndMs = 2000, Translation = "初稿" };
        var options = new ExportOptions(SubtitleLayout.TranslationOnly, Style: "ass-default");
        var latest = cue with { Translation = "校对定稿" };
        subs.Update(p, new(), options, [cue]);
        subs.Update(p, new(), options, [latest]);
        await done.Task.WaitAsync(TimeSpan.FromSeconds(3), Ct);
        var content = await File.ReadAllTextAsync(subs.Path, Ct);
        Assert.Contains("校对定稿", content);
        Assert.DoesNotContain("初稿", content);
        Assert.DoesNotContain("原文", content);
        Assert.Equal(1, reloads);
        Assert.Equal(AssWriter.Write([latest with { StartMs = 90, EndMs = 1990 }], p.Media, SubtitleLayout.TranslationOnly, AssStyle.Load("ass-default").ResolveFonts(null),
            new AppSettings().Anime.TranslationLimit, p.Options.SourceLanguage, p.Options.TargetLanguage, Ct), content);
        await subs.CloseAsync();
        Assert.False(File.Exists(subs.Path));
    }

    [Theory]
    [InlineData(1_023_357, 1_024_953)]
    [InlineData(1_023_350, 1_024_950)]
    [InlineData(5, 900)]
    public void PreviewLeadKeepsThePausedStartFrameInsideTheCue(long start, long end)
    {
        // mpv 停在 ≥ 目标 − 5 ms 的帧；导出四舍五入到百分秒。预览起点必须不晚于 start − 5，终点不晚于下一条的起点。
        var lead = PreviewSubtitles.Lead([new() { Id = 1, Source = "a", StartMs = start, EndMs = end }])[0];
        long Rounded(long ms) => (ms / 10 + (ms % 10 >= 5 ? 1 : 0)) * 10;
        Assert.True(Rounded(lead.StartMs) <= Math.Max(0, start - 5));
        Assert.True(Rounded(lead.EndMs) <= end - 5);
    }

    [Fact]
    public void PlaybackFollowsOnlyActiveCueAndEditorTimeUsesUndoableMillisecondBoundaries()
    {
        Cue[] cues = [new() { Id = 9, Source = "a", StartMs = 200, EndMs = 1200 }];
        var state = new PlayerState(true, 777, false);
        Assert.Same(cues[0], PlaybackEditing.Follow(cues, state, true, TimeSpan.FromSeconds(2)));
        Assert.Null(PlaybackEditing.Follow(cues, state, true, TimeSpan.FromMilliseconds(1999)));
        Assert.Null(PlaybackEditing.Follow(cues, state with { Paused = true }, true, TimeSpan.MaxValue));
        Assert.Null(PlaybackEditing.Follow(cues, state, false, TimeSpan.MaxValue));
        Assert.Null(PlaybackEditing.Follow(cues, state with { PositionMs = 1200 }, true, TimeSpan.MaxValue));
        var buffer = new EditorBuffer(cues);
        buffer.Edit([PlaybackEditing.SetBoundary(cues[0], 777, true, 2000)], [9]);
        Assert.Equal(777, buffer.Cues[0].StartMs);
        buffer.Undo();
        Assert.Equal(200, buffer.Cues[0].StartMs);
        Assert.Equal(999, PlaybackEditing.SetBoundary(cues[0], 999, false, 2000).EndMs);
        Assert.Throws<ArgumentException>(() => PlaybackEditing.SetBoundary(cues[0], 1800, true, 2000));
    }
}
