using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;
using Video2Subtitle.App.Views;
using Video2Subtitle.App.Services;
using Video2Subtitle.App.ViewModels;
using Video2Subtitle.Core.Workspace;
using Video2Subtitle.Core.Players;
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
    internal VideoSurface Surface { get; }

    public MainWindow()
    {
        InitializeComponent();
        App.Get<PageNavigation>().Requested += (page, search) =>
        {
            NavBar.SelectedItem = page == "editor" ? NavEditor : NavProject;
            if (search != null) App.Get<EditorViewModel>().SearchForSource(search);
        };

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));

        RootGrid.ActualThemeChanged += (_, _) => UpdateCaptionButtons();
        var preferences = App.Get<SettingsViewModel>();
        void UpdateTheme() => ApplyTheme(Environment.GetEnvironmentVariable("V2S_THEME") switch
        {
            "Light" => ElementTheme.Light, "Dark" => ElementTheme.Dark,
            _ => preferences.ThemeIndex switch { 1 => ElementTheme.Light, 2 => ElementTheme.Default, _ => ElementTheme.Dark }
        });
        UpdateTheme();
        preferences.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(preferences.ThemeIndex)) UpdateTheme(); };
        AppWindow.Closing += OnClosing;
        Closed += (_, _) => Application.Current.Exit();

        SizeWindow(1440, 900, minWidth: 1024, minHeight: 680);
        Surface = new(WindowNative.GetWindowHandle(this));
        // 开发期可用 V2S_PAGE 指定初始页面，便于截图自查
        switch (Environment.GetEnvironmentVariable("V2S_PAGE"))
        {
            case "editor": NavBar.SelectedItem = NavEditor; break;
            case "bible": NavBar.SelectedItem = NavBible; break;
            case "settings": SettingsButton_Click(this, new RoutedEventArgs()); break;
            default: NavBar.SelectedItem = NavProject; break;
        }
    }

    private bool closing, readyToClose;

    private async void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (readyToClose) return;
        Surface.Suspend(true);
        args.Cancel = true;
        if (closing) return;
        closing = true;
        try
        {
            var host = App.Get<PipelineHost>();
            if (host.Active is { } active)
            {
                if (!await DesktopDialogs.ShowAsync(AppText.Get("StopProcessingAndExit"), AppText.Get("YourProgressIsSavedYouCanResumeNext"), AppText.Get("StopAndExit"))) return;
                host.Cancel();
                try { await active.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (OperationCanceledException) { }
                catch (TimeoutException) { throw new InvalidOperationException(AppText.Get("CancellationIsInProgressWaitForThePending")); }
            }
            await CommitFocusedInputAsync();
            await App.Get<WorkspaceSettings>().FlushAsync(CancellationToken.None);
            var editor = App.Get<EditorViewModel>();
            async Task StopPlayersAsync()
            {
                await editor.ClosePlayerAsync();
                await Surface.WaitForRetiredAsync();
            }
            if (!await PreviewShutdown.CloseWindowAsync(editor.OwnedExternalPlayer, StopPlayersAsync, VideoSurfaceLifetime.ShutdownTimeout))
            {
                // 常规 Close 会级联销毁子 HWND。已保存数据，直接结束进程交由系统统一回收。
                Environment.Exit(0);
                return;
            }
            Surface.Dispose();
            readyToClose = true;
            DispatcherQueue.TryEnqueue(Close);
        }
        catch (Exception ex)
        {
            var settings = App.Get<WorkspaceSettings>();
            settings.SetClosing(false);
            await DesktopDialogs.ShowAsync(AppText.Get("CouldnTCloseTheWindow"), SettingsChecks.Redact(ex.Message, settings.Current));
        }
        finally
        {
            closing = false;
            if (!readyToClose) Surface.Suspend(false);
        }
    }

    // 点关闭按钮不会让输入框失焦，按 LostFocus 提交的绑定（设置页、时间码）会漏掉最后一次输入，
    // 而 FlushAsync 一开始就冻结设置。先把焦点移到设置按钮，等原控件的 LostFocus 跑完：
    // 绑定和 NumberBox 的处理器注册得更早，会先于这里执行。
    private async Task CommitFocusedInputAsync()
    {
        if (FocusManager.GetFocusedElement(Content.XamlRoot) is not Control focused || focused == SettingsButton) return;
        var lost = new TaskCompletionSource();
        void Done(object sender, RoutedEventArgs e) => lost.TrySetResult();
        focused.LostFocus += Done;
        try
        {
            if ((await FocusManager.TryFocusAsync(SettingsButton, FocusState.Programmatic)).Succeeded)
                await Task.WhenAny(lost.Task, Task.Delay(500));
        }
        finally { focused.LostFocus -= Done; }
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
            Navigate(NavPages[index].Page, effect);
        }
    }

    // WinUI 横向滑动：新页先透明 150 ms 等旧页淡出，再用 300 ms 滑入
    private static readonly TimeSpan SlideTransition = TimeSpan.FromMilliseconds(450);

    private void Navigate(Type page, SlideNavigationTransitionEffect effect)
    {
        Surface.HoldFor(SlideTransition);
        RootFrame.Navigate(page, null, new SlideNavigationTransitionInfo { Effect = effect });
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        if (RootFrame.CurrentSourcePageType == typeof(SettingsPage))
        {
            return;
        }

        NavBar.SelectedItem = null;
        _navIndex = NavPages.Length;
        Navigate(typeof(SettingsPage), SlideNavigationTransitionEffect.FromRight);
    }

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(nint hwnd);
}
