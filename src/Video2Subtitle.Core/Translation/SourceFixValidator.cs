using System.Text;
using Video2Subtitle.Core.Text;

namespace Video2Subtitle.Core.Translation;

internal static class SourceFixValidator
{
    internal static bool IsPlausible(string source, string correction)
    {
        static Rune[] Normalize(string s) => s.Normalize(NormalizationForm.FormKC).EnumerateRunes()
            .Where(r => !Rune.IsWhiteSpace(r)).ToArray();
        var original = Normalize(source);
        var candidate = Normalize(correction);
        if (candidate.Length == 0 || original.AsSpan().SequenceEqual(candidate)) return false;
        foreach (char marker in "<>/\\{}[]=&|\u0060")
            if (candidate.Contains(new Rune(marker)) && !original.Contains(new Rune(marker))) return false;

        // 极短日语姓名的汉字和音译可能没有共同字，要求姓名形态及相同的称谓或句尾。
        if (IsNameReading(original, candidate)) return true;
        var a = original.Where(Rune.IsLetterOrDigit).ToArray();
        var b = candidate.Where(Rune.IsLetterOrDigit).ToArray();
        int required = (int)(((long)a.Length + b.Length + 3) / 4); // 2 * LCS / (a+b) >= 0.5
        if (required == 0 || Math.Min(a.Length, b.Length) < required) return false;
        int prefix = 0;
        while (prefix < Math.Min(a.Length, b.Length) && a[prefix] == b[prefix]) prefix++;
        int left = a.Length, right = b.Length;
        while (left > prefix && right > prefix && a[left - 1] == b[right - 1]) { left--; right--; }
        required -= prefix + a.Length - left;
        if (required <= 0) return true;
        // 异常超长输出不做无界的平方级比较。
        if ((long)(left - prefix) * (right - prefix) > 1_000_000) return false;
        var lengths = new int[right - prefix + 1];
        for (int i = prefix; i < left; i++)
        {
            int diagonal = 0;
            for (int j = 1; j < lengths.Length; j++)
            {
                int previous = lengths[j];
                lengths[j] = a[i] == b[prefix + j - 1] ? diagonal + 1 : Math.Max(previous, lengths[j - 1]);
                diagonal = previous;
            }
            if (lengths[^1] >= required) return true;
        }
        return false;
    }

    private static bool IsNameReading(Rune[] source, Rune[] fix)
    {
        int suffix = 0;
        while (suffix < Math.Min(source.Length, fix.Length) && source[^(suffix + 1)] == fix[^(suffix + 1)]) suffix++;
        int kanji = source.Length - suffix, kana = fix.Length - suffix;
        if (suffix is < 1 or > 4 || kanji is < 1 or > 3 || kana is < 2 or > 6) return false;
        if (!source.Take(kanji).All(TextMetrics.IsHan) || !fix.Take(kana).All(r => r.Value is >= 0x30A1 and <= 0x30FA or 0x30FC))
            return false;
        // 两段姓名使用不同文字，完整串的 LCS 就是共同后缀。单靠句尾标点时要求更高。
        int total = source.Length + fix.Length;
        return string.Concat(source.Skip(kanji)) switch
        {
            "君" or "様" or "氏" or "さん" or "ちゃん" => 7 * suffix >= total, // Dice >= 2/7
            "。" or "!" or "?" => 6 * suffix >= total, // Dice >= 1/3
            _ => false
        };
    }
}
