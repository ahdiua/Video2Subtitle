using System.Globalization;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using Video2Subtitle.App.Controls;
using Video2Subtitle.App.Services;
using Video2Subtitle.Core.Audio;
using Video2Subtitle.Core.Export;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Workspace;

namespace Video2Subtitle.App.ViewModels;

public sealed partial class ProjectViewModel
{
    private readonly List<string> sourceCodes = ["auto", "ja", "en", "zh"];
    private readonly List<string> targetCodes = ["zh-Hans", "zh-Hant"];
    private readonly WorkspaceSettings? settings;
    private readonly ProjectSession? session;
    private readonly PipelineHost? host;
    private readonly DispatcherQueueTimer clock = DispatcherQueue.GetForCurrentThread().CreateTimer();
    private readonly Stopwatch elapsed = new();
    private TimeSpan? waitingSince;
    private PipelineProgress? last;
    private decimal initialCost;
    private bool opening, managing, batchPending;
    private int filmVersion, recentVersion, styleFontsVersion;
    private CancellationTokenSource? planning;
    private RunPlan? plan;
    private Task? processing;
    private string[] outputs = [];
    private string recentRoot = "";
    private bool recentProofread = true;

    public ProjectViewModel() { } // 截图样例

    internal ProjectViewModel(WorkspaceSettings settings, ProjectSession session, PipelineHost host)
    {
        (this.settings, this.session, this.host) = (settings, session, host);
        SyncStages(Enum.GetValues<StageName>().Where(stage => stage is not (StageName.Proofread or StageName.Annotate)).ToArray());
        settings.Changed += SettingsChanged;
        host.RunningChanged += _ => CommandsChanged();
        settings.ClosingChanged += _ => CommandsChanged();
        clock.Interval = TimeSpan.FromSeconds(1);
        clock.Tick += (_, _) => Tick();
        PropertyChanged += OptionChanged;
    }

    public ObservableCollection<ProjectLogLine> Log { get; } = [];
    [ObservableProperty] public partial string ErrorText { get; set; } = "";
    [ObservableProperty] public partial string OutputText { get; set; } = "";
    [ObservableProperty] public partial int DensityFrameMs { get; set; } = 32;
    [ObservableProperty] public partial string ModelsDifferText { get; set; } = "";
    [ObservableProperty] public partial string RunCostText { get; set; } = "";
    [ObservableProperty] public partial bool HasCloudJob { get; set; }
    [ObservableProperty] public partial int CueCount { get; set; }

    internal Task InitializeAsync()
    {
        if (settings == null) return Task.CompletedTask;
        DesktopDialogs.TrackWindowClosing(settings, host!);
        return RefreshRecentAsync();
    }
    private async void SettingsChanged()
    {
        var fonts = RefreshStyleFontsAsync();
        if (settings!.Current.ProjectsRoot != recentRoot || settings.Current.ProofreadSourceOnly != recentProofread)
            await RefreshRecentAsync();
        if (!IsRunning && !opening) await RefreshPlanAsync();
        await fonts;
    }

