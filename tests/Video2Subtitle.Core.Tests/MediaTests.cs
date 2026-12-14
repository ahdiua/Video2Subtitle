using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Models;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed class MediaTests
{
    [Fact]
    public async Task ReadsActualFfprobeJson()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "ffprobe_mkv_hevc_aac_ass.json");
        var media = MediaProbe.Parse(await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
        Assert.Equal((65670L, 1920, 1080, 24000, 1001, 15L),
            (media.DurationMs, media.Width, media.Height, media.FrameRateNum, media.FrameRateDen, media.AudioOffsetMs));
        Assert.Equal(new AudioTrack(1, 0, "aac", 2, 44100, "jpn", null, 15), Assert.Single(media.AudioTracks));
        Assert.Equal(new SubtitleTrack(2, 0, "ass", "chi", null), Assert.Single(media.SubtitleTracks));
    }

    [Fact]
    public void AudioOnlyHasNoVideoOffsetAndNumbersAudioTracksIndependently()
    {
        var media = MediaProbe.Parse("""
            {"streams":[{"index":0,"codec_type":"subtitle","tags":{"title":"中文"}},
                {"index":1,"codec_type":"audio","start_time":"0.050"},
                {"index":3,"codec_type":"audio","tags":{"title":"评论"}}],"format":{"duration":"1.0005"}}
            """);
        Assert.Equal((0, 0, 0, 1, 0L, 1001L), (media.Width, media.Height, media.FrameRateNum,
            media.FrameRateDen, media.AudioOffsetMs, media.DurationMs));
        Assert.Equal([0, 1], media.AudioTracks.Select(t => t.AudioIndex));
        Assert.Equal([1, 3], media.AudioTracks.Select(t => t.StreamIndex));
        Assert.Equal("评论", media.AudioTracks[1].Title);
        Assert.Equal("中文", media.SubtitleTracks[0].Title);
    }

    [Theory]
    [InlineData("0/0", 25, 1)]
    [InlineData("24000/1001", 24000, 1001)]
    public void UsesAverageRateAndPreservesNegativeOffset(string avg, int num, int den)
    {
        var media = MediaProbe.Parse($$$"""
            {"streams":[{"index":0,"codec_type":"video","start_time":"2","r_frame_rate":"25/1","avg_frame_rate":"{{{avg}}}"},
                {"index":1,"codec_type":"audio","start_time":"1.975"}],"format":{}}
            """);
        Assert.Equal((num, den, -25L), (media.FrameRateNum, media.FrameRateDen, media.AudioOffsetMs));
    }

    [Fact]
    public void FfmpegArgumentsKeepPathsIntactAndSeekBeforeInput()
    {
        Assert.Equal(["-hide_banner", "-nostdin", "-y", "-progress", "pipe:1", "-nostats",
            "-i", "in file", "-map", "0:a:2", "-vn", "-ac", "1", "-af", "aresample=async=1", "-ar", "16000", "-c:a", "flac", "out file"],
            AudioExtractor.BuildArguments("in file", 2, "out file"));
        Assert.Equal(["-hide_banner", "-nostdin", "-y", "-ss", "1.234", "-i", "in file",
            "-t", "0.067", "-vn", "-af", "asetnsamples=n=4096:p=0", "-c:a", "flac", "out file"],
            AudioExtractor.BuildRangeArguments("in file", 1234, 67, "out file"));
    }

    [Theory]
    [InlineData("out_time_us=123000", 1000, 0.123)]
    [InlineData("out_time_ms=123000", 1000, 0.123)]
    [InlineData("out_time_us=-100", 1000, 0d)]
    [InlineData("out_time_us=9999999", 1000, 1d)]
    [InlineData("out_time_us=N/A", 1000, null)]
    [InlineData("out_time_us=1", 0, null)]
    [InlineData("progress=end", 1000, null)]
    public void ParsesProgress(string line, long duration, double? expected) =>
        Assert.Equal(expected, AudioExtractor.ParseProgress(line, duration));
}
