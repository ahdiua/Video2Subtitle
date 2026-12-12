using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Video2Subtitle.App.ViewModels;

namespace Video2Subtitle.App.Views;

public sealed partial class SettingsPage : Page
{
    private readonly FrameworkElement[] sections;
    private bool syncingIndex;

    public SettingsPage()
    {
        InitializeComponent();
        sections = [SectionAppearance, SectionStt, SectionLlm, SectionTiming, SectionTools, SectionNetwork];

        Loaded += (_, _) =>
        {
            SelectIndex(0);
            // 用户可能在 App 运行期间装好了订阅 CLI
            ViewModel.RefreshCliAvailability();
            // 开发期：V2S_DEMO=batch 预选批量翻译；V2S_SECTION 跳到指定分节，便于截图自查
            if (Environment.GetEnvironmentVariable("V2S_DEMO") == "batch")
            {
                ViewModel.TranslationModeIndex = 1;
            }
            if (int.TryParse(Environment.GetEnvironmentVariable("V2S_SECTION"), out var section) && section > 0 && section < sections.Length)
            {
                DispatcherQueue.TryEnqueue(() => SectionIndex.SelectedIndex = section);
            }

            // V2S_SCROLL：直接滚到指定像素偏移，截长分节的下半部分
            if (double.TryParse(Environment.GetEnvironmentVariable("V2S_SCROLL"), out var scroll) && scroll > 0)
            {
                DispatcherQueue.TryEnqueue(() => FormScroller.ChangeView(null, scroll, null, true));
            }
        };
    }

    public SettingsViewModel ViewModel { get; } = App.Get<SettingsViewModel>();

    // 密钥原文只经过命令参数，用完立即清空输入框，不绑定到 VM
    private void SaveOpenRouterKey_Click(object sender, RoutedEventArgs e) => SaveKey(OpenRouterKeyBox, ViewModel.SaveOpenRouterKeyCommand);

    private void SaveAiStudioKey_Click(object sender, RoutedEventArgs e) => SaveKey(AiStudioKeyBox, ViewModel.SaveAiStudioKeyCommand);

    private void SaveOpenAiKey_Click(object sender, RoutedEventArgs e) => SaveKey(OpenAiKeyBox, ViewModel.SaveOpenAiKeyCommand);

    // 常用地址：按钮的 Tag 是预设本身
    private void OpenAiPreset_Click(object sender, RoutedEventArgs e) =>
        ViewModel.FillOpenAiPresetCommand.Execute((sender as FrameworkElement)?.Tag as Video2Subtitle.Core.Settings.EndpointPreset);

    // DataTemplate 直接绑定路由行。弹出菜单打开时，Target 的 DataContext 可能为空。
    private void ModelList_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not DropDownButton { Tag: LlmRouteRow row } button) return;
        var flyout = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
        var settings = ViewModel;
        int opening = 0;
        flyout.Closed += (_, _) => ++opening;
        flyout.Opening += async (source, _) =>
        {
            if (source is not MenuFlyout menu) return;
            int version = ++opening;
            var provider = row.Provider;
            var fetch = settings.EnsureModelListAsync(row, CancellationToken.None);
            if (!fetch.IsCompleted) FillModelList(menu, row, AppText.Get("FetchingModelList"));
            string error = await fetch;
            // 关闭菜单不取消其他路由共用的查询，也不让旧回调改写再次打开的菜单。
            if (version == opening && provider == row.Provider) FillModelList(menu, row, error);
        };
        button.Flyout = flyout;
    }

    private static void FillModelList(MenuFlyout flyout, LlmRouteRow row, string hint)
    {
        flyout.Items.Clear();
        var models = row.ModelCandidates;
        if (models.Length == 0 && hint.Length == 0)
            hint = row.IsOpenAiCompatible ? AppText.Get("NoModelsAvailableSelectFetchModelListBelow") : AppText.Get("SettingsModelListUnavailable");
        if (hint.Length > 0)
            flyout.Items.Add(new MenuFlyoutItem { Text = hint, IsEnabled = false });

        foreach (string model in models)
        {
            var item = new MenuFlyoutItem { Text = model };
            item.Click += (_, _) => row.Model = model;
            flyout.Items.Add(item);
        }
    }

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
