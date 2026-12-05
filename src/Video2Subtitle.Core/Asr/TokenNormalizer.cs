using System.Text;
using Video2Subtitle.Core.Models;

namespace Video2Subtitle.Core.Asr;

public static class TokenNormalizer
{
    public static Token[] Normalize(SttResponse response, long extractionStartMs)
    {
        long Milliseconds(decimal seconds) => extractionStartMs + (long)decimal.Round(seconds * 1000, 0, MidpointRounding.AwayFromZero);
        var tokens = new List<Token>();
        int cjk = 0, fixedEnd = 0;
        foreach (var word in response.Words)
        {
            string text = word.Word.Trim();
            if (text.Length == 0) continue;
            int end = text.Length;
            while (end > 0)
            {
                Rune.DecodeLastFromUtf16(text.AsSpan(0, end), out var rune, out int size);
                if (!Rune.IsPunctuation(rune) && !Rune.IsSymbol(rune)) break;
                end -= size;
            }
            if (end == 0)
            {
                if (tokens.Count > 0)
                    tokens[^1] = tokens[^1] with { PunctAfter = tokens[^1].PunctAfter + text };
                continue;
            }

            var token = new Token(text[..end].TrimEnd(), Milliseconds(word.Start),
                word.End is { } seconds ? Milliseconds(seconds) : null, text[end..], word.Speaker);
            if (token.IsCjk)
            {
                cjk++;
                if (token.EndMs - token.StartMs is >= 78 and <= 82) fixedEnd++;
            }
            tokens.Add(token);
        }

        var sorted = tokens.OrderBy(t => t.StartMs).ToArray();
        if (cjk > 0 && (long)fixedEnd * 10 >= (long)cjk * 9)
            for (int i = 0; i < sorted.Length; i++) sorted[i] = sorted[i] with { EndMs = null };

        int count = 0;
        foreach (var segment in response.Segments.OrderBy(s => s.End))
        {
            long end = Milliseconds(segment.End);
            while (count < sorted.Length && sorted[count].StartMs < end) count++;
            if (count > 0) sorted[count - 1] = sorted[count - 1] with { SegmentBreakAfter = true };
        }
        return sorted;
    }
}
