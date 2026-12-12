using System.Text;
using System.Text.RegularExpressions;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Export;

public static partial class SrtWriter
{
    public static string Write(IEnumerable<Cue> cues, SubtitleLayout layout, CancellationToken ct = default, bool annotations = false)
    {
        var text = new StringBuilder();
        int index = 0;
        foreach (var cue in cues.OrderBy(c => c.StartMs))
        {
            ct.ThrowIfCancellationRequested();
            if (SubtitleText.Lines(cue, layout, Clean) is not { } lines) continue;
            long start = Math.Clamp(cue.StartMs, 0, long.MaxValue - 1), end = Math.Max(start + 1, cue.EndMs);
            text.AppendLine((++index).ToString(System.Globalization.CultureInfo.InvariantCulture))
                .Append(Time(start)).Append(" --> ").Append(Time(end));
            text.AppendLine().AppendLine(lines.Main.Text);
            if (lines.Secondary is { } secondary) text.AppendLine(secondary.Text);
            if (annotations && cue.Annotation is { Visible: true } note && Clean(note.Text) is { Length: > 0 } clean)
                text.Append('[').Append(clean).AppendLine("]");
            text.AppendLine();
        }
        return text.ToString();
    }

    private static string Time(long ms) => FormattableString.Invariant($"{ms / 3600000:D2}:{ms / 60000 % 60:D2}:{ms / 1000 % 60:D2},{ms % 1000:D3}");

    private static string Clean(string text)
    {
        string clean = Override().Replace(text, "").Replace("{", "").Replace("}", "").Replace(@"\N", "\n")
            .Replace(@"\n", "\n").Replace(@"\h", " ");
        return string.Join(Environment.NewLine, clean.ReplaceLineEndings("\n").Split('\n',
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
    }

    [GeneratedRegex(@"\{\\[^{}\r\n]*\}")]
    private static partial Regex Override();
}
