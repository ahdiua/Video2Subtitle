using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Video2Subtitle.App.Views;
using Windows.UI;
using WinRT.Interop;

namespace Video2Subtitle.App;

public sealed partial class MainWindow : Window
{
    private static readonly (string Tag, Type Page)[] NavPages =
    [
        ("project", typeof(ProjectPage)),
        ("editor", typeof(EditorPage)),
        ("bible", typeof(BiblePage)),
    ];

    private int _navIndex = -1;

    public MainWindow()
    {
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));

        RootGrid.ActualThemeChanged += (_, _) => UpdateCaptionButtons();
        // 开发期可用环境变量指定初始主题；运行中由设置页切换
        ApplyTheme(Environment.GetEnvironmentVariable("V2S_THEME") switch
        {
            "Light" => ElementTheme.Light,
            _ => ElementTheme.Dark,
        });

        SizeWindow(1440, 900, minWidth: 1024, minHeight: 680);
        // 开发期可用 V2S_PAGE 指定初始页面，便于截图自查
        switch (Environment.GetEnvironmentVariable("V2S_PAGE"))
        {
            case "editor": NavBar.SelectedItem = NavEditor; break;
            case "bible": NavBar.SelectedItem = NavBible; break;
            case "settings": SettingsButton_Click(this, new RoutedEventArgs()); break;
            default: NavBar.SelectedItem = NavProject; break;
        }
    }

    public void ApplyTheme(ElementTheme theme)
    {
        RootGrid.RequestedTheme = theme;
        UpdateCaptionButtons();
    }

    // 标题栏系统按钮不跟随 XAML 主题，按实际主题手动配色
    private void UpdateCaptionButtons()
    {
        var dark = RootGrid.ActualTheme != ElementTheme.Light;
        var tb = AppWindow.TitleBar;
        tb.ButtonBackgroundColor = Colors.Transparent;
        tb.ButtonInactiveBackgroundColor = Colors.Transparent;
        tb.ButtonForegroundColor = dark ? Rgb(0x9C9DA5) : Rgb(0x5A5D66);
        tb.ButtonInactiveForegroundColor = dark ? Rgb(0x686A72) : Rgb(0x8B8E97);
        tb.ButtonHoverBackgroundColor = dark ? Rgb(0x2A2E37) : Rgb(0xDADCE2);
        tb.ButtonHoverForegroundColor = dark ? Rgb(0xECE9E2) : Rgb(0x18191D);
        tb.ButtonPressedBackgroundColor = dark ? Rgb(0x20232A) : Rgb(0xCFD1D8);
        tb.ButtonPressedForegroundColor = dark ? Rgb(0xECE9E2) : Rgb(0x18191D);
    }

    private static Color Rgb(uint rgb) =>
        Color.FromArgb(0xFF, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    private void SizeWindow(int width, int height, int minWidth, int minHeight)
    {
        var scale = GetDpiForWindow(WindowNative.GetWindowHandle(this)) / 96.0;
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        var w = Math.Min((int)(width * scale), area.Width);
        var h = Math.Min((int)(height * scale), area.Height);
        AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(
            area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h));
        if (AppWindow.Presenter is OverlappedPresenter p)
        {
            p.PreferredMinimumWidth = (int)(minWidth * scale);
            p.PreferredMinimumHeight = (int)(minHeight * scale);
        }
    }

    private void NavBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        var tag = sender.SelectedItem?.Tag as string;
        var index = Array.FindIndex(NavPages, p => p.Tag == tag);
        if (index < 0)
        {
            return;
        }

        // 方向跟随标签顺序：往右的标签从右侧滑入
        var effect = index >= _navIndex ? SlideNavigationTransitionEffect.FromRight : SlideNavigationTransitionEffect.FromLeft;
        _navIndex = index;
        if (RootFrame.CurrentSourcePageType != NavPages[index].Page)
        {
            RootFrame.Navigate(NavPages[index].Page, null, new SlideNavigationTransitionInfo { Effect = effect });
        }
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        if (RootFrame.CurrentSourcePageType == typeof(SettingsPage))
        {
            return;
        }

        NavBar.SelectedItem = null;
        _navIndex = NavPages.Length;
        RootFrame.Navigate(typeof(SettingsPage), null, new SlideNavigationTransitionInfo { Effect = SlideNavigationTransitionEffect.FromRight });
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);
}
