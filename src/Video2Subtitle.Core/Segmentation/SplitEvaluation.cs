using System.Globalization;
using System.Text.RegularExpressions;
using Video2Subtitle.Core.Models;

namespace Video2Subtitle.Core.Segmentation;

public sealed record AssEvent(long Start, long End, string Text);
public sealed record SplitReference(AssEvent[] Dialogue, AssEvent[] Songs)
{
    public static SplitReference Parse(IEnumerable<string> lines)
    {
        bool events = false;
        List<AssEvent> dialogue = [], songs = [];
        string[] format = [];
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.StartsWith('[')) events = line.Equals("[Events]", StringComparison.OrdinalIgnoreCase);
            if (!events) continue;
            if (line.StartsWith("Format:", StringComparison.OrdinalIgnoreCase))
                format = line[7..].Split(',', StringSplitOptions.TrimEntries);
            if (!line.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase) || format.Length == 0) continue;
            string[] values = line[9..].Split(',', format.Length, StringSplitOptions.TrimEntries);
            if (values.Length != format.Length) continue;
            string Field(string key) => values[Array.FindIndex(format, f => f.Equals(key, StringComparison.OrdinalIgnoreCase))];
            string style = Field("Style");
            bool song = Regex.IsMatch(style, @"^(op|ed)(\b|[_0-9])", RegexOptions.IgnoreCase);
            if (!song && (!Regex.IsMatch(style, @"^(?:Default(?:[ _-](?:Top|Bottom|Alt))?|Dialogue|对白)$",
                    RegexOptions.IgnoreCase) || Field("Effect").Length > 0 ||
                Regex.IsMatch(Field("Text"), @"\{[^}]*\\(?:pos|move|p[1-9]|k[fo]?\d|clip|t\()",
                    RegexOptions.IgnoreCase))) continue;
            static long Time(string time) => (long)TimeSpan.ParseExact(time, @"h\:mm\:ss\.ff", CultureInfo.InvariantCulture).TotalMilliseconds;
            string text = Regex.Replace(Field("Text"), @"\{[^}]*\}", "").Replace("\\N", " ").Trim();
            if (text.Length > 0) (song ? songs : dialogue).Add(new(Time(Field("Start")), Time(Field("End")), text));
        }
        return new(dialogue.OrderBy(e => e.Start).ToArray(), songs.ToArray());
    }

    public (int Hits, int Predicted, int Reference) Boundaries(SplitResult result)
    {
        bool InSong(long x) => Songs.Any(e => e.Start <= x && x < e.End) && !Dialogue.Any(e => e.Start <= x && x < e.End);
        // 强制组首由规则决定，先配走其对应的参考点，再比较新增边界。
        var refs = Dialogue.Select(e => e.Start).Distinct().Order().ToArray();
        var excluded = Match(result.Windows.Select(w => w.StartMs), refs).ToHashSet();
        var remaining = refs.Where((time, i) => !excluded.Contains(i) &&
            result.Windows.Any(w => time > w.StartMs && time <= w.EndMs)).ToArray();
        var predicted = result.AddedBoundaryStarts.Where(t => !InSong(t)).ToArray();
        return (Match(predicted, remaining).Count(), predicted.Length, remaining.Length);
    }

    internal static IEnumerable<int> Match(IEnumerable<long> predicted, long[] refs)
    {
        var times = predicted.Order().ToArray();
        int reference = 0;
        for (int start = 0; start < times.Length;)
        {
            // 两侧 ±250 ms 的窗口不相交时，可以独立求解，避免为整集建立矩阵。
            int end = start + 1;
            while (end < times.Length && times[end] - times[end - 1] <= 500) end++;
            while (reference < refs.Length && refs[reference] < times[start] - 250) reference++;
            int first = reference;
            while (reference < refs.Length && refs[reference] <= times[end - 1] + 250) reference++;
            if (first < reference)
                foreach (int index in MatchWindow(times, start, end, refs, first, reference)) yield return index;
            start = end;
        }
    }

    private enum Step : byte { SkipTime, SkipReference, Pair }

    private static IEnumerable<int> MatchWindow(long[] times, int start, int end, long[] refs, int first, int limit)
    {
        int n = end - start, m = limit - first;
        var trace = new Step[n + 1, m + 1];
        var previous = new (int Hits, long NegativeError)[m + 1];
        var current = new (int Hits, long NegativeError)[m + 1];
        for (int i = 1; i <= n; i++)
        {
            for (int j = 1; j <= m; j++)
            {
                var best = previous[j];
                Step step = Step.SkipTime;
                if (current[j - 1].CompareTo(best) >= 0)
                {
                    best = current[j - 1];
                    step = Step.SkipReference;
                }
                long distance = Math.Abs(times[start + i - 1] - refs[first + j - 1]);
                var paired = (previous[j - 1].Hits + 1, previous[j - 1].NegativeError - distance);
                if (distance <= 250 && paired.CompareTo(best) > 0)
                {
                    best = paired;
                    step = Step.Pair;
                }
                current[j] = best;
                trace[i, j] = step;
            }
            (previous, current) = (current, previous);
        }
        var matched = new Stack<int>();
        while (n > 0 && m > 0)
        {
            var step = trace[n, m];
            if (step == Step.Pair) matched.Push(first + m - 1);
            if (step != Step.SkipReference) n--;
            if (step != Step.SkipTime) m--;
        }
        return matched;
    }
}
