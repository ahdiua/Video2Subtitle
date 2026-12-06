using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;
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
    private readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Stopwatch elapsed = new();
    private TimeSpan? waitingSince;
    private PipelineProgress? last;
    private decimal initialCost;
    private bool opening, managing, batchPending;
    private int filmVersion, recentVersion;
    private CancellationTokenSource? planning;
    private RunPlan? plan;
    private string[] outputs = [];
    private string recentRoot = "";

    public ProjectViewModel() { } // 截图样例

    internal ProjectViewModel(WorkspaceSettings settings, ProjectSession session, PipelineHost host)
    {
        (this.settings, this.session, this.host) = (settings, session, host);
        foreach (var stage in Enum.GetValues<StageName>())
            Stages.Add(new() { Index = (int)stage + 1, Name = WorkspaceProgress.Name(stage) });
        settings.Changed += SettingsChanged;
        host.RunningChanged += _ => CommandsChanged();
        settings.ClosingChanged += _ => CommandsChanged();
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
        if (settings!.Current.ProjectsRoot != recentRoot) await RefreshRecentAsync();
        if (!IsRunning && !opening) await RefreshPlanAsync();
    }

    private async void OptionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (opening || IsRunning || e.PropertyName is not (nameof(PresetIndex) or nameof(AudioTrackIndex) or
            nameof(SourceLanguageIndex) or nameof(TargetLanguageIndex) or nameof(LayoutIndex) or nameof(ExportAss) or nameof(ExportSrt))) return;
        await RefreshPlanAsync();
    }

    private PipelineOptions Options()
    {
        var s = settings!.Current;
        return new((Preset)PresetIndex, sourceCodes[SourceLanguageIndex], targetCodes[TargetLanguageIndex],
            MaxCost: s.MaxCostPerRun > 0 ? s.MaxCostPerRun : null,
            Export: CurrentExport())
        { AudioIndex = session!.Project!.Media.AudioTracks[AudioTrackIndex].AudioIndex };
    }

    private bool ValidOptions => (ExportAss || ExportSrt) && (uint)AudioTrackIndex < AudioTracks.Length &&
        (uint)SourceLanguageIndex < sourceCodes.Count && (uint)TargetLanguageIndex < targetCodes.Count &&
        (uint)PresetIndex < Presets.Length && (uint)LayoutIndex < Layouts.Length;
    internal bool HasExportOptions => (ExportAss || ExportSrt) && (uint)LayoutIndex < Layouts.Length;
    internal ExportOptions PreviewOptions() => new((SubtitleLayout)LayoutIndex);
    internal ExportOptions CurrentExport() => HasExportOptions
        ? PreviewOptions() with { Format = ExportAss && ExportSrt ? SubtitleFormat.Both : ExportAss ? SubtitleFormat.Ass : SubtitleFormat.Srt }
        : throw new InvalidOperationException("请先在项目页选择 ASS 或 SRT。");
    internal Task EditorSavedAsync() => RefreshPlanAsync(preserveError: true);
    internal void EditorProgress(PipelineProgress value)
    {
        Append(WorkspaceProgress.Name(value.Stage), value.Message);
        CostText = WorkspaceProgress.Cost(initialCost + value.TotalCost);
        RunCostText = WorkspaceProgress.RunCost(value.TotalCost);
    }
    private bool CanOpen() => settings?.IsClosing != true && host?.Active == null && !opening && !IsRunning && !managing;
    private bool CanStart() => settings != null && CanOpen() && HasProject && ValidOptions && plan != null && settings.RunErrorFor(session!.Project!.Options, plan).Length == 0;
    private bool CanAbandon() => settings?.IsClosing != true && !opening && !managing && (IsRunning ? waitingSince.HasValue : batchPending);
    private void CommandsChanged()
    {
        StartCommand.NotifyCanExecuteChanged();
        UseSettingsModelsCommand.NotifyCanExecuteChanged();
        OpenVideoCommand.NotifyCanExecuteChanged();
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
            if (!File.Exists(path))
            {
                ErrorText = "视频已移动或删除，请选择视频的当前位置。";
                await DesktopDialogs.ShowAsync("找不到视频", ErrorText);
                return;
            }
            await session!.OpenAsync(path, settings!.Current, CancellationToken.None);
            var project = session.Project!;
            var media = project.Media;
            HasProject = true;
            FilePath = project.VideoPath;
            Title = Path.GetFileNameWithoutExtension(FilePath);
            DurationMs = media.DurationMs;
            DurationText = ClockText(TimeSpan.FromMilliseconds(DurationMs));
            VideoText = $"{media.Width} × {media.Height}  {(double)media.FrameRateNum / Math.Max(1, media.FrameRateDen):0.###} fps";
            AudioTracks = media.AudioTracks.Select(TrackText).ToArray();
            var o = project.Options;
            AudioTrackIndex = Array.FindIndex(media.AudioTracks, t => t.AudioIndex == o.AudioIndex);
            PresetIndex = (int)o.Preset;
            SourceLanguageIndex = LanguageIndex(o.SourceLanguage, sourceCodes, SourceLanguages);
            TargetLanguageIndex = LanguageIndex(o.TargetLanguage, targetCodes, TargetLanguages);
            LayoutIndex = (int)(o.Layout ?? settings.Current.Layout);
            ExportAss = o.ExportFormat is not SubtitleFormat.Srt;
            ExportSrt = o.ExportFormat is SubtitleFormat.Both or SubtitleFormat.Srt;
            SetOutputs(project.ExportedFileHashes.Keys.Where(File.Exists).ToArray());
            Log.Clear();
            last = null;
            RunCostText = "";
            ElapsedText = "0:00";
            ErrorText = "";
            await RefreshPlanAsync();
        }
        catch (Exception ex) { Fail(ex.Message); }
        finally { opening = false; CommandsChanged(); }
    }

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
            "jpn" or "ja" => "日语", "eng" or "en" => "英语", "chi" or "zho" or "zh" => "中文",
            null or "und" => "未知语言", var other => other
        };
        string channels = t.Channels switch { 1 => "单声道", 2 => "立体声", 6 => "5.1", 8 => "7.1", _ => $"{t.Channels} 声道" };
        return $"{language} {t.Codec.ToUpperInvariant()} {channels}";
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
        ShowModels(session.Project!.Options, s);
        AudioText = AudioTracks.ElementAtOrDefault(AudioTrackIndex) ?? "无可用音轨";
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
            var overview = await Task.Run(() => ProjectOverview.ReadAsync(paths, next, source.Token), source.Token);
            if (source.IsCancellationRequested || paths != session.Paths) return;
            plan = next;
            StartText = plan?.StartText ?? "开始处理";
            var runError = next == null ? settings.RunError : settings.RunErrorFor(overview.Project?.Options ?? session.Project!.Options, next);
            if (planError != null && (!preserveError || ErrorText.Length == 0)) ErrorText = planError;
            else if (!preserveError) ErrorText = runError.Length > 0 ? $"请先检查设置。{runError}" :
                AudioTracks.Length == 0 ? "该视频没有可用音轨，请选择含音频的视频。" : "";
            ApplyFilm(overview);
            if (overview.Project != null)
            {
                session.Refresh(overview.Project);
                ShowModels(overview.Project.Options, s);
            }
            HasCloudJob = batchPending = overview.HasPendingBatch;
            initialCost = overview.KnownCost;
            CostText = WorkspaceProgress.Cost(initialCost);
            foreach (var stage in overview.Stages)
            {
                var item = Stages[(int)stage.Stage];
                item.State = Visual(stage.State);
                item.Progress = stage.State == WorkspaceStageState.Done ? 1 : 0;
                item.Detail = stage.State switch
                {
                    WorkspaceStageState.Done => stage.Updated?.LocalDateTime.ToString("MM-dd HH:mm") ?? "已完成",
                    WorkspaceStageState.Failed => Safe(stage.Error ?? "失败，可重试"),
                    WorkspaceStageState.Stale => "需要重跑", WorkspaceStageState.Stopped => "已停止",
                    _ => "未开始"
                };
                if (batchPending && stage.Stage == StageName.Translate) item.Detail = "等待云端批量结果";
            }
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (Exception ex) { if (!source.IsCancellationRequested) Fail(ex.Message); }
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
        var root = recentRoot;
        try
        {
            var items = await Task.Run(() => ProjectOverview.RecentAsync(root, CancellationToken.None));
            if (version != recentVersion) return;
            Recent.Clear();
            foreach (var r in items) Recent.Add(new(r.Title, r.Summary, r.When, r.VideoPath, r.Missing));
        }
        catch (Exception ex) { if (version == recentVersion) Fail(ex.Message); }
    }

    private static string RouteName(LlmRoute route) =>
        $"{route.Provider}:{route.Model}{(route.ThinkingLevel == null ? "" : "/" + route.ThinkingLevel)}" +
        $"{(route.ServiceTier == ServiceTier.Standard ? "" : "/" + route.ServiceTier)}" +
        $"{(route.Temperature == null ? "" : $"（温度 {route.Temperature}）")}";

    private void ShowModels(ProjectOptions project, AppSettings defaults)
    {
        SttModelText = project.Stt.Model;
        LlmModelText = RouteName(project.Translate);
        List<string> differences = [];
        if (project.Stt != defaults.Stt) differences.Add($"设置里的转写模型是 {defaults.Stt.Model}，本项目仍用 {project.Stt.Model}。");
        foreach (var (purpose, saved, current) in new[] { ("断句", project.Split, defaults.Split),
            ("全片分析", project.Analyze, defaults.Analyze), ("翻译", project.Translate, defaults.Translate) })
            if (saved != current) differences.Add($"设置里的{purpose}路由是 {RouteName(current)}，本项目仍用 {RouteName(saved)}。");
        ModelsDifferText = string.Join(Environment.NewLine, differences);
    }

    private bool CanUseModels() => settings != null && CanOpen() && HasProject && ValidOptions && ModelsDifferText.Length > 0;
    private static string StageNames(StageName[] stages) => string.Join("、", stages.Select(WorkspaceProgress.Name));

    [RelayCommand(CanExecute = nameof(CanUseModels))]
    private async Task UseSettingsModelsAsync()
    {
        if (!CanUseModels()) return;
        managing = true;
        CommandsChanged();
        try
        {
            var s = settings!.Current;
            if (session?.FlushEditor != null) await session.FlushEditor(CancellationToken.None);
            var planner = new RunPlanner(session!.Store!, s);
            var options = Options() with { UseSettingsModels = true };
            var next = await Task.Run(() => planner.PlanAsync(FilePath, options, CancellationToken.None));
            string steps = next.Stages.Length == 0 ? "当前结果均可复用。" : $"下次处理的阶段为{StageNames(next.Stages)}。";
            if (next.PaidReruns.Length > 0) steps += $" {next.RerunReason}，可能再次计费。";
            else if (next.ReplacedEditCount > 0) steps += $" {next.RerunReason}。";
            if (await DesktopDialogs.ShowAsync("应用设置中的模型", $"{ModelsDifferText}\n\n{steps}\n此次只保存模型选择。", "应用模型") &&
                !settings.IsClosing && settings.Current == s)
                await Task.Run(() => planner.ApplySettingsModelsAsync(FilePath, options, next, CancellationToken.None));
        }
        catch (Exception ex) { Fail(ex.Message); }
        finally { managing = false; await RefreshPlanAsync(preserveError: true); }
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartAsync()
    {
        if (!CanStart()) return;
        try { if (session?.FlushEditor != null) await session.FlushEditor(CancellationToken.None); }
        catch (Exception ex) { Fail(ex.Message); return; }
        if (!CanStart()) return;
        var options = Options();
        var reviewed = plan!;
        if (reviewed.PaidReruns.Length > 0 || reviewed.ReplacedEditCount > 0)
        {
            string work = reviewed.MissingIds.Length > 0 ? "只处理这些缺项，可能产生费用。" :
                reviewed.PaidReruns.Length > 0 ? $"已完成的{StageNames(reviewed.PaidReruns)}将重新执行，可能再次产生费用。" : "";
            bool accepted = await DesktopDialogs.ShowAsync("确认重新处理", $"{reviewed.RerunReason}。{work}", "继续处理");
            if (!accepted || !CanStart() || reviewed != plan || options != Options()) return;
        }
        IsRunning = true;
        CommandsChanged();
        var s = settings!.Current;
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
                failed = result.Stages.First(s => s.Value == StageStatus.Failed).Key;
                Fail(result.Error ?? "处理失败，请查看阶段日志。", options.MaxCost);
            }
            else if (result.Outcome == PipelineOutcome.Completed)
            {
                SetOutputs(result.OutputFiles);
                Append("导出", $"已生成 {result.OutputFiles.Length} 个字幕文件。");
            }
            else Append("翻译", "云端任务尚未结束，可稍后收取结果。");
        }
        catch (OperationCanceledException)
        {
            stopped = last?.Stage;
            Append("项目", "已停止，下次可以继续处理。");
        }
        catch (Exception ex) { Fail(ex.Message, options.MaxCost); }
        finally
        {
            clock.Stop();
            elapsed.Stop();
            ++filmVersion;
            await RefreshPlanAsync(preserveError: true);
            if (stopped != null) RunCostText = WorkspaceProgress.RunCost(last?.TotalCost ?? 0);
            if (stopped is { } ended && Stages[(int)ended].State == StageVisualState.Done) stopped = plan?.First;
            if (stopped.HasValue)
            {
                var item = Stages[(int)stopped.Value];
                item.State = StageVisualState.Stopped;
                item.Detail = "已停止";
            }
            if (failed is { } stage)
            {
                Stages[(int)stage].State = StageVisualState.Failed;
                Stages[(int)stage].Detail = ErrorText;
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
        if (value.Stage != last?.Stage) waitingSince = null;
        last = value;
        if (value.Message == "云端处理中")
        {
            waitingSince ??= elapsed.Elapsed;
            batchPending = true;
        }
        if (value.Event == PipelineEvent.Ended) waitingSince = null;
        HasCloudJob = batchPending || waitingSince.HasValue || value is { Stage: StageName.Translate, Message: "等待云端任务" };
        AbandonBatchCommand.NotifyCanExecuteChanged();
        var display = WorkspaceProgress.Map(value, elapsed.Elapsed - waitingSince);
        var item = Stages[(int)value.Stage];
        (item.State, item.Progress, item.Detail) = (Visual(display.State), display.Progress, Safe(display.Detail));
        CostText = WorkspaceProgress.Cost(initialCost + value.TotalCost);
        RunCostText = WorkspaceProgress.RunCost(value.TotalCost);
        Append(item.Name, value.Message, display.State == WorkspaceStageState.Failed);
        if (value.Event != PipelineEvent.Ended) return;
        int version = ++filmVersion;
        var paths = session!.Paths!;
        try
        {
            var overview = await Task.Run(() => ProjectOverview.ReadAsync(paths, null, CancellationToken.None));
            if (version == filmVersion && IsRunning)
            {
                ApplyFilm(overview);
                batchPending = overview.HasPendingBatch;
                HasCloudJob = batchPending || waitingSince.HasValue;
                if (overview.Project != null) session.Refresh(overview.Project);
            }
        }
        catch (Exception ex) { if (version == filmVersion) Append(item.Name, ex.Message, true); }
    }

    private void Tick()
    {
        ElapsedText = ClockText(elapsed.Elapsed);
        if (waitingSince != null && last != null)
            Stages[(int)last.Stage].Detail = WorkspaceProgress.Map(last, elapsed.Elapsed - waitingSince).Detail;
    }
    private static string ClockText(TimeSpan time) => time.TotalHours >= 1 ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}" :
        $"{(int)time.TotalMinutes}:{time.Seconds:00}";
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
            if (!await DesktopDialogs.ShowAsync("取消云端批量任务", "这会向 Vertex 请求取消本项目未完成的云端任务。已经处理的部分仍可能计费。", "取消云端任务") || settings!.IsClosing) return;
            if (IsRunning && StartCommand.ExecutionTask is { } local)
            {
                host!.Cancel();
                await local;
            }
            var service = new ProjectTranslation(session!.Store!, settings!.Current);
            var progress = new Progress<string>(m => Append("翻译", m));
            var jobs = await Task.Run(() => service.ManageBatchAsync(FilePath, cancel: true,
                progress: ((IProgress<string>)progress).Report, ct: CancellationToken.None));
            Append("翻译", jobs.Length == 0 ? "未找到已确认的云端任务，请核对批量状态。" : "已查询云端取消结果。");
            await RefreshPlanAsync();
            await RefreshRecentAsync();
        }
        catch (Exception ex) { Fail(ex.Message); }
        finally { managing = false; CommandsChanged(); }
    }

    private string Safe(string value) => SettingsChecks.Redact(value, settings!.Current);
    private void Append(string stage, string value, bool error = false)
    {
        if (Log.Count >= 500) Log.RemoveAt(0);
        Log.Add(new(DateTime.Now.ToString("HH:mm:ss"), stage, Safe(value).ReplaceLineEndings(" "), error));
    }
    private void Fail(string message, decimal? limit = null)
    {
        string detail = Safe(message);
        if (message.Contains("其他任务使用")) detail = "该项目正在由其他进程处理，请等待其结束后再试。";
        else if (message.Contains("预算"))
        {
            decimal amount = limit ?? settings!.Current.MaxCostPerRun;
            string cap = amount == 0 ? "不限" : WorkspaceProgress.Cost(amount);
            detail += $" 当前上限为{cap}，可到设置中的「每次运行费用上限」调整。";
        }
        else if (message.Contains("密钥"))
            detail += " " + SettingsChecks.Key(message.Contains("AI Studio") ? settings!.Current.AiStudio.ApiKey : settings!.Current.OpenRouterKeyRef);
        ErrorText = detail;
        Append(last == null ? "项目" : WorkspaceProgress.Name(last.Stage), detail, true);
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
                Fail("无法打开资源管理器，请检查文件位置。");
        }
        catch (Exception ex) { Fail(ex.Message); }
    }
}
