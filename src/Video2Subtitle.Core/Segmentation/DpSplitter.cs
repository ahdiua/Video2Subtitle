using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Segmentation;

internal sealed class DpSplitter(Token[] tokens, SplitGroup group, SegmentationOptions options)
{
    internal long Duration(TokenSpan s) => Math.Max(1, (tokens[s.End - 1].EndMs ?? tokens[s.End - 1].StartMs) - tokens[s.Start].StartMs);
    private int Length(TokenSpan s) => SplitGroup.Length(group.Slice(s.Start, s.End));
    private bool Fits(TokenSpan s) => Length(s) <= options.SourceHardLimit && Duration(s) <= options.MaxDurationMs;

    internal List<TokenSpan> Split(TokenSpan span)
    {
        int count = span.End - span.Start;
        var costs = new double[count + 1];
        var previous = new int[count + 1];
        for (int end = 1; end <= count; end++)
        {
            costs[end] = double.PositiveInfinity;
            for (int start = end - 1; start >= 0; start--)
            {
                var piece = new TokenSpan(span.Start + start, span.Start + end);
                int length = Length(piece);
                if (length > options.SourceHardLimit || start != end - 1 && Duration(piece) > options.MaxDurationMs) break;
                int extra = Math.Max(0, length - options.SourceSoftLimit);
                int quality = end == count ? 0 : (int)group.Quality[piece.End - group.Span.Start];
                double cost = costs[start] + 8 + 3 * quality + extra * extra + (length < 3 ? 4 : 0);
                if (cost >= costs[end]) continue;
                costs[end] = cost;
                previous[end] = start;
            }
            if (!double.IsFinite(costs[end]))
                throw new InvalidDataException(UiCulture.Format(Messages.TokenExceedsTheHardCueLengthLimitAnd, span.Start + end));
        }
        List<TokenSpan> result = [];
        for (int end = count; end > 0; end = previous[end]) result.Add(new(span.Start + previous[end], span.Start + end));
        result.Reverse();
        return result;
    }

    internal void MergeShort(List<TokenSpan> pieces)
    {
        for (int i = 0; i < pieces.Count && pieces.Count > 1; i++)
        {
            if (Duration(pieces[i]) >= options.MinDurationMs) continue;
            int best = -1;
            (bool crossesSentence, long gap) score = (true, long.MaxValue);
            for (int j = Math.Max(0, i - 1); j <= Math.Min(pieces.Count - 2, i); j++)
            {
                int boundary = pieces[j].End;
                long gap = PreSplitter.Gap(tokens[boundary - 1], tokens[boundary]);
                var candidate = (PreSplitter.SentenceEnd(tokens[boundary - 1]), gap);
                if (gap >= options.ChainingThresholdMs || !Fits(new(pieces[j].Start, pieces[j + 1].End)) ||
                    candidate.CompareTo(score) >= 0) continue;
                score = candidate;
                best = j;
            }
            if (best < 0) continue;
            pieces[best] = new(pieces[best].Start, pieces[best + 1].End);
            pieces.RemoveAt(best + 1);
            i = best - 1;
        }
    }
}
