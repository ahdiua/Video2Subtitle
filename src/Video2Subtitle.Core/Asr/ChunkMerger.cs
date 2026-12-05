using Video2Subtitle.Core.Audio;
using Video2Subtitle.Core.Models;

namespace Video2Subtitle.Core.Asr;

public sealed record ChunkTokens(AudioChunk Chunk, Token[] Tokens);
public sealed record MergeResult(Token[] Tokens, int DuplicateCount);

public static class ChunkMerger
{
    public static MergeResult Merge(IEnumerable<ChunkTokens> chunks)
    {
        var all = new List<Token>();
        foreach (var (chunk, tokens) in chunks)
        {
            int before = all.Count;
            all.AddRange(tokens.Where(t => t.StartMs >= chunk.CoreStartMs && t.StartMs < chunk.CoreEndMs)
                .OrderBy(t => t.StartMs));
            if (all.Count > before) all[^1] = all[^1] with { SegmentBreakAfter = true };
        }
        return new(all.OrderBy(t => t.StartMs).ToArray(), 0);
    }
}
