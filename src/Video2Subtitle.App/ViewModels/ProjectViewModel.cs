using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Video2Subtitle.App.Controls;

namespace Video2Subtitle.App.ViewModels;

// 绑定契约：属性名由 Claude 的 XAML 使用，逻辑由 codex 实现。改名前先同步 docs/UI.md。

public enum StageVisualState
{
    Pending,
    Running,
    Done,
    Failed,
    Skipped,
}

public sealed partial class StageItemViewModel : ObservableObject
{
    public required int Index { get; init; }

    public required string Name { get; init; }

    [ObservableProperty]
    public partial StageVisualState State { get; set; }

    /// <summary>0–1；NaN 表示进度不确定。</summary>
    [ObservableProperty]
    public partial double Progress { get; set; }

    /// <summary>右侧说明：完成时显示耗时，进行中显示「15 / 24 批」等。</summary>
    [ObservableProperty]
    public partial string Detail { get; set; } = "";
}

public sealed record RecentProjectItem(string Title, string Summary, string When, string VideoPath);

public sealed partial class ProjectViewModel : ObservableObject
{
    [ObservableProperty]
    public partial bool HasProject { get; set; }

    [ObservableProperty]
    public partial string Title { get; set; } = "";

    [ObservableProperty]
    public partial string FilePath { get; set; } = "";

    [ObservableProperty]
    public partial string DurationText { get; set; } = "";

    /// <summary>「1920 × 1080  23.976 fps」</summary>
    [ObservableProperty]
    public partial string VideoText { get; set; } = "";

    /// <summary>「日语 AAC 立体声」</summary>
    [ObservableProperty]
    public partial string AudioText { get; set; } = "";

    // ---- 片轴 ----
    [ObservableProperty]
    public partial long DurationMs { get; set; }

    [ObservableProperty]
    public partial TimeRangeMs[] Speech { get; set; } = [];

    /// <summary>vad.json 的逐帧人声概率（0–255），片轴据此画高度。</summary>
    [ObservableProperty]
    public partial byte[]? Density { get; set; }

    [ObservableProperty]
    public partial TimeRangeMs[] Transcribed { get; set; } = [];

    [ObservableProperty]
    public partial TimeRangeMs[] Translated { get; set; } = [];

    public ObservableCollection<StageItemViewModel> Stages { get; } = [];

    // ---- 处理选项 ----
    public string[] Presets { get; } = ["动画电影", "讲座"];

    [ObservableProperty]
    public partial int PresetIndex { get; set; }

    [ObservableProperty]
    public partial string[] AudioTracks { get; set; } = [];

    [ObservableProperty]
    public partial int AudioTrackIndex { get; set; }

    public string[] SourceLanguages { get; } = ["自动检测", "日语", "英语", "中文"];

    [ObservableProperty]
    public partial int SourceLanguageIndex { get; set; }

    public string[] TargetLanguages { get; } = ["简体中文", "繁体中文"];

    [ObservableProperty]
    public partial int TargetLanguageIndex { get; set; }

    public string[] Layouts { get; } = ["译文在上", "原文在上", "仅译文", "仅原文"];

    [ObservableProperty]
    public partial int LayoutIndex { get; set; }

    [ObservableProperty]
    public partial bool ExportAss { get; set; } = true;

    [ObservableProperty]
    public partial bool ExportSrt { get; set; }

    [ObservableProperty]
    public partial string SttModelText { get; set; } = "";

    [ObservableProperty]
    public partial string LlmModelText { get; set; } = "";

    // ---- 运行状态 ----
    [ObservableProperty]
    public partial bool IsRunning { get; set; }

    [ObservableProperty]
    public partial string ElapsedText { get; set; } = "";

    [ObservableProperty]
    public partial string CostText { get; set; } = "";

    /// <summary>主按钮文字：「开始处理」或从中断处「继续处理」。</summary>
    [ObservableProperty]
    public partial string StartText { get; set; } = "开始处理";

    public ObservableCollection<RecentProjectItem> Recent { get; } = [];

    /// <summary>参数为视频路径（拖放时传入）；为 null 时由实现弹出文件选择框。</summary>
    [RelayCommand]
    private Task OpenVideoAsync(string? path) => Task.CompletedTask;

    [RelayCommand]
    private void Start()
    {
    }

    [RelayCommand]
    private void Cancel()
    {
    }
}
