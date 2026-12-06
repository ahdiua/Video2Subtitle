namespace Video2Subtitle.Core.Models;

[Flags]
public enum CueFlags { None = 0, TooLong = 1, TooFast = 2, TooShort = 4, Edited = 8, NeedsReview = 16 }

/// <summary>TokenStart 包含在内，TokenEnd 为排他上界。</summary>
public sealed record Cue
{
    public required int Id { get; init; }
    public long StartMs { get; set; }
    public long EndMs { get; set; }
    public required string Source { get; set; }
    public string? Translation { get; set; }
    public string? SourceFix { get; set; }
    public int TokenStart { get; set; }
    public int TokenEnd { get; set; }
    public string? Speaker { get; set; }
    public CueFlags Flags { get; set; }

    /// <summary>显式交还给翻译器，调用者负责保存修改。</summary>
    public void ReleaseForRetranslation()
    {
        Flags &= ~(CueFlags.Edited | CueFlags.NeedsReview | CueFlags.TooLong | CueFlags.TooFast);
        Translation = null;
        SourceFix = null;
    }
}
