using System.Text.Json.Serialization;

namespace Video2Subtitle.Core.Models;

public sealed record Token(string Text, long StartMs, long? EndMs = null, string PunctAfter = "",
    string? Speaker = null, bool SegmentBreakAfter = false)
{
    [JsonIgnore]
    public bool IsCjk => Core.Text.TextMetrics.IsCjk(Text);
}
