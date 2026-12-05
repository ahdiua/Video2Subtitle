using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Settings;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed class LocalMediaTests
{
    [Fact, Trait("Category", "Local")]
    public async Task ProbesExtractsAndCutsSampleAccurately()
    {
        var ct = TestContext.Current.CancellationToken;
        var tools = new ToolLocator(await new SettingsStore().LoadAsync(ct));
        if (!File.Exists(tools.Find("ffmpeg")) || !File.Exists(tools.Find("ffprobe")))
            Assert.Skip("本机缺少 ffmpeg 或 ffprobe");
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Video2Subtitle.slnx")))
            root = root.Parent;
        var sample = Path.Combine(root?.FullName ?? "", "samples", "rezero-s4e67", "clip_1620_60s.mkv");
        if (!File.Exists(sample))
            Assert.Skip("本机缺少测试样片");
        var directory = Directory.CreateTempSubdirectory("v2s-media-");
        try
        {
            var runner = new ProcessRunner();
            var probe = new MediaProbe(tools, runner);
            var extractor = new AudioExtractor(tools, runner);
            var media = await probe.ProbeAsync(sample, ct);
            Assert.True(media.DurationMs > 1000);
            Assert.NotEmpty(media.AudioTracks);
            var audio = Path.Combine(directory.FullName, "音 轨.flac");
            var progress = new ProgressCapture();
            await extractor.ExtractAsync(sample, 0, media, audio, progress, ct);
            var flac = await probe.ProbeAsync(audio, ct);
            var track = Assert.Single(flac.AudioTracks);
            Assert.Equal(("flac", 16000, 1), (track.Codec, track.SampleRate, track.Channels));
            Assert.Equal(1d, progress.Values[^1]);
            Assert.All(progress.Values, value => Assert.InRange(value, 0, 1));
            var chunk = Path.Combine(directory.FullName, "片段.flac");
            await extractor.ExtractRangeAsync(audio, 345, 1234, chunk, ct);
            Assert.Equal(1234, (await probe.ProbeAsync(chunk, ct)).DurationMs);
        }
        finally { directory.Delete(true); }
    }

    private sealed class ProgressCapture : IProgress<double>
    {
        internal List<double> Values { get; } = [];
        public void Report(double value) => Values.Add(value);
    }
}
