using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Translation;

namespace Video2Subtitle.Core.Editing;

// 快照共享未改动的 Cue。编辑操作始终用新记录替换原记录。
public sealed class EditorBuffer(Cue[] cues)
{
    private sealed record Snapshot(Cue[] Cues, int[] Selection);
    private readonly List<Snapshot> undo = [], redo = [];
    private (int Id, string Field)? typing;
    public Cue[] Cues { get; private set; } = cues;
    public int[] Selection { get; private set; } = [];
    public bool CanUndo => undo.Count > 0;
    public bool CanRedo => redo.Count > 0;
    public bool CanMerge => CueEditing.CanMerge(Cues, Selection.ToHashSet());

    public void Select(IEnumerable<int> ids)
    {
        var selection = ids.Distinct().ToArray();
        if (!Selection.SequenceEqual(selection)) typing = null;
        Selection = selection;
    }

    public bool Edit(Cue[] next, int[] selected, (int Id, string Field)? field = null)
    {
        if (Cues.SequenceEqual(next)) return false;
        if (field == null || typing != field)
        {
            undo.Add(new(Cues, Selection));
            if (undo.Count > 100) undo.RemoveAt(0);
        }
        redo.Clear();
        Cues = next;
        Select(selected);
        typing = field;
        return true;
    }

    public void Undo() => Restore(undo, redo);
    public void Redo() => Restore(redo, undo);
    private void Restore(List<Snapshot> from, List<Snapshot> to)
    {
        if (from.Count == 0) return;
        to.Add(new(Cues, Selection));
        (Cues, Selection) = from[^1];
        from.RemoveAt(from.Count - 1);
        typing = null;
    }

    public static bool Chinese(string language) => ChineseTextReview.IsChinese(language);

    public static bool Visible(Cue c, string search, bool issuesOnly, bool hasIssue, bool keepSelected) =>
        (!issuesOnly || hasIssue || keepSelected) && (string.IsNullOrWhiteSpace(search) ||
        c.Source.Contains(search, StringComparison.OrdinalIgnoreCase) ||
        c.Translation?.Contains(search, StringComparison.OrdinalIgnoreCase) == true);

    public static string CountText(int visible, int total, bool filtered) =>
        filtered ? UiCulture.Format(Messages.ShowingOfCues, visible, total) : UiCulture.Format(Messages.CueCount, total);
}
