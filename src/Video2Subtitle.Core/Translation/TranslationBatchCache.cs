using System.Text.Json;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Serialization;

namespace Video2Subtitle.Core.Translation;

internal sealed class TranslationBatchCache(string current, string[] previous)
{
    internal string PathFor(int offset) => Path.Combine(current, $"{offset:D6}.json");

    internal async Task<(CachedTranslation? Batch, string? Path)> ReadAsync(int offset, string inputHash, Cue[] pending, CancellationToken ct)
    {
        foreach (string directory in previous.Prepend(current))
        {
            string path = Path.Combine(directory, $"{offset:D6}.json");
            if (!File.Exists(path)) continue;
            try
            {
                var saved = await AtomicJson.ReadAsync(path, TranslationText.Json.CachedTranslation, ct);
                if (saved.InputHash == inputHash && saved.Lines != null && saved.DiscardedSourceFixes >= 0 &&
                    saved.Lines.All(l => l != null && !string.IsNullOrWhiteSpace(l.Translation)) &&
                    saved.Lines.Select(l => l.Id).SequenceEqual(pending.Select(c => c.Id))) return (saved, path);
            }
            catch (JsonException) { /* 损坏的批次继续查找兼容缓存。 */ }
        }
        return (null, null);
    }
}
