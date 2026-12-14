using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Settings;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed class MediaTimelineTests : IDisposable
{
    private readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("v2s-timing-");
    private readonly ProcessRunner runner = new();
    private readonly ToolLocator tools = new(new AppSettings());
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task Ffmpeg(params string[] args)
    {
        var result = await runner.RunAsync(new(tools.Require("ffmpeg"), ["-v", "error", "-nostdin", .. args]), Ct);
        Assert.True(result.ExitCode == 0, result.StandardError);
    }

    [Fact]
    public async Task RangeExtractionSurvivesTinyFirstFrameAfterSeek()
    {
        // 块长 1000 采样时从 62 ms 定位，首帧只剩 8 个采样，旧参数会让 FLAC 编码器报 -22。
        string flac = Path.Combine(dir.FullName, "audio.flac");
        await Ffmpeg("-f", "lavfi", "-i", "sine=f=440:r=16000:d=2", "-af", "asetnsamples=n=1000:p=0", "-c:a", "flac", flac);
        string chunk = Path.Combine(dir.FullName, "chunk.flac");
        await new AudioExtractor(tools, runner).ExtractRangeAsync(flac, 62, 1000, chunk, Ct);
        string raw = Path.Combine(dir.FullName, "chunk.pcm");
        await Ffmpeg("-i", chunk, "-f", "s16le", "-ac", "1", raw);
        Assert.Equal(16_000, new FileInfo(raw).Length / 2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExtractionPreservesSignalTimeAcrossGapOrLateStart(bool late)
    {
        // 每帧 16 ms；2.048 秒处开始的正弦作为定位标记。
        string video = Path.Combine(dir.FullName, "input.mkv");
        string signal = "aevalsrc=0.5*(lt(t\\,0.8)*sin(2*PI*440*t)+gte(t\\,2.048)*sin(2*PI*880*t)):s=16000:d=3.072";
        string filter = late ? "aselect=gte(t\\,0.512)" : "aselect=lt(t\\,1.024)+gte(t\\,2.048)";
        await Ffmpeg("-f", "lavfi", "-i", "color=s=32x32:r=25:d=3.072", "-f", "lavfi", "-i", signal,
            "-af", "asetnsamples=n=256," + filter, "-c:a", "pcm_s16le", "-c:v", "ffv1", video);
        var media = await new MediaProbe(tools, runner).ProbeAsync(video, Ct);
        Assert.Equal(late ? 512 : 0, media.AudioOffsetMs);
        string flac = Path.Combine(dir.FullName, "audio.flac");
        await new AudioExtractor(tools, runner).ExtractAsync(video, 0, media, flac, null, Ct);
        string raw = Path.Combine(dir.FullName, "pcm");
        await Ffmpeg("-i", flac, "-f", "s16le", raw);
        byte[] pcm = await File.ReadAllBytesAsync(raw, Ct);
        Assert.InRange(pcm.Length / 32 + media.AudioOffsetMs, 3050, 3095);
        // 开头的 440 Hz 在视频 0.6 秒仍可听见，1 秒之后的首个信号应是 880 Hz。
        int first = checked((int)(600 - media.AudioOffsetMs) * 32);
        Assert.Contains(Enumerable.Range(0, 160), j => Math.Abs((int)BitConverter.ToInt16(pcm, first + 2 * j)) >= 2000);
        int i = checked((int)(1000 - media.AudioOffsetMs) * 32);
        while (i < pcm.Length && Math.Abs((int)BitConverter.ToInt16(pcm, i)) < 2000) i += 2;
        Assert.InRange(i / 32 + media.AudioOffsetMs, 2020, 2076);
    }

    [Fact]
    public async Task LinuxCaseDistinctSourcesExtractDifferentAudio()
    {
        if (!OperatingSystem.IsLinux()) Assert.Skip("仅在 Linux 验证区分大小写的实际文件系统");
        var settings = new AppSettings { ProjectsRoot = Path.Combine(dir.FullName, "projects") };
        var store = new ProjectStore(settings, new(tools, runner));
        var extraction = new ProjectExtraction(store, new(tools, runner));
        var stamp = DateTime.UtcNow.AddMinutes(-5);
        async Task<(string Id, string Path, byte[] Audio, long Size)> Extract(string folder, int frequency)
        {
            string video = Path.Combine(Directory.CreateDirectory(Path.Combine(dir.FullName, folder)).FullName, "episode.wav");
            await Ffmpeg("-f", "lavfi", "-i", $"sine=f={frequency}:d=0.25:r=16000", video);
            File.SetLastWriteTimeUtc(video, stamp);
            var project = await store.OpenOrCreateAsync(video, Ct);
            var result = await extraction.ExtractAsync(video, null, false, null, Ct);
            return (project.Id, result.Paths.DirectoryPath, await File.ReadAllBytesAsync(result.Paths.Audio, Ct), project.VideoSize);
        }
        var a = await Extract("Show", 440);
        var b = await Extract("show", 880);
        Assert.Equal(a.Size, b.Size);
        Assert.NotEqual(a.Id, b.Id);
        Assert.NotEqual(a.Path, b.Path);
        Assert.NotEqual(a.Audio, b.Audio);
    }

    public void Dispose() => dir.Delete(true);
}
