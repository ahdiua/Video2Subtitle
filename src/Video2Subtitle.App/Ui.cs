using Microsoft.UI.Xaml;
using Video2Subtitle.App.ViewModels;

namespace Video2Subtitle.App;

/// <summary>供 x:Bind 函数绑定使用的小工具，避免为简单映射写转换器。</summary>
public static class Ui
{
    public static Visibility Show(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility Hide(bool value) => value ? Visibility.Collapsed : Visibility.Visible;

    public static Visibility ShowText(string? value) => string.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible;

    public static Visibility ShowStage(StageVisualState state, StageVisualState target) =>
        state == target ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility HideStage(StageVisualState state, StageVisualState target) =>
        state == target ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>未开始的阶段整体压暗，让视线落在正在做和做完的部分。</summary>
    public static double StageOpacity(StageVisualState state) => state == StageVisualState.Pending ? 0.4 : 1;

    public static double Percent(double fraction) => double.IsNaN(fraction) ? 0 : fraction * 100;

    public static bool IsIndeterminate(double fraction) => double.IsNaN(fraction);
}
