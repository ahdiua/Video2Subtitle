using System.Globalization;

namespace Video2Subtitle.Core.Models;

public enum AnnotationMode { Off, Selected, Standard, Detailed }

// 手动清空保留空记录，防止下一轮自动生成时恢复。未指定时间时跟随字幕。
public sealed record SubtitleAnnotation(string Text, bool Right = false, long? StartMs = null, long? EndMs = null,
    string? Concept = null, bool Manual = true)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Visible => !string.IsNullOrWhiteSpace(Text);

    public (long Start, long End) Interval(long cueStart, long cueEnd)
    {
        const long maxDuration = 6000;
        long start = Math.Clamp(StartMs ?? cueStart, 0, long.MaxValue - maxDuration);
        // 手动结束时间不晚于起点时视为无效，退回自动时长
        if (EndMs is long end && end > start) return (start, end);

        long readingTime = 1000 + new StringInfo(Text).LengthInTextElements * 150L;
        long remaining = cueEnd > start ? cueEnd - start : 0;
        long duration = Math.Clamp(Math.Max(remaining, readingTime), 2000, maxDuration);
        return (start, start + duration);
    }
}
