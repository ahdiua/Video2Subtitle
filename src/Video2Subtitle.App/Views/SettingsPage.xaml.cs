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

    public SettingsViewModel ViewModel { get; } = App.Get<SettingsViewModel>();

    // 密钥原文只经过命令参数，用完立即清空输入框，不绑定到 VM
    private void SaveOpenRouterKey_Click(object sender, RoutedEventArgs e) => SaveKey(OpenRouterKeyBox, ViewModel.SaveOpenRouterKeyCommand);

    private void SaveAiStudioKey_Click(object sender, RoutedEventArgs e) => SaveKey(AiStudioKeyBox, ViewModel.SaveAiStudioKeyCommand);

    private static void SaveKey(PasswordBox box, System.Windows.Input.ICommand command)
    {
        if (box.Password.Length > 0)
        {
            command.Execute(box.Password);
        }

        box.Password = "";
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
