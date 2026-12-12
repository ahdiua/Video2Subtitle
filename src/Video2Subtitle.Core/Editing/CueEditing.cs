using System.Globalization;
using System.Text;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Segmentation;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Text;
using Video2Subtitle.Core.Translation;

namespace Video2Subtitle.Core.Editing;

public static class CueEditing
{
    public static string SplitReview => Messages.TranslationSplitProportionallyCheckBothParts;

    public static Cue Translation(Cue cue, string? text)
    {
        var copy = cue with { Translation = string.IsNullOrWhiteSpace(text) ? null : text };
        copy.Flags &= ~(CueFlags.Edited | CueFlags.NeedsReview | CueFlags.IncompleteTranslation);
        ChineseTextReview.SetKanaReview(copy, false);
        if (copy.Translation != null) copy.Flags |= CueFlags.Edited;
        return copy;
    }

    public static Cue Source(Cue cue, string text) => text == cue.Source ? cue :
        cue with { Source = text, SourceFix = null, Flags = cue.SourceFix == null ? cue.Flags : cue.Flags & ~CueFlags.NeedsReview };
    public static Cue ApplySourceFix(Cue cue) => cue.SourceFix is { Length: > 0 } fix
        ? cue with { Source = fix, SourceFix = null, Flags = cue.Flags & ~CueFlags.NeedsReview } : cue;
    public static Cue DismissSourceFix(Cue cue) => cue.SourceFix is { Length: > 0 }
        ? cue with { SourceFix = null, Flags = cue.Flags & ~CueFlags.NeedsReview } : cue;

    public static Cue Timing(Cue cue, long start, long end, long duration)
    {
        if (start < 0 || start >= end || end > duration)
            throw new ArgumentException(Messages.StartMustBeAtOrAfterZeroAnd);
        return cue with { StartMs = start, EndMs = end };
    }

    public static Cue[] Replace(Cue[] cues, Cue cue) =>
        cues.Select(c => c.Id == cue.Id ? cue : c).OrderBy(c => c.StartMs).ToArray();

    public static Cue[] Delete(Cue[] cues, IReadOnlySet<int> ids) => cues.Where(c => !ids.Contains(c.Id)).ToArray();

    public static bool CanMerge(Cue[] cues, IReadOnlySet<int> ids)
    {
        if (ids.Count == 0) return false;
        int start = Array.FindIndex(cues, c => ids.Contains(c.Id));
        int count = Math.Max(2, ids.Count);
        if (start < 0 || start + count > cues.Length) return false;
        var group = cues.AsSpan(start, count);
        for (int i = 0; i < group.Length; i++)
            if (ids.Count > 1 && !ids.Contains(group[i].Id)) return false;
        int low = int.MaxValue, high = 0;
        foreach (var c in group) { low = Math.Min(low, c.TokenStart); high = Math.Max(high, c.TokenEnd); }
        return !cues.Where((_, i) => i < start || i >= start + count)
            .Any(c => c.TokenStart < c.TokenEnd && c.TokenStart < high && c.TokenEnd > low);
    }

