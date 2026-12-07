using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Video2Subtitle.App.Services;
using Video2Subtitle.Core.Editing;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Workspace;

namespace Video2Subtitle.App.ViewModels;

public sealed partial class BibleViewModel
{
    private readonly ProjectSession? session;
    private readonly WorkspaceSettings? settings;
    private readonly PipelineHost? host;
    private readonly ProjectViewModel? projectPage;
    internal PageNavigation? Navigation { get; set; }
    private ProjectStore? loadedStore;
    private BibleDocument? document;
    private FilmBible? draft;
    private string fileHash = "";
    private EditorAutosave? autosave;
    private bool populating, loading, busy;
    private CancellationTokenSource? operation;
    private int generation;
    public BibleViewModel() { }

    internal BibleViewModel(ProjectSession session, WorkspaceSettings settings, PipelineHost host, ProjectViewModel projectPage)
    {
        (this.session, this.settings, this.host, this.projectPage) = (session, settings, host, projectPage);
        Characters.CollectionChanged += CollectionChanged;
        Terms.CollectionChanged += CollectionChanged;
        session.Changed += () =>
        {
            if (loadedStore != session.Store || !busy && host.Active == null && ConflictText.Length == 0) _ = LoadAsync();
        };
        session.OpeningChanged += NotifyState;
        host.RunningChanged += running =>
        {
            NotifyState();
            if (!running && !busy && !HasPendingSave && ConflictText.Length == 0) _ = LoadAsync();
        };
        settings.ClosingChanged += _ => NotifyState();
    }

    public bool HasBible => session == null ? Characters.Count > 0 || Synopsis.Length > 0 : draft != null;
    public string EmptyText => HasBible ? "" : session?.Project == null ? AppText.Get("OpenAVideoOnTheProjectPageFirst") : AppText.Get("AnalyzeTheVideoFirst");
    public bool IsEditable => session == null || HasBible && !busy && !loading && !session.IsOpening && settings?.IsClosing != true &&
        host?.Active == null && ConflictText.Length == 0;
    public bool HasPendingSave => autosave?.Pending == true;
    public bool IsWorking => busy;
    [ObservableProperty] public partial string ConflictText { get; set; } = "";
    [ObservableProperty] public partial string AffectedText { get; set; } = "";
    [ObservableProperty] public partial string RetranslateHint { get; set; } = "";
    [ObservableProperty] public partial string StatusText { get; set; } = "";
    [ObservableProperty] public partial string ErrorText { get; set; } = "";

    private async Task LoadAsync(bool discard = false)
    {
        if (session?.Project is not { } project) return;
        var store = session.Store!;
        int version = ++generation;
        string priorHash = fileHash;
        bool switched = store != loadedStore;
        if (switched || discard) { loading = true; NotifyState(); }
        try
        {
            var service = new BibleStore(store, settings!.Current);
            var data = await Task.Run(() => service.LoadAsync(project, CancellationToken.None));
            if (version != generation || store != session.Store) return;
            if (!switched && !discard && priorHash != fileHash) return;
            if (!switched && !discard && HasPendingSave)
            {
                if (data.FileHash != fileHash) return;
                document = data;
            }
            else
            {
                bool replace = switched || discard || data.FileHash != fileHash || document == null;
                document = data;
                loadedStore = store;
                if (replace)
                {
                    draft = data.Bible;
                    fileHash = data.FileHash;
                    Populate();
                    autosave = new(WriteAsync);
                    autosave.Failed += Failed;
                    ConflictText = ErrorText = "";
                    if (switched) StatusText = RetranslateHint = "";
                }
            }
            RefreshInfo();
        }
        catch (Exception ex)
        {
            if (version != generation) return;
            if (switched) { draft = null; document = null; Populate(); }
            Failed(ex);
        }
        finally { if (version == generation) { loading = false; NotifyState(); } }
    }

