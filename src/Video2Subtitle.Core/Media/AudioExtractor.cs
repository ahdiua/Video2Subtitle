using System.Globalization;
using Video2Subtitle.Core.Models;

namespace Video2Subtitle.Core.Media;

public sealed class AudioExtractor(ToolLocator tools, IProcessRunner runner)
{
    public Task ExtractAsync(string videoPath, int audioIndex, MediaInfo media, string outputPath,
        IProgress<double>? progress, CancellationToken ct) =>
        RunAsync(outputPath, temp => BuildArguments(Path.GetFullPath(videoPath), audioIndex, temp),
            media.DurationMs, progress, ct);

    public Task ExtractRangeAsync(string flacIn, long startMs, long durationMs, string outputPath, CancellationToken ct) =>
        RunAsync(outputPath, temp => BuildRangeArguments(Path.GetFullPath(flacIn), startMs, durationMs, temp),
            durationMs, null, ct);

    public static string[] BuildArguments(string input, int audioIndex, string output)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(audioIndex);
        return ["-hide_banner", "-nostdin", "-y", "-progress", "pipe:1", "-nostats",
            "-i", input, "-map", FormattableString.Invariant($"0:a:{audioIndex}"), "-vn", "-ac", "1",
            "-af", "aresample=async=1", "-ar", "16000", "-c:a", "flac", output];
    }

    public static string[] BuildRangeArguments(string input, long startMs, long durationMs, string output)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(startMs);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(durationMs);
        static string Seconds(long ms) => (ms / 1000m).ToString("0.000", CultureInfo.InvariantCulture);
        // 定位后首帧可能只剩几个采样，FLAC 编码器按首帧定块长，小于 16 会报 -22；先重组成定长帧。
        return ["-hide_banner", "-nostdin", "-y", "-ss", Seconds(startMs), "-i", input,
            "-t", Seconds(durationMs), "-vn", "-af", "asetnsamples=n=4096:p=0", "-c:a", "flac", output];
    }

    public static double? ParseProgress(string line, long durationMs)
    {
        int equals = line.IndexOf('=');
        // ffmpeg 的 out_time_ms 是历史名称，两种字段的实际单位都是微秒。
        if (durationMs <= 0 || equals < 0 || line[..equals] is not ("out_time_us" or "out_time_ms") ||
            !long.TryParse(line.AsSpan(equals + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var us))
            return null;
        return Math.Clamp(us / 1000d / durationMs, 0, 1);
    }

    private async Task RunAsync(string output, Func<string, string[]> arguments, long durationMs,
        IProgress<double>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var directory = Path.GetDirectoryName(Path.GetFullPath(output))!;
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp.flac");
        string? lastError = null;
        try
        {
            var request = new ProcessRequest(tools.Require("ffmpeg"), arguments(temp))
            {
                CollectOutput = false, CollectError = false,
                OnError = line => lastError = line,
                OnOutput = line =>
                {
                    if (progress is not null && ParseProgress(line, durationMs) is { } value)
                        progress.Report(value);
                }
            };
            var result = await runner.RunAsync(request, ct);
            if (result.ExitCode != 0)
                throw new IOException(UiCulture.Format(Messages.FfmpegExitedWithCode, result.ExitCode, lastError));
            ct.ThrowIfCancellationRequested();
            File.Move(temp, output, true);
            progress?.Report(1);
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
