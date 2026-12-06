using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Video2Subtitle.Core.Editing;
using Video2Subtitle.Core.Players;

namespace Video2Subtitle.App.ViewModels;

public sealed partial class EditorViewModel
{
    private MpvController? player;
    private PreviewSubtitles? preview;
    private readonly SemaphoreSlim playerGate = new(1);
    private CancellationTokenSource? starting, seekDelay;
    private bool followingPlayer;
    private long lastEdit;
    // 时间框尚未失焦提交时，页面也可以转发用户键入，不改变时间值。
    public void NotifyEditing() => lastEdit = Stopwatch.GetTimestamp();
    private int? lastPlayerSelection;
    public bool HasPlayer => starting != null || player != null;
    [ObservableProperty] public partial bool FollowPlayback { get; set; } = true;
    private long observedPosition;
    public long PlayerPositionMs => IsMpvConnected && player != null ? observedPosition : SelectedCue?.StartMs ?? -1;
    [ObservableProperty] public partial bool IsPlayerPaused { get; set; } = true;

    private bool CanPreview() => DemoSelected || settings != null && !loading && session?.IsOpening != true &&
        settings.IsClosing == false && document != null && SelectedCue != null && starting == null;

    [RelayCommand(CanExecute = nameof(CanPreview))]
    private Task PreviewInMpvAsync() => WithPlayerAsync((p, ct) => p.SeekAsync(SelectedCue!.StartMs, ct), false);

    [RelayCommand(CanExecute = nameof(CanPreview))]
    private Task PlaySelectedAsync()
    {
        if (SelectedCue is not { } cue) return Task.CompletedTask;
        long start = cue.StartMs, end = cue.EndMs;
        return WithPlayerAsync((p, ct) => p.PlayAsync(start, end, ct), true);
    }

