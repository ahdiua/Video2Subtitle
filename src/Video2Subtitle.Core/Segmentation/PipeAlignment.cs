using System.Text;

namespace Video2Subtitle.Core.Segmentation;

internal static class PipeAlignment
{
    // 原始码点 LCS / 较长串长度。缺字、增字与全半角改写都会降低一致率。
    internal static (int Matched, int Length) Fidelity(string original, string answer)
    {
        string output = answer.Replace("|", "");
        var a = original.EnumerateRunes().ToArray();
        if (original == output) return (a.Length, a.Length);
        var b = output.EnumerateRunes().ToArray();
        var row = new int[b.Length + 1];
        foreach (var rune in a)
        {
            int diagonal = 0;
            for (int j = 1; j <= b.Length; j++)
            {
                int previous = row[j];
                row[j] = rune == b[j - 1] ? diagonal + 1 : Math.Max(row[j - 1], previous);
                diagonal = previous;
            }
        }
        return (row[^1], Math.Max(a.Length, b.Length));
    }

    private static string Normalize(string text) => string.Concat(text.Normalize(NormalizationForm.FormKC)
        .EnumerateRunes().Where(r => !Rune.IsWhiteSpace(r)));

    internal static bool TryMap(SplitGroup group, string answer, out int[] cuts, out bool exact, out bool lcs)
    {
        cuts = [];
        string[] parts = answer.Split('|');
        exact = string.Concat(parts) == group.Text;
        string original = Normalize(group.Text);
        string output = Normalize(string.Concat(parts));
        lcs = original != output;
        if (parts.Any(p => Normalize(p).Length == 0)) return false;
        // 仅允许能投影到原 token 边界的切点。整串规范化也涵盖跨 token 的组合字符。
        Dictionary<int, int> offsets = [];
        for (int i = 1; i < group.Offsets.Length - 1; i++)
        {
            int pos = group.Offsets[i];
            string left = Normalize(group.Text[..pos]);
            if (left + Normalize(group.Text[pos..]) == original) offsets[left.EnumerateRunes().Count()] = group.Span.Start + i;
        }
        var positions = new List<int>();
        var prefix = new StringBuilder();
        string joined = string.Concat(parts);
        foreach (var part in parts[..^1])
        {
            prefix.Append(part);
            string normalized = Normalize(prefix.ToString());
            if (normalized + Normalize(joined[prefix.Length..]) != output) return false;
            positions.Add(normalized.EnumerateRunes().Count());
        }
        if (lcs)
        {
            var map = Align(original.EnumerateRunes().ToArray(), output.EnumerateRunes().ToArray());
            if (map is null) return false;
            for (int i = 0; i < positions.Count; i++)
            {
                int k = positions[i];
                if (k <= 0 || k >= map.Length || map[k - 1] < 0 || map[k] != map[k - 1] + 1) return false;
                positions[i] = map[k];
            }
        }
        var result = new List<int>();
        foreach (int k in positions)
        {
            if (!offsets.TryGetValue(k, out int cut) || result.Count > 0 && cut <= result[^1]) return false;
            result.Add(cut);
        }
        cuts = result.ToArray();
        return true;
    }

    private static int[]? Align(Rune[] original, Rune[] output)
    {
        if ((long)(original.Length + 1) * (output.Length + 1) > 4_000_000) return null;
        var lengths = new int[original.Length + 1, output.Length + 1];
        for (int i = 1; i <= original.Length; i++)
            for (int j = 1; j <= output.Length; j++)
                lengths[i, j] = original[i - 1] == output[j - 1] ? 1 + lengths[i - 1, j - 1] : Math.Max(lengths[i - 1, j], lengths[i, j - 1]);
        int longest = lengths[original.Length, output.Length];
        if (5L * longest < 4L * Math.Max(original.Length, output.Length)) return null;
        var map = Enumerable.Repeat(-1, output.Length).ToArray();
        int x = original.Length, y = output.Length;
        while (x > 0 && y > 0)
        {
            if (original[x - 1] == output[y - 1]) { map[--y] = --x; }
            else if (lengths[x - 1, y] >= lengths[x, y - 1]) x--;
            else y--;
        }
        // 在重复音中，另一条等长对齐可能把同一个切点投影到不同位置。
        var suffix = new int[output.Length + 1];
        for (int i = original.Length - 1; i >= 0; i--)
        {
            int diagonal = 0;
            for (int j = output.Length - 1; j >= 0; j--)
            {
                int previous = suffix[j];
                if (original[i] == output[j])
                {
                    if (map[j] != i && lengths[i, j] + 1 + diagonal == longest) map[j] = -1;
                    suffix[j] = diagonal + 1;
                }
                else suffix[j] = Math.Max(previous, suffix[j + 1]);
                diagonal = previous;
            }
        }
        return map;
    }
}
