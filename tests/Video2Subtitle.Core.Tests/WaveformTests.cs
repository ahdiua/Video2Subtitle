using System.Diagnostics;
using Video2Subtitle.Core.Audio;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Segmentation;
using Video2Subtitle.Core.Serialization;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed class WaveformTests(ITestOutputHelper output) : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("v2s-wave-");
    private ProjectPaths Paths => new(directory.FullName);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    public void Dispose() => directory.Delete(true);

    private async Task<Project> WriteExtractAsync(long durationMs, long offsetMs = 0, int index = 0)
    {
        var project = new Project
        {
            Id = "wave", VideoPath = "wave.mkv", Options = new() { AudioIndex = index },
            Media = new() { DurationMs = durationMs, AudioOffsetMs = offsetMs,
                AudioTracks = [new(index, index, "flac", 1, 16000, null, null, offsetMs)] }
        };
        project.Stages[StageName.Extract] = new(StageStatus.Done, DateTimeOffset.UtcNow, ProjectExtraction.InputHash(project, index));
        await AtomicJson.WriteAsync(Paths.Manifest, project, V2sJsonContext.Default.Project, Ct);
        return project;
    }

    private sealed class Runner(Func<ProcessRequest, CancellationToken, Task<ProcessResult>> run) : IProcessRunner
    {
        public int Decodes { get; private set; }
        public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken ct)
        {
            Decodes++;
            return run(request, ct);
        }
    }

    [Fact]
    public async Task LavfiSilenceToneAndSplitUseTheSameVideoOffset()
    {
        var tools = new ToolLocator(new());
        string? ffmpeg = tools.Find("ffmpeg");
        if (ffmpeg == null) Assert.Skip("本机缺少 ffmpeg");
        var process = new ProcessRunner();
        var made = await process.RunAsync(new(ffmpeg, ["-nostdin", "-v", "error", "-f", "lavfi", "-i",
            "sine=frequency=400:sample_rate=16000:duration=1,volume=0:enable='between(t,0.32,0.63)':eval=frame",
            "-af", "asetnsamples=n=160:p=0", Paths.Audio]), Ct);
        Assert.True(made.ExitCode == 0, made.StandardError);
        var runner = new Runner(process.RunAsync);
        var cache = new WaveformCache(tools, runner);
        var project = await WriteExtractAsync(1600, 235);
        var wave = await cache.LoadAsync(Paths, project, Ct);
        var cue = new Cue { Id = 1, Source = "音", TokenEnd = 1 };
        TimingPolisher.Polish([cue], [new("音", 0)], new(1000, 32, [], []), project.Media, new() { StartLeadMs = 0 });
        Assert.Equal(235, cue.StartMs);
        Assert.Equal(default, wave.Sample(0, cue.StartMs, 1)[0]);
        var tone = wave.Sample(cue.StartMs, cue.StartMs + 100, 1)[0];
        Assert.InRange(tone.Peak, .98f, 1);
        Assert.InRange(tone.Rms, .68f, .74f);
        Assert.All(wave.Sample(235 + 480, 235 + 600, 20), c => Assert.Equal(default, c));
        Assert.InRange(wave.Sample(235 + 850, 235 + 950, 1)[0].Peak, .98f, 1);
        Assert.Equal(default, wave.Sample(1235, 1600, 1)[0]);

        var shifted = await cache.LoadAsync(Paths, await WriteExtractAsync(1600, -480), Ct);
        Assert.Equal(1, runner.Decodes);
        Assert.Equal(default, shifted.Sample(0, 100, 1)[0]);
        Assert.Equal(default, shifted.Sample(-200, 0, 1)[0]);
        Assert.InRange(shifted.Sample(370, 470, 1)[0].Peak, .98f, 1);
        Assert.Equal(64 + 2 * 100, new FileInfo(Paths.Waveform).Length);

        File.SetLastWriteTimeUtc(Paths.Audio, File.GetLastWriteTimeUtc(Paths.Audio).AddMinutes(-1));
        project = await WriteExtractAsync(1600, 235);
        await cache.LoadAsync(Paths, project, Ct);
        Assert.Equal(2, runner.Decodes);
        await File.WriteAllBytesAsync(Paths.Waveform, [0, 1], Ct);
        await cache.LoadAsync(Paths, project, Ct);
        Assert.Equal(3, runner.Decodes);
        var silence = await process.RunAsync(new(ffmpeg, ["-nostdin", "-v", "error", "-y", "-f", "lavfi", "-i",
            "anullsrc=r=16000:cl=mono", "-t", "0.5", Paths.Audio]), Ct);
        Assert.True(silence.ExitCode == 0, silence.StandardError);
        var replaced = await cache.LoadAsync(Paths, project, Ct);
        Assert.Equal(4, runner.Decodes);
        Assert.Equal(default, replaced.Sample(cue.StartMs, cue.StartMs + 100, 1)[0]);
    }

    [Fact]
    public async Task CancellingDuringFfmpegOutputKeepsPreviousCache()
    {
        var tools = new ToolLocator(new());
        if (tools.Find("ffmpeg") == null) Assert.Skip("本机缺少 ffmpeg");
        await File.WriteAllBytesAsync(Paths.Audio, [0], Ct);
        byte[] old = [8, 9];
        await File.WriteAllBytesAsync(Paths.Waveform, old, Ct);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var process = new ProcessRunner();
        var runner = new Runner((request, ct) => process.RunAsync(request with
        {
            ArgumentList = new[] { "-nostdin", "-v", "error", "-re", "-f", "lavfi", "-i",
                "sine=frequency=600:sample_rate=16000:duration=10", "-f", "s16le", "pipe:1" },
            StdoutHandler = async (stream, token) =>
            {
                await stream.ReadExactlyAsync(new byte[320], token);
                started.SetResult();
                await request.StdoutHandler!(stream, token);
            }
        }, ct));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var generating = new WaveformCache(tools, runner).LoadAsync(Paths, await WriteExtractAsync(10000), cancel.Token);
        try { await started.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct); }
        finally { cancel.Cancel(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => generating);
        Assert.Equal(old, await File.ReadAllBytesAsync(Paths.Waveform, Ct));
        Assert.Empty(directory.GetFiles("*.tmp"));
    }

    [Fact]
    public async Task CancellationAndChangedInputKeepPreviousCache()
    {
        var paths = Paths;
        var tools = new ToolLocator(new() { FfmpegPath = paths.Audio });
        await File.WriteAllBytesAsync(paths.Audio, [0], Ct);
        byte[] old = [7, 8];
        await File.WriteAllBytesAsync(paths.Waveform, old, Ct);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var runner = new Runner(async (request, ct) =>
        {
            await request.StdoutHandler!(new MemoryStream(new byte[320]), ct);
            cancel.Cancel();
            return new(0, "", "");
        });
        var project = await WriteExtractAsync(10);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new WaveformCache(tools, runner).LoadAsync(paths, project, cancel.Token));
        Assert.Equal(old, await File.ReadAllBytesAsync(paths.Waveform, Ct));

        var replacing = new Runner(async (request, ct) =>
        {
            await request.StdoutHandler!(new MemoryStream(new byte[320]), ct);
            await File.WriteAllBytesAsync(paths.Audio, [0, 1], ct);
            return new(0, "", "");
        });
        await Assert.ThrowsAsync<IOException>(() => new WaveformCache(tools, replacing).LoadAsync(paths, project, Ct));
        Assert.Empty(directory.GetFiles("*.tmp"));
        Assert.Equal(old, await File.ReadAllBytesAsync(paths.Waveform, Ct));
        File.Delete(paths.Audio);
        await Assert.ThrowsAsync<FileNotFoundException>(() => new WaveformCache(tools, replacing).LoadAsync(paths, project, Ct));
    }

    [Fact]
    public async Task TrackChangedDuringDecodeKeepsPreviousCache()
    {
        await File.WriteAllBytesAsync(Paths.Audio, [0], Ct);
        byte[] old = [1, 2, 3];
        await File.WriteAllBytesAsync(Paths.Waveform, old, Ct);
        var a = await WriteExtractAsync(10);
        var switching = new Runner(async (request, ct) =>
        {
            await request.StdoutHandler!(new MemoryStream(new byte[320]), ct);
            await WriteExtractAsync(10, 25, 1);
            return new(0, "", "");
        });
        var cache = new WaveformCache(new(new() { FfmpegPath = Paths.Audio }), switching);
        await Assert.ThrowsAsync<AudioTrackUnavailableException>(() => cache.LoadAsync(Paths, a, Ct));
        Assert.Equal(old, await File.ReadAllBytesAsync(Paths.Waveform, Ct));
        Assert.Empty(directory.GetFiles("*.tmp"));
    }

    [Fact]
    public void SampleUpsamplesCombinesEnergyAndClipsPartialColumns()
    {
        var wave = WaveformData.FromCells([new(1, 1), default], new() { DurationMs = 20, AudioOffsetMs = 5 });
        Assert.Empty(wave.Sample(0, 20, 0));
        Assert.All(wave.Sample(20, 0, 3), c => Assert.Equal(default, c));
        Assert.Equal(new float[] { 0, 0, 1, 1, 1, 1, 0, 0 }, wave.Sample(0, 20, 8).Select(x => x.Peak));
        var partial = wave.Sample(-5, 15, 1)[0];
        Assert.Equal(1, partial.Peak);
        Assert.Equal(Math.Sqrt(.5), partial.Rms, 5);
        var clipped = WaveformData.FromCells([new(1, 1), new(1, 1)], new() { DurationMs = 13 });
        Assert.Equal(Math.Sqrt(.3), clipped.Sample(10, 20, 1)[0].Rms, 5);
        Assert.All(clipped.Sample(13, 21, 12), c => Assert.Equal(default, c));
        var tail = new WaveformData([255, 255], 8, new() { DurationMs = 100 });
        Assert.Equal(Math.Sqrt(.5), tail.Sample(0, 1, 1)[0].Rms, 5);
        Assert.Equal(default, tail.Sample(1, 2, 1)[0]);
    }

    [Fact]
    public void PercentileClipsIsolatedImpulseAndPreservesQuietSpeech()
    {
        var levels = Enumerable.Repeat(new WaveformColumn(.001f, .0005f), 999).Append(new(1, 1));
        var wave = WaveformData.FromCells(levels, new() { DurationMs = 10000 });
        var quiet = wave.Sample(0, 100, 1)[0];
        Assert.Equal(1, quiet.Peak);
        Assert.InRange(quiet.Rms, .4f, .6f);
        Assert.Equal(new(1, 1), wave.Sample(9990, 10000, 1)[0]);
    }

    [Fact]
    public void TwoHourWaveformSamplesA120SecondViewport()
    {
        const int count = 720_000;
        var bytes = new byte[2 * count];
        new Random(12).NextBytes(bytes);
        var wave = new WaveformData(bytes, count * 160L, new() { DurationMs = count * 10L });
        Assert.True(bytes.Length + 64 < 2_000_000);
        for (int i = 0; i < 20; i++) wave.Sample(i, i + 120000, 2000);
        var timer = Stopwatch.StartNew();
        float peaks = 0;
        for (int i = 0; i < 300; i++) peaks += wave.Sample(i * 137, i * 137 + 120000, 2000)[0].Peak;
        timer.Stop();
        Assert.True(peaks > 0);
        output.WriteLine($"120 秒 × 2000 列，300 次查询平均 {timer.Elapsed.TotalMilliseconds / 300:F3} ms。");
    }
}
