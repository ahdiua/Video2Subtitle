using System.Globalization;

namespace Video2Subtitle.Core.Models;

public enum AnnotationMode { Off, Selected, Standard, Detailed }

// 手动清空保留空记录，防止下一轮自动生成时恢复。未指定时间时跟随字幕。
public sealed record SubtitleAnnotation(string Text, bool Right = false, long? StartMs = null, long? EndMs = null,
    string? Concept = null, bool Manual = true)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Visible => !string.IsNullOrWhiteSpace(Text);

    public (long Start, long End) Interval(long cueStart)
    {
        long start = Math.Clamp(StartMs ?? cueStart, 0, long.MaxValue - 8000);
        long duration = Math.Clamp(new StringInfo(Text).LengthInTextElements * 180L, 4000, 8000);
        return (start, EndMs > start ? EndMs.Value : start + duration);
    }
}
