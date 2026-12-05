namespace Video2Subtitle.Core.Models;

public sealed record AudioTrack(int StreamIndex, int AudioIndex, string Codec, int Channels,
    int SampleRate, string? Language, string? Title, long AudioOffsetMs = 0);

public sealed record SubtitleTrack(int StreamIndex, int SubtitleIndex, string Codec, string? Language, string? Title);

public sealed record MediaInfo
{
    public long DurationMs { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public int FrameRateNum { get; init; }
    public int FrameRateDen { get; init; } = 1;
    public AudioTrack[] AudioTracks { get; init; } = [];
    public SubtitleTrack[] SubtitleTracks { get; init; } = [];
    public long AudioOffsetMs { get; init; }
}
