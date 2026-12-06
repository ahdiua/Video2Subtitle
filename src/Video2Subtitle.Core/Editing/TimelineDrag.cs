using Video2Subtitle.Core.Audio;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Segmentation;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Editing;

public enum TimelineEdge { Start, End, Body }
public enum TimelineSnapKind { Neighbor, Token, Speech, Playhead }
public sealed record TimelineSnap(long PositionMs, TimelineSnapKind Kind, TimelineEdge Edge);
public sealed record CueRange(int Id, long StartMs, long EndMs);
public sealed record TimelinePreview(CueRange Cue, CueRange? Pushed, TimelineSnap? Snap, long SeekMs);

public sealed class TimelineSnapPoints
{
    internal long[] Tokens { get; }
    internal long[] Speech { get; }

    // token 用音频时间；ProjectOverview.VadSpeech 已在视频时间轴上。
    public TimelineSnapPoints(IEnumerable<Token> tokens, long audioOffsetMs, IEnumerable<SpeechInterval> videoSpeech)
    {
        var words = new SortedSet<long>();
        foreach (var token in tokens)
        {
            words.Add(token.StartMs + audioOffsetMs);
            if (token.EndMs is long end && end > token.StartMs) words.Add(end + audioOffsetMs);
        }
        Tokens = words.ToArray();
        Speech = videoSpeech.SelectMany(s => new[] { s.StartMs, s.EndMs }).Distinct().Order().ToArray();
    }
}

/// <summary>一次手势始终相对于开始时的字幕计算。松手时才生成可提交的字幕数组。</summary>
public sealed class TimelineDrag
{
    public const long MinimumMs = 100;
    private readonly Cue[] original;
    private readonly Cue cue;
    private readonly Cue? previous, next;
    private readonly TimelineEdge edge;
    private readonly TimelineSnapPoints points;
    private readonly long duration, gap, frame, playhead;
    private readonly long earlierEnd = long.MinValue, laterStart = long.MaxValue;

    private TimelineDrag(Cue[] cues, int index, TimelineEdge edge, MediaInfo media, int gapFrames,
        TimelineSnapPoints points, long playhead)
    {
        original = cues;
        cue = cues[index];
        previous = index > 0 ? cues[index - 1] : null;
        next = index + 1 < cues.Length ? cues[index + 1] : null;
        this.edge = edge;
        this.points = points;
        this.playhead = playhead;
        duration = media.DurationMs;
        gap = TimingPolisher.FrameSpanMs(media, gapFrames);
        frame = TimingPolisher.FrameSpanMs(media, 1);
        // 直接邻居单独参与推挤。其余条目的界限只需在手势开始时扫描一次。
        for (int i = 0; i < index - 1; i++) earlierEnd = Math.Max(earlierEnd, cues[i].EndMs);
        for (int i = index + 2; i < cues.Length; i++) laterStart = Math.Min(laterStart, cues[i].StartMs);
    }

    public static TimelineDrag? Begin(bool editable, Cue[] cues, int id, TimelineEdge edge, MediaInfo media,
        int gapFrames, TimelineSnapPoints points, long playhead)
    {
        if (!editable || media.DurationMs < MinimumMs) return null;
        int index = Array.FindIndex(cues, c => c.Id == id);
        if (index < 0 || edge == TimelineEdge.Body && cues[index].EndMs - cues[index].StartMs < MinimumMs) return null;
        return new(cues, index, edge, media, gapFrames, points, playhead);
    }

    public TimelinePreview? Preview { get; private set; }

