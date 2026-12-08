using Video2Subtitle.Core.Export;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Players;
using Video2Subtitle.Core.Settings;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed class LibMpvSmokeTests
{
    [Fact(Timeout = 10_000)]
    public async Task HeadlessLibrarySelectsPreviewSeeksAndStopsAtIntervalEnd()
    {
        var ct = TestContext.Current.CancellationToken;
        var settings = new AppSettings();
        // 实库冒烟只从本机目录定位；注册表发现由隔离的替身测试覆盖。
        var env = new TestPlayerEnvironment { LocalAppDataFolder = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) };
        foreach (var key in new[] { "PATH", "LOCALAPPDATA", "ProgramFiles", "USERPROFILE", "ProgramData", "SCOOP", "SCOOP_GLOBAL" })
            env.Variables[key] = Environment.GetEnvironmentVariable(key);
        var locations = new PlayerLocations(env);
        var lib = LibMpv.Probe(settings, locations, AppContext.BaseDirectory);
        if (lib.Path == null) Assert.Skip(lib.Message);
        Assert.True(lib.Available, lib.Message);
        var dir = Directory.CreateTempSubdirectory("v2s-libmpv-");
        try
        {
            var fallback = LibMpv.Probe(settings with { LibMpvPath = Path.Combine(dir.FullName, "missing.dll") },
                locations, AppContext.BaseDirectory);
            Assert.True(fallback.Available, fallback.Message);
            Assert.Equal(lib.Path, fallback.Path);
            Assert.Contains("指定的 libmpv 不存在", fallback.Message);
            Assert.Contains(lib.Path, fallback.Message);
            string ass = Path.Combine(dir.FullName, "预览 test.ass"), video = Path.Combine(dir.FullName, "测试.mkv");
            var text = AssWriter.Write([new Cue { Id = 1, StartMs = 0, EndMs = 2000, Source = "字幕" }],
                new MediaInfo { Width = 160, Height = 90 }, SubtitleLayout.SourceOnly, AssStyle.Load("ass-default"), 20, "ja", "zh", ct);
            await File.WriteAllTextAsync(ass, text, ct);
            var result = await new ProcessRunner().RunAsync(new(new ToolLocator(settings).Require("ffmpeg"),
                ["-v", "error", "-f", "lavfi", "-i", "testsrc=size=160x90:rate=25", "-f", "lavfi", "-i", "sine",
                 "-i", ass, "-map", "0:v", "-map", "1:a", "-map", "2:s", "-c:v", "mpeg4", "-c:a", "pcm_s16le",
                 "-c:s", "ass", "-t", "3", video]), ct);
            Assert.True(result.ExitCode == 0, result.StandardError);
            await using var player = new EmbeddedMpvPlayer(() => new MpvNativeClient(lib.Path), 0, headless: true);
            await player.StartAsync(video, ass, 200, ct);
            Assert.True(player.State.Connected && player.State.Paused);
            await player.ReloadAsync(ct);
            await player.SeekAsync(800, ct);
            while (Math.Abs(player.State.PositionMs - 800) > 50) await Task.Delay(10, ct);
            await player.PlayAsync(1000, 1400, ct);
            while (!player.State.Paused || player.State.PositionMs < 1400) await Task.Delay(10, ct);
            await Task.Delay(120, ct);
            long stopped = player.State.PositionMs;
            await Task.Delay(120, ct);
            Assert.InRange(stopped, 1400, 1800);
            Assert.Equal(stopped, player.State.PositionMs);
            await player.DisposeAsync();
            // 销毁播放器后 DLL 句柄仍保持常驻，再次创建新会话直接复用。
            Assert.True(MpvNativeApi.TryGetCached(lib.Path, out var cached));
            await using var reopened = new EmbeddedMpvPlayer(() => new MpvNativeClient(lib.Path), 0, headless: true);
            await reopened.StartAsync(video, ass, 0, ct);
            Assert.True(reopened.State.Connected);
            Assert.True(MpvNativeApi.TryGetCached(lib.Path, out var cachedAgain));
            Assert.Same(cached, cachedAgain);
        }
        finally { dir.Delete(true); }
    }
}
