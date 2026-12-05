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
        var merged = new List<Token>();
        foreach (var token in all.OrderBy(t => t.StartMs))
        {
            if (merged.Count == 0 || merged[^1].Text != token.Text || token.StartMs - merged[^1].StartMs >= 30)
                merged.Add(token);
            else
            {
                var first = merged[^1];
                merged[^1] = first with { SegmentBreakAfter = first.SegmentBreakAfter || token.SegmentBreakAfter,
                    PunctAfter = first.PunctAfter.Length > 0 ? first.PunctAfter : token.PunctAfter };
            }
        }
        return new(merged.ToArray(), all.Count - merged.Count);
    }
}
