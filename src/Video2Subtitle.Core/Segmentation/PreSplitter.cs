using System.Text;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Segmentation;

public readonly record struct TokenSpan(int Start, int End);

public static class PreSplitter
{
    internal static bool SentenceEnd(Token token) => token.PunctAfter.IndexOfAny(['。', '？', '！', '?', '!', '.']) >= 0;
    internal static long Gap(Token left, Token right) => right.StartMs - (left.EndMs ?? left.StartMs);

    public static IEnumerable<TokenSpan> Groups(Token[] tokens, SegmentationOptions options)
    {
        int start = 0;
        for (int i = 1; i < tokens.Length; i++)
        {
            var left = tokens[i - 1];
            long gap = Gap(left, tokens[i]);
            if (left.SegmentBreakAfter || left.Speaker != tokens[i].Speaker || gap >= options.PreSplitPauseMs ||
                SentenceEnd(left) && gap >= options.SentenceEndPauseMs)
            {
                yield return new(start, i);
                start = i;
            }
        }
        if (start < tokens.Length) yield return new(start, tokens.Length);
    }
}

internal sealed class SplitGroup
{
    public int Id { get; }
    public TokenSpan Span { get; }
    public string Text { get; }
    public int[] Offsets { get; }
    public BoundaryQuality[] Quality { get; }
    public int[] Candidates { get; }

    public SplitGroup(int id, TokenSpan span, Token[] tokens, WordBreaker breaker)
    {
        Id = id;
        Span = span;
        Offsets = new int[span.End - span.Start + 1];
        var source = new StringBuilder();
        for (int i = span.Start; i < span.End; i++)
        {
            Offsets[i - span.Start] = source.Length;
            if (i > span.Start && !tokens[i].IsCjk && !tokens[i - 1].IsCjk) source.Append(' ');
            source.Append(tokens[i].Text).Append(tokens[i].PunctAfter);
        }
        Offsets[^1] = source.Length;
        Text = source.ToString();
        Quality = breaker.Classify(this, tokens);
        Candidates = Enumerable.Range(1, Offsets.Length - 2).Where(i => Quality[i] < BoundaryQuality.Character).ToArray();
    }

    public string Slice(int start, int end) => Text[Offsets[start - Span.Start]..Offsets[end - Span.Start]].Trim();
    public static int Length(string text) => text.EnumerateRunes().Count();
}
