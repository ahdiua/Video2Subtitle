using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Video2Subtitle.Core.Editing;
using Video2Subtitle.Core.Players;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.App.ViewModels;

public sealed partial class EditorViewModel
{
    private IPreviewPlayer? player;
    internal MpvController? OwnedExternalPlayer { get; private set; }
    private nint videoHost;
    private LibMpvInfo? library;
    private (PlayerMode Mode, string? Dll, string? Exe)? configuration;
    private bool choosingMode, releasingPlayer;
    private int modeGeneration;
    private string modeMessage = "";
    private string? playerFailure;
    private PreviewSubtitles? preview;
    private readonly SemaphoreSlim playerGate = new(1);
    private CancellationTokenSource? starting, seekDelay;
    private bool followingPlayer;
    private long lastEdit;
    // 时间框尚未失焦提交时，页面也可以转发用户键入，不改变时间值。
    public void NotifyEditing() => lastEdit = Stopwatch.GetTimestamp();
    private int? lastPlayerSelection;
    public bool HasPlayer => starting != null || player != null || releasingPlayer;
    [ObservableProperty] public partial bool FollowPlayback { get; set; } = true;
    private int playerAudioIndex;
    private long observedPosition;
    public long PlayerPositionMs => IsMpvConnected && player != null ? observedPosition : SelectedCue?.StartMs ?? -1;
    [ObservableProperty] public partial bool IsPlayerPaused { get; set; } = true;

    [ObservableProperty] public partial bool IsEmbeddedPlayer { get; set; } = true;
    [ObservableProperty] public partial bool IsMuted { get; set; }
    public bool IsVideoLoaded => IsMpvConnected;
    public double VideoAspectRatio => document?.Project.Media is { Width: > 0, Height: > 0 } media
        ? (double)media.Width / media.Height : 16d / 9;

    private void SetPlayerStatus(string message) => PlayerStatusText =
        modeMessage.Length == 0 ? message : (modeMessage + " " + message).TrimEnd();

    private async void UpdatePlayerMode()
    {
        if (settings == null) return;
        var s = settings.Current;
        var next = (s.PlayerMode, s.LibMpvPath, s.MpvPath);
        if (configuration == next) return;
        configuration = next;
        int generation = ++modeGeneration;
        choosingMode = true;
        SetPlayerStatus(AppText.Get("CheckingPlayer"));
        try
        {
            await ClosePlayerAsync();
            var info = s.PlayerMode == PlayerMode.Embedded ? await Task.Run(() => LibMpv.Probe(s)) : null;
            if (generation != modeGeneration) return;
            var mode = PreviewMode.Select(s.PlayerMode, info);
            library = info;
            modeMessage = mode.Message;
            IsEmbeddedPlayer = mode.Mode == PlayerMode.Embedded;
            SetPlayerStatus(IsEmbeddedPlayer ? AppText.Get("WaitingToLoadVideo") : modeMessage.Length == 0 ? AppText.Get("MpvIsNotRunning") : "");
        }
        catch (Exception ex) { if (generation == modeGeneration) SetPlayerStatus(Safe(ex)); }
        finally
        {
            if (generation == modeGeneration)
            {
                choosingMode = false;
                PlayerCommandsChanged();
                AutoLoadVideo();
            }
        }
    }

    internal void SetVideoHost(nint handle)
    {
        if (videoHost == handle) return;
        videoHost = handle;
        PlayerCommandsChanged();
        if (handle != 0) AutoLoadVideo();
        else if (IsEmbeddedPlayer && player is { } active)
        {
            CancelBoundaryDrag();
            _ = PauseHiddenAsync(active);
        }
    }

    private async Task PauseHiddenAsync(IPreviewPlayer active)
    {
        await playerGate.WaitAsync();
        try { if (player == active && active.State.Connected) await active.PauseAsync(CancellationToken.None); }
        catch (Exception ex) { if (player == active) SetPlayerStatus(Safe(ex)); }
        finally { playerGate.Release(); }
    }

    private async Task SyncPlayerAudioAsync(IPreviewPlayer active)
    {
        await playerGate.WaitAsync();
        try
        {
            if (active != player || session?.Project is not { } project || document?.Project.Id != project.Id ||
                playerAudioIndex == project.Options.AudioIndex) return;
            int index = project.Options.AudioIndex;
            await active.SetAudioTrackAsync(index, CancellationToken.None);
            playerAudioIndex = index;
        }
        catch (Exception ex) { if (active == player) ErrorText = Safe(ex); }
        finally { playerGate.Release(); }
    }

