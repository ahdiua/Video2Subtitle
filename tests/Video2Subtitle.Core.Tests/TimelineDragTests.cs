using Video2Subtitle.Core.Editing;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Segmentation;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Workspace;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed class TimelineDragTests
{
    private static Cue Row(int id, long start, long end) => new() { Id = id, StartMs = start, EndMs = end, Source = "词" };
    private static readonly MediaInfo Media = new() { DurationMs = 2000, FrameRateNum = 25 };
    private static Cue[] Rows() => [Row(1, 100, 400), Row(2, 600, 1000), Row(3, 1200, 1800)];
    private static TimelineDrag Begin(TimelineEdge edge, int id = 2, Cue[]? rows = null, TimelineSnapPoints? points = null,
        long playhead = -1) => TimelineDrag.Begin(true, rows ?? Rows(), id, edge, Media, 2, points ?? new([], 0, []), playhead)!;

    [Theory]
    [InlineData(TimelineEdge.Start, -100, 480, 1000)]
    [InlineData(TimelineEdge.Start, 1100, 900, 1000)]
    [InlineData(TimelineEdge.End, 100, 600, 700)]
    [InlineData(TimelineEdge.End, 1800, 600, 1120)]
    [InlineData(TimelineEdge.Body, -1, 480, 880)]
    [InlineData(TimelineEdge.Body, 1300, 720, 1120)]
    public void EdgesClampToGapAndHardMinimum(TimelineEdge edge, long at, long start, long end)
    {
        var result = Begin(edge).Update(at, false, false, 0);
        Assert.Equal(new(2, start, end), result.Cue);
        Assert.Null(result.Pushed);
    }

    [Theory]
    [InlineData(TimelineEdge.Start, 1, -1000, 0, 400)]
    [InlineData(TimelineEdge.End, 3, 9999, 1200, 2000)]
    [InlineData(TimelineEdge.Body, 1, -1000, 0, 300)]
    [InlineData(TimelineEdge.Body, 3, 9999, 1400, 2000)]
    public void OuterEdgesStopAtVideoLimits(TimelineEdge edge, int id, long at, long start, long end)
    {
        var result = Begin(edge, id).Update(at, true, true, 0);
        Assert.Equal(new(id, start, end), result.Cue);
    }

    [Theory]
    [InlineData(TimelineEdge.Start, 450, 450, 1000, 1, 100, 370)]
    [InlineData(TimelineEdge.Start, 0, 280, 1000, 1, 100, 200)]
    [InlineData(TimelineEdge.End, 1200, 600, 1200, 3, 1280, 1800)]
    [InlineData(TimelineEdge.End, 1999, 600, 1620, 3, 1700, 1800)]
    [InlineData(TimelineEdge.Body, -100, 280, 680, 1, 100, 200)]
    [InlineData(TimelineEdge.Body, 1900, 1220, 1620, 3, 1700, 1800)]
    public void ShiftPushesOneNearEdgeAndStopsAtItsMinimum(TimelineEdge edge, long at, long start, long end,
        int pushed, long pushedStart, long pushedEnd)
    {
        var drag = Begin(edge);
        var result = drag.Update(at, false, true, 0);
        Assert.Equal(new(2, start, end), result.Cue);
        Assert.Equal(new(pushed, pushedStart, pushedEnd), result.Pushed);
        Assert.Null(drag.Update(edge == TimelineEdge.End ? 1000 : 600, true, false, 0).Pushed);
    }

    [Theory]
    [InlineData(699, 700, TimelineSnapKind.Token)]
    [InlineData(719, 720, TimelineSnapKind.Token)]
    [InlineData(752, 750, TimelineSnapKind.Speech)]
    [InlineData(798, 800, TimelineSnapKind.Speech)]
    [InlineData(803, 804, TimelineSnapKind.Playhead)]
    [InlineData(483, 480, TimelineSnapKind.Neighbor)]
    public void SnapChoosesNearestVideoTimeAndReportsKind(long at, long expected, TimelineSnapKind kind)
    {
        var points = new TimelineSnapPoints([new("词", 600, 620), new("字", 780)], 100, [new(750, 800)]);
        var drag = Begin(TimelineEdge.Start, points: points, playhead: 804);
        var result = drag.Update(at, true, false, 10);
        Assert.Equal(expected, result.Cue.StartMs);
        Assert.Equal(new(expected, kind, TimelineEdge.Start), result.Snap);
    }

    [Fact]
    public async Task TouchingVadIntervalsKeepTheirSharedBoundaryAfterOffset()
    {
        var dir = Directory.CreateTempSubdirectory("v2s-vad-snap-");
        try
        {
            var ct = TestContext.Current.CancellationToken;
            var paths = new ProjectPaths(dir.FullName);
            var project = new Project { Id = "test", VideoPath = "test.mkv", Media = Media with { AudioOffsetMs = 35 } };
            await AtomicJson.WriteAsync(paths.Manifest, project, V2sJsonContext.Default.Project, ct);
            await AtomicJson.WriteAsync(paths.Vad, new(2000, 32, [], [new(400, 600), new(600, 800)]), SttJsonContext.Default.VadResult, ct);
            var overview = await ProjectOverview.ReadAsync(paths, null, true, ct);
            Assert.Single(overview.Speech);
            var drag = Begin(TimelineEdge.Start, points: new([], 35, overview.VadSpeech));
            Assert.Equal(new(635, TimelineSnapKind.Speech, TimelineEdge.Start), drag.Update(637, true, false, 4).Snap);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void AltThresholdAndIllegalOrUnknownEndsDoNotSnap()
    {
        var points = new TimelineSnapPoints([new("字", 478), new("字", 650), new("hi", 803, 802)], 0, []);
        var drag = Begin(TimelineEdge.Start, points: points);
        Assert.Null(drag.Update(651, false, false, 20).Snap);
        Assert.Null(drag.Update(655, true, false, 4).Snap);
        Assert.Equal(650, drag.Update(655, true, false, 5).Snap!.PositionMs);
        Assert.Null(drag.Update(730, true, false, 1).Snap);
        Assert.Null(drag.Update(802, true, false, 0).Snap);
        Assert.Equal(TimelineSnapKind.Neighbor, drag.Update(478, true, false, 2).Snap!.Kind);
        Assert.Null(drag.Update(long.MinValue, true, false, 100).Snap);
    }

    [Fact]
    public void BodyChoosesEitherEdgeAndSeeksOneFrameBeforeSnappedEnd()
    {
        var points = new TimelineSnapPoints([new("a", 620), new("b", 1022)], 0, []);
        var drag = Begin(TimelineEdge.Body, points: points);
        var left = drag.Update(619, true, false, 5);
        Assert.Equal(new(620, TimelineSnapKind.Token, TimelineEdge.Start), left.Snap);
        Assert.Equal(620, left.SeekMs);
        var right = drag.Update(623, true, false, 5);
        Assert.Equal(new(1022, TimelineSnapKind.Token, TimelineEdge.End), right.Snap);
        Assert.Equal(new(2, 622, 1022), right.Cue);
        Assert.Equal(982, right.SeekMs);
        Assert.Equal(960, Begin(TimelineEdge.End).Update(1000, false, false, 0).SeekMs);
        Assert.Equal(TimelineSnapKind.Neighbor, drag.Update(718, true, false, 2).Snap!.Kind);
    }

    [Fact]
    public void TiesPreferNeighborThenWordThenSpeechThenLeftEdge()
    {
        var points = new TimelineSnapPoints([new("字", 480), new("词", 620), new("end", 1020)], 0, [new(620, 800)]);
        var drag = Begin(TimelineEdge.Body, points: points, playhead: 800);
        Assert.Equal(TimelineSnapKind.Neighbor, drag.Update(480, true, false, 0).Snap!.Kind);
        Assert.Equal(new(620, TimelineSnapKind.Token, TimelineEdge.Start), drag.Update(620, true, false, 0).Snap);
        Assert.Equal(TimelineSnapKind.Speech, Begin(TimelineEdge.Start, points: points, playhead: 800)
            .Update(800, true, false, 0).Snap!.Kind);
    }

    [Fact]
    public void ReadOnlyAndImpossibleLegacyTimesPreserveDocument()
    {
        var rows = Rows();
        Assert.Null(TimelineDrag.Begin(false, rows, 2, TimelineEdge.Start, Media, 2, new([], 0, []), 0));
        Assert.Null(TimelineDrag.Begin(true, rows, 24, TimelineEdge.End, Media, 2, new([], 0, []), 0));
        rows[1] = Row(2, 390, 430);
        Assert.Null(TimelineDrag.Begin(true, rows, 2, TimelineEdge.Body, Media, 2, new([], 0, []), 0));
        var drag = Begin(TimelineEdge.Start, rows: rows);
        Assert.Equal(new(2, 390, 430), drag.Update(0, true, false, 100).Cue);
        Assert.Null(drag.Changes(rows, new(), true));
        Assert.Equal(84, TimingPolisher.FrameSpanMs(new(), 2));
        Assert.Equal(84, TimingPolisher.FrameSpanMs(new() { FrameRateNum = 24000, FrameRateDen = 1001 }, 2));
    }

    [Fact]
    public void EarlierLongCueLimitsBodyAndStartEvenWhenImmediateNeighborCanBePushed()
    {
        Cue[] rows = [Row(1, 0, 1000), Row(2, 100, 200), Row(3, 1200, 1500)];
        foreach (var edge in new[] { TimelineEdge.Start, TimelineEdge.Body })
        foreach (bool push in new[] { false, true })
        {
            var drag = Begin(edge, 3, rows, playhead: 300);
            var p = drag.Update(300, true, push, 25);
            Assert.Equal(new(3, 1080, edge == TimelineEdge.Body ? 1380 : 1500), p.Cue);
            Assert.Null(p.Pushed);
            Assert.Null(p.Snap);
            var edited = drag.Changes(rows, new(), false)!;
            Assert.Equal((p.Cue.StartMs, p.Cue.EndMs), (edited[2].StartMs, edited[2].EndMs));
            Assert.Same(rows[0], edited[0]);
            Assert.Same(rows[1], edited[1]);
        }
    }

    [Theory]
    [InlineData(TimelineEdge.End, 900, 100, 620)]
    [InlineData(TimelineEdge.Body, 900, 320, 620)]
    public void ShiftStopsAtTheNextUnpushedCue(TimelineEdge edge, long target, long start, long end)
    {
        Cue[] rows = [Row(1, 100, 400), Row(2, 600, 1400), Row(3, 700, 800)];
        var drag = Begin(edge, 1, rows);
        var p = drag.Update(target, false, true, 0);
        Assert.Equal(new(1, start, end), p.Cue);
        Assert.Equal(new(2, 700, 1400), p.Pushed);
        var edited = drag.Changes(rows, new(), false)!;
        Assert.Equal(end, edited[0].EndMs);
        Assert.Equal(700, edited[1].StartMs);
        Assert.Same(rows[2], edited[2]);
    }

    [Fact]
    public void ExistingOverlapCanShrinkButCannotGrowOrForceANeighborEdit()
    {
        Cue[] rows = [Row(1, 0, 1000), Row(2, 100, 200), Row(3, 400, 700), Row(4, 650, 1100)];
        var right = Begin(TimelineEdge.End, 3, rows);
        Assert.Equal(new(3, 400, 700), right.Update(900, false, true, 0).Cue);
        Assert.Null(right.Changes(rows, new(), false));
        Assert.Equal(new(3, 400, 675), right.Update(675, false, true, 0).Cue);
        var edited = right.Changes(rows, new(), false)!;
        Assert.Equal(675, edited[2].EndMs);
        Assert.Same(rows[3], edited[3]);
        var left = Begin(TimelineEdge.Start, 3, rows);
        Assert.Equal(450, left.Update(450, false, false, 0).Cue.StartMs);
        Assert.Equal(450, left.Changes(rows, new(), false)![2].StartMs);
    }

    [Fact]
    public void ShiftInsideLegacyOverlapMovesOnlyByThePointerDelta()
    {
        Cue[] nested = [Row(1, 0, 1000), Row(2, 400, 600)];
        var body = Begin(TimelineEdge.Body, 2, nested);
        var p = body.Update(399, false, true, 0);
        Assert.Equal(new(2, 399, 599), p.Cue);
        Assert.Equal(new(1, 0, 999), p.Pushed);
        Assert.Equal(999, body.Changes(nested, new(), false)![0].EndMs);
        var start = Begin(TimelineEdge.Start, 2, nested);
        Assert.Null(start.Update(399, false, true, 0).Pushed);
        Assert.Null(start.Changes(nested, new(), false));
        var end = Begin(TimelineEdge.End, 1, nested);
        Assert.Equal(new(2, 401, 600), end.Update(1001, false, true, 0).Pushed);
        Assert.Equal(401, end.Changes(nested, new(), false)![1].StartMs);
    }

    [Fact]
    public void NestedLegacyLayoutsNeverGainPairwiseOverlapInPreviewOrCommit()
    {
        Cue[][] layouts = [
            [Row(1, 0, 1000), Row(2, 100, 200), Row(3, 1200, 1500)],
            [Row(1, 0, 800), Row(2, 300, 700), Row(3, 400, 620), Row(4, 600, 1600)],
            [Row(1, 100, 280), Row(2, 100, 1000), Row(3, 570, 1200), Row(4, 900, 1300)] ];
        foreach (var rows in layouts)
        foreach (var cue in rows)
        foreach (var edge in Enum.GetValues<TimelineEdge>())
        foreach (bool push in new[] { false, true })
        {
            var drag = Begin(edge, cue.Id, rows, playhead: 620);
            for (long ms = 0; ms <= 1800; ms += 50)
            {
                var preview = drag.Update(ms, true, push, 25);
                var edited = drag.Changes(rows, new(), false) ?? rows;
                Assert.Equal(edited.OrderBy(c => c.StartMs), edited);
                foreach (var row in rows)
                {
                    CueRange expected = row.Id == cue.Id ? preview.Cue : row.Id == preview.Pushed?.Id ? preview.Pushed :
                        new(row.Id, row.StartMs, row.EndMs);
                    var actual = edited.Single(c => c.Id == row.Id);
                    Assert.Equal((expected.StartMs, expected.EndMs), (actual.StartMs, actual.EndMs));
                    foreach (var peer in rows.Where(c => c.Id > row.Id))
                        Assert.True(Overlap(actual, edited.Single(c => c.Id == peer.Id)) <= Overlap(row, peer));
                }
            }
        }

        static long Overlap(Cue a, Cue b) => Math.Max(0, Math.Min(a.EndMs, b.EndMs) - Math.Max(a.StartMs, b.StartMs));
    }

    [Fact]
    public void PreviewIsIsolatedAndPushedCommitIsOneUndoStep()
    {
        var original = Rows();
        var buffer = new EditorBuffer(original);
        buffer.Select([2]);
        var cancelled = Begin(TimelineEdge.End, rows: buffer.Cues);
        cancelled.Update(1700, true, true, 3);
        Assert.Same(original, buffer.Cues);
        Assert.False(buffer.CanUndo);
        Assert.Equal(1000, buffer.Cues[1].EndMs);

        var drag = Begin(TimelineEdge.Start, rows: buffer.Cues);
        drag.Update(470, false, true, 0);
        drag.Update(280, false, true, 0);
        var changes = drag.Changes(buffer.Cues, new() { MinDurationMs = 800 }, true)!;
        Assert.True(changes[0].Flags.HasFlag(CueFlags.TooShort));
        Assert.True(changes[1].Flags.HasFlag(CueFlags.TooShort));
        Assert.Same(original[2], changes[2]);
        buffer.Edit(changes, buffer.Selection);
        Assert.Null(cancelled.Changes(buffer.Cues, new(), true));
        buffer.Undo();
        Assert.Same(original, buffer.Cues);
        Assert.Equal([2], buffer.Selection);
        Assert.False(buffer.CanUndo);
        buffer.Redo();
        Assert.Same(changes, buffer.Cues);
    }
}