    public static Cue[] Merge(Cue[] cues, IReadOnlySet<int> ids)
    {
        if (!CanMerge(cues, ids)) throw new ArgumentException(Messages.SelectAdjacentCuesThatCanBeMerged);
        int start = Array.FindIndex(cues, c => ids.Contains(c.Id));
        var group = cues[start..(start + Math.Max(2, ids.Count))];
        string source = group.Select(c => c.Source.Trim()).Aggregate((l, r) =>
            l + (TextMetrics.IsCjk(l) && TextMetrics.IsCjk(r) ? "" : " ") + r);
        string translation = string.Join(" ", group.Select(c => c.Translation?.Trim()).Where(s => !string.IsNullOrEmpty(s)));
        string note = string.Join(Messages.IssueSeparator, group.Select(c => c.ReviewNote).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct());
        var flags = group.Aggregate(CueFlags.None, (result, c) => result | c.Flags);
        string? otherNotes = group.Any(c => ChineseTextReview.NoteWithoutKana(c) != null)
            ? string.Join(Messages.IssueSeparator, group.Select(c => ChineseTextReview.NoteWithoutKana(c) ?? c.ReviewNote)
                .Where(s => !string.IsNullOrWhiteSpace(s)).Distinct()) : null;
        if (translation.Length > 0 && group.Any(c => string.IsNullOrWhiteSpace(c.Translation))) flags |= CueFlags.IncompleteTranslation;
        if (translation.Length == 0 || flags.HasFlag(CueFlags.IncompleteTranslation)) flags &= ~CueFlags.Edited;
        var notes = group.Select(c => c.Annotation).OfType<SubtitleAnnotation>().Where(a => a.Visible).ToArray();
        var merged = group[0] with
        {
            Annotation = notes.Length switch
            {
                0 => group.Select(c => c.Annotation).FirstOrDefault(a => a != null),
                1 => notes[0],
                _ => new SubtitleAnnotation(string.Join("\n", notes.Select(a => a.Text)), notes[0].Right)
            },
            Source = source, Translation = translation.Length == 0 ? null : translation,
            SourceFix = null, ReviewNote = note.Length == 0 ? null : note, NoteWithoutKana = otherNotes,
            StartMs = group.Min(c => c.StartMs), EndMs = group.Max(c => c.EndMs),
            TokenStart = group.Min(c => c.TokenStart), TokenEnd = group.Max(c => c.TokenEnd),
            Flags = flags
        };
        return [.. cues[..start], merged, .. cues[(start + group.Length)..]];
    }

    public static bool CanSplit(Cue cue, int caret) => cue.EndMs - cue.StartMs >= 2 &&
        caret > 0 && caret < cue.Source.Length && !char.IsLowSurrogate(cue.Source[caret]) &&
        !cue.Source.AsSpan(0, caret).IsWhiteSpace() && !cue.Source.AsSpan(caret).IsWhiteSpace();

    public static Cue[] Split(Cue[] cues, int id, int caret, Token[] tokens, long audioOffset)
    {
        var c = cues.Single(c => c.Id == id);
        if (!CanSplit(c, caret)) throw new ArgumentException(Messages.PlaceTheCursorInsideTheSourceTextBoth);
        string left = c.Source[..caret].Trim(), right = c.Source[caret..].Trim();
        int length = Length(left);
        double ratio = (double)length / (length + Length(right));
        int split = c.TokenStart + (int)Math.Round((c.TokenEnd - c.TokenStart) * ratio);
        long time = c.StartMs + (long)Math.Round((c.EndMs - c.StartMs) * ratio);
        if (c.TokenStart >= 0 && c.TokenEnd <= tokens.Length && c.TokenStart < c.TokenEnd)
        {
            var words = tokens[c.TokenStart..c.TokenEnd].Select(t => Normalize(t.Text + t.PunctAfter)).ToArray();
            if (string.Concat(words) == Normalize(c.Source))
            {
                int pos = Length(Normalize(left)), offset = 0;
                for (int i = 0; i < words.Length; i++)
                {
                    int within = pos - offset;
                    int wordLength = Length(words[i]);
                    offset += wordLength;
                    if (offset <= pos) continue;
                    split = c.TokenStart + i;
                    var word = tokens[split];
                    time = word.StartMs + audioOffset;
                    if (within > 0)
                    {
                        // 词尾未知时不能跨字幕取下一词。手工缩短过的字幕也只在可见区间插值。
                        long end = word.EndMs ?? (split + 1 < c.TokenEnd ? tokens[split + 1].StartMs : c.EndMs - audioOffset);
                        long start = Math.Max(time, c.StartMs);
                        end = Math.Min(end + audioOffset, c.EndMs);
                        double fraction = (double)within / wordLength;
                        time = end > start ? start + (long)Math.Round((end - start) * fraction)
                            : c.StartMs + (long)Math.Round((c.EndMs - c.StartMs) * ratio);
                        if (fraction >= .5) split++;
                    }
                    break;
                }
            }
        }
        time = Math.Clamp(time, c.StartMs + 1, c.EndMs - 1);
        string text = c.Translation ?? "";
        int[] boundaries = StringInfo.ParseCombiningCharacters(text);
        int cut = ratio >= .5 ? text.Length : 0;
        if (boundaries.Length > 1)
        {
            int ideal = Math.Clamp((int)Math.Round(boundaries.Length * ratio), 1, boundaries.Length - 1);
            var choices = Enumerable.Range(1, boundaries.Length - 1)
                .Where(i => char.IsPunctuation(text[boundaries[i] - 1]) || char.IsWhiteSpace(text[boundaries[i] - 1]) || char.IsWhiteSpace(text[boundaries[i]]));
            cut = boundaries[choices.OrderBy(i => Math.Abs(i - ideal)).FirstOrDefault(ideal)];
        }
        Cue Half(Cue half, string zh) => half with { SourceFix = null, ReviewNote = SplitReview, NoteWithoutKana = null,
            Translation = zh.Trim() is { Length: > 0 } value ? value : null,
            Flags = string.IsNullOrWhiteSpace(zh) ? half.Flags & ~CueFlags.Edited : half.Flags };
        var first = Half(c with { Source = left, EndMs = time, TokenEnd = split }, text[..cut]);
        var second = Half(c with { Id = checked(cues.Max(r => r.Id) + 1), Annotation = null, Source = right, StartMs = time, TokenStart = split }, text[cut..]);
        return Replace(cues, first).Append(second).OrderBy(r => r.StartMs).ToArray();
    }