    // Body 的 ms 是拟移到的新起点。固定抓取位置到左边缘的距离由控件保存。
    public TimelinePreview Update(long ms, bool snap, bool push, long thresholdMs)
    {
        long length = cue.EndMs - cue.StartMs;
        long left = previous == null ? 0 : previous.EndMs + gap;
        long right = next == null ? duration : next.StartMs - gap;
        long leftContact = Math.Min(cue.StartMs, left), rightContact = Math.Max(cue.EndMs, right);
        bool pushLeft = push && previous != null && edge != TimelineEdge.End && ms < cue.StartMs;
        bool pushRight = push && next != null && edge != TimelineEdge.Start && ms > (edge == TimelineEdge.Body ? cue.StartMs : cue.EndMs);

        // 只移动直接邻居的近边，移动量等于拖过接触点的距离。旧重叠从原位置起算。
        long earliest = leftContact, latest = rightContact;
        if (pushLeft && previous is { } before)
            earliest = Math.Max(before.StartMs, leftContact - Math.Max(0, before.EndMs - before.StartMs - MinimumMs));
        if (pushRight && next is { } after)
        {
            long travel = Math.Max(0, Math.Min(laterStart, after.EndMs - MinimumMs) - after.StartMs);
            latest += Math.Min(travel, duration - latest);
        }
        earliest = Math.Max(earliest, Math.Max(0, Math.Min(cue.StartMs, earlierEnd + gap)));
        latest = Math.Min(latest, Math.Min(duration, Math.Max(cue.EndMs, laterStart - gap)));
        // 当前条目完全落在一条更早的长字幕内时，即使起点不动，延长右缘也会增加交集。
        if (edge == TimelineEdge.End && Math.Max(earlierEnd, previous?.EndMs ?? 0) > cue.EndMs)
            latest = Math.Min(latest, cue.EndMs);
        // 同样，左缘左移时等量收短包住它的邻居，仍然会增加交集。
        if (edge == TimelineEdge.Start && previous?.EndMs > cue.EndMs)
            earliest = Math.Max(earliest, cue.StartMs);
        long low = edge == TimelineEdge.End ? cue.StartMs + MinimumMs : earliest;
        long high = edge switch { TimelineEdge.Start => cue.EndMs - MinimumMs, TimelineEdge.Body => latest - length, _ => latest };

        // 旧的手工时间可能重叠。固定边本身无解时保留原条目。
        if (low > high || edge == TimelineEdge.Start && cue.EndMs > latest || edge == TimelineEdge.End && cue.StartMs < earliest)
            return Preview = Result(cue.StartMs, cue.EndMs, null, null);

        long anchor = Math.Clamp(ms, low, high);
        TimelineSnap? best = null;
        Int128 bestDistance = Int128.MaxValue;
        if (snap && thresholdMs >= 0)
        {
            if (edge != TimelineEdge.End) Find(TimelineEdge.Start, 0, previous == null ? null : left);
            if (edge != TimelineEdge.Start) Find(TimelineEdge.End, edge == TimelineEdge.Body ? length : 0, next == null ? null : right);
        }

        long start = edge == TimelineEdge.End ? cue.StartMs : anchor;
        long end = edge switch { TimelineEdge.Start => cue.EndMs, TimelineEdge.Body => anchor + length, _ => anchor };
        CueRange? pushed = null;
        if (pushLeft && start < leftContact) pushed = new(previous!.Id, previous.StartMs, previous.EndMs - (leftContact - start));
        if (pushRight && end > rightContact) pushed = new(next!.Id, next.StartMs + (end - rightContact), next.EndMs);
        return Preview = Result(start, end, pushed, best);

        void Find(TimelineEdge moving, long delta, long? neighbor)
        {
            long target = Math.Clamp(ms, low, high) + delta;
            if (neighbor.HasValue) Consider(neighbor.Value, TimelineSnapKind.Neighbor);
            Nearest(points.Tokens, TimelineSnapKind.Token);
            Nearest(points.Speech, TimelineSnapKind.Speech);
            if (playhead >= 0) Consider(playhead, TimelineSnapKind.Playhead);

            void Nearest(long[] sorted, TimelineSnapKind kind)
            {
                int i = Array.BinarySearch(sorted, target);
                if (i < 0) i = ~i;
                if (i > 0) Consider(sorted[i - 1], kind);
                if (i < sorted.Length) Consider(sorted[i], kind);
            }

            void Consider(long point, TimelineSnapKind kind)
            {
                if (point < low + delta || point > high + delta) return;
                long candidate = point - delta;
                Int128 distance = Int128.Abs((Int128)candidate - ms);
                if (distance > thresholdMs || distance > bestDistance) return;
                // 相同距离按种类、左边缘、较早时间排序。两组二分候选均先检查较早者。
                if (distance == bestDistance && kind >= best!.Kind) return;
                anchor = candidate;
                bestDistance = distance;
                best = new(point, kind, moving);
            }
        }
    }

    private TimelinePreview Result(long start, long end, CueRange? pushed, TimelineSnap? snap)
    {
        bool atEnd = edge == TimelineEdge.End || edge == TimelineEdge.Body && snap?.Edge == TimelineEdge.End;
        return new(new(cue.Id, start, end), pushed, snap, atEnd ? Math.Max(start, end - frame) : start);
    }

    public Cue[]? Changes(Cue[] current, SegmentationOptions timing, bool chinese)
    {
        if (!ReferenceEquals(original, current) || Preview is not { } preview) return null;
        var changed = (Cue[])original.Clone();
        bool any = false;
        for (int i = 0; i < changed.Length; i++)
        {
            var c = changed[i];
            var range = c.Id == cue.Id ? preview.Cue : c.Id == preview.Pushed?.Id ? preview.Pushed : null;
            if (range == null || range.StartMs == c.StartMs && range.EndMs == c.EndMs) continue;
            changed[i] = CueEditing.Assess(CueEditing.Timing(c, range.StartMs, range.EndMs, duration), timing, chinese);
            any = true;
        }
        // 缩短包住其他条目的旧长字幕时，其左缘可能越过内层条目的起点。
        return any ? changed.OrderBy(c => c.StartMs).ToArray() : null;
    }
}
