using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Video2Subtitle.App.ViewModels;

namespace Video2Subtitle.App.Views;

public sealed partial class SettingsPage : Page
{
    private readonly FrameworkElement[] sections;
    private bool syncingIndex;

    public SettingsPage()
    {
        InitializeComponent();
        sections = [SectionAppearance, SectionStt, SectionLlm, SectionTiming, SectionTools];

        Loaded += (_, _) =>
        {
            // 主题选项反映窗口当前的选择；之后改动立即作用到窗口根元素，
            // 标题栏按钮由 MainWindow 跟随实际主题自行更新
            ViewModel.PropertyChanged -= ViewModel_PropertyChanged;
            ViewModel.ThemeIndex = WindowRoot?.RequestedTheme switch
            {
                ElementTheme.Light => 1,
                ElementTheme.Default => 2,
                _ => 0,
            };
            ViewModel.PropertyChanged += ViewModel_PropertyChanged;
            SelectIndex(0);
            // 开发期：V2S_DEMO=batch 预选批量翻译；V2S_SECTION 跳到指定分节，便于截图自查
            if (Environment.GetEnvironmentVariable("V2S_DEMO") == "batch")
            {
                ViewModel.TranslationModeIndex = 1;
            }
            if (int.TryParse(Environment.GetEnvironmentVariable("V2S_SECTION"), out var section) && section > 0 && section < sections.Length)
            {
                DispatcherQueue.TryEnqueue(() => SectionIndex.SelectedIndex = section);
            }
        };
    }

    public SettingsViewModel ViewModel { get; } = SampleData.Settings();

    private FrameworkElement? WindowRoot => XamlRoot?.Content as FrameworkElement;

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.ThemeIndex))
        {
            if (WindowRoot is { } root)
            {
                root.RequestedTheme = ViewModel.ThemeIndex switch
                {
                    1 => ElementTheme.Light,
                    2 => ElementTheme.Default,
                    _ => ElementTheme.Dark,
                };
            }
        }
    }

    // 点索引：把对应分节滚到顶部
    private void SectionIndex_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (syncingIndex || SectionIndex.SelectedIndex < 0)
        {
            return;
        }

        var target = sections[SectionIndex.SelectedIndex];
        var y = target.TransformToVisual(Form).TransformPoint(default).Y;
        FormScroller.ChangeView(null, Math.Max(0, y - 32), null);
    }

    // 滚动时：索引跟着高亮当前分节
    private void FormScroller_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        var offset = FormScroller.VerticalOffset;
        var current = 0;
        for (var i = 0; i < sections.Length; i++)
        {
            if (sections[i].TransformToVisual(Form).TransformPoint(default).Y - 80 <= offset)
            {
                current = i;
            }
        }

        // 滚到底时最后一节可能到不了顶部
        if (offset >= FormScroller.ScrollableHeight - 1 && FormScroller.ScrollableHeight > 0)
        {
            current = sections.Length - 1;
        }

        SelectIndex(current);
    }

    private void SelectIndex(int index)
    {
        if (SectionIndex.SelectedIndex == index)
        {
            return;
        }

        syncingIndex = true;
        SectionIndex.SelectedIndex = index;
        syncingIndex = false;
    }
}