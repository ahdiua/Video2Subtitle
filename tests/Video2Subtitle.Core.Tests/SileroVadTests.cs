using Video2Subtitle.Core.Asr;
using Video2Subtitle.Core.Audio;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Settings;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed class SileroVadTests(ITestOutputHelper output)
{
    [Fact]
    public void HysteresisMinimumDurationAndPaddingMatchSpeechBoundaries()
    {
        // 0–128 的短语音被丢弃，中间短静音不会结束语音。
        var p = new float[38];
        Array.Fill(p, .8f, 0, 4);
        Array.Fill(p, .5f, 10, 5);
        Array.Fill(p, .8f, 17, 4);
        p[21] = .35f;
        Array.Fill(p, .9f, 28, 10);
        Assert.Equal([new(290, 734), new(866, 1209)], SileroVad.SpeechTimestamps(p, 1209, new()));
        Assert.Empty(SileroVad.SpeechTimestamps(new float[16], 512, new()));
    }

    [Fact]
    public void LargePadsShareShortGapsAndClampToAudio()
    {
        var p = new float[20];
        Array.Fill(p, 1, 0, 8);
        Array.Fill(p, 1, 10, 10);
        var options = new VadOptions(MinSpeechMs: 100, MinSilenceMs: 32, SpeechPadMs: 100);
        Assert.Equal([new(0, 288), new(288, 631)], SileroVad.SpeechTimestamps(p, 631, options));
    }

    [Fact, Trait("Category", "Local")]
    public async Task InfersDenseDialogueAndOneProbabilityPerFrame()
    {
        var ct = TestContext.Current.CancellationToken;
        var tools = new ToolLocator(await new SettingsStore().LoadAsync(ct));
        if (!File.Exists(tools.Find("ffmpeg"))) Assert.Skip("本机缺少 ffmpeg");
        var result = await new SileroVad(tools, new ProcessRunner()).AnalyzeAsync(Sample("clip_1620_60s.flac"), new(), ct);
        var speechMs = result.Speech.Sum(s => s.EndMs - s.StartMs);
        output.WriteLine($"时长 {result.DurationMs} ms，帧数 {result.Probabilities.Length}，区间 {result.Speech.Length}，语音 {speechMs} ms");
        Assert.InRange(result.DurationMs, 59990, 60010);
        Assert.Equal(32, result.FrameMs);
        Assert.Equal((result.DurationMs + 31) / 32, result.Probabilities.Length);
        Assert.InRange(result.Speech.Length, 8, 80);
        Assert.InRange(speechMs, 25000, 57000);
        Assert.Contains(result.Probabilities, b => b >= 240);
        Assert.Contains(result.Probabilities, b => b < 20);
        Assert.All(result.Speech, s => Assert.InRange(s.EndMs, s.StartMs + 1, result.DurationMs));
    }

    [Fact, Trait("Category", "Live")]
    public async Task TranscribesThirtySecondsViaOpenRouter()
    {
        if (Environment.GetEnvironmentVariable("V2S_LIVE") != "1") Assert.Skip("需要 V2S_LIVE=1 才会调用付费 API");
        var ct = TestContext.Current.CancellationToken;
        var settings = await new SettingsStore().LoadAsync(ct);
        var api = new OpenRouterTranscriber(settings);
        var response = await api.TranscribeAsync(Sample("clip_1630_30s.flac"),
            new(settings.Stt.Model, "auto", "verbatim", []), ct);
        Assert.NotEmpty(response.Parsed.Words);
        Assert.NotEmpty(response.Parsed.Segments);
        Assert.NotNull(response.GenerationId);
        Assert.InRange(response.Parsed.Usage!.Seconds, 29m, 31m);
    }

    private static string Sample(string name)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Video2Subtitle.slnx"))) root = root.Parent;
        var path = Path.Combine(root?.FullName ?? "", "samples", "rezero-s4e67", name);
        if (!File.Exists(path)) Assert.Skip("本机缺少测试样片");
        return path;
    }
}
