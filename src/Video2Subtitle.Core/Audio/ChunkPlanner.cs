using System.Globalization;

namespace Video2Subtitle.Core.Audio;

public enum CutQuality { Silence, Poor, End }
public sealed record AudioChunk(string Index, long CoreStartMs, long CoreEndMs, long StartMs, long EndMs, CutQuality CutQuality);

public static class ChunkPlanner
{
    public const long DefaultTargetMs = 300_000;
    private const int WindowMs = 30_000, MinSilenceMs = 300, PaddingMs = 2000;

    public static AudioChunk[] Plan(VadResult vad, long targetChunkMs = DefaultTargetMs)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(targetChunkMs);
        var chunks = new List<AudioChunk>();
        long start = 0;
        while (start < vad.DurationMs)
        {
            var (end, quality) = vad.DurationMs - start <= targetChunkMs
                ? (vad.DurationMs, CutQuality.End)
                : FindCut(vad, start, vad.DurationMs, start + targetChunkMs, 1);
            chunks.Add(Make(chunks.Count.ToString("D3", CultureInfo.InvariantCulture), start, end, quality, vad.DurationMs));
            start = end;
        }
        return chunks.ToArray();
    }

    public static AudioChunk[] Split(VadResult vad, AudioChunk chunk, long minChunkMs = 30_000)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(minChunkMs);
        long half = (chunk.CoreEndMs - chunk.CoreStartMs) / 2;
        if (half < minChunkMs) return [];
        var (cut, quality) = FindCut(vad, chunk.CoreStartMs, chunk.CoreEndMs, chunk.CoreStartMs + half, minChunkMs);
        return [Make(chunk.Index + ".0", chunk.CoreStartMs, cut, quality, vad.DurationMs),
            Make(chunk.Index + ".1", cut, chunk.CoreEndMs, chunk.CutQuality, vad.DurationMs)];
    }

    private static AudioChunk Make(string index, long start, long end, CutQuality quality, long duration) =>
        new(index, start, end, Math.Max(0, start - PaddingMs), Math.Min(duration, end + PaddingMs), quality);

    private static (long, CutQuality) FindCut(VadResult vad, long start, long end, long target, long margin)
    {
        long windowStart = Math.Max(start, target - WindowMs), windowEnd = Math.Min(end, target + WindowMs);
        long first = Math.Max(windowStart, start + margin), last = Math.Min(windowEnd, end - margin);
        long best = target, longest = 0;
        void ConsiderSilence(long from, long to)
        {
            long length = to - from;
            if (length < MinSilenceMs || to < first || from > last) return;
            long mid = Math.Clamp(from + length / 2, first, last);
            if (length > longest || (length == longest && Math.Abs(mid - target) < Math.Abs(best - target)))
                (longest, best) = (length, mid);
        }

        long cursor = windowStart;
        foreach (var speech in vad.Speech)
        {
            if (speech.EndMs <= cursor) continue;
            if (speech.StartMs >= windowEnd) break;
            ConsiderSilence(cursor, speech.StartMs);
            cursor = Math.Max(cursor, speech.EndMs);
        }
        ConsiderSilence(cursor, windowEnd);
        if (longest > 0) return (best, CutQuality.Silence);

        int lowest = 256;
        for (long i = (first + vad.FrameMs - 1) / vad.FrameMs; i < vad.Probabilities.Length && i * vad.FrameMs <= last; i++)
        {
            int probability = vad.Probabilities[i];
            long time = i * vad.FrameMs;
            if (probability < lowest || (probability == lowest && Math.Abs(time - target) < Math.Abs(best - target)))
                (lowest, best) = (probability, time);
        }
        return (best, CutQuality.Poor);
    }
}