    private void Populate()
    {
        populating = true;
        try
        {
            Synopsis = draft?.Synopsis ?? "";
            Tone = draft?.Tone ?? "";
            foreach (var row in Characters) row.PropertyChanged -= FieldChanged;
            foreach (var row in Terms) row.PropertyChanged -= FieldChanged;
            Characters.Clear();
            Terms.Clear();
            foreach (var c in draft?.Characters ?? []) Characters.Add(new() { Original = c, Source = c.Source, Target = c.Target, Gender = c.Gender ?? "", Notes = c.Notes ?? "" });
            foreach (var t in draft?.Terms ?? []) Terms.Add(new() { Original = t, Source = t.Source, Target = t.Target, Note = t.Note ?? "" });
        }
        finally { populating = false; }
    }

    private void CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems != null) foreach (INotifyPropertyChanged row in e.OldItems) row.PropertyChanged -= FieldChanged;
        if (e.NewItems != null) foreach (INotifyPropertyChanged row in e.NewItems) row.PropertyChanged += FieldChanged;
        Edited();
    }
    private void FieldChanged(object? sender, PropertyChangedEventArgs e) => Edited();
    partial void OnToneChanged(string value) => Edited();
    partial void OnSynopsisChanged(string value) => Edited();
    private static string? Optional(string value, string? original) => value.Length > 0 || original == "" ? value : null;

    private void Edited()
    {
        if (populating || session == null) return;
        if (!IsEditable) { Populate(); return; }
        draft = new(Synopsis, Tone,
            Characters.Select(c => new Character(c.Source, c.Target, Optional(c.Gender, c.Original?.Gender), Optional(c.Notes, c.Original?.Notes))).ToArray(),
            Terms.Select(t => new Term(t.Source, t.Target, Optional(t.Note, t.Original?.Note))).ToArray());
        autosave!.Changed();
        RefreshInfo();
    }

    private void RefreshInfo()
    {
        if (document == null || draft == null) { IsDirty = false; AffectedText = AnalyzedText = ""; return; }
        var impact = document.Impact(draft);
        IsDirty = impact.Dirty;
        AffectedText = impact.Text;
        if (document.Used != null && (document.Used.Bible.Synopsis != draft.Synopsis || document.Used.Bible.Tone != draft.Tone))
            AffectedText = AppText.Format("ChangedSynopsisOrTone", AffectedText);
        if (IsDirty && !document.BaselineMatches)
            AffectedText = AppText.Format("UnverifiedTranslationHint", AffectedText);
        // 只说明出处：哪个模型生成、是否改过。旧项目没有记录模型时退回调用日志，再退回项目路由。
        string model = document.Project.LastAnalysis?.Model ?? document.LastLoggedAnalysis?.Model ?? document.Project.Options.Analyze.Model;
        AnalyzedText = AppText.Format("GeneratedBy", model);
        if (BibleStore.IsManual(document.Project, draft)) AnalyzedText = AppText.Format("ManuallyEdited", AnalyzedText);
        NotifyState();
    }

    private void Failed(Exception ex)
    {
        ErrorText = SettingsChecks.Redact(ex.Message, settings!.Current);
        if (ex is EditorConflictException) ConflictText = ErrorText;
        NotifyState();
    }

    private async Task WriteAsync(CancellationToken ct)
    {
        var snapshot = draft!;
        var data = document!;
        var service = new BibleStore(loadedStore!, settings!.Current);
        string expected = fileHash;
        fileHash = await Task.Run(() => service.SaveAsync(data, expected, snapshot, ct), ct);
        StatusText = AppText.Format("AutosavedAt", DateTime.Now);
        await projectPage!.EditorSavedAsync();
    }

    internal async Task FlushAsync(CancellationToken ct)
    {
        try { if (autosave != null) await autosave.FlushAsync(ct); }
        catch (Exception ex) { Failed(ex); throw; }
    }

    private bool CanRun() => session?.Project != null && !busy && !loading && !session.IsOpening && !settings!.IsClosing && host!.Active == null;
    private bool CanTranslate() => session == null ? HasBible : CanRun() && IsEditable && document?.Cues.Length > 0;
    private bool CanAccept() => CanTranslate() && IsDirty && (session == null || document?.BaselineMatches == true);
    private bool CanAnalyze() => session == null ? HasBible : CanRun() && ConflictText.Length == 0 && document?.Cues.Length > 0;

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task ReloadAsync()
    {
        if (!CanRun()) return;
        if (ConflictText.Length == 0) try { await FlushAsync(CancellationToken.None); } catch { return; }
        await LoadAsync(true);
    }

    [RelayCommand(CanExecute = nameof(CanAccept))] private Task RetranslateAsync() => RunAsync(false, false);
    [RelayCommand(CanExecute = nameof(CanTranslate))] private Task RetranslateAllAsync() => RunAsync(true, false);
    [RelayCommand(CanExecute = nameof(CanAnalyze))] private Task ReanalyzeAsync() => RunAsync(false, true);
    private bool CanCancel() => operation is { IsCancellationRequested: false };
    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel()
    {
        operation?.Cancel();
        CancelCommand.NotifyCanExecuteChanged();
    }

    private async Task RunAsync(bool all, bool analysis)
    {
        if (session == null || !(analysis ? CanAnalyze() : all ? CanTranslate() : CanAccept())) return;
        busy = true;
        using var source = operation = new CancellationTokenSource();
        ErrorText = StatusText = "";
        NotifyState();
        try
        {
            var original = loadedStore!;
            await session!.FlushEditor!(CancellationToken.None);
            if (session.Store != original || session.IsOpening) throw new InvalidOperationException(AppText.Get("TheProjectHasChangedConfirmAgain"));
            var service = new BibleStore(original, settings!.Current);
            var reviewed = await Task.Run(() => service.LoadAsync(session.Project!, source.Token), source.Token);
            if (reviewed.FileHash != fileHash || reviewed.CuesHash != document!.CuesHash || session.Store != original) throw new EditorConflictException(AppText.Get("TheSubtitlesOrReferenceHaveChangedReloadTo"));
            var progress = new Progress<PipelineProgress>(p => projectPage!.EditorProgress(p));
            if (analysis)
            {
                if (await host!.ReanalyzeAsync(session, settings.Current, reviewed, m => DesktopDialogs.ShowAsync(AppText.Get("AnalyzeVideoAgain"), m, AppText.Get("AnalyzeAgain")), progress, source.Token))
                    StatusText = AppText.Get("AnalysisComplete");
            }
            else
            {
                var result = await host!.TranslateBibleAsync(session, settings.Current, reviewed, all, RetranslateHint,
                    m => DesktopDialogs.ShowAsync(AppText.Get("RetranslateAllAction"), m, AppText.Get("RetranslateAction")), progress, source.Token);
                if (result != null)
                {
                    StatusText = AppText.Format("GlossaryRetranslationSummary", result.Translated, result.SkippedEdited, result.Cost);
                    RetranslateHint = "";
                }
            }
        }
        catch (OperationCanceledException) { StatusText = AppText.Get("Canceled"); }
        catch (Exception ex) { Failed(ex); }
        finally
        {
            operation = null;
            try
            {
                string error = ErrorText;
                if (ConflictText.Length == 0 && !HasPendingSave) await LoadAsync();
                if (error.Length > 0) ErrorText = error;
                await projectPage!.EditorSavedAsync();
            }
            finally { busy = false; NotifyState(); }
        }
    }

    [RelayCommand]
    private void ShowInEditor(object? row)
    {
        var source = row switch { CharacterRow c => c.Source, TermRow t => t.Source, _ => null };
        if (!string.IsNullOrWhiteSpace(source)) Navigation?.Editor(source);
    }

    private void NotifyState()
    {
        OnPropertyChanged(nameof(HasBible));
        OnPropertyChanged(nameof(EmptyText));
        OnPropertyChanged(nameof(IsEditable));
        OnPropertyChanged(nameof(IsWorking));
        CancelCommand.NotifyCanExecuteChanged();
        AddCharacterCommand.NotifyCanExecuteChanged();
        RemoveCharacterCommand.NotifyCanExecuteChanged();
        AddTermCommand.NotifyCanExecuteChanged();
        RemoveTermCommand.NotifyCanExecuteChanged();
        RetranslateCommand.NotifyCanExecuteChanged();
        RetranslateAllCommand.NotifyCanExecuteChanged();
        ReanalyzeCommand.NotifyCanExecuteChanged();
        ReloadCommand.NotifyCanExecuteChanged();
    }
}
