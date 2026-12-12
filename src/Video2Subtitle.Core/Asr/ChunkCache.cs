using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Video2Subtitle.Core.Audio;
using Video2Subtitle.Core.Serialization;

namespace Video2Subtitle.Core.Asr;

internal sealed record ChunkParameters(string AudioHash, SttOptions Options, AudioChunk Chunk,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    Guid Generation = default);
internal sealed record CacheEntry(string RequestHash, bool Split, string? ResponseHash = null);

internal sealed class ChunkCache
{
    private readonly string path, hash;
    private string Metadata => path + ".meta";

    internal ChunkCache(string directory, string audioHash, SttOptions options, AudioChunk chunk, Guid generation = default)
    {
        string model = string.Concat(options.Model.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' ? c : '_'));
        if (model.Trim('.').Length == 0) throw new ArgumentException(Messages.TheSpeechModelNameIsEmptyOrInvalid);
        path = Path.Combine(directory, model, FormattableString.Invariant($"{chunk.Index}_{chunk.StartMs}-{chunk.EndMs}.json"));
        hash = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new ChunkParameters(audioHash, options, chunk, generation), SttJsonContext.Default.ChunkParameters)));
    }

    internal async Task<(bool Split, SttResponse? Response)> ReadAsync(CancellationToken ct)
    {
        try
        {
            var entry = await AtomicJson.ReadAsync(Metadata, SttJsonContext.Default.CacheEntry, ct);
            if (entry.RequestHash != hash) return default;
            if (entry.Split) return (true, null);
            var bytes = await File.ReadAllBytesAsync(path, ct);
            if (entry.ResponseHash != Convert.ToHexStringLower(SHA256.HashData(bytes))) return default;
            return (false, SttResponse.Parse(Encoding.UTF8.GetString(bytes)));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            return default;
        }
    }

    internal Task MarkSplitAsync(CancellationToken ct) =>
        AtomicJson.WriteAsync(Metadata, new CacheEntry(hash, true), SttJsonContext.Default.CacheEntry, ct);

    internal async Task SaveAsync(string raw, CancellationToken ct)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(raw);
        await AtomicJson.WriteRawAsync(path, bytes, ct);
        await AtomicJson.WriteAsync(Metadata, new CacheEntry(hash, false, Convert.ToHexStringLower(SHA256.HashData(bytes))),
            SttJsonContext.Default.CacheEntry, ct);
    }
}
