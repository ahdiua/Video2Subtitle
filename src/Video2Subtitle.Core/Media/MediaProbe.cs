using System.Globalization;
using System.Text.Json;
using Video2Subtitle.Core.Models;

namespace Video2Subtitle.Core.Media;

public sealed class MediaProbe(ToolLocator tools, IProcessRunner runner)
{
    public async Task<MediaInfo> ProbeAsync(string videoPath, CancellationToken ct)
    {
        var request = new ProcessRequest(tools.Require("ffprobe"),
            ["-v", "error", "-show_format", "-show_streams", "-of", "json", Path.GetFullPath(videoPath)]);
        var result = await runner.RunAsync(request, ct);
        if (result.ExitCode != 0)
            throw new IOException(UiCulture.Format(Messages.FfprobeExitedWithCode, result.ExitCode, result.StandardError.Trim()));
        return Parse(result.StandardOutput);
    }

    public static MediaInfo Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var streams = root.GetProperty("streams").EnumerateArray().ToArray();
        var video = streams.FirstOrDefault(s => Field(s, "codec_type") == "video" &&
            Integer(Property(s, "disposition"), "attached_pic") == 0);
        var videoStart = Seconds(video, "start_time");
        var frameRate = Rate(Field(video, "avg_frame_rate")) ?? Rate(Field(video, "r_frame_rate")) ?? (0, 1);
        var audio = new List<AudioTrack>();
        var subtitles = new List<SubtitleTrack>();
        foreach (var stream in streams)
        {
            var index = Integer(stream, "index");
            var codec = Field(stream, "codec_name") ?? "";
            var tags = Property(stream, "tags");
            var language = Field(tags, "language");
            var title = Field(tags, "title");
            switch (Field(stream, "codec_type"))
            {
                case "audio":
                    var delta = Seconds(stream, "start_time") - videoStart;
                    long offset = Milliseconds(delta ?? 0);
                    audio.Add(new(index, audio.Count, codec, Integer(stream, "channels"),
                        Integer(stream, "sample_rate"), language, title, offset));
                    break;
                case "subtitle":
                    subtitles.Add(new(index, subtitles.Count, codec, language, title));
                    break;
            }
        }
        return new()
        {
            DurationMs = Milliseconds(Seconds(Property(root, "format"), "duration") ?? 0),
            Width = Integer(video, "width"), Height = Integer(video, "height"),
            FrameRateNum = frameRate.Item1, FrameRateDen = frameRate.Item2,
            AudioTracks = audio.ToArray(), SubtitleTracks = subtitles.ToArray(),
            AudioOffsetMs = audio.FirstOrDefault()?.AudioOffsetMs ?? 0
        };
    }

    private static JsonElement Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;
    private static string? Field(JsonElement element, string name) =>
        Property(element, name) is { ValueKind: JsonValueKind.String or JsonValueKind.Number } value ? value.ToString() : null;
    private static int Integer(JsonElement element, string name) =>
        int.TryParse(Field(element, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : 0;
    private static decimal? Seconds(JsonElement element, string name) =>
        decimal.TryParse(Field(element, name), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) ? seconds : null;
    private static long Milliseconds(decimal seconds) => (long)Math.Round(seconds * 1000, MidpointRounding.AwayFromZero);

    private static (int, int)? Rate(string? rate)
    {
        var parts = rate?.Split('/');
        if (parts?.Length == 2 && int.TryParse(parts[0], out var num) && int.TryParse(parts[1], out var den)
            && num > 0 && den > 0)
            return (num, den);
        return null;
    }
}
