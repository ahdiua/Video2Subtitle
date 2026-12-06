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

    internal static Task WriteAsync<T>(string path, T value, JsonTypeInfo<T> type, CancellationToken ct) =>
        WriteFileAsync(path, stream => JsonSerializer.SerializeAsync(stream, value, type, ct), ct);

    internal static Task WriteRawAsync(string path, byte[] contents, CancellationToken ct) =>
        WriteFileAsync(path, stream => stream.WriteAsync(contents, ct).AsTask(), ct);

    internal static Task WriteFileAsync(string path, Func<Stream, Task> write, CancellationToken ct) =>
        WriteFileAsync(path, write, null, ct);

    internal static async Task WriteFileAsync(string path, Func<Stream, Task> write,
        Func<CancellationToken, Task<bool>>? canReplace, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await write(stream);
            ct.ThrowIfCancellationRequested();
            bool overwrite = canReplace == null || await canReplace(ct);
            ct.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite);
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