    private void AutoLoadVideo()
    {
        if (IsEmbeddedPlayer && !HasPlayer && CanOpenPlayer()) _ = WithPlayerAsync(null, false);
    }

    private bool CanOpenPlayer() => settings != null && !choosingMode && !releasingPlayer && !loading && session?.IsOpening == false &&
        settings.IsClosing == false && document != null && loadedStore == session.Store &&
        (!IsEmbeddedPlayer || videoHost != 0) && starting == null;
    private bool CanPreview() => DemoSelected || CanOpenPlayer() && SelectedCue != null;

    [RelayCommand(CanExecute = nameof(CanPreview))]
    private Task PreviewInMpvAsync() => WithPlayerAsync((p, ct) => p.SeekAsync(SelectedCue!.StartMs, ct), false);

    [RelayCommand(CanExecute = nameof(CanPreview))]
    private Task PlaySelectedAsync()
    {
        if (SelectedCue is not { } cue) return Task.CompletedTask;
        long start = cue.StartMs, end = cue.EndMs;
        return WithPlayerAsync((p, ct) => p.PlayAsync(start, end, ct), true);
    }

    private async Task WithPlayerAsync(Func<IPreviewPlayer, CancellationToken, Task>? action, bool actOnLaunch)
    {
        if (!CanOpenPlayer()) return;
        var requestedDocument = document;
        CancelSeek();
        await playerGate.WaitAsync();
        using var source = new CancellationTokenSource();
        if (!CanOpenPlayer() || !ReferenceEquals(requestedDocument, document)) { playerGate.Release(); return; }
        starting = source;
        try
        {
            if (document == null || settings == null || session == null) return;
            string video = document.Project.VideoPath;
            if (!File.Exists(video))
            {
                SetPlayerStatus(AppText.Format("VideoFileNotFound", Path.GetFileName(video)));
                return;
            }
            PlayerCommandsChanged();
            bool launched = player == null;
            if (player == null)
            {
                playerFailure = null;
                int audioIndex = playerAudioIndex = session.Project?.Options.AudioIndex ?? document.Project.Options.AudioIndex;
                var opened = player = IsEmbeddedPlayer
                    ? new EmbeddedMpvPlayer(library!.Path!, videoHost)
                    : new MpvController(settings.Current);
                if (opened is MpvController external) OwnedExternalPlayer = external;
                var progress = new Progress<PlayerState>(s => PlayerChanged(opened, s));
                opened.Changed += ((IProgress<PlayerState>)progress).Report;
                var errors = new Progress<string>(message =>
                {
                    if (player != opened) return;
                    playerFailure = Video2Subtitle.Core.Workspace.SettingsChecks.Redact(message, settings.Current);
                    SetPlayerStatus(ErrorText = playerFailure);
                });
                opened.Failed += ((IProgress<string>)errors).Report;
                bool updatedDuringLoad = false;
                preview = new(session.Paths!, ct =>
                {
                    if (opened.State.Connected) return opened.ReloadAsync(ct);
                    updatedDuringLoad = true;
                    return Task.CompletedTask;
                });
                preview.Failed += ex => { if (player == opened && opened.State.Connected) ErrorText = Safe(ex); };
                RefreshPreview();
                await preview.FlushAsync(source.Token);
                updatedDuringLoad = false;
                SetPlayerStatus(IsEmbeddedPlayer ? AppText.Get("LoadingVideo") : AppText.Get("ConnectingToMpv"));
                string subtitles = preview.Path;
                long start = SelectedCue?.StartMs ?? 0;
                await Task.Run(() => opened.StartAsync(video, subtitles, start, audioIndex, source.Token), source.Token);
                if (updatedDuringLoad) await opened.ReloadAsync(source.Token);
                PlayerChanged(opened, opened.State);
            }
            if (action != null && SelectedCue != null && (!launched || actOnLaunch) && (!IsEmbeddedPlayer || videoHost != 0))
                await action(player, source.Token);
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (EmbeddedPlayerUnavailableException ex)
        {
            await ReleasePlayerAsync();
            var fallback = PreviewMode.Select(PlayerMode.Embedded, new(library?.Path, null, Safe(ex)));
            modeMessage = fallback.Message;
            IsEmbeddedPlayer = false;
            SetPlayerStatus("");
        }
        catch (Exception ex)
        {
            string reason = playerFailure ?? Safe(ex);
            SetPlayerStatus(reason);
            await ReleasePlayerAsync(ex is TimeoutException ? TimeSpan.Zero : null);
            SetPlayerStatus(reason);
        }
        finally { starting = null; playerGate.Release(); PlayerCommandsChanged(); }
    }

    private void PlayerChanged(IPreviewPlayer sender, PlayerState value)
    {
        if (player != sender) return;
        if (!value.Connected)
        {
            if (IsMpvConnected) _ = ClosePlayerAsync(sender);
            return;
        }
        playerFailure = null;
        bool connectedNow = !IsMpvConnected;
        IsMpvConnected = true;
        observedPosition = value.PositionMs;
        IsPlayerPaused = value.Paused;
        IsMuted = value.Muted;
        SetPlayerStatus($"{Timecode.Format(value.PositionMs)} / {Timecode.Format(DurationMs)[..^3]}");
        var cue = PlaybackEditing.Follow(buffer.Cues, value, FollowPlayback && drag == null && seekDelay == null && starting == null,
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
        if (!followingPlayer && (IsMpvConnected || starting != null)) ScheduleSeek(SelectedCue?.StartMs);
    }

    private void CancelSeek() { seekDelay?.Cancel(); seekDelay = null; }
    private async void ScheduleSeek(long? ms)
    {
        CancelSeek();
        if (player is not { } active) return;
        using var delay = seekDelay = new();
        try
        {
            await Task.Delay(100, delay.Token);
            await playerGate.WaitAsync(delay.Token);
            try
            {
                if (active != player) return;
                if (ms.HasValue) await active.SeekAsync(ms.Value, delay.Token);
                else await active.CancelIntervalAsync(delay.Token);
            }
            finally { playerGate.Release(); }
        }
        catch (OperationCanceledException) when (delay.IsCancellationRequested) { }
        catch (Exception ex) { if (player == active && active.State.Connected) ErrorText = Safe(ex); }
        finally { if (seekDelay == delay) seekDelay = null; }
    }

    private bool CanControlPlayer() => IsMpvConnected && player != null && (!IsEmbeddedPlayer || videoHost != 0);
    private bool CanSetPlayerTime() => CanControlPlayer() && CanSingle();
    [RelayCommand(CanExecute = nameof(CanControlPlayer))]
    private async Task TogglePauseAsync()
    {
        try { if (player != null) await player.TogglePauseAsync(CancellationToken.None); }
        catch (Exception ex) { if (player?.State.Connected == true) ErrorText = Safe(ex); }
    }
    [RelayCommand(CanExecute = nameof(CanControlPlayer))]
    private async Task ToggleMuteAsync()
    {
        try { if (player != null) await player.ToggleMuteAsync(CancellationToken.None); }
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
        ToggleMuteCommand.NotifyCanExecuteChanged();
        SetStartFromPlayerCommand.NotifyCanExecuteChanged();
        SetEndFromPlayerCommand.NotifyCanExecuteChanged();
    }

    internal Task ClosePlayerAsync() => ClosePlayerAsync(null);

    private async Task ClosePlayerAsync(IPreviewPlayer? expected)
    {
        if (expected != null && player != expected) return;
        CancelBoundaryDrag();
        scrubCancellation?.Cancel();
        CancelSeek();
        starting?.Cancel();
        if (player != null) _ = player.RequestStop();
        await playerGate.WaitAsync();
        try { if (expected == null || player == expected) await ReleasePlayerAsync(); }
        finally { playerGate.Release(); PlayerCommandsChanged(); }
    }

    private async Task ReleasePlayerAsync(TimeSpan? limit = null)
    {
        CancelSeek();
        var active = player;
        var subs = preview;
        releasingPlayer = true;
        player = null;
        preview = null;
        IsMpvConnected = false;
        IsPlayerPaused = true;
        IsMuted = false;
        OnPropertyChanged(nameof(PlayerPositionMs));
        OnPropertyChanged(nameof(PlayheadMs));
        try
        {
            var exit = CloseSessionAsync(active, subs);
            if (active is EmbeddedMpvPlayer embedded &&
                !await App.Window.Surface.ReleasePlayerAsync(embedded.WindowId, exit, limit ?? VideoSurfaceLifetime.ShutdownTimeout))
            {
                SetPlayerStatus(AppText.Get("ThePreviousVideoIsStillClosing"));
                return;
            }
            await exit;
            if (active != null) SetPlayerStatus(playerFailure ?? AppText.Get("MpvClosed"));
        }
        finally
        {
            if (active is MpvController external && OwnedExternalPlayer == external) OwnedExternalPlayer = null;
            releasingPlayer = false;
        }
    }

    private static async Task CloseSessionAsync(IPreviewPlayer? active, PreviewSubtitles? subs)
    {
        try { if (active != null) await active.DisposeAsync(); }
        finally { if (subs != null) await subs.CloseAsync(); }
    }
}