    private static int Length(string value) => value.EnumerateRunes().Count();
    private static string Normalize(string text) => string.Concat(text.Normalize(NormalizationForm.FormKC).Where(ch => !char.IsWhiteSpace(ch)));

    public static Cue Assess(Cue cue, SegmentationOptions options, bool chinese)
    {
        var c = cue with { };
        Translator.UpdateFlags(c, options);
        TimingPolisher.UpdateShortFlag(c, options);
        if (chinese && ChineseTextReview.Suspicious(c.Translation, c.Source)) c.Flags |= CueFlags.NeedsReview;
        if (chinese && ChineseTextReview.HasKana(c.Translation))
        {
            c.Flags |= CueFlags.NeedsReview;
            ChineseTextReview.SetKanaReview(c, true);
        }
        return c;
    }

    public static string? Issue(Cue assessed, Cue? previous, SegmentationOptions options,
        SubtitleLayout layout = SubtitleLayout.TranslationAbove)
    {
        var c = assessed;
        int length = Length(c.Translation ?? "");
        double seconds = (c.EndMs - c.StartMs) / 1000d;
        List<string> issues = [];
        if (layout != SubtitleLayout.SourceOnly)
        {
            if (string.IsNullOrWhiteSpace(c.Translation)) issues.Add(Messages.Untranslated);
            if (c.Flags.HasFlag(CueFlags.IncompleteTranslation)) issues.Add(Messages.SomeMergedCuesWereUntranslatedTheTranslationIs);
        }
        if (c.Flags.HasFlag(CueFlags.TooLong)) issues.Add(UiCulture.Format(Messages.TranslationLengthCharsLimit, length, options.TranslationLimit));
        if (c.Flags.HasFlag(CueFlags.TooFast)) issues.Add(UiCulture.Format(Messages.ReadingSpeedCharsSecLimit, length / seconds, options.CpsWarningThreshold));
        if (c.Flags.HasFlag(CueFlags.TooShort)) issues.Add(UiCulture.Format(Messages.DurationSecMinimumSec, seconds, options.MinDurationMs / 1000d));
        if (previous?.EndMs > c.StartMs) issues.Add(Messages.OverlapsThePreviousCue);
        if (!string.IsNullOrWhiteSpace(c.SourceFix)) issues.Add(Messages.PossibleTranscriptionErrorReviewTheSource);
        if (c.Flags.HasFlag(CueFlags.NeedsReview))
        {
            if (ChineseTextReview.Suspicious(c.Translation, c.Source)) issues.Add(Messages.CheckTheTranslationForKoreanTextOrPinyin);
            else if (c.SourceFix == null && ChineseTextReview.NoteWithoutKana(c) == null) issues.Add(Messages.ReviewTheTranslation);
        }
        if (c.ReviewNote != null) issues.Add(c.ReviewNote);
        return issues.Count == 0 ? null : string.Join(Messages.IssueSeparator, issues);
    }
}
