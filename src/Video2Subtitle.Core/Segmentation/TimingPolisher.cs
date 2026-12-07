using Video2Subtitle.Core.Audio;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Segmentation;

public static class TimingPolisher
{
    public static long FrameSpanMs(MediaInfo media, int frames) =>
        media.FrameRateNum > 0 && media.FrameRateDen > 0
            ? (long)Math.Ceiling((double)frames * 1000 * media.FrameRateDen / media.FrameRateNum)
            : (long)Math.Ceiling(frames * 1000d / 24);

    public static void Polish(IReadOnlyList<Cue> cues, Token[] tokens, VadResult vad, MediaInfo media, SegmentationOptions options)
    {
        long gap = FrameSpanMs(media, options.MinGapFrames);
        var steps = tokens.Zip(tokens.Skip(1), (a, b) => b.StartMs - a.StartMs).Where(s => s is > 0 and < 1000).Order().ToArray();
        long median = steps.Length > 0 ? steps[steps.Length / 2] : 100;
        var ends = vad.Speech.Select(s => s.EndMs).ToArray();
        for (int i = 0; i < cues.Count; i++)
        {
            var cue = cues[i];
            cue.StartMs = Math.Max(tokens[cue.TokenStart].StartMs + media.AudioOffsetMs - options.StartLeadMs,
                i == 0 ? 0 : cues[i - 1].StartMs + gap + 1);
        }
        long playbackEnd = media.DurationMs > 0 ? media.DurationMs : vad.DurationMs + media.AudioOffsetMs;
        long latest = playbackEnd - 1;
        for (int i = cues.Count - 1; i >= 0; i--)
        {
            if (latest < 0) throw new InvalidDataException(Messages.TheMediaIsTooShortForAllRequired);
            cues[i].StartMs = Math.Min(cues[i].StartMs, latest);
            latest = cues[i].StartMs - gap - 1;
        }
        for (int i = 0; i < cues.Count; i++)
        {
            var cue = cues[i];
            var last = tokens[cue.TokenEnd - 1];
            long end = last.EndMs ?? last.StartMs + median;
            if (last.IsCjk)
            {
                int index = Array.BinarySearch(ends, last.StartMs + 100);
                if (index < 0) index = ~index;
                end = index < ends.Length && ends[index] <= last.StartMs + 1500 ? ends[index] :
                    Math.Min(last.StartMs + median, cue.TokenEnd < tokens.Length ? tokens[cue.TokenEnd].StartMs : long.MaxValue);
            }
            long nextStart = i + 1 < cues.Count ? cues[i + 1].StartMs : long.MaxValue;
            end += media.AudioOffsetMs;
            long ceiling = Math.Min(cue.StartMs + options.MaxDurationMs, i + 1 < cues.Count ? nextStart - gap : playbackEnd);
            end = Math.Max(end, cue.StartMs + options.MinDurationMs);
            if (i + 1 < cues.Count && nextStart - end < options.ChainingThresholdMs) end = nextStart - gap;
            cue.EndMs = Math.Clamp(end, cue.StartMs + 1, Math.Max(cue.StartMs + 1, ceiling));
            long duration = cue.EndMs - cue.StartMs;
            UpdateShortFlag(cue, options);
            cue.Flags &= ~CueFlags.TooFast;
            if (cue.Translation is { } translation && SplitGroup.Length(translation) * 1000d / duration > options.CpsWarningThreshold)
                cue.Flags |= CueFlags.TooFast;
        }
    }

    internal static void UpdateShortFlag(Cue cue, SegmentationOptions options)
    {
        cue.Flags &= ~CueFlags.TooShort;
        if (cue.EndMs - cue.StartMs < options.MinDurationMs) cue.Flags |= CueFlags.TooShort;
    }
}