    private async Task WithPlayerAsync(Func<MpvController, CancellationToken, Task> action, bool actOnLaunch)
    {
        if (settings == null || !CanPreview()) return;
        CancelSeek();
        await playerGate.WaitAsync();
        using var source = new CancellationTokenSource();
        starting = source;
        try
        {
            if (document == null || SelectedCue == null || session!.IsOpening || settings!.IsClosing) return;
            PlayerCommandsChanged();
            bool launched = player == null;
            if (player == null)
            {
                var opened = player = new(settings.Current);
                var progress = new Progress<PlayerState>(s => PlayerChanged(opened, s));
                opened.Changed += ((IProgress<PlayerState>)progress).Report;
                var errors = new Progress<string>(message =>
                {
                    if (player == opened && opened.State.Connected)
                        MpvStatusText = ErrorText = Video2Subtitle.Core.Workspace.SettingsChecks.Redact(message, settings.Current);
                });
                opened.Failed += ((IProgress<string>)errors).Report;
                preview = new(session.Paths!, ct => opened.State.Connected ? opened.ReloadAsync(ct) : Task.CompletedTask);
                preview.Failed += ex => { if (player == opened && opened.State.Connected) ErrorText = Safe(ex); };
                RefreshPreview();
                await preview.FlushAsync(source.Token);
                MpvStatusText = "正在连接 mpv";
                string video = document.Project.VideoPath, subtitles = preview.Path;
                long start = SelectedCue.StartMs;
                await Task.Run(() => opened.StartAsync(video, subtitles, start, source.Token), source.Token);
                PlayerChanged(opened, opened.State);
            }
            if (SelectedCue != null && (!launched || actOnLaunch)) await action(player, source.Token);
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (Exception ex)
        {
            bool closed = IsMpvConnected && player?.State.Connected == false;
            await ReleasePlayerAsync();
            MpvStatusText = closed ? "mpv 已关闭" : Safe(ex);
        }
        finally { starting = null; playerGate.Release(); PlayerCommandsChanged(); }
    }

    private void PlayerChanged(MpvController sender, PlayerState value)
    {
        if (player != sender) return;
        if (!value.Connected)
        {
            if (IsMpvConnected) _ = ClosePlayerAsync();
            return;
        }
        bool connectedNow = !IsMpvConnected;
        IsMpvConnected = true;
        observedPosition = value.PositionMs;
        IsPlayerPaused = value.Paused;
        MpvStatusText = $"mpv 已连接 · {Timecode.Format(value.PositionMs)[..^3]}";
        var cue = PlaybackEditing.Follow(buffer.Cues, value, FollowPlayback && seekDelay == null && starting == null,
            lastEdit == 0 ? TimeSpan.MaxValue : Stopwatch.GetElapsedTime(lastEdit));
        if (cue != null && cue.Id != SelectedCue?.Id && rows.TryGetValue(cue.Id, out var row) && Cues.Contains(row))
        {
            followingPlayer = true;
            try { SetSelection(new[] { row }); }
            finally { followingPlayer = false; }
        }
        OnPropertyChanged(nameof(PlayheadMs));
        OnPropertyChanged(nameof(PlayerPositionMs));
        if (connectedNow) PlayerCommandsChanged();
    }

    private void RefreshPreview()
    {
        if (preview == null || document == null) return;
        preview.Update(document.Project, settings!.Current, projectPage!.PreviewOptions(), buffer.Cues);
    }

    private void SelectionForPlayer()
    {
        int? id = SelectedCue?.Id;
        if (lastPlayerSelection == id) return;
        lastPlayerSelection = id;
        if (!followingPlayer && (IsMpvConnected || starting != null) && SelectedCue != null) ScheduleSeek(SelectedCue.StartMs);
    }

    private void CancelSeek() { seekDelay?.Cancel(); seekDelay = null; }
    private async void ScheduleSeek(long ms)
    {
        CancelSeek();
        if (player is not { } active) return;
        using var delay = seekDelay = new();
        try
        {
            await Task.Delay(100, delay.Token);
            await playerGate.WaitAsync(delay.Token);
            try { if (active == player) await active.SeekAsync(ms, delay.Token); }
            finally { playerGate.Release(); }
        }
        catch (OperationCanceledException) when (delay.IsCancellationRequested) { }
        catch (Exception ex) { if (player == active && active.State.Connected) ErrorText = Safe(ex); }
        finally { if (seekDelay == delay) seekDelay = null; }
    }

    private bool CanControlPlayer() => IsMpvConnected && player != null;
    private bool CanSetPlayerTime() => CanControlPlayer() && CanSingle();
    [RelayCommand(CanExecute = nameof(CanControlPlayer))]
    private async Task TogglePauseAsync()
    {
        try { if (player != null) await player.TogglePauseAsync(CancellationToken.None); }
        catch (Exception ex) { if (player?.State.Connected == true) ErrorText = Safe(ex); }
    }
    [RelayCommand(CanExecute = nameof(CanSetPlayerTime))] private void SetStartFromPlayer() => SetPlayerTime(true);
    [RelayCommand(CanExecute = nameof(CanSetPlayerTime))] private void SetEndFromPlayer() => SetPlayerTime(false);

    private void SetPlayerTime(bool start)
    {
        if (!CanSetPlayerTime()) return;
        var c = buffer.Cues.Single(c => c.Id == SelectedCue!.Id);
        try
        {
            var next = PlaybackEditing.SetBoundary(c, PlayerPositionMs, start, DurationMs);
            Change(CueEditing.Replace(buffer.Cues, CueEditing.Assess(next, Timing, Chinese)), buffer.Selection);
        }
        catch (ArgumentException ex) { TimingError = ex.Message; }
    }

    private void PlayerCommandsChanged()
    {
        PreviewInMpvCommand.NotifyCanExecuteChanged();
        PlaySelectedCommand.NotifyCanExecuteChanged();
        TogglePauseCommand.NotifyCanExecuteChanged();
        SetStartFromPlayerCommand.NotifyCanExecuteChanged();
        SetEndFromPlayerCommand.NotifyCanExecuteChanged();
    }

    internal async Task ClosePlayerAsync()
    {
        starting?.Cancel();
        await playerGate.WaitAsync();
        try { await ReleasePlayerAsync(); }
        finally { playerGate.Release(); PlayerCommandsChanged(); }
    }

    private async Task ReleasePlayerAsync()
    {
        CancelSeek();
        var active = player;
        var subs = preview;
        player = null;
        preview = null;
        IsMpvConnected = false;
        IsPlayerPaused = true;
        OnPropertyChanged(nameof(PlayerPositionMs));
        OnPropertyChanged(nameof(PlayheadMs));
        if (active != null)
        {
            await active.DisposeAsync();
            MpvStatusText = "mpv 已关闭";
        }
        if (subs != null) await subs.CloseAsync();
    }
}
