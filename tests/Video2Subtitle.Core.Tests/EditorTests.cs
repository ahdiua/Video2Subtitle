using System.Text.Json;
using Video2Subtitle.Core.Editing;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Workspace;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed class EditorTests
{
    [Theory]
    [InlineData("hello", 2, 400, 0)]
    [InlineData("hello there", 5, 1200, 1)]
    [InlineData("hello there", 9, 1500, 2)]
    [InlineData("𠮷野家", 2, 333, 0)]
    [InlineData("こんにちは世界", 2, 480, 0)]
    [InlineData("こんにちは世界", 6, 1450, 2)]
    public void SplitInterpolatesInsideWordAndKeepsTokenBoundary(string source, int caret, long expected, int split)
    {
        const long offset = 350;
        Token[] words = source switch
        {
            "𠮷野家" => [new("𠮷野家", 0, 1000)],
            "hello" => [new("hello", 0, 1000)],
            "hello there" => [new("hello", 0, 1000), new("there", 1200, 1700)],
            _ => [new("こんにちは", 0), new("世界", 1200)]
        };
        var cue = new Cue { Id = 1, Source = source, StartMs = offset, EndMs = 1700 + offset, TokenEnd = words.Length };
        var halves = CueEditing.Split([cue], 1, caret, words, offset);
        Assert.Equal((expected + offset, split), (halves[0].EndMs, halves[0].TokenEnd));
        Assert.Equal((expected + offset, split), (halves[1].StartMs, halves[1].TokenStart));
        Assert.True(CueEditing.CanMerge(halves, new HashSet<int> { 1, 2 }));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static Cue Example => new() { Id = 17, StartMs = 100, EndMs = 2100, Source = "花、咲く",
        Translation = "春天 花开", TokenStart = 0, TokenEnd = 3 };

    [Fact]
    public void MergeRetainsOuterIntervalWhenNextCueIsNested()
    {
        var outer = Example with { StartMs = 1000, EndMs = 8000 };
        var inner = Example with { Id = 18, StartMs = 3000, EndMs = 4000, TokenStart = 3, TokenEnd = 4 };
        var merged = Assert.Single(CueEditing.Merge([outer, inner], new HashSet<int> { outer.Id }));
        Assert.Equal((1000L, 8000L), (merged.StartMs, merged.EndMs));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SplitAlignsJapaneseTokenStartsOrUsesEditedCharacterRatio(bool edited)
    {
        Token[] tokens = [new("花", 0, 200000, "、"), new("咲", 680, 500000), new("く", 1300, null)];
        var first = Example;
        if (edited) first.Source = "春風 花開";
        var result = CueEditing.Split([first], 17, edited ? 3 : 2, tokens, 120);
        Assert.Equal([17, 18], result.Select(c => c.Id));
        Assert.Equal(edited ? 1100 : 800, result[0].EndMs);
        Assert.Equal(result[0].EndMs, result[1].StartMs);
        Assert.Equal(edited ? 2 : 1, result[0].TokenEnd);
        Assert.Equal(result[0].TokenEnd, result[1].TokenStart);
        Assert.Equal(["春天", "花开"], result.Select(c => c.Translation));
        Assert.All(result, c => { Assert.Equal(CueEditing.SplitReview, c.ReviewNote); Assert.True(c.StartMs < c.EndMs); });
        Assert.Equal(first.EndMs, result[1].EndMs);
        Assert.False(CueEditing.CanSplit(first, 0));
        Assert.False(CueEditing.CanSplit(first, first.Source.Length));
        Assert.False(CueEditing.CanSplit(first with { Source = "  字" }, 2));
        Assert.False(CueEditing.CanSplit(first with { Source = "a🌷b" }, 2));
    }

    [Fact]
    public void FieldEditsMergeAndDeleteKeepIdsTimesAndHumanOwnership()
    {
        var c = CueEditing.Translation(Example, "人工译文");
        Assert.True(c.Flags.HasFlag(CueFlags.Edited));
        var copy = CueEditing.Source(Example with { SourceFix = "旧建议" }, "新原文");
        Assert.Null(copy.SourceFix);
        Assert.Equal(Example.Translation, copy.Translation);
        Assert.False(copy.Flags.HasFlag(CueFlags.Edited));
        var released = CueEditing.Translation(c, " ");
        Assert.Null(released.Translation);
        Assert.False(released.Flags.HasFlag(CueFlags.Edited));
        var fixedCue = CueEditing.ApplySourceFix(c with { SourceFix = "修正" });
        Assert.Equal(("修正", null, "人工译文"), (fixedCue.Source, fixedCue.SourceFix, fixedCue.Translation));
        var withFix = c with { SourceFix = "误判修正", Flags = c.Flags | CueFlags.NeedsReview };
        var dismissed = CueEditing.DismissSourceFix(withFix);
        Assert.Equal((c.Source, null, "人工译文"), (dismissed.Source, dismissed.SourceFix, dismissed.Translation));
        Assert.False(dismissed.Flags.HasFlag(CueFlags.NeedsReview));
        Assert.True(dismissed.Flags.HasFlag(CueFlags.Edited));
        var withoutFix = c with { SourceFix = null, Flags = c.Flags | CueFlags.NeedsReview };
        Assert.Same(withoutFix, CueEditing.DismissSourceFix(withoutFix));
        var emptyFix = c with { SourceFix = "", Flags = c.Flags | CueFlags.NeedsReview };
        Assert.Same(emptyFix, CueEditing.DismissSourceFix(emptyFix));
        Cue[] group = [c with { Source = "甲", EndMs = 500, TokenEnd = 1 },
            c with { Id = 4, Source = "乙", Translation = "第二", StartMs = 510, EndMs = 700, TokenStart = 1, TokenEnd = 2 },
            c with { Id = 22, StartMs = 750, EndMs = 900, TokenStart = 2, TokenEnd = 3 }];
        Assert.False(CueEditing.CanMerge(group, new HashSet<int> { 17, 22 }));
        Assert.False(CueEditing.CanMerge(group, new HashSet<int> { 22 }));
        var merged = CueEditing.Merge(group, new HashSet<int> { 17 });
        Assert.Equal([17, 22], merged.Select(r => r.Id));
        Assert.Equal(("甲乙", "人工译文 第二", 100L, 700L, 0, 2),
            (merged[0].Source, merged[0].Translation, merged[0].StartMs, merged[0].EndMs, merged[0].TokenStart, merged[0].TokenEnd));
        Assert.True(merged[0].Flags.HasFlag(CueFlags.Edited));
        Assert.Equal("one two", CueEditing.Merge([group[0] with { Source = "one" }, group[1] with { Source = "two" }], new HashSet<int> { 17, 4 })[0].Source);
        Assert.Equal([4], CueEditing.Delete(group, new HashSet<int> { 17, 22 }).Select(c => c.Id));
        Assert.Throws<ArgumentException>(() => CueEditing.Timing(c, -1, 10, 100));
        Assert.Throws<ArgumentException>(() => CueEditing.Timing(c, 10, 10, 100));
        Assert.Throws<ArgumentException>(() => CueEditing.Timing(c, 1, 101, 100));
        Assert.Equal([22, 17, 4], CueEditing.Replace(group, CueEditing.Timing(group[2], 0, 120, 1000)).Select(c => c.Id));
    }

    [Fact]
    public void IssuesUsePresetThresholdsAndNullReviewNotePreservesOldJson()
    {
        var timing = new SegmentationOptions { MinDurationMs = 1000, TranslationLimit = 2, CpsWarningThreshold = 5 };
        var c = Example with { StartMs = 300, EndMs = 900, Translation = "中文한字", ReviewNote = CueEditing.SplitReview };
        var issue = CueEditing.Issue(CueEditing.Assess(c, timing, true), Example, timing);
        Assert.Equal("译文 4 字，超出 2 字；读速 6.7 字/秒，超过 5；显示 0.6 秒，短于 1.0 秒；与上一条重叠；译文疑似混入韩文或拼音，请复核；" + CueEditing.SplitReview, issue);
        Assert.Contains("未翻译", CueEditing.Issue(CueEditing.Assess(c with { Translation = null }, timing, true), null, timing));
        // 时长按毫秒精度显示，不能把 0.95 秒四舍五入成与下限相同的 1.0 秒
        Assert.Equal("显示 0.95 秒，短于 1.0 秒", CueEditing.Issue(CueEditing.Assess(Example with { StartMs = 0, EndMs = 950, Translation = "好" }, timing, true), null, timing));
        var previous = """
            [
              {
                "id": 1,
                "startMs": 0,
                "endMs": 0,
                "source": "a",
                "translation": null,
                "sourceFix": null,
                "tokenStart": 0,
                "tokenEnd": 0,
                "speaker": null,
                "flags": "None"
              }
            ]
            """.ReplaceLineEndings(Environment.NewLine);
        foreach (var type in new[] { V2sJsonContext.Default.CueArray, V2sJsonContext.Readable.CueArray })
            Assert.Equal(previous, JsonSerializer.Serialize(JsonSerializer.Deserialize(previous, type), type));
    }

    [Fact]
    public void HistoryCoalescesTypingRestoresSelectionAndFiltersBothFields()
    {
        var buffer = new EditorBuffer([Example, Example with { Id = 3, StartMs = 3000, TokenStart = 3, TokenEnd = 4 }]);
        buffer.Select([17, 3]);
        Assert.True(buffer.CanMerge);
        buffer.Edit([.. buffer.Cues.Skip(1)], [3]);
        Assert.False(buffer.CanMerge);
        buffer.Undo();
        Assert.Equal([17, 3], buffer.Selection);
        buffer.Redo();
        Assert.Equal([3], buffer.Selection);
        for (int i = 0; i < 110; i++)
            buffer.Edit([buffer.Cues[0] with { Source = $"输入{i}" }], [3]);
        for (int i = 0; i < 100; i++) buffer.Undo();
        Assert.False(buffer.CanUndo);
        var old = buffer.Cues[0];
        foreach (string value in new[] { "a", "ab", "abc" })
            buffer.Edit([old with { Source = value }], [3], (3, "原文"));
        buffer.Undo();
        Assert.Equal(old, buffer.Cues[0]);
        Assert.True(EditorBuffer.Visible(Example, "咲", false, false, false));
        Assert.True(EditorBuffer.Visible(Example, "花开", true, false, true));
        Assert.False(EditorBuffer.Visible(Example, "花开", true, false, false));
        Assert.Equal("显示 3 / 1,248 条", EditorBuffer.CountText(3, 1248, true));
    }

    [Theory]
    [InlineData("16:21.40", 981400)]
    [InlineData("1:16:21.40", 4581400)]
    [InlineData("23.125", 23125)]
    [InlineData("1:65", -1)]
    [InlineData("-1", -1)]
    [InlineData("x", -1)]
    public void InspectorParsesTimecodeAndSeconds(string text, long ms)
    {
        Assert.Equal(ms >= 0, EditorTime.TryParse(text, out var parsed));
        if (ms >= 0) Assert.Equal(ms, parsed);
    }

    [Theory]
    [InlineData("12,15-18,17", true)]
    [InlineData("12-18", false)]
    [InlineData("18-15", false)]
    [InlineData("1-2147483647", false)]
    [InlineData("12,", false)]
    [InlineData("0x12", false)]
    public void CliIdsValidateRangesAgainstExistingCues(string text, bool valid)
    {
        int[] ids = [12, 15, 16, 17, 18];
        if (valid) Assert.Equal(ids, TranslationCommands.ParseIds(text, ids));
        else Assert.Throws<ArgumentException>(() => TranslationCommands.ParseIds(text, ids));
    }

    [Fact]
    public async Task AutosaveDebouncesAndFailedCloseRetainsPendingEditor()
    {
        int writes = 0;
        var wrote = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool fail = false;
        var editor = new EditorAutosave(_ =>
        {
            if (fail) throw new IOException("无法保存字幕");
            Interlocked.Increment(ref writes);
            wrote.TrySetResult();
            return Task.CompletedTask;
        }, TimeSpan.FromMilliseconds(100));
        editor.Changed();
        editor.Changed();
        await wrote.Task.WaitAsync(Ct);
        await editor.FlushAsync(Ct);
        Assert.Equal(1, writes);
        fail = true;
        editor.Changed();
        var settings = new WorkspaceSettings(null, new()) { FlushEditor = editor.FlushAsync };
        settings.FlushRequested += () => settings.SetClosing(true);
        await Assert.ThrowsAsync<IOException>(() => settings.FlushAsync(Ct));
        Assert.False(settings.IsClosing);
        Assert.True(editor.Pending);
        fail = false;
        await settings.FlushAsync(Ct);
        Assert.False(editor.Pending);
        Assert.True(settings.IsClosing);
    }
}
