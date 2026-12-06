using System.Globalization;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Export;

internal readonly record struct SubtitleLine(string Text, bool IsTranslation);

internal static class SubtitleText
{
    internal static (SubtitleLine Main, SubtitleLine? Secondary)? Lines(Cue cue, SubtitleLayout layout,
        Func<string, string> clean)
    {
        var source = new SubtitleLine(clean(cue.SourceFix ?? cue.Source).Trim(), false);
        var translation = new SubtitleLine(clean(cue.Translation ?? "").Trim(), true);
        bool duplicate = translation.Text == source.Text || translation.Text == clean(cue.Source).Trim();
        bool placeholder = duplicate && cue.Flags.HasFlag(CueFlags.NeedsReview);
        if (layout == SubtitleLayout.TranslationOnly)
            return translation.Text.Length == 0 || placeholder ? null : (translation, null);
        if (layout == SubtitleLayout.SourceOnly || translation.Text.Length == 0 || duplicate)
            return source.Text.Length == 0 ? null : (source, null);
        if (source.Text.Length == 0) return (translation, null);
        return layout == SubtitleLayout.SourceAbove ? (source, translation) : (translation, source);
    }

    internal static IEnumerable<string> Wrap(string text, int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        foreach (string paragraph in text.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            int[] offsets = StringInfo.ParseCombiningCharacters(paragraph);
            int start = 0;
            while (offsets.Length - start > limit)
            {
                int remaining = offsets.Length - start;
                int lines = (remaining - 1) / limit + 1;
                int ideal = (int)Math.Round((double)remaining / lines, MidpointRounding.AwayFromZero);
                int min = Math.Max(remaining - (lines - 1) * limit, ideal - Math.Max(1, limit / 4));
                int cut = ideal, distance = int.MaxValue;
                for (int length = Math.Max(1, min); length <= Math.Min(limit, ideal + Math.Max(1, limit / 4)); length++)
                {
                    int boundary = offsets[start + length];
                    if ((char.IsWhiteSpace(paragraph[boundary]) || char.IsWhiteSpace(paragraph[boundary - 1]) ||
                        char.IsPunctuation(paragraph[boundary - 1])) && Math.Abs(length - ideal) < distance)
                    {
                        cut = length;
                        distance = Math.Abs(length - ideal);
                    }
                }
                string line = paragraph[offsets[start]..offsets[start + cut]].Trim();
                if (line.Length > 0) yield return line;
                start += cut;
                while (start < offsets.Length && char.IsWhiteSpace(paragraph[offsets[start]])) start++;
            }
            if (start < offsets.Length) yield return paragraph[offsets[start]..].Trim();
        }
    }

}