    private async void OptionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (opening || IsRunning || e.PropertyName is not (nameof(PresetIndex) or nameof(AudioTrackIndex) or
            nameof(SourceLanguageIndex) or nameof(TargetLanguageIndex) or nameof(LayoutIndex) or nameof(StyleIndex) or
            nameof(AnnotationModeIndex) or nameof(AnnotationsRight) or nameof(AnnotationRoute) or nameof(HideAnnotations) or
            nameof(SrtAnnotations) or nameof(ExportAss) or nameof(ExportSrt))) return;
        if (e.PropertyName == nameof(StyleIndex) && HasProject && SelectedStyle is { } style &&
            settings is { IsClosing: false } service && service.Current.NewProjectStyle != style)
        {
            service.Update(service.Current with { NewProjectStyle = style }, service.RunError);
            return;
        }
        var fonts = e.PropertyName is nameof(SourceLanguageIndex) or nameof(TargetLanguageIndex) or nameof(LayoutIndex) or nameof(StyleIndex)
            ? RefreshStyleFontsAsync() : Task.CompletedTask;
        await Task.WhenAll(fonts, RefreshPlanAsync());
    }

    private async Task RefreshStyleFontsAsync()
    {
        int version = ++styleFontsVersion;
        if (!HasProject || SelectedStyle is not { } style || (uint)LayoutIndex >= Layouts.Length ||
            (uint)SourceLanguageIndex >= sourceCodes.Count || (uint)TargetLanguageIndex >= targetCodes.Count)
        {
            StyleFontsText = StyleFontNotesText = "";
            return;
        }
        var layout = (SubtitleLayout)LayoutIndex;
        string source = sourceCodes[SourceLanguageIndex], target = targetCodes[TargetLanguageIndex];
        var fonts = await Task.Run(() => AssStyle.DescribeFonts(style, layout, source, target));
        if (version != styleFontsVersion) return;
        StyleFontsText = AppText.Format("SubtitleStyleFonts",
            string.Join(AppText.Get("SubtitleStyleFontSeparator"), fonts.Select(f => f.UsedFont).Distinct(StringComparer.OrdinalIgnoreCase)));
        // 首选字体没装但备用字体已装好属于正常情况（上一行已写明实际字体），不再逐个说明
        var notes = fonts.Where(f => !f.PreferredInstalled && (f.PreferredIsVariable || !f.UsedInstalled)).Select(f => (f.PreferredIsVariable, f.UsedInstalled) switch
        {
            (true, true) => AppText.Format("SubtitleStyleFontVariable", f.PreferredFont, f.UsedFont),
            (true, false) => AppText.Format("SubtitleStyleFontVariableMissing", f.PreferredFont),
            _ => AppText.Format("SubtitleStyleFontMissing", f.PreferredFont)
        });
        StyleFontNotesText = string.Join(Environment.NewLine, notes);
    }

    [ObservableProperty] public partial int AnnotationModeIndex { get; set; }
    [ObservableProperty] public partial bool AnnotationsRight { get; set; }
    [ObservableProperty] public partial bool HideAnnotations { get; set; }
    [ObservableProperty] public partial bool SrtAnnotations { get; set; }
    [ObservableProperty] public partial LlmRoute? AnnotationRoute { get; set; }

    internal PipelineOptions AnnotationOptions => new()
    {
        Annotations = (AnnotationMode)Math.Clamp(AnnotationModeIndex, 0, 3),
        AnnotationsRight = AnnotationsRight, AnnotationRoute = AnnotationRoute
    };

    private PipelineOptions Options()
    {
        return new((Preset)PresetIndex, sourceCodes[SourceLanguageIndex], targetCodes[TargetLanguageIndex],
            Export: CurrentExport())
        {
            AudioIndex = session!.Project!.Media.AudioTracks[AudioTrackIndex].AudioIndex,
            Annotations = AnnotationOptions.Annotations, AnnotationsRight = AnnotationsRight, AnnotationRoute = AnnotationRoute
        };
    }

    private bool ValidOptions => HasExportOptions && (uint)AudioTrackIndex < AudioTracks.Length &&
        (uint)SourceLanguageIndex < sourceCodes.Count && (uint)TargetLanguageIndex < targetCodes.Count &&
        (uint)PresetIndex < Presets.Length;
    private string? SelectedStyle => (uint)StyleIndex < AssStyle.PresetIds.Length ? AssStyle.PresetIds[StyleIndex] : null;
    internal bool HasExportOptions => (ExportAss || ExportSrt) && (uint)LayoutIndex < Layouts.Length && SelectedStyle != null;
    internal ExportOptions PreviewOptions() => new((SubtitleLayout)LayoutIndex, SelectedStyle)
        { HideAnnotations = HideAnnotations, SrtAnnotations = SrtAnnotations };
    internal ExportOptions CurrentExport() => HasExportOptions
        ? PreviewOptions() with { Format = ExportAss && ExportSrt ? SubtitleFormat.Both : ExportAss ? SubtitleFormat.Ass : SubtitleFormat.Srt }
        : throw new InvalidOperationException(AppText.Get("SelectASSOrSRTOnTheProjectPage"));
    internal Task EditorSavedAsync() => RefreshPlanAsync(preserveError: true);
    internal void EditorProgress(PipelineProgress value)
    {
        Append(WorkspaceProgress.Name(value.Stage), value.Message);
        if (value.Event == PipelineEvent.Log) return;
        CostText = WorkspaceProgress.Cost(initialCost + value.TotalCost);
        RunCostText = WorkspaceProgress.RunCost(value.TotalCost);
    }
    private StageItemViewModel? StageItem(StageName stage) => Stages.FirstOrDefault(item => item.Stage == stage);

    private void SyncStages(IReadOnlyList<StageName> applicable)
    {
        // 智能译注一行常驻：没开启或仅原文布局时显示为跳过，失败提示指向的阶段总能找到
        bool annotating = applicable.Contains(StageName.Annotate);
        var shown = annotating ? applicable : applicable.Append(StageName.Annotate).Order().ToArray();
        if (Stages.Count != shown.Count || !Stages.Select(item => item.Stage).SequenceEqual(shown))
        {
            Stages.Clear();
            for (int i = 0; i < shown.Count; i++)
            {
                var stage = shown[i];
                Stages.Add(new StageItemViewModel
                {
                    Stage = stage, Index = i + 1, Name = WorkspaceProgress.Name(stage),
                    RerunCommand = new AsyncRelayCommand(() => RerunAsync(stage), () => CanRerun(stage))
                });
            }
        }
        if (!annotating && StageItem(StageName.Annotate) is { } skipped)
        {
            skipped.State = StageVisualState.Skipped;
            skipped.IsRerunnable = false;
            skipped.Progress = 0;
            skipped.Detail = AppText.Get((SubtitleLayout)LayoutIndex == SubtitleLayout.SourceOnly
                ? "AnnotationStageSourceOnly" : "AnnotationStageOff");
        }
    }

    private bool CanOpen() => settings?.IsClosing != true && host?.Active == null && !opening && !IsRunning && !managing;
    private bool CanStart() => settings != null && CanOpen() && HasProject && ValidOptions && plan != null && settings.RunErrorFor(session!.Project!.Options, plan).Length == 0;
    private bool CanRerun(StageName stage) => settings is { RunError.Length: 0 } && CanOpen() && HasProject &&
        ValidOptions && !batchPending && StageItem(stage)?.IsRerunnable == true;
    private bool CanAbandon() => settings?.IsClosing != true && !opening && !managing && (IsRunning ? waitingSince.HasValue : batchPending);
    private void CommandsChanged()
    {
        StartCommand.NotifyCanExecuteChanged();
        foreach (var item in Stages) item.RerunCommand.NotifyCanExecuteChanged();
        OpenVideoCommand.NotifyCanExecuteChanged();
        GoHomeCommand.NotifyCanExecuteChanged();
        AbandonBatchCommand.NotifyCanExecuteChanged();
        OpenOutputFolderCommand.NotifyCanExecuteChanged();
        OpenProjectFolderCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanOpen))]
    private async Task OpenVideoAsync(string? path)
    {
        if (settings == null || !CanOpen()) return;
        opening = true;
        CommandsChanged();
        try
        {
            path ??= await DesktopDialogs.FileAsync(".mkv", ".mp4", ".mov", ".avi", ".webm", ".m4v", ".ts", ".m2ts", ".wmv");
            if (path == null) return;
            // 选中的就是当前项目：直接回去，不重新载入，也不清空日志
            if (HasProject && string.Equals(Path.GetFullPath(path), Path.GetFullPath(FilePath), StringComparison.OrdinalIgnoreCase))
            {
                ShowHome = false;
                return;
            }
            if (!File.Exists(path))
            {
                string missing = AppText.Get("TheVideoWasMovedOrDeletedSelectIts");
                // 主页上打开失败不影响当前项目的错误区
                if (!IsHomeVisible) ErrorText = missing;
                await DesktopDialogs.ShowAsync(AppText.Get("VideoNotFound"), missing);
                return;
            }
            await session!.OpenAsync(path, settings!.Current, CancellationToken.None);
            var project = session.Project!;
            var media = project.Media;
            HasProject = true;
            ShowHome = false;
            FilePath = project.VideoPath;
            Title = Path.GetFileNameWithoutExtension(FilePath);
            DurationMs = media.DurationMs;
            DurationText = ClockText(TimeSpan.FromMilliseconds(DurationMs));
            VideoText = AppText.Format("VideoTrackDetails", media.Width, media.Height, (double)media.FrameRateNum / Math.Max(1, media.FrameRateDen));
            AudioTracks = media.AudioTracks.Select(TrackText).ToArray();
            var o = project.Options;
            AudioTrackIndex = Array.FindIndex(media.AudioTracks, t => t.AudioIndex == o.AudioIndex);
            PresetIndex = (int)o.Preset;
            SourceLanguageIndex = LanguageIndex(o.SourceLanguage, sourceCodes, SourceLanguages);
            TargetLanguageIndex = LanguageIndex(o.TargetLanguage, targetCodes, TargetLanguages);
            LayoutIndex = (int)(o.Layout ?? settings.Current.Layout);
            StyleIndex = Math.Max(0, AssStyle.PresetIds.IndexOf(o.Style ?? settings.Current.StylePreset));
            ExportAss = o.ExportFormat is not SubtitleFormat.Srt;
            ExportSrt = o.ExportFormat is SubtitleFormat.Both or SubtitleFormat.Srt;
            // 译注设置从项目恢复；旧版项目文件没记录模式时，按已完成的译注结果反推
            var annotations = o.Annotations is { } savedMode ? (savedMode, o.AnnotationsRight ?? false)
                : await new ProjectAnnotations(session.Store!, settings.Current).RecoverOptionsAsync(project.VideoPath, new PipelineOptions())
                    ?? (AnnotationMode.Off, false);
            AnnotationModeIndex = (int)annotations.Item1;
            AnnotationsRight = annotations.Item2;
            HideAnnotations = o.HideAnnotations ?? false;
            SrtAnnotations = o.SrtAnnotations ?? false;
            SetOutputs(project.ExportedFileHashes.Keys.Where(File.Exists).ToArray());
            Log.Clear();
            last = null;
            RunCostText = "";
            ElapsedText = "0:00";
            ErrorText = "";
            await Task.WhenAll(RefreshStyleFontsAsync(), RefreshPlanAsync());
        }
        // 在主页打开失败时，项目视图的错误区看不到，改用对话框；当前项目保持不变
        catch (Exception ex) when (!IsHomeVisible) { Fail(ex); }
        catch (Exception ex) { await DesktopDialogs.ShowAsync(AppText.Get("CouldnTOpenTheVideo"), Describe(ex.Message, null, PipelineErrors.Classify(ex))); }
        finally { opening = false; CommandsChanged(); }
    }

    private bool CanGoHome() => HasProject && CanOpen();

    // 回主页只换显示，项目仍打开，校对和术语页照常可用
    [RelayCommand(CanExecute = nameof(CanGoHome))]
    private async Task GoHomeAsync()
    {
        if (!CanGoHome()) return;
        ShowHome = true;
        await RefreshRecentAsync();
    }

    [RelayCommand] private void ReturnToProject() => ShowHome = false;

    private static int LanguageIndex(string code, List<string> codes, ObservableCollection<string> labels)
    {
        int index = codes.FindIndex(c => c.Equals(code, StringComparison.OrdinalIgnoreCase));
        if (index >= 0) return index;
        codes.Add(code);
        labels.Add(code);
        return codes.Count - 1;
    }

    private static string TrackText(AudioTrack t)
    {
        string language = t.Language?.ToLowerInvariant() switch
        {
            "jpn" or "ja" => AppText.Get("Japanese"), "eng" or "en" => AppText.Get("English"), "chi" or "zho" or "zh" => AppText.Get("Chinese"),
            null or "und" => AppText.Get("UnknownLanguage"), var other => other
        };
        string channels = t.Channels switch { 1 => AppText.Get("Mono"), 2 => AppText.Get("Stereo"), 6 => "5.1", 8 => "7.1", _ => AppText.Format("Channels", t.Channels) };
        return AppText.Format("AudioTrackDetails", language, t.Codec.ToUpperInvariant(), channels);
    }

    private async Task RefreshPlanAsync(bool preserveError = false)
    {
        if (session?.Video is not { } video) return;
        planning?.Cancel();
        using var source = new CancellationTokenSource();
        planning = source;
        plan = null;
        CommandsChanged();
        var s = settings!.Current;
        RefreshModelTexts(s);
        AudioText = AudioTracks.ElementAtOrDefault(AudioTrackIndex) ?? AppText.Get("NoAvailableAudioTracks");
        var paths = session.Paths!;
        var planner = new RunPlanner(session.Store!, s);
        var options = ValidOptions ? Options() : null;
        try
        {
            RunPlan? next = null;
            string? planError = null;
            try
            {
                if (options != null && settings.RunError.Length == 0)
                    next = await Task.Run(() => planner.PlanAsync(video, options, source.Token), source.Token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { planError = Safe(ex.Message); }
            var overview = await Task.Run(() => ProjectOverview.ReadAsync(paths, next, s.ProofreadSourceOnly, source.Token), source.Token);
            if (source.IsCancellationRequested || paths != session.Paths) return;
            plan = next;
            StartText = plan?.StartText ?? AppText.Get("StartProcessing");
            var runError = next == null ? settings.RunError : settings.RunErrorFor(overview.Project?.Options ?? session.Project!.Options, next);
            if (planError != null && (!preserveError || ErrorText.Length == 0)) ErrorText = planError;
            else if (!preserveError) ErrorText = runError.Length > 0 ? AppText.Format("CheckYourSettingsFirst", runError) :
                AudioTracks.Length == 0 ? AppText.Get("ThisVideoHasNoAvailableAudioTrackChoose") : "";
            ApplyFilm(overview);
            if (overview.Project != null) session.Refresh(overview.Project);
            ShowModelDifferences(overview, s);
            HasCloudJob = batchPending = overview.HasPendingBatch;
            initialCost = overview.KnownCost;
            CostText = WorkspaceProgress.Cost(initialCost);
            SyncStages(next?.Applicable ?? overview.Stages.Select(stage => stage.Stage).ToArray());
            foreach (var stage in overview.Stages)
            {
                if (StageItem(stage.Stage) is not { } item) continue;
                item.State = Visual(stage.State);
                item.IsRerunnable = stage.State == WorkspaceStageState.Done && stage.Stage >= StageName.Transcribe;
                item.Progress = stage.State == WorkspaceStageState.Done ? 1 : 0;
                item.Detail = stage.State switch
                {
                    WorkspaceStageState.Done => stage.Updated?.LocalDateTime.ToString("MM-dd HH:mm", CultureInfo.CurrentUICulture) ?? AppText.Get("Complete"),
                    WorkspaceStageState.Failed => Safe(stage.Error ?? AppText.Get("FailedReadyToRetry")),
                    WorkspaceStageState.Stale => AppText.Get("NeedsRerun"), WorkspaceStageState.Stopped => AppText.Get("Stopped"),
                    _ => AppText.Get("NotStarted")
                };
                if (batchPending && stage.Stage == StageName.Translate) item.Detail = AppText.Get("WaitingForCloudBatchResults");
            }
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (Exception ex) { if (!source.IsCancellationRequested) Fail(ex); }
        finally { if (ReferenceEquals(planning, source)) { planning = null; CommandsChanged(); } }
    }

    private void ApplyFilm(ProjectOverview overview)
    {
        static TimeRangeMs[] Ranges(SpeechInterval[] values) => values.Select(r => new TimeRangeMs(r.StartMs, r.EndMs)).ToArray();
        (Speech, Transcribed, Translated) = (Ranges(overview.Speech), Ranges(overview.Transcribed), Ranges(overview.Translated));
        DensityFrameMs = overview.DensityFrameMs;
        Density = overview.Density;
        CueCount = overview.CueCount;
    }

    private async Task RefreshRecentAsync()
    {
        var version = ++recentVersion;
        recentRoot = settings!.Current.ProjectsRoot;
        recentProofread = settings.Current.ProofreadSourceOnly;
        var root = recentRoot;
        bool proofread = recentProofread;
        try
        {
            var items = await Task.Run(() => ProjectOverview.RecentAsync(root, proofread, CancellationToken.None));
            if (version != recentVersion) return;
            Recent.Clear();
            foreach (var r in items) Recent.Add(new(r.Title, r.Summary, r.When, r.VideoPath, r.Missing));
        }
        catch (Exception ex) { if (version == recentVersion) Fail(ex); }
    }

    private void RefreshModelTexts(AppSettings current)
    {
        SttModelText = current.Stt.Model;
        LlmModelText = RouteName(current.Translate);
        var analyze = current.Analyze;
        AnalyzeModelText = RouteName(analyze);
        var annotation = AnnotationRoute is { } route ? current.OpenAiCompatible.Bind(route) : analyze;
        AnnotationModelText = annotation == analyze ? "" : RouteName(annotation);
    }

    private static string RouteName(LlmRoute route) =>
        AppText.Format("RouteDetails", route, route.Provider == LlmProvider.OpenAiCompatible ?
            AppText.Format("Endpoint", route.Endpoint ?? AppText.Get("UnknownIdentity")) : "",
            route.Temperature == null ? "" : AppText.Format("Temperature", route.Temperature));

    private void ShowModelDifferences(ProjectOverview overview, AppSettings current)
    {
        var differences = overview.CompletedModelDifferences(current);
        if (differences.Length == 0) { ModelsDifferText = ""; return; }
        var recorded = overview.Project!.Options;
        ModelsDifferText = string.Join(Environment.NewLine, differences.Select(stage =>
        {
            (string saved, string next) = stage switch
            {
                StageName.Transcribe => (recorded.Stt.Model, current.Stt.Model),
                StageName.Segment => (RouteName(recorded.Split), RouteName(current.Split)),
                StageName.Analyze => (RouteName(recorded.Analyze), RouteName(current.Analyze)),
                StageName.Proofread => (RouteName(recorded.Proofread ?? recorded.Translate), RouteName(current.Translate)),
                StageName.Annotate => (RouteName(recorded.Annotate ?? recorded.Analyze), RouteName(AnnotationRoute ?? current.Analyze)),
                _ => (RouteName(recorded.Translate), RouteName(current.Translate))
            };
            return AppText.Format("CompletedStageModelDiffers", WorkspaceProgress.Name(stage), saved, next);
        }).Append(AppText.Get("RerunToReplaceCompletedResults")));
    }

    private static string StageNames(StageName[] stages) => string.Join(AppText.Get("ListSeparator"), stages.Select(WorkspaceProgress.Name));

    private static string RerunCostHint(RunPlan plan)
    {
        if (plan.MissingIds.Length > 0)
            return AppText.Get(plan.SubscriptionReruns.Contains(StageName.Translate)
                ? "OnlyMissingItemsWillUseSubscriptionQuota" : "OnlyMissingItemsWillBeProcessedChargesMay");
        List<string> messages = [];
        if (plan.PaidReruns.Length > 0)
            messages.Add(AppText.Format("CompletedStagesWillRunAgainAdditionalChargesMay", StageNames(plan.PaidReruns)));
        if (plan.SubscriptionReruns.Length > 0)
            messages.Add(AppText.Format("CompletedStagesWillUseSubscriptionQuota", StageNames(plan.SubscriptionReruns)));
        return string.Join(" ", messages);
    }

    private async Task RerunAsync(StageName stage)
    {
        if (!CanRerun(stage)) return;
        try
        {
            if (!await FlushEditorAsync() || !CanRerun(stage)) return;
            var s = settings!.Current;
            string video = FilePath;
            var planner = new RunPlanner(session!.Store!, s);
            var options = Options() with { FromStage = stage };
            var reviewed = await Task.Run(() => planner.PlanAsync(video, options, CancellationToken.None));
            bool CanRunReviewed() => CanRerun(stage) && video == FilePath && settings.Current == s &&
                options == (Options() with { FromStage = stage });
            if (!CanRunReviewed()) return;
            string error = settings.RunErrorFor(session.Project!.Options, reviewed);
            if (error.Length > 0) { Fail(error); return; }
            List<string> details = [AppText.Format("StagesToRun", StageNames(reviewed.Stages))];
            var costs = RerunCostHint(reviewed);
            if (costs.Length > 0) details.Add(costs);
            if (reviewed.ReplacedEditCount > 0) details.Add(reviewed.RerunReason);
            if (reviewed.Stages.Contains(StageName.Translate) && !reviewed.Stages.Contains(StageName.Segment))
                details.Add(AppText.Get("RerunPreservesEditedTranslations"));
            bool accepted = await DesktopDialogs.ShowAsync(AppText.Format("RerunFromStageTitle", WorkspaceProgress.Name(stage)),
                string.Join(Environment.NewLine, details), AppText.Get("RerunStage"));
            if (accepted && CanRunReviewed()) await RunReviewedAsync(s, options, reviewed);
        }
        catch (Exception ex) { Fail(ex); }
    }

    private async Task<bool> FlushEditorAsync()
    {
        try
        {
            if (session?.FlushEditor != null) await session.FlushEditor(CancellationToken.None);
            return true;
        }
        catch (Exception ex) { Fail(ex); return false; }
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartAsync()
    {
        if (!CanStart() || !await FlushEditorAsync() || !CanStart()) return;
        var options = Options();
        var reviewed = plan!;
        if (reviewed.PaidReruns.Length > 0 || reviewed.SubscriptionReruns.Length > 0 || reviewed.ReplacedEditCount > 0)
        {
            string work = RerunCostHint(reviewed);
            bool accepted = await DesktopDialogs.ShowAsync(AppText.Get("RunAgain"), AppText.Format("ConfirmRerunMessage", reviewed.RerunReason, work), AppText.Get("Continue"));
            if (!accepted || !CanStart() || reviewed != plan || options != Options()) return;
        }
        await RunReviewedAsync(settings!.Current, options, reviewed);
    }

    private async Task RunReviewedAsync(AppSettings snapshot, PipelineOptions options, RunPlan reviewed)
    {
        try { await (processing = RunProjectAsync(snapshot, options, reviewed)); }
        finally { processing = null; }
    }

    private async Task RunProjectAsync(AppSettings s, PipelineOptions options, RunPlan reviewed)
    {
        SyncStages(reviewed.Applicable);
        IsRunning = true;
        CommandsChanged();
        ErrorText = "";
        RunCostText = WorkspaceProgress.RunCost(0);
        SetOutputs([]);
        last = null;
        waitingSince = null;
        elapsed.Restart();
        Tick();
        clock.Start();
        StageName? stopped = null, failed = null;
        try
        {
            var result = await host!.RunAsync(session!, s, options, reviewed, new Progress<PipelineProgress>(UpdateProgress), CancellationToken.None);
            RunCostText = WorkspaceProgress.RunCost(result.TotalCost);
            if (result.Outcome == PipelineOutcome.Failed)
            {
                failed = result.Stages.Where(s => s.Value == StageStatus.Failed).Select(s => (StageName?)s.Key).FirstOrDefault();
                Fail(result.Error ?? AppText.Get("ProcessingFailedCheckTheStageLog"), options.MaxCost, result.Failure);
            }
            else if (result.Outcome == PipelineOutcome.Completed)
            {
                SetOutputs(result.OutputFiles);
                Append(AppText.Get("Export"), AppText.Format("SubtitleFilesCreated", result.OutputFiles.Length));
            }
            else Append(AppText.Get("Translate"), AppText.Get("TheCloudJobIsStillRunningCollectIts"));
        }
        catch (OperationCanceledException)
        {
            stopped = last?.Stage;
            Append(AppText.Get("Project"), AppText.Get("StoppedYouCanResumeNextTime"));
        }
        catch (Exception ex) { Fail(ex, options.MaxCost); }
        finally
        {
            clock.Stop();
            elapsed.Stop();
            ++filmVersion;
            await RefreshPlanAsync(preserveError: true);
            if (stopped != null) RunCostText = WorkspaceProgress.RunCost(last?.TotalCost ?? 0);
            if (stopped is { } ended && StageItem(ended)?.State == StageVisualState.Done) stopped = plan?.First;
            if (stopped is { } stoppedStage && StageItem(stoppedStage) is { } stoppedItem)
            {
                stoppedItem.State = StageVisualState.Stopped;
                stoppedItem.IsRerunnable = false;
                stoppedItem.Detail = AppText.Get("Stopped");
            }
            if (failed is { } failedStage && StageItem(failedStage) is { } failedItem)
            {
                failedItem.State = StageVisualState.Failed;
                failedItem.IsRerunnable = false;
                failedItem.Detail = ErrorText;
            }
            waitingSince = null;
            IsRunning = false;
            CommandsChanged();
            await RefreshRecentAsync();
        }
    }

    private async void UpdateProgress(PipelineProgress value)
    {
        if (!IsRunning) return;
        if (value.Event == PipelineEvent.Log)
        {
            Append(WorkspaceProgress.Name(value.Stage), value.Message);
            return;
        }
        if (value.Stage != last?.Stage) waitingSince = null;
        last = value;
        if (value.Signal == PipelineSignal.CloudProcessing)
        {
            waitingSince ??= elapsed.Elapsed;
            batchPending = true;
        }
        if (value.Event == PipelineEvent.Ended) waitingSince = null;
        HasCloudJob = batchPending || waitingSince.HasValue || value is { Stage: StageName.Translate, Signal: PipelineSignal.WaitingForCloud };
        AbandonBatchCommand.NotifyCanExecuteChanged();
        var display = WorkspaceProgress.Map(value, elapsed.Elapsed - waitingSince)!;
        string stageName = WorkspaceProgress.Name(value.Stage);
        if (StageItem(value.Stage) is { } item)
        {
            (item.State, item.Progress, item.Detail) = (Visual(display.State), display.Progress, Safe(display.Detail));
            stageName = item.Name;
        }
        CostText = WorkspaceProgress.Cost(initialCost + value.TotalCost);
        RunCostText = WorkspaceProgress.RunCost(value.TotalCost);
        Append(stageName, value.Message, display.State == WorkspaceStageState.Failed);
        if (value.Event != PipelineEvent.Ended) return;
        int version = ++filmVersion;
        var paths = session!.Paths!;
        try
        {
            var overview = await Task.Run(() => ProjectOverview.ReadAsync(paths, null, settings!.Current.ProofreadSourceOnly, CancellationToken.None));
            if (version == filmVersion && IsRunning)
            {
                ApplyFilm(overview);
                batchPending = overview.HasPendingBatch;
                HasCloudJob = batchPending || waitingSince.HasValue;
                if (overview.Project != null) session.Refresh(overview.Project);
            }
        }
        catch (Exception ex) { if (version == filmVersion) Append(stageName, ex.Message, true); }
    }

    private void Tick()
    {
        ElapsedText = ClockText(elapsed.Elapsed);
        if (waitingSince != null && last != null && StageItem(last.Stage) is { } item)
            item.Detail = WorkspaceProgress.Map(last, elapsed.Elapsed - waitingSince)!.Detail;
    }
    private static string ClockText(TimeSpan time) => time.TotalHours >= 1 ?
        string.Create(CultureInfo.CurrentUICulture, $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}") :
        string.Create(CultureInfo.CurrentUICulture, $"{(int)time.TotalMinutes}:{time.Seconds:00}");
    private static StageVisualState Visual(WorkspaceStageState state) => state switch
    {
        WorkspaceStageState.Running => StageVisualState.Running, WorkspaceStageState.Done => StageVisualState.Done,
        WorkspaceStageState.Failed => StageVisualState.Failed, WorkspaceStageState.Stopped => StageVisualState.Stopped,
        WorkspaceStageState.Stale => StageVisualState.Stale, _ => StageVisualState.Pending
    };

    [RelayCommand] private void Cancel() => host?.Cancel();

    [RelayCommand(CanExecute = nameof(CanAbandon))]
    private async Task AbandonBatchAsync()
    {
        if (!CanAbandon()) return;
        managing = true;
        CommandsChanged();
        try
        {
            if (!await DesktopDialogs.ShowAsync(AppText.Get("CancelCloudBatchJob"), AppText.Get("AskVertexToCancelThisProjectSUnfinished"), AppText.Get("CancelCloudJob")) || settings!.IsClosing) return;
            if (IsRunning && processing is { } local)
            {
                host!.Cancel();
                await local;
            }
            var service = new ProjectTranslation(session!.Store!, settings!.Current);
            var progress = new Progress<string>(m => Append(AppText.Get("Translate"), m));
            var logProgress = new Progress<PipelineProgress>(EditorProgress);
            var jobs = await Task.Run(() => service.ManageBatchAsync(FilePath, cancel: true,
                progress: ((IProgress<string>)progress).Report, ct: CancellationToken.None, logProgress: logProgress));
            Append(AppText.Get("Translate"), jobs.Length == 0 ? AppText.Get("NoConfirmedCloudJobsFoundCheckBatchStatus") : AppText.Get("CheckedCloudCancellationStatus"));
            await RefreshPlanAsync();
            await RefreshRecentAsync();
        }
        catch (Exception ex) { Fail(ex); }
        finally { managing = false; CommandsChanged(); }
    }

    private string Safe(string value) => SettingsChecks.Redact(value, settings!.Current);
    private void Append(string stage, string value, bool error = false)
    {
        if (Log.Count >= 500) Log.RemoveAt(0);
        Log.Add(new(DateTime.Now.ToString("HH:mm:ss", CultureInfo.CurrentUICulture), stage, Safe(value).ReplaceLineEndings(" "), error));
    }
    private void Fail(Exception error, decimal? limit = null) => Fail(error.Message, limit, PipelineErrors.Classify(error));

    private void Fail(string message, decimal? limit = null, PipelineFailure failure = PipelineFailure.None)
    {
        string detail = Describe(message, limit, failure);
        ErrorText = detail;
        Append(last == null ? AppText.Get("Project") : WorkspaceProgress.Name(last.Stage), detail, true);
    }

    private string Describe(string message, decimal? limit, PipelineFailure failure)
    {
        string detail = SettingsChecks.Redact(message, settings!.Current, summarize: !PipelineErrors.ShowsFullMessage(failure));
        if (failure == PipelineFailure.ProjectBusy) detail = AppText.Get("AnotherProcessIsWorkingOnThisProjectWait");
        else if (failure == PipelineFailure.Budget)
        {
            decimal amount = limit ?? settings!.Current.MaxCostPerRun;
            string cap = amount == 0 ? AppText.Get("Unlimited") : WorkspaceProgress.Cost(amount);
            detail = AppText.Format("CostLimitHint", detail, cap);
        }
        else if (failure is PipelineFailure.OpenRouterKey or PipelineFailure.AiStudioKey or PipelineFailure.CompatibleKey)
            detail = AppText.Format("KeyFailureDetail", detail, SettingsChecks.Key(failure switch
            {
                PipelineFailure.AiStudioKey => settings!.Current.AiStudio.ApiKey,
                PipelineFailure.CompatibleKey => settings!.Current.OpenAiCompatible.CurrentKey,
                _ => settings!.Current.OpenRouterKeyRef
            }));
        return detail;
    }
    private void SetOutputs(string[] files)
    {
        outputs = files;
        OutputText = string.Join(Environment.NewLine, files);
        OpenOutputFolderCommand.NotifyCanExecuteChanged();
    }
    private bool HasOutput() => outputs.Length > 0;
    private bool HasDirectory() => session?.Paths != null;
    [RelayCommand(CanExecute = nameof(HasOutput))] private Task OpenOutputFolderAsync() => ExploreAsync(outputs[0], true);
    [RelayCommand(CanExecute = nameof(HasDirectory))] private Task OpenProjectFolderAsync() => ExploreAsync(session!.Paths!.DirectoryPath, false);
    private async Task ExploreAsync(string path, bool select)
    {
        try
        {
            var options = new Windows.System.FolderLauncherOptions();
            if (select) options.ItemsToSelect.Add(await Windows.Storage.StorageFile.GetFileFromPathAsync(path));
            if (!await Windows.System.Launcher.LaunchFolderPathAsync(select ? Path.GetDirectoryName(path)! : path, options))
                Fail(AppText.Get("CouldnTOpenFileExplorerCheckTheFile"));
        }
        catch (Exception ex) { Fail(ex); }
    }
}
