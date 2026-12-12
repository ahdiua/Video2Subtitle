using Microsoft.UI.Xaml;
using Video2Subtitle.App.ViewModels;

namespace Video2Subtitle.App;

/// <summary>供 x:Bind 函数绑定使用的小工具，避免为简单映射写转换器。</summary>
public static class Ui
{
    public static Visibility Show(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility Hide(bool value) => value ? Visibility.Collapsed : Visibility.Visible;

    public static Visibility ShowText(string? value) => string.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible;

    public static Visibility HideText(string? value) => string.IsNullOrEmpty(value) ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>文字非空且条件成立时显示。</summary>
    public static Visibility ShowTextIf(string? value, bool condition) =>
        condition && !string.IsNullOrEmpty(value) ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>文字非空、且另一段文字为空时显示（避免两条提示重复同一句话）。</summary>
    public static Visibility ShowTextUnless(string? value, string? other) =>
        !string.IsNullOrEmpty(value) && string.IsNullOrEmpty(other) ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>条件成立、或文字非空时显示（分组本该隐藏，但里面还有要处理的错误）。</summary>
    public static Visibility ShowOr(bool value, string? text) =>
        value || !string.IsNullOrEmpty(text) ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>有选中、且只选了一条。</summary>
    public static Visibility ShowSingle(bool hasSelection, bool multiple) =>
        hasSelection && !multiple ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>条件成立、且排除条件不成立时显示。</summary>
    public static Visibility ShowUnless(bool value, bool exclude) =>
        value && !exclude ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>条件成立、且例外条件不成立时隐藏。</summary>
    public static Visibility HideUnless(bool value, bool exception) =>
        value && !exception ? Visibility.Collapsed : Visibility.Visible;

    public static bool Not(bool value) => !value;

    /// <summary>下拉框选了「关闭」以外的项（索引大于 0）时显示。</summary>
    public static Visibility ShowPositive(int index) => index > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>可空的绝对毫秒显示为时间码，空值显示空串（输入框出占位提示）。</summary>
    public static string OptionalTimecode(long? ms) => ms is { } value ? Timecode.Format(value) : "";

    /// <summary>失效的条目（如视频已移走的最近项目）压暗显示。</summary>
    public static double Dim(bool value) => value ? 0.45 : 1;

    public static Visibility ShowStage(StageVisualState state, StageVisualState target) =>
        state == target ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility HideStage(StageVisualState state, StageVisualState target) =>
        state == target ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>未开始的阶段整体压暗，让视线落在正在做和做完的部分；需要重跑的稍暗。</summary>
    public static double StageOpacity(StageVisualState state) => state switch
    {
        StageVisualState.Pending or StageVisualState.Skipped => 0.4,
        StageVisualState.Stale => 0.7,
        _ => 1,
    };

    public static double Percent(double fraction) => double.IsNaN(fraction) ? 0 : fraction * 100;

    public static bool IsIndeterminate(double fraction) => double.IsNaN(fraction);
}
