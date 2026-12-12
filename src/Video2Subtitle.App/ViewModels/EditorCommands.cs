using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Video2Subtitle.App.Controls;
using Video2Subtitle.App.Services;
using Video2Subtitle.Core.Editing;
using Video2Subtitle.Core.Export;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Workspace;

namespace Video2Subtitle.App.ViewModels;

public sealed partial class EditorViewModel
{
    private readonly WorkspaceSettings? settings;
    private readonly ProjectSession? session;
    private readonly PipelineHost? host;
    private readonly ProjectViewModel? projectPage;
    private EditorBuffer buffer = new([]);
    private readonly Dictionary<int, CueRowViewModel> rows = [];
    private EditorDocument? document;
    private EditorStore? editorStore;
    private ProjectStore? loadedStore, loadingStore;
    private (ProjectStore Store, string Text)? pendingSearch;
    private EditorAutosave? autosave;
    private string fileHash = "";
    private bool loading, exporting, rendering, editingTime;
    private string? loadingId;
    private int loadVersion;
    private int? keepVisible;
    private HashSet<int> translating = [];
    private CancellationTokenSource? localRetranslation;
    public EditorViewModel()
    {
        // 异步命令拿到 Task 后才更新 IsRunning，此时 IsRetranslating 可能已经置为 true。
        GenerateAnnotationCommand.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(GenerateAnnotationCommand.IsRunning)) CommandsChanged();
        };
    }

    internal EditorViewModel(WorkspaceSettings settings, ProjectSession session, PipelineHost host, ProjectViewModel projectPage) : this()
    {
        (this.settings, this.session, this.host, this.projectPage) = (settings, session, host, projectPage);
        session.Changed += SessionChanged;
        session.OpeningChanged += CommandsChanged;
        session.OpeningChanged += AutoLoadVideo;
        host.RunningChanged += RunningChanged;
        settings.ClosingChanged += closing =>
        {
            CommandsChanged();
            if (closing) waveformLoad?.Cancel();
            else if (!loading && WaveformStatus is WaveformStatus.Unloaded or WaveformStatus.Generating &&
                document != null && session.Paths != null)
                _ = LoadWaveformAsync(session.Paths, document.Project);
        };
        settings.Changed += Render;
        settings.Changed += RefreshPreview;
        settings.Changed += UpdatePlayerMode;
        UpdatePlayerMode();
        projectPage.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(projectPage.LayoutIndex) or nameof(projectPage.StyleIndex) or nameof(projectPage.ExportAss) or nameof(projectPage.ExportSrt) or nameof(projectPage.HideAnnotations))
            {
                if (e.PropertyName == nameof(projectPage.LayoutIndex)) RefreshReviewLayout();
                ExportCommand.NotifyCanExecuteChanged();
                RefreshPreview();
            }
        };
        SessionChanged();
    }

    public bool HasCues => document == null ? Cues.Count > 0 : buffer.Cues.Length > 0;
    internal PageNavigation? Navigation { get; set; }
    [RelayCommand] private void GoToProject() => Navigation?.Project();

    internal void SearchForSource(string text)
    {
        if (session?.Store is { } target && target != loadedStore) pendingSearch = (target, text);
        ShowIssuesOnly = false;
        SearchText = text;
    }
    public string EmptyText => HasCues ? "" : buffer.CanUndo ? AppText.Get("AllCuesWereDeletedUseUndoToRestore") :
        session?.Project == null ? AppText.Get("OpenAVideoOnTheProjectPageFirst") : AppText.Get("RunSegmentationOnTheProjectPageFirst");
    public bool HasPendingSave => autosave?.Pending == true;
    public bool IsEditable => !GenerateAnnotationCommand.IsRunning && CanChange;
    private bool CanChange => !loading && !exporting && !IsRetranslating && host?.Active == null && settings?.IsClosing != true &&
        session?.IsOpening != true && ConflictText.Length == 0 && (document != null || settings == null);
    public string ReadOnlyText => IsEditable ? "" : ConflictText.Length > 0 ? ConflictText : loading ? AppText.Get("LoadingSubtitles") :
        GenerateAnnotationCommand.IsRunning ? AppText.Get("GeneratingNoteReadOnly") :
        IsRetranslating ? AppText.Get("RetranslatingCuesReadOnly") :
        host?.Active != null ? AppText.Get("ProcessingTheProjectSubtitlesAreTemporarilyReadOnly") :
        session?.Project == null ? AppText.Get("OpenAProjectFirst") : AppText.Get("SubtitlesAreTemporarilyReadOnly");
    public bool HasMultipleSelection => buffer.Selection.Length > 1;
    public string MergeText => HasMultipleSelection ? AppText.Format("MergeSelected", buffer.Selection.Length) : AppText.Get("MergeWithNext");
    public string RetranslateText => HasMultipleSelection ? AppText.Format("RetranslateSelected", buffer.Selection.Length) : AppText.Get("Retranslate");
    public IReadOnlyList<CueRowViewModel> SelectedRows =>
        buffer.Selection.Where(rows.ContainsKey).Select(id => rows[id]).ToArray();
    [ObservableProperty] public partial string EditStartText { get; set; } = "";
    [ObservableProperty] public partial string EditEndText { get; set; } = "";
    [ObservableProperty] public partial string TimingError { get; set; } = "";
    [ObservableProperty] public partial string ConflictText { get; set; } = "";
    [ObservableProperty] public partial string ErrorText { get; set; } = "";
    [ObservableProperty] public partial string StatusText { get; set; } = "";
    [ObservableProperty] public partial string RetranslateHint { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ReadOnlyText), nameof(IsEditable))]
    public partial bool IsRetranslating { get; set; }
    [ObservableProperty] public partial int DensityFrameMs { get; set; } = 32;

    private SegmentationOptions Timing => document?.Project.Options.Preset == Preset.Lecture ? settings!.Current.Lecture : settings?.Current.Anime ?? new();
    private bool Chinese => document == null || EditorBuffer.Chinese(document.Project.Options.TargetLanguage);
    private SubtitleLayout ReviewLayout => projectPage?.PreviewOptions().Layout ?? document?.Project.Options.Layout
        ?? settings?.Current.Layout ?? SubtitleLayout.TranslationAbove;

    private void SessionChanged()
    {
        if (session?.Project is not { } p)
        {
            if (HasPlayer) _ = ClosePlayerAsync();
            return;
        }
        if (player is { } active && document?.Project.Id == p.Id)
            _ = SyncPlayerAudioAsync(active);
        if (p.Id == loadingId && session.Store == loadingStore) return;
        if (p.Id == document?.Project.Id && session.Store == loadedStore && document.Project.VideoPath == p.VideoPath)
        {
            var previous = document.Project;
            if (previous.Options.AudioIndex == p.Options.AudioIndex && previous.Media.AudioOffsetMs == p.Media.AudioOffsetMs &&
                previous.Stages.GetValueOrDefault(StageName.Extract) == p.Stages.GetValueOrDefault(StageName.Extract)) return;
            waveformLoad?.Cancel();
            ClearTimelineAudio(AppText.Get("TheAudioTrackOrExtractionStatusHasChanged"));
            if (IsEditable && !HasPendingSave) _ = LoadAsync(preserveHistory: true);
            return;
        }
        _ = LoadAsync();
    }

    private void RunningChanged(bool running)
    {
        CommandsChanged();
        if (!running && !exporting && !IsRetranslating && !HasPendingSave && ConflictText.Length == 0) _ = LoadAsync();
    }

    private async Task LoadAsync(bool preserveHistory = false, bool reopenVideo = false)
    {
        if (session?.Project is not { } p) return;
        int version = ++loadVersion;
        loadingId = p.Id;
        var store = loadingStore = session.Store!;
        loading = true;
        CommandsChanged();
        BeginTimelineLoad(store.GetPaths(p).DirectoryPath);
        var service = new EditorStore(store, () => settings!.Current);
        try
        {
            if (IsEmbeddedPlayer && HasPlayer && (reopenVideo || document?.Project.VideoPath != p.VideoPath || !File.Exists(p.VideoPath)))
                await ClosePlayerAsync();
            var (data, points) = await Task.Run(async () =>
            {
                var loaded = await service.LoadAsync(p, CancellationToken.None);
                return (loaded, new TimelineSnapPoints(loaded.Tokens, loaded.Project.Media.AudioOffsetMs, loaded.Overview.VadSpeech));
            });
            if (loadVersion != version || session.Project?.Id != p.Id) return;
            bool same = document?.Project.Id == p.Id;
            bool resetSelection = ConflictText.Length != 0;
            var selection = same && !resetSelection ? buffer.Selection : [];
            document = data;
            editorStore = service;
            loadedStore = store;
            fileHash = data.FileHash;
            if (same && preserveHistory) buffer.Edit(data.Cues, selection);
            else buffer = new(data.Cues);
            var existing = data.Cues.Select(c => c.Id).ToHashSet();
            buffer.Select(selection.Where(existing.Contains));
            if (!resetSelection && buffer.Selection.Length == 0 && data.Cues.Length > 0) buffer.Select(new[] { data.Cues[0].Id });
            autosave = new(WriteSnapshotAsync);
            autosave.Failed += SaveFailed;
            var overview = data.Overview;
            DurationMs = data.Project.Media.DurationMs;
            Density = overview.Density;
            DensityFrameMs = overview.DensityFrameMs;
            Speech = overview.Speech.Select(r => new TimeRangeMs(r.StartMs, r.EndMs)).ToArray();
            snapPoints = points;
            initialCues = data.Cues.ToDictionary(c => c.Id);
            editedIds = data.Project.EditorChangedIds.ToHashSet();
            _ = LoadWaveformAsync(store.GetPaths(p), data.Project);
            ConflictText = ErrorText = TimingError = "";
            if (!preserveHistory) SavedText = "";
            if (!same) StatusText = SearchText = RetranslateHint = "";
            if (pendingSearch is { } search)
            {
                if (search.Store == store) SearchForSource(search.Text);
                pendingSearch = null;
            }
            keepVisible = null;
            Render();
            RefreshPreview();
        }
        catch (Exception ex)
        {
            if (version != loadVersion) return;
            if (document?.Project.Id != p.Id || loadedStore != store)
            {
                document = null;
                buffer = new([]);
                foreach (var row in rows.Values) row.PropertyChanged -= RowChanged;
                rows.Clear();
                Cues.Clear();
                SelectedCue = null;
                PublishTimeline();
            }
            WaveformStatusText = AppText.Get("CouldnTLoadTheWaveformForThisProject");
            WaveformStatus = WaveformStatus.Unavailable;
            ErrorText = Safe(ex);
        }
        finally
        {
            if (version == loadVersion)
            {
                loading = false;
                loadingId = null;
                loadingStore = null;
                OnPropertyChanged(nameof(VideoAspectRatio));
                CommandsChanged();
                AutoLoadVideo();
            }
        }
    }

    private async Task WriteSnapshotAsync(CancellationToken ct)
    {
        var p = document!.Project;
        var snapshot = buffer.Cues;
        var expected = fileHash;
        var editor = editorStore!;
        fileHash = await Task.Run(() => editor.SaveAsync(p, expected, snapshot, ct), ct);
        SavedText = AppText.Format("AutosavedAt", DateTime.Now);
        ErrorText = "";
        await projectPage!.EditorSavedAsync();
    }

    public async Task FlushAsync(CancellationToken ct)
    {
        try { if (autosave != null) await autosave.FlushAsync(ct); }
        catch (Exception ex) { SaveFailed(ex); throw; }
    }

    private string Safe(Exception ex) => SettingsChecks.Redact(ex.Message, settings!.Current);
    private void SaveFailed(Exception ex)
    {
        ErrorText = Safe(ex);
        if (ex is EditorConflictException) ConflictText = ErrorText;
        SavedText = AppText.Get("UnsavedChanges");
        CommandsChanged();
    }

    private void RowChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (rendering || sender is not CueRowViewModel row || document == null ||
            args.PropertyName is not (nameof(row.Source) or nameof(row.Translation) or nameof(row.StartMs) or nameof(row.EndMs)
                or nameof(row.AnnotationText) or nameof(row.AnnotationRight) or nameof(row.AnnotationStartMs) or nameof(row.AnnotationEndMs))) return;
        if (!IsEditable) { Render(); return; }
        var c = buffer.Cues.First(c => c.Id == row.Id);
        try
        {
            if (args.PropertyName is nameof(row.AnnotationText) or nameof(row.AnnotationRight) or nameof(row.AnnotationStartMs) or nameof(row.AnnotationEndMs))
            {
                // 仅清空可见译注才表示手动删除，空白行的位置和时间不落入撤销历史。
                if (!row.HasAnnotation && (args.PropertyName != nameof(row.AnnotationText) || c.Annotation?.Visible != true))
                {
                    Render();
                    return;
                }
                if (row.AnnotationStartMs is < 0 || row.AnnotationEndMs <= (row.AnnotationStartMs ?? c.StartMs) ||
                    row.AnnotationStartMs >= DurationMs || row.AnnotationEndMs > DurationMs)
                    throw new ArgumentException(AppText.Get("AnnotationTimeInvalid"));
                TimingError = "";
                var note = new SubtitleAnnotation(row.AnnotationText, row.AnnotationRight, row.AnnotationStartMs,
                    row.AnnotationEndMs, c.Annotation?.Concept);
                Change(CueEditing.Replace(buffer.Cues, c with { Annotation = note }), buffer.Selection, (c.Id, args.PropertyName));
                return;
            }
            var changed = args.PropertyName switch
            {
                nameof(row.Translation) => CueEditing.Translation(c, row.Translation),
                nameof(row.Source) => CueEditing.Source(c, row.Source),
                _ => CueEditing.Timing(c, row.StartMs, row.EndMs, DurationMs)
            };
            Change(CueEditing.Replace(buffer.Cues, CueEditing.Assess(changed, Timing, Chinese)), buffer.Selection, (c.Id, args.PropertyName!));
        }
        catch (ArgumentException ex) { Render(); TimingError = ex.Message; }
    }

    private void Change(Cue[] next, int[] selection, (int, string)? field = null)
    {
        // 生成命令返回前需要写入建议，此时界面仍然只读。
        if (!CanChange || !buffer.Edit(next, selection, field)) return;
        if (SelectedCue?.HasIssue == true && selection.Contains(SelectedCue.Id)) keepVisible = SelectedCue.Id;
        Edited();
    }

    private void Edited()
    {
        NotifyEditing();
        if (settings == null) { Render(); return; }
        RefreshPreview();
        StatusText = "";
        SavedText = AppText.Get("WaitingToAutosave");
        autosave!.Changed();
        Render();
    }

    partial void OnSelectedCueChanged(CueRowViewModel? value)
    {
        if (!rendering && rows.Count > 0) SetSelection(value == null ? Array.Empty<CueRowViewModel>() : new[] { value });
        else if (!rendering && settings == null) CommandsChanged();
    }

    public void SetSelection(IReadOnlyList<CueRowViewModel> selection)
    {
        if (rendering || rows.Count == 0) return;
        var ids = selection.Select(c => c.Id).Where(rows.ContainsKey).Distinct().ToArray();
        if (buffer.Selection.SequenceEqual(ids) && SelectedCue?.Id == ids.Cast<int?>().FirstOrDefault()) return;
        buffer.Select(ids);
        keepVisible = null;
        Render();
    }

    partial void OnSearchTextChanged(string value) { keepVisible = null; Render(); }
    partial void OnShowIssuesOnlyChanged(bool value) { keepVisible = null; Render(); }
    private void RefreshReviewLayout() { keepVisible = null; Render(); }

    private void Render()
    {
        if (rendering) return;
        if (drag != null) CancelBoundaryDrag();
        if (document == null)
        {
            if (settings == null && rows.Count > 0) RenderDemoTimeline();
            return;
        }
        rendering = true;
        try
        {
            var visible = new List<CueRowViewModel>();
            var ids = new HashSet<int>();
            int issues = 0;
            var timing = Timing;
            bool chinese = Chinese;
            var layout = ReviewLayout;
            Cue? previous = null;
            foreach (var c in buffer.Cues)
            {
                ids.Add(c.Id);
                if (!rows.TryGetValue(c.Id, out var row))
                {
                    row = new() { Id = c.Id };
                    rows.Add(c.Id, row);
                    row.PropertyChanged += RowChanged;
                }
                row.Index = ids.Count;
                row.Source = c.Source;
                row.Translation = c.Translation ?? "";
                row.AnnotationText = c.Annotation?.Text ?? "";
                row.AnnotationRight = c.Annotation?.Right ?? projectPage?.AnnotationsRight ?? false;
                row.AnnotationStartMs = c.Annotation?.StartMs;
                row.AnnotationEndMs = c.Annotation?.EndMs;
                row.SourceFix = c.SourceFix;
                row.StartMs = c.StartMs;
                row.EndMs = c.EndMs;
                row.IsEdited = c.Flags.HasFlag(CueFlags.Edited);
                row.IsRetranslating = translating.Contains(c.Id);
                if (!ReferenceEquals(row.Assessment.Cue, c) || row.Assessment.PreviousEnd != previous?.EndMs ||
                    row.Assessment.Timing != timing || row.Assessment.Chinese != chinese || row.Assessment.Layout != layout)
                {
                    row.Issue = CueEditing.Issue(CueEditing.Assess(c, timing, chinese), previous, timing, layout);
                    row.Assessment = (c, previous?.EndMs, timing, chinese, layout);
                }
                previous = c;
                if (row.HasIssue) issues++;
                if (EditorBuffer.Visible(c, SearchText, ShowIssuesOnly, row.HasIssue, keepVisible == c.Id)) visible.Add(row);
            }
            foreach (var id in rows.Keys.Where(id => !ids.Contains(id)).ToArray())
            {
                rows[id].PropertyChanged -= RowChanged;
                rows.Remove(id);
            }
            // 保持正在输入的 TextBox 和行对象；仅在筛选或行顺序变化时更新集合。
            if (!Cues.SequenceEqual(visible))
            {
                Cues.Clear();
                foreach (var row in visible) Cues.Add(row);
            }
            var visibleIds = visible.Select(r => r.Id).ToHashSet();
            buffer.Select(buffer.Selection.Where(visibleIds.Contains));
            SelectedCue = buffer.Selection.Length == 0 ? null : rows[buffer.Selection[0]];
            PublishTimeline();
            CountText = EditorBuffer.CountText(visible.Count, ids.Count, ShowIssuesOnly || !string.IsNullOrWhiteSpace(SearchText));
            IssueCountText = AppText.Format("Issues", issues);
            Translated = buffer.Cues.Where(c => !string.IsNullOrWhiteSpace(c.Translation)).Select(c => new TimeRangeMs(c.StartMs, c.EndMs)).ToArray();
            if (!editingTime)
            {
                EditStartText = SelectedCue?.StartText ?? "";
                EditEndText = SelectedCue?.EndText ?? "";
                TimingError = "";
            }
            OnPropertyChanged(nameof(PlayheadMs));
            OnPropertyChanged(nameof(PlayerPositionMs));
            OnPropertyChanged(nameof(SelectionRange));
            OnPropertyChanged(nameof(SelectionTitle));
            OnPropertyChanged(nameof(MergeText));
            OnPropertyChanged(nameof(RetranslateText));
            OnPropertyChanged(nameof(HasMultipleSelection));
            OnPropertyChanged(nameof(SelectedRows));
        }
        finally { rendering = false; }
        SelectionForPlayer();
        CommandsChanged();
    }

    private void CommandsChanged()
    {
        if (drag != null && !IsEditable) CancelBoundaryDrag();
        PlayerCommandsChanged();
        OnPropertyChanged(nameof(IsEditable));
        OnPropertyChanged(nameof(ReadOnlyText));
        OnPropertyChanged(nameof(HasCues));
        OnPropertyChanged(nameof(EmptyText));
        MergeWithNextCommand.NotifyCanExecuteChanged();
        SplitAtCommand.NotifyCanExecuteChanged();
        ApplySourceFixCommand.NotifyCanExecuteChanged();
        DismissSourceFixCommand.NotifyCanExecuteChanged();
        DeleteCommand.NotifyCanExecuteChanged();
        UndoCommand.NotifyCanExecuteChanged();
        RedoCommand.NotifyCanExecuteChanged();
        RetranslateCommand.NotifyCanExecuteChanged();
        GenerateAnnotationCommand.NotifyCanExecuteChanged();
        DeleteAnnotationCommand.NotifyCanExecuteChanged();
        CancelRetranslateCommand.NotifyCanExecuteChanged();
        ExportCommand.NotifyCanExecuteChanged();
        ReloadCommand.NotifyCanExecuteChanged();
        NextIssueCommand.NotifyCanExecuteChanged();
        PreviousIssueCommand.NotifyCanExecuteChanged();
    }

    partial void OnEditStartTextChanged(string value) => EditTime(true);
    partial void OnEditEndTextChanged(string value) => EditTime(false);
    private void EditTime(bool start)
    {
        if (rendering || !CanSingle() || SelectedCue == null) return;
        var c = buffer.Cues.Single(c => c.Id == SelectedCue.Id);
        if (!EditorTime.TryParse(EditStartText, out long startMs) || !EditorTime.TryParse(EditEndText, out long endMs))
        { TimingError = AppText.Get("EnterMmSsFfHhMmSsFf"); return; }
        try
        {
            editingTime = true;
            // 显示只到百分秒。另一端的文字仍是原值的显示形式时，保留原毫秒精度。
            // 按文字比较（时间码格式与界面语言无关）：用户明确输入的值即使解析结果相同也照样采用。
            if (EditStartText == Timecode.Format(c.StartMs) && !start) startMs = c.StartMs;
            if (EditEndText == Timecode.Format(c.EndMs) && start) endMs = c.EndMs;
            var next = CueEditing.Timing(c, startMs, endMs, DurationMs);
            TimingError = "";
            Change(CueEditing.Replace(buffer.Cues, CueEditing.Assess(next, Timing, Chinese)), buffer.Selection, (c.Id, start ? nameof(Cue.StartMs) : nameof(Cue.EndMs)));
        }
        catch (ArgumentException ex) { TimingError = ex.Message; }
        finally { editingTime = false; }
    }

    private bool DemoSelected => settings == null && SelectedCue != null;
    private bool CanSelect() => DemoSelected || IsEditable && buffer.Selection.Length > 0;
    private bool CanSingle() => document != null && IsEditable && buffer.Selection.Length == 1;
    private bool CanMerge() => DemoSelected || CanSelect() && buffer.CanMerge;
    private bool CanSplit(int caret) => CanSingle() && SelectedCue != null && CueEditing.CanSplit(buffer.Cues.Single(c => c.Id == SelectedCue.Id), caret);
    private bool CanFix() => (DemoSelected || CanSingle()) && SelectedCue?.HasSourceFix == true;
    private bool CanUndo() => IsEditable && buffer.CanUndo;
    private bool CanRedo() => IsEditable && buffer.CanRedo;
    private bool CanExport() => DemoSelected || IsEditable && HasCues && document != null && projectPage!.HasExportOptions;
    private bool CanRetranslate() => DemoSelected || CanSelect() && document?.HasBible == true;
    private bool CanReload() => session?.Project != null && !session.IsOpening && settings?.IsClosing != true && !loading &&
        !exporting && host?.Active == null && !IsRetranslating;
    private bool CanCancel() => IsRetranslating && localRetranslation is { IsCancellationRequested: false } && host?.Active != null;

    [RelayCommand(CanExecute = nameof(CanMerge))]
    private void MergeWithNext()
    {
        if (settings == null || !CanMerge()) return;
        var first = buffer.Cues.First(c => buffer.Selection.Contains(c.Id));
        var next = CueEditing.Merge(buffer.Cues, buffer.Selection.ToHashSet());
        Change(AssessSelection(next, [first.Id]), [first.Id]);
    }

    private Cue[] AssessSelection(Cue[] next, int[] ids) => next.Select(c => ids.Contains(c.Id) ? CueEditing.Assess(c, Timing, Chinese) : c).ToArray();

    [RelayCommand(CanExecute = nameof(CanSplit))]
    private void SplitAt(int caret)
    {
        if (!CanSplit(caret)) return;
        int id = SelectedCue!.Id;
        var next = CueEditing.Split(buffer.Cues, id, caret, document!.Tokens, document.Project.Media.AudioOffsetMs);
        Change(AssessSelection(next, [id, next.Max(c => c.Id)]), [id]);
    }

    [RelayCommand(CanExecute = nameof(CanSelect))]
    private void Delete()
    {
        if (settings == null || !CanSelect()) return;
        int index = SelectedCue!.Index - 1;
        var next = CueEditing.Delete(buffer.Cues, buffer.Selection.ToHashSet());
        Change(next, next.Length == 0 ? [] : [next[Math.Min(index, next.Length - 1)].Id]);
    }

    [RelayCommand(CanExecute = nameof(CanFix))]
    private void ApplySourceFix()
    {
        if (!CanFix()) return;
        if (DemoSelected)
        {
            SelectedCue!.Source = SelectedCue.SourceFix!;
            SelectedCue.SourceFix = SelectedCue.Issue = null;
            CommandsChanged();
            return;
        }
        var c = buffer.Cues.Single(c => c.Id == SelectedCue!.Id);
        Change(CueEditing.Replace(buffer.Cues, CueEditing.Assess(CueEditing.ApplySourceFix(c), Timing, Chinese)), [c.Id]);
    }

    [RelayCommand(CanExecute = nameof(CanFix))]
    private void DismissSourceFix()
    {
        if (!CanFix()) return;
        if (DemoSelected)
        {
            SelectedCue!.SourceFix = SelectedCue.Issue = null;
            CommandsChanged();
            return;
        }
        var c = buffer.Cues.Single(c => c.Id == SelectedCue!.Id);
        Change(CueEditing.Replace(buffer.Cues, CueEditing.Assess(CueEditing.DismissSourceFix(c), Timing, Chinese)), [c.Id]);
    }

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private void Undo() { if (CanUndo()) { buffer.Undo(); RestoreSelection(); } }
    [RelayCommand(CanExecute = nameof(CanRedo))]
    private void Redo() { if (CanRedo()) { buffer.Redo(); RestoreSelection(); } }

    private void RestoreSelection()
    {
        var selected = buffer.Selection.ToHashSet();
        rendering = true;
        try
        {
            for (int i = 0; i < buffer.Cues.Length; i++)
            {
                var cue = buffer.Cues[i];
                if (!selected.Contains(cue.Id)) continue;
                if (!EditorBuffer.Visible(cue, SearchText, false, false, false)) SearchText = "";
                if (!ShowIssuesOnly) continue;
                var issue = CueEditing.Issue(CueEditing.Assess(cue, Timing, Chinese), i == 0 ? null : buffer.Cues[i - 1], Timing, ReviewLayout);
                if (issue == null && selected.Count == 1) keepVisible = cue.Id;
                else if (issue == null) ShowIssuesOnly = false;
            }
        }
        finally { rendering = false; }
        Edited();
    }

    private bool HasVisibleIssues() => Cues.Any(r => r.HasIssue);
    [RelayCommand(CanExecute = nameof(HasVisibleIssues))] private void NextIssue() => MoveIssue(1);
    [RelayCommand(CanExecute = nameof(HasVisibleIssues))] private void PreviousIssue() => MoveIssue(-1);
    private void MoveIssue(int step)
    {
        int index = SelectedCue == null ? (step > 0 ? -1 : 0) : Cues.IndexOf(SelectedCue);
        for (int i = 0; i < Cues.Count; i++)
        {
            index = (index + step + Cues.Count) % Cues.Count;
            if (Cues[index].HasIssue) { SelectedCue = Cues[index]; break; }
        }
    }

    [RelayCommand(CanExecute = nameof(CanReload))]
    private async Task ReloadAsync()
    {
        if (!CanReload()) return;
        if (HasPendingSave && ConflictText.Length == 0) { try { await FlushAsync(CancellationToken.None); } catch { return; } }
        await LoadAsync(reopenVideo: true);
    }

    [RelayCommand(CanExecute = nameof(CanSingle))]
    private void DeleteAnnotation()
    {
        if (!CanSingle() || SelectedCue == null) return;
        var cue = buffer.Cues.Single(c => c.Id == SelectedCue.Id);
        if (cue.Annotation is not { Visible: true } note) return;
        Change(CueEditing.Replace(buffer.Cues, cue with { Annotation = new("", Concept: note.Concept) }), buffer.Selection);
    }

    [RelayCommand(CanExecute = nameof(CanSingle), IncludeCancelCommand = true)]
    private async Task GenerateAnnotationAsync(string? focus, CancellationToken ct)
    {
        if (!CanSingle() || settings == null || loadedStore == null || SelectedCue == null) return;
        var reviewed = document!;
        var cue = buffer.Cues.Single(c => c.Id == SelectedCue.Id);
        var options = projectPage!.AnnotationOptions;
        if (options.Annotations == AnnotationMode.Off) options = options with { Annotations = AnnotationMode.Selected };
        ErrorText = StatusText = "";
        IsRetranslating = true;
        CommandsChanged();
        try
        {
            await session!.FlushEditor!(ct);
            if (!ReferenceEquals(document, reviewed) || session.Store != loadedStore) throw new EditorConflictException();
            var suggestion = await host!.SuggestAnnotationAsync(loadedStore, settings.Current, reviewed.Project, buffer.Cues,
                cue.Id, focus, options, ct);
            ct.ThrowIfCancellationRequested();
            if (!ReferenceEquals(document, reviewed) || session.Store != loadedStore || SelectedCue?.Id != cue.Id ||
                !buffer.Cues.Contains(cue)) return;
            if (suggestion == null) { StatusText = AppText.Get("NoAnnotationSuggested"); return; }
            if (cue.Annotation is { } existing)
                suggestion = suggestion with { StartMs = existing.StartMs, EndMs = existing.EndMs, Right = existing.Right };
            IsRetranslating = false;
            Change(CueEditing.Replace(buffer.Cues, cue with { Annotation = suggestion }), buffer.Selection);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ErrorText = Safe(ex); }
        finally { IsRetranslating = false; CommandsChanged(); }
    }

    [RelayCommand(CanExecute = nameof(CanRetranslate))]
    private async Task RetranslateAsync()
    {
        if (settings == null || !CanRetranslate()) return;
        ErrorText = StatusText = "";
        IsRetranslating = true;
        var reviewedDocument = document;
        int[] ids = buffer.Selection;
        translating = ids.ToHashSet();
        Render();
        bool started = false;
        using var cancellation = new CancellationTokenSource();
        try
        {
            await session!.FlushEditor!(CancellationToken.None);
            if (session!.IsOpening || session.Store != loadedStore || !ReferenceEquals(document, reviewedDocument))
                throw new InvalidOperationException(AppText.Get("TheProjectHasChangedSelectTheCuesTo"));
            string? hint = string.IsNullOrWhiteSpace(RetranslateHint) ? null : RetranslateHint.Trim();
            RetranslateHint = "";
            started = true;
            localRetranslation = cancellation;
            var progress = new Progress<PipelineProgress>(p =>
            {
                if (p.Event is PipelineEvent.Started or PipelineEvent.Progress)
                    StatusText = SettingsChecks.Redact(p.Message, settings!.Current);
                projectPage!.EditorProgress(p);
            });
            var result = await host!.RetranslateAsync(session!, settings!.Current, ids, hint, progress, fileHash, cancellation.Token);
            StatusText = AppText.Format("RetranslatedCost", result.Applied, result.Cost);
        }
        catch (OperationCanceledException) { StatusText = AppText.Get("RetranslationCanceled"); }
        catch (EditorConflictException ex) { ConflictText = ErrorText = ex.Message; }
        catch (Exception ex) { ErrorText = Safe(ex); }
        finally
        {
            localRetranslation = null;
            CancelRetranslateCommand.NotifyCanExecuteChanged();
            translating.Clear();
            if (started && ConflictText.Length == 0)
            {
                string error = ErrorText;
                await LoadAsync(preserveHistory: true);
                if (error.Length > 0) ErrorText = error;
                await projectPage!.EditorSavedAsync();
            }
            IsRetranslating = false;
            Render();
        }
    }

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void CancelRetranslate()
    {
        localRetranslation?.Cancel();
        CancelRetranslateCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanExport))]
    private async Task ExportAsync()
    {
        if (settings == null || !CanExport()) return;
        ErrorText = StatusText = "";
        exporting = true;
        CommandsChanged();
        try
        {
            await FlushAsync(CancellationToken.None);
            var options = projectPage!.CurrentExport();
            var result = await host!.ExportEditorAsync(session!, settings!.Current, options, fileHash,
                message => DesktopDialogs.ShowAsync(AppText.Get("OverwriteSubtitles"), message, AppText.Get("Overwrite")), CancellationToken.None);
            StatusText = AppText.Format("Exported", string.Join(AppText.Get("ListSeparator"), result.OutputFiles));
            await projectPage.EditorSavedAsync();
        }
        catch (OperationCanceledException) { StatusText = AppText.Get("ExportCanceled"); }
        catch (EditorConflictException ex) { ConflictText = ErrorText = ex.Message; }
        catch (Exception ex) { ErrorText = Safe(ex); }
        finally { exporting = false; CommandsChanged(); }
    }
}
