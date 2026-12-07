using System.Collections.Frozen;
using System.Text;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Text;

namespace Video2Subtitle.Core.Translation;

internal static class ChineseTextReview
{
    internal static string KanaNote => Messages.CheckTheTranslationForJapaneseKana;
    internal const string KanaRetry = "上次中文译文混入日文假名。请用完整中文重译，去掉平假名、片假名并保留正确的专名译名。";

    internal static bool HasKana(string? text) => text != null && text.EnumerateRunes().Any(r =>
        (r.Value is >= 0x3041 and <= 0x30ff or >= 0x31f0 and <= 0x31ff or >= 0xff66 and <= 0xff9d or
            >= 0x1aff0 and <= 0x1afff or >= 0x1b000 and <= 0x1b16f) &&
        r.Value is not (0x30fc or 0xff70) && Rune.IsLetter(r));

    internal static string? NoteWithoutKana(Cue cue)
    {
        if (cue.NoteWithoutKana != null || cue.ReviewNote == null) return cue.NoteWithoutKana;
        // 旧 cues.json 只存中文合并备注。在兼容边界识别旧格式，不改动磁盘快照。
        const string legacyNote = "译文混入日文假名，请复核";
        var parts = cue.ReviewNote.Split('；');
        return Array.IndexOf(parts, legacyNote) < 0 ? null : string.Join("；", parts.Where(s => s != legacyNote));
    }

    internal static void SetKanaReview(Cue cue, bool required)
    {
        var other = NoteWithoutKana(cue);
        if (required)
        {
            if (other == null)
            {
                other = cue.ReviewNote ?? "";
                cue.ReviewNote = other.Length == 0 ? KanaNote : other + Messages.IssueSeparator + KanaNote;
            }
            cue.NoteWithoutKana = other;
        }
        else if (other != null)
        {
            cue.ReviewNote = other.Length == 0 ? null : other;
            cue.NoteWithoutKana = null;
        }
    }
    // 只收录较有辨识度的音节，避开 min、long、pin 等同时是单位或常用英文的写法。
    private static readonly FrozenSet<string> Pinyin = (
        "lei fei luo ruo shuo guo kuo zhuo chuo shui zhui chui xiao xian xiang xing xiong xiu xuan xue xun " +
        "qiao qian qiang qing qiong qiu quan qun jiao jian jiang jiong jiu juan jue wen ning meng " +
        "zhao zhai zhan zhang zhen zheng zhong zhou zhuan zhuang chuang chuan cheng chong " +
        "shao shan shang sheng shuang shuai guang huang lian liang liao niang niao")
        .Split(' ').ToFrozenSet(StringComparer.Ordinal);

    internal static bool IsChinese(string language) =>
        language.Equals("zh", StringComparison.OrdinalIgnoreCase) || language.StartsWith("zh-", StringComparison.OrdinalIgnoreCase);

    internal static bool Suspicious(string? text, string? source = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var runes = text.Normalize(NormalizationForm.FormKC).EnumerateRunes().ToArray();
        for (int i = 0; i < runes.Length; i++)
        {
            int value = runes[i].Value;
            if (value is >= 0x1100 and <= 0x11FF or >= 0x3130 and <= 0x318F or >= 0xA960 and <= 0xA97F or
                >= 0xAC00 and <= 0xD7A3 or >= 0xD7B0 and <= 0xD7FF) return true;
            if (!PinyinLetter(runes[i]) || i == 0 || !TextMetrics.IsHan(runes[i - 1])) continue;
            int start = i;
            while (i + 1 < runes.Length && PinyinLetter(runes[i + 1])) i++;
            if (i - start >= 6 || i + 1 >= runes.Length || !TextMetrics.IsHan(runes[i + 1])) continue;
            string token = string.Concat(runes[start..(i + 1)]);
            string syllable = string.Concat(token.Normalize(NormalizationForm.FormD).Where(char.IsAsciiLetterLower));
            if (Pinyin.Contains(syllable) && !IsOriginalWord(source, token)) return true;
        }
        return false;
    }

    private static bool PinyinLetter(Rune r) => r.Value is >= 'a' and <= 'z' ||
        r.IsBmp && "āáǎàēéěèīíǐìōóǒòūúǔùǖǘǚǜü".Contains((char)r.Value);

    // 原稿中有分词边界的拉丁词可以原样引用，例如人名 Lei。
    private static bool IsOriginalWord(string? source, string token)
    {
        if (source == null) return false;
        for (int start = 0; start < source.Length;)
        {
            int index = source.IndexOf(token, start, StringComparison.OrdinalIgnoreCase);
            if (index < 0) break;
            start = index + token.Length;
            if ((index == 0 || !char.IsLetterOrDigit(source[index - 1])) &&
                (start == source.Length || !char.IsLetterOrDigit(source[start]))) return true;
        }
        return false;
    }

    internal static string[] BibleFields(FilmBible bible)
    {
        List<string> fields = [];
        void Check(string field, string? value, string? source = null) { if (Suspicious(value, source)) fields.Add(field); }
        Check(Messages.Synopsis2, bible.Synopsis);
        Check(Messages.Tone, bible.Tone);
        for (int i = 0; i < bible.Characters.Length; i++)
        {
            var c = bible.Characters[i];
            Check(UiCulture.Format(Messages.CharacterTranslatedName, i + 1), c.Target, c.Source);
            Check(UiCulture.Format(Messages.ReviewCharacterGender, i + 1), c.Gender);
            Check(UiCulture.Format(Messages.CharacterNotes, i + 1), c.Notes, c.Source);
        }
        for (int i = 0; i < bible.Terms.Length; i++)
        {
            var t = bible.Terms[i];
            Check(UiCulture.Format(Messages.TermTranslation, i + 1), t.Target, t.Source);
            Check(UiCulture.Format(Messages.TermNotes, i + 1), t.Note, t.Source);
        }
        return fields.ToArray();
    }
}
