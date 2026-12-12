using System.Text.Json;
using System.Text.Json.Serialization;
using Video2Subtitle.Core.Serialization;

namespace Video2Subtitle.Core.Asr;

public sealed record SttWord([property: JsonRequired] string Word, [property: JsonRequired] decimal Start,
    decimal? End, string? Speaker = null);
public sealed record SttSegment(decimal Start, [property: JsonRequired] decimal End);
public sealed record SttUsage(decimal? Cost, decimal Seconds);
public sealed record SttResponse
{
    public SttResponse() { }

    // 只在空白文本时接受缺失的 words，显式空数组仍然有效。
    [JsonConstructor]
    internal SttResponse(SttWord[]? words, string? text)
    {
        Text = text;
        Words = words ?? (string.IsNullOrWhiteSpace(text)
            ? [] : throw new JsonException(Messages.TheSpeechResponseIsMissingWordsOrTimestamps));
    }

    public SttWord[] Words { get; init; } = [];
    public required SttSegment[] Segments { get; init; }
    public string? Text { get; init; }
    public SttUsage? Usage { get; init; }

    public static SttResponse Parse(string raw)
    {
        var response = JsonSerializer.Deserialize(raw, SttJsonContext.Default.SttResponse);
        if (response is not { Segments: not null } || response.Words.Any(w => w?.Word is null) ||
            response.Segments.Any(s => s is null))
            throw new JsonException(Messages.TheSpeechResponseIsMissingWordsOrTimestamps);
        return response;
    }
}

public sealed record TranscriptionResponse(string Raw, SttResponse Parsed, string? GenerationId);
public sealed record SttOptions(string Model, string Language, string Style, string[] Keyterms)
{
    [JsonIgnore] public Func<SttAttempt, Task>? OnAttempt { get; init; }
}
public sealed record SttAttempt(DateTimeOffset Time, string Model, long ElapsedMs, int? StatusCode,
    decimal? Cost, decimal Seconds, string? GenerationId, string Status)
{
    // 收到 2xx 后才可能缺少账单，包括响应体解析失败的情况。
    public decimal? Cost { get => StatusCode is >= 200 and < 300 ? field : 0m; init; } = Cost;
}

public interface ITranscriber
{
    Task<TranscriptionResponse> TranscribeAsync(string chunkAudioPath, SttOptions options, CancellationToken ct);
}

public sealed class ChunkSplitException(string message) : IOException(message);

internal sealed record SttAudio(byte[] Data, string Format = "flac");
internal sealed record ModelOptions(string TranscribeStyle);
internal sealed record EnhancedMode(ModelOptions ModelOptions);
internal sealed record AzureOptions(EnhancedMode EnhancedMode);
internal sealed record ProviderOptions(AzureOptions Azure);
internal sealed record SttProviderOptions(ProviderOptions Options);
internal sealed record SttRequest(string Model,
    [property: JsonPropertyName("input_audio")] SttAudio InputAudio, string? Language, string[]? Keyterms,
    SttProviderOptions? Provider)
{
    [JsonPropertyName("response_format")] public string ResponseFormat => "verbose_json";
    [JsonPropertyName("timestamp_granularities")] public string[] TimestampGranularities => ["word", "segment"];
    public int Temperature => 0;
}
