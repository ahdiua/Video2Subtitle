using CommunityToolkit.Mvvm.ComponentModel;
using Video2Subtitle.Core.Audio;
using Video2Subtitle.Core.Editing;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Players;
using Video2Subtitle.Core.Projects;

namespace Video2Subtitle.App.ViewModels;

public enum WaveformStatus { Unloaded, Generating, Ready, Unavailable }

public readonly record struct TimelineCue(int Id, int Index, long StartMs, long EndMs, bool IsSelected,
    bool IsPrimary, bool HasIssue, bool IsEdited);

public sealed partial class EditorViewModel
{
    [ObservableProperty] public partial WaveformStatus WaveformStatus { get; private set; }
    [ObservableProperty] public partial string WaveformStatusText { get; private set; } = AppText.Get("NoWaveformLoaded");
    [ObservableProperty] public partial WaveformData? Waveform { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<TimelineCue> TimelineCues { get; private set; } = Array.Empty<TimelineCue>();

    private long timelineStartMs, timelineSpanMs = 15_000;
    public long TimelineStartMs
    {
        get => timelineStartMs;
        set => SetProperty(ref timelineStartMs, Math.Clamp(value, 0, Math.Max(0, DurationMs - TimelineSpanMs)));
    }
    public long TimelineSpanMs
    {
        get => timelineSpanMs;
        set
        {
            if (SetProperty(ref timelineSpanMs, Math.Clamp(value, 3_000, 120_000))) TimelineStartMs = timelineStartMs;
        }
    }
    partial void OnDurationMsChanged(long value) => TimelineStartMs = timelineStartMs;

    private CancellationTokenSource? waveformLoad, scrubCancellation;
    private TimelineScrub? scrub;
    private TimelineDrag? drag;
    private TimelineSnapPoints snapPoints = new([], 0, []);
    private TimelineCue[] committedTimeline = [];
    private Dictionary<int, Cue> initialCues = [];
    private HashSet<int> editedIds = [];
    private string? timelineDirectory;

    private void BeginTimelineLoad(string directory)
    {
        scrubCancellation?.Cancel();
        waveformLoad?.Cancel();
        snapPoints = new([], 0, []);
        Waveform = null;
        WaveformStatus = WaveformStatus.Unloaded;
        WaveformStatusText = AppText.Get("NoWaveformLoaded");
        if (StringComparer.OrdinalIgnoreCase.Equals(timelineDirectory, directory)) return;
        timelineDirectory = directory;
        TimelineStartMs = 0;
        TimelineSpanMs = 15_000;
        committedTimeline = [];
        TimelineCues = Array.Empty<TimelineCue>();
    }

    private async Task LoadWaveformAsync(ProjectPaths paths, Project project)
    {
        if (settings!.IsClosing) return;
        using var source = waveformLoad = new();
        WaveformStatus = WaveformStatus.Generating;
        WaveformStatusText = AppText.Get("GeneratingWaveform");
        var cache = new WaveformCache(new(settings.Current), new ProcessRunner());
        try
        {
            var data = await Task.Run(() => cache.LoadAsync(paths, project, source.Token), source.Token);
            if (source.IsCancellationRequested) return;
            Waveform = data;
            WaveformStatusText = AppText.Get("WaveformReady");
            WaveformStatus = WaveformStatus.Ready;
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (source.IsCancellationRequested) return;
            if (ex is AudioTrackUnavailableException) { ClearTimelineAudio(ex.Message); return; }
            Waveform = null;
            WaveformStatusText = Safe(ex);
            WaveformStatus = WaveformStatus.Unavailable;
        }
        finally { if (waveformLoad == source) waveformLoad = null; }
    }

    private void ClearTimelineAudio(string message)
    {
        CancelBoundaryDrag();
        snapPoints = new([], 0, []);
        Speech = [];
        Density = [];
        Waveform = null;
        WaveformStatusText = message;
        WaveformStatus = WaveformStatus.Unavailable;
    }

    private void PublishTimeline()
    {
        var selected = buffer.Selection.ToHashSet();
        var snapshot = new TimelineCue[buffer.Cues.Length];
        for (int i = 0; i < snapshot.Length; i++)
        {
            var c = buffer.Cues[i];
            var row = rows[c.Id];
            bool edited = row.IsEdited || editedIds.Contains(c.Id) || !initialCues.TryGetValue(c.Id, out var original) || c != original;
            snapshot[i] = new(c.Id, row.Index, c.StartMs, c.EndMs, selected.Contains(c.Id),
                SelectedCue?.Id == c.Id, row.HasIssue, edited);
        }
        committedTimeline = snapshot;
        TimelineCues = Array.AsReadOnly(snapshot);
    }

    public void SelectCue(int id, bool add)
    {
        if (loading || !rows.TryGetValue(id, out var row)) return;
        if (!Cues.Contains(row))
        {
            // 显式点中全片轴上的隐藏行时，使表格能同步到这一行。
            if (!EditorBuffer.Visible(buffer.Cues.First(c => c.Id == id), SearchText, false, false, false)) SearchText = "";
            if (ShowIssuesOnly && !row.HasIssue) ShowIssuesOnly = false;
        }
        SetSelection(add ? SelectedRows.Where(r => r.Id != id).Prepend(row).ToArray() : new[] { row });
    }

    public bool BeginBoundaryDrag(int id, TimelineEdge edge)
    {
        CancelBoundaryDrag();
        scrubCancellation?.Cancel();
        var media = document?.Project.Media ?? new MediaInfo { DurationMs = DurationMs };
        var gesture = TimelineDrag.Begin(IsEditable, buffer.Cues, id, edge, media, Timing.MinGapFrames, snapPoints, PlayerPositionMs);
        if (gesture == null) return false;
        if (SelectedCue?.Id != id) SelectCue(id, false);
        drag = gesture;
        NotifyEditing();
        CancelSeek();
        if (IsMpvConnected && player is { State.Connected: true } active) _ = ScrubAsync(active);
        return true;
    }

    public TimelinePreview? UpdateBoundaryDrag(long ms, bool snap, bool push, long snapThresholdMs)
    {
        if (drag == null) return null;
        if (!IsEditable) { CancelBoundaryDrag(); return null; }
        var previous = drag.Preview;
        var preview = drag.Update(ms, snap, push, snapThresholdMs);
        PaintPreview(previous, preview);
        scrub?.Move(preview.SeekMs);
        return preview;
    }

    // 只更新行的显示投影。防抖写盘、预览 ASS、撤销都从 buffer 读取已提交字幕。
    private void PaintPreview(TimelinePreview? previous, TimelinePreview? preview)
    {
        if (previous == null && preview == null) return;
        var snapshot = preview == null ? committedTimeline : (TimelineCue[])committedTimeline.Clone();
        rendering = true;
        try
        {
            if (previous?.Cue.Id != preview?.Cue.Id) Apply(previous?.Cue, false);
            if (previous?.Pushed?.Id != preview?.Pushed?.Id) Apply(previous?.Pushed, false);
            Apply(preview?.Cue, true);
            Apply(preview?.Pushed, true);
            EditStartText = SelectedCue?.StartText ?? "";
            EditEndText = SelectedCue?.EndText ?? "";
            OnPropertyChanged(nameof(SelectionRange));
            if (!IsMpvConnected)
            {
                OnPropertyChanged(nameof(PlayerPositionMs));
                OnPropertyChanged(nameof(PlayheadMs));
            }
            TimelineCues = Array.AsReadOnly(snapshot);
        }
        finally { rendering = false; }

        void Apply(CueRange? range, bool overlay)
        {
            if (range == null || !rows.TryGetValue(range.Id, out var row)) return;
            int i = Array.FindIndex(committedTimeline, item => item.Id == range.Id);
            if (i < 0) return;
            var item = committedTimeline[i];
            row.StartMs = overlay ? range.StartMs : item.StartMs;
            row.EndMs = overlay ? range.EndMs : item.EndMs;
            if (overlay) snapshot[i] = item with { StartMs = row.StartMs, EndMs = row.EndMs };
        }
    }

    public void CommitBoundaryDrag()
    {
        if (drag == null) return;
        if (!IsEditable) { CancelBoundaryDrag(); return; }
        var changes = drag.Changes(buffer.Cues, Timing, Chinese);
        var previous = drag.Preview;
        drag = null;
        scrub?.Finish();
        if (changes != null) Change(changes, buffer.Selection);
        else PaintPreview(previous, null);
    }

    public void CancelBoundaryDrag()
    {
        if (drag == null) return;
        var previous = drag.Preview;
        drag = null;
        scrubCancellation?.Cancel();
        PaintPreview(previous, null);
    }

    private async Task ScrubAsync(IPreviewPlayer active)
    {
        using var source = scrubCancellation = new();
        var moves = scrub = new();
        try
        {
            await playerGate.WaitAsync(source.Token);
            try { if (player == active) await moves.RunAsync(active, source.Token); }
            finally { playerGate.Release(); }
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (Exception ex) { if (player == active && active.State.Connected) ErrorText = Safe(ex); }
        finally
        {
            if (scrub == moves) { scrub = null; scrubCancellation = null; }
        }
    }

    internal void InitializeDemoTimeline(WaveformData waveform)
    {
        var cues = Cues.Select(r => new Cue { Id = r.Id, StartMs = r.StartMs, EndMs = r.EndMs,
            Source = r.Source, Translation = r.Translation }).ToArray();
        buffer = new(cues);
        foreach (var row in Cues) rows.Add(row.Id, row);
        initialCues = cues.ToDictionary(c => c.Id);
        buffer.Select(new[] { SelectedCue!.Id });
        snapPoints = new([], 0, Speech.Select(r => new SpeechInterval(r.StartMs, r.EndMs)));
        TimelineStartMs = SelectedCue.StartMs - TimelineSpanMs / 2;
        Waveform = waveform;
        WaveformStatusText = AppText.Get("SampleWaveform");
        WaveformStatus = WaveformStatus.Ready;
        PublishTimeline();
    }

    private void RenderDemoTimeline()
    {
        rendering = true;
        try
        {
            foreach (var c in buffer.Cues)
            {
                rows[c.Id].StartMs = c.StartMs;
                rows[c.Id].EndMs = c.EndMs;
            }
            SelectedCue = buffer.Selection.Length == 0 ? null : rows[buffer.Selection[0]];
            EditStartText = SelectedCue?.StartText ?? "";
            EditEndText = SelectedCue?.EndText ?? "";
            PublishTimeline();
            OnPropertyChanged(nameof(SelectedRows));
            OnPropertyChanged(nameof(SelectionRange));
            OnPropertyChanged(nameof(HasMultipleSelection));
            OnPropertyChanged(nameof(SelectionTitle));
        }
        finally { rendering = false; }
        CommandsChanged();
    }
}
