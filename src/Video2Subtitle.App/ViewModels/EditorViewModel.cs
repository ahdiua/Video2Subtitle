using System.Globalization;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Video2Subtitle.App.Controls;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.App.ViewModels;

// 绑定契约：页面 XAML 按名字绑定这些属性和命令，改名时要同步修改对应页面。

public sealed partial class CueRowViewModel : ObservableObject
{
    [ObservableProperty] public partial int Index { get; set; }
    public int Id { get; init; }
    internal (Cue? Cue, long? PreviousEnd, SegmentationOptions? Timing, bool Chinese, SubtitleLayout Layout) Assessment { get; set; }
    [ObservableProperty] public partial bool IsEdited { get; set; }
    [ObservableProperty] public partial bool IsRetranslating { get; set; }
    public bool HasTranslation => !string.IsNullOrWhiteSpace(Translation);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StartText), nameof(EndText), nameof(DurationText))]
    public partial long StartMs { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EndText), nameof(DurationText))]
    public partial long EndMs { get; set; }

    [ObservableProperty]
    public partial string Source { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTranslation))]
    public partial string Translation { get; set; } = "";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasAnnotation))]
    public partial string AnnotationText { get; set; } = "";
    public bool HasAnnotation => !string.IsNullOrWhiteSpace(AnnotationText);
    [ObservableProperty] public partial bool AnnotationRight { get; set; }
    [ObservableProperty] public partial long? AnnotationStartMs { get; set; }
    [ObservableProperty] public partial long? AnnotationEndMs { get; set; }

    /// <summary>需要处理的问题（读速过快、超长、未译、识别存疑等），没有则为 null。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasIssue))]
    public partial string? Issue { get; set; }

    /// <summary>翻译模型给出的原文修正建议（src_fix），例如把「明けて確かめる」改成「開けて確かめる」。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSourceFix))]
    public partial string? SourceFix { get; set; }

    public bool HasIssue => !string.IsNullOrEmpty(Issue);

    public bool HasSourceFix => !string.IsNullOrEmpty(SourceFix);

    public string StartText => Timecode.Format(StartMs);

    public string EndText => Timecode.Format(EndMs);

    public string DurationText => AppText.Format("CueDurationSeconds", (EndMs - StartMs) / 1000.0);
}

public static class Timecode
{
    /// <summary>「16:21.40」；超过一小时为「1:16:21.40」。</summary>
    public static string Format(long ms)
    {
        var t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        var cs = t.Milliseconds / 10;
        return t.TotalHours >= 1
            ?
            string.Create(CultureInfo.CurrentUICulture, $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}.{cs:00}")
            :
            string.Create(CultureInfo.CurrentUICulture, $"{t.Minutes:00}:{t.Seconds:00}.{cs:00}");
    }
}

public sealed partial class EditorViewModel : ObservableObject
{
    public ObservableCollection<CueRowViewModel> Cues { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(PlayheadMs), nameof(PlayerPositionMs), nameof(SelectionTitle), nameof(SelectionRange))]
    public partial CueRowViewModel? SelectedCue { get; set; }

    public bool HasSelection => SelectedCue is not null;

    public long PlayheadMs => PlayerPositionMs;

    public string SelectionTitle => HasMultipleSelection ? AppText.Format("Selected", buffer.Selection.Length) : SelectedCue is { } c ? AppText.Format("Cue", c.Index) : "";

    public string SelectionRange => SelectedCue is { } c ? $"{c.StartText}  →  {c.EndText}" : "";

    // ---- 片轴 ----
    [ObservableProperty]
    public partial long DurationMs { get; set; }

    [ObservableProperty]
    public partial byte[]? Density { get; set; }

    [ObservableProperty]
    public partial TimeRangeMs[] Speech { get; set; } = [];

    [ObservableProperty]
    public partial TimeRangeMs[] Translated { get; set; } = [];

    // ---- 筛选与状态 ----
    [ObservableProperty]
    public partial string SearchText { get; set; } = "";

    [ObservableProperty]
    public partial bool ShowIssuesOnly { get; set; }

    [ObservableProperty]
    public partial string CountText { get; set; } = "";

    [ObservableProperty]
    public partial string IssueCountText { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVideoLoaded))]
    public partial bool IsMpvConnected { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MpvStatusText))]
    public partial string PlayerStatusText { get; set; } = AppText.Get("VideoPlaybackIsUnavailableWithSampleData");
    public string MpvStatusText => PlayerStatusText;

    [ObservableProperty]
    public partial string SavedText { get; set; } = "";

    // ---- 命令（逻辑由 codex 实现） ----
    /// <summary>片轴点击/拖动：选中该时刻所在或之后最近的一条，并让 mpv 跳转。</summary>
    [RelayCommand]
    private void SeekTo(long ms)
    {
        SelectedCue = Cues.FirstOrDefault(c => c.EndMs > ms) ?? Cues.LastOrDefault();
        if (IsMpvConnected) ScheduleSeek(ms);
    }

}
