using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Video2Subtitle.App.Controls;
using Video2Subtitle.Core.Export;
using Video2Subtitle.Core.Models;

namespace Video2Subtitle.App.ViewModels;

// 绑定契约：页面 XAML 按名字绑定这些属性和命令，改名时要同步修改对应页面。

public enum StageVisualState
{
    Pending,
    Running,
    Done,
    Failed,
    Skipped,
    Stopped,
    Stale,
}

public sealed partial class StageItemViewModel : ObservableObject
{
    public required int Index { get; init; }

    public required string Name { get; init; }

    public required StageName Stage { get; init; }

    public required IAsyncRelayCommand RerunCommand { get; init; }

    [ObservableProperty]
    public partial bool IsRerunnable { get; set; }

    [ObservableProperty]
    public partial StageVisualState State { get; set; }

    /// <summary>0–1；NaN 表示进度不确定。</summary>
    [ObservableProperty]
    public partial double Progress { get; set; }

    /// <summary>右侧说明：完成时显示耗时，进行中显示「15 / 24 批」等。</summary>
    [ObservableProperty]
    public partial string Detail { get; set; } = "";
}

public sealed record RecentProjectItem(string Title, string Summary, string When, string VideoPath, bool Missing = false);
public sealed record ProjectLogLine(string Time, string Stage, string Message, bool IsError);

public sealed partial class ProjectViewModel : ObservableObject
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsHomeVisible))]
    public partial bool HasProject { get; set; }

    /// <summary>已打开项目时临时回到主页（最近项目），项目本身保持打开。</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsHomeVisible))]
    public partial bool ShowHome { get; set; }

    public bool IsHomeVisible => !HasProject || ShowHome;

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
    public string[] Presets { get; } = [AppText.Get("Anime"), AppText.Get("Lecture")];

    [ObservableProperty]
    public partial int PresetIndex { get; set; }

    [ObservableProperty]
    public partial string[] AudioTracks { get; set; } = [];

    [ObservableProperty]
    public partial int AudioTrackIndex { get; set; }

    public ObservableCollection<string> SourceLanguages { get; } = [AppText.Get("DetectAutomatically"), AppText.Get("Japanese"), AppText.Get("English"), AppText.Get("Chinese")];

    [ObservableProperty]
    public partial int SourceLanguageIndex { get; set; }

    public ObservableCollection<string> TargetLanguages { get; } = [AppText.Get("SimplifiedChinese"), AppText.Get("TraditionalChinese")];

    [ObservableProperty]
    public partial int TargetLanguageIndex { get; set; }

    public string[] Layouts { get; } = [AppText.Get("TranslationFirst"), AppText.Get("SourceFirst"), AppText.Get("TranslationOnly"), AppText.Get("SourceOnly")];

    [ObservableProperty]
    public partial int LayoutIndex { get; set; }

    public string[] Styles { get; } = [.. AssStyle.PresetIds.Select(id =>
        AppText.Get("SubtitleStyle" + CultureInfo.InvariantCulture.TextInfo.ToTitleCase(id["ass-".Length..])))];

    [ObservableProperty]
    public partial int StyleIndex { get; set; }

    [ObservableProperty]
    public partial string StyleFontsText { get; set; } = "";

    [ObservableProperty]
    public partial string StyleFontNotesText { get; set; } = "";

    [ObservableProperty]
    public partial bool ExportAss { get; set; } = true;

    [ObservableProperty]
    public partial bool ExportSrt { get; set; }

    [ObservableProperty]
    public partial string SttModelText { get; set; } = "";

    [ObservableProperty]
    public partial string LlmModelText { get; set; } = "";

    [ObservableProperty]
    public partial string AnalyzeModelText { get; set; } = "";

    [ObservableProperty]
    public partial string AnnotationModelText { get; private set; } = "";

    // ---- 运行状态 ----
    [ObservableProperty]
    public partial bool IsRunning { get; set; }

    [ObservableProperty]
    public partial string ElapsedText { get; set; } = "";

    [ObservableProperty]
    public partial string CostText { get; set; } = "";

    /// <summary>主按钮文字：「开始处理」或从中断处「继续处理」。</summary>
    [ObservableProperty]
    public partial string StartText { get; set; } = AppText.Get("StartProcessing");

    public ObservableCollection<RecentProjectItem> Recent { get; } = [];

}
