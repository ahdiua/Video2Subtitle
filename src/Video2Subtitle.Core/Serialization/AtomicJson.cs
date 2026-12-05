using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Video2Subtitle.Core.Serialization;

internal static class AtomicJson
{
    internal static async Task<T> ReadAsync<T>(string path, JsonTypeInfo<T> type, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return await JsonSerializer.DeserializeAsync(stream, type, ct) ?? throw new JsonException("JSON 内容为空");
    }

    internal static async Task WriteAsync<T>(string path, T value, JsonTypeInfo<T> type, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await JsonSerializer.SerializeAsync(stream, value, type, ct);
            ct.ThrowIfCancellationRequested();
            File.Move(temp, path, true);
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
