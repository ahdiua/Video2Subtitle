using System.Text;
using Video2Subtitle.Core.Audio;
using Video2Subtitle.Core.Models;

namespace Video2Subtitle.Core.Asr;

public sealed record ChunkTokens(AudioChunk Chunk, Token[] Tokens);
public sealed record MergeResult(Token[] Tokens, int DuplicateCount);

public static class ChunkMerger
{
    private const int BoundaryBandMs = 500;
    private const int MatchToleranceMs = 300;

    public static MergeResult Merge(IEnumerable<ChunkTokens> chunks)
    {
        var ordered = chunks.OrderBy(c => c.Chunk.CoreStartMs).ToArray();
        var keep = ordered.Select(c => c.Tokens.Select(t =>
            t.StartMs >= c.Chunk.CoreStartMs && t.StartMs < c.Chunk.CoreEndMs).ToArray()).ToArray();
        int duplicates = 0;
        for (int i = 1; i < ordered.Length; i++)
        {
            long boundary = ordered[i].Chunk.CoreStartMs;
            if (ordered[i - 1].Chunk.CoreEndMs != boundary) continue;
            var left = Candidates(ordered[i - 1], boundary);
            var right = Candidates(ordered[i], boundary);
            foreach (var (l, r) in Align(left, right))
            {
                bool useLeft = (l.Start - boundary) + (r.Start - boundary) < 0;
                keep[i - 1][l.Index] = useLeft;
                keep[i][r.Index] = !useLeft;
                duplicates++;
            }
        }
        var all = new List<Token>();
        for (int i = 0; i < ordered.Length; i++)
        {
            int before = all.Count;
            all.AddRange(ordered[i].Tokens.Where((_, j) => keep[i][j]).OrderBy(t => t.StartMs));
            if (all.Count > before) all[^1] = all[^1] with { SegmentBreakAfter = true };
        }
        return new(all.OrderBy(t => t.StartMs).ToArray(), duplicates);
    }

    private readonly record struct Candidate(int Index, long Start, string Key);

    private static Candidate[] Candidates(ChunkTokens chunk, long boundary) =>
        chunk.Tokens.Select((token, index) => (token, index))
            .Where(x => x.token.StartMs - boundary is >= -BoundaryBandMs and < BoundaryBandMs)
            .Select(x => new Candidate(x.index, x.token.StartMs, Normalize(x.token.Text))).ToArray();

    private static string Normalize(string text)
    {
        string key = text.Normalize(NormalizationForm.FormKC).Trim();
        int first = 0, end = key.Length;
        foreach (var rune in key.EnumerateRunes())
        {
            if (!Rune.IsPunctuation(rune)) break;
            first += rune.Utf16SequenceLength;
        }
        while (end > first)
        {
            Rune.DecodeLastFromUtf16(key.AsSpan(first, end - first), out var rune, out int length);
            if (!Rune.IsPunctuation(rune)) break;
            end -= length;
        }
        return key[first..end];
    }

    private static IEnumerable<(Candidate Left, Candidate Right)> Align(Candidate[] left, Candidate[] right)
    {
        // 元组按配对数、负总时差依次比较，表的每一格表示两个后缀的最优解。
        var score = new (int Count, long NegDistance)[left.Length + 1, right.Length + 1];
        var pair = new bool[left.Length, right.Length];
        for (int i = left.Length - 1; i >= 0; i--)
        for (int j = right.Length - 1; j >= 0; j--)
        {
            var skipLeft = score[i + 1, j];
            var skipRight = score[i, j + 1];
            var best = skipLeft.CompareTo(skipRight) >= 0 ? skipLeft : skipRight;
            long distance = Math.Abs(left[i].Start - right[j].Start);
            if (distance <= MatchToleranceMs && left[i].Key.Equals(right[j].Key, StringComparison.OrdinalIgnoreCase))
            {
                var tail = score[i + 1, j + 1];
                var match = (tail.Count + 1, tail.NegDistance - distance);
                if (match.CompareTo(best) >= 0) { best = match; pair[i, j] = true; }
            }
            score[i, j] = best;
        }
        int l = 0, r = 0;
        while (l < left.Length && r < right.Length)
        {
            if (pair[l, r]) yield return (left[l++], right[r++]);
            else if (score[l, r] == score[l + 1, r]) l++;
            else r++;
        }
    }
}
