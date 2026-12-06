using System.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Video2Subtitle.App.Services;
using Video2Subtitle.App.ViewModels;
using Video2Subtitle.Core.Players;
using Windows.Foundation;

namespace Video2Subtitle.App.Controls;

// 此元素只提供位置、尺寸和页面生命期。空白底色与操作按钮由页面提供。
public sealed partial class VideoHost : FrameworkElement
{
    private VideoSurface? surface;
    private EditorViewModel? editor;
    private XamlRoot? root;
    private DispatcherQueueTimer? timer;
    private VideoBounds? previous;
    private bool covered;

    public VideoHost()
    {
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += (_, _) => Update(false);
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => Update(false));
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        surface = App.Window.Surface;
        surface.Host = this;
        editor = App.Get<EditorViewModel>();
        root = XamlRoot;
        root.Changed += RootChanged;
        LayoutUpdated += LayoutChanged;
        editor.PropertyChanged += PlayerChanged;
        timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(100);
        timer.Tick += Tick;
        Update(true);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (timer != null) { timer.Stop(); timer.Tick -= Tick; timer = null; }
        LayoutUpdated -= LayoutChanged;
        if (root != null) root.Changed -= RootChanged;
        if (editor != null) editor.PropertyChanged -= PlayerChanged;
        if (surface?.Host == this)
        {
            surface.Host = null;
            surface.Hide();
            editor?.SetVideoHost(0);
        }
        root = null;
        editor = null;
        surface = null;
        previous = null;
    }

    private void Tick(DispatcherQueueTimer sender, object args) => Update(true);
    private void LayoutChanged(object? sender, object e) => Update(false);
    private void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => Update(true);
    private void PlayerChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(EditorViewModel.IsVideoLoaded) or nameof(EditorViewModel.IsEmbeddedPlayer)) Update(true);
    }

    internal void RefreshSurface() => Update(true);

    internal void TogglePlayback()
    {
        if (surface?.Host == this && !covered && editor?.TogglePauseCommand.CanExecute(null) == true)
            editor.TogglePauseCommand.Execute(null);
    }

    private bool VisibleInPage()
    {
        DependencyObject? page = null;
        for (DependencyObject? element = this; element != null; element = VisualTreeHelper.GetParent(element))
        {
            if (element is UIElement { Visibility: Visibility.Collapsed }) return false;
            if (element is Page) page = element;
            if (element is Frame frame && page != null && !Equals(frame.Content, page)) return false;
        }
        return true;
    }

    private VideoBounds Bounds(UIElement element, double width, double height)
    {
        var rect = element.TransformToVisual(null).TransformBounds(new Rect(0, 0, width, height));
        return VideoBounds.FromLayout(rect.X, rect.Y, rect.Width, rect.Height, root!.RasterizationScale);
    }

    private bool PopupIntersects(VideoBounds video)
    {
        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root))
        {
            if (!popup.IsOpen || popup.Child is not FrameworkElement child || child.Visibility != Visibility.Visible) continue;
            if (video.Intersects(Bounds(child, child.ActualWidth, child.ActualHeight))) return true;
        }
        return false;
    }

    private void Update(bool checkPopups)
    {
        if (surface?.Host != this || editor == null || root == null || timer == null) return;
        var bounds = IsLoaded && root.IsHostVisible && editor.IsEmbeddedPlayer && ActualWidth > 0 && ActualHeight > 0 && VisibleInPage()
            ? Bounds(this, ActualWidth, ActualHeight) : default;
        if (!bounds.HasArea)
        {
            timer.Stop();
            surface.Hide();
            previous = null;
            editor.SetVideoHost(0);
            return;
        }

        if (editor.IsVideoLoaded)
        {
            if (checkPopups || bounds != previous || !timer.IsRunning) covered = PopupIntersects(bounds);
            if (!timer.IsRunning) timer.Start();
        }
        else timer.Stop();
        previous = bounds;
        surface.Place(bounds, editor.IsVideoLoaded && !covered);
        editor.SetVideoHost(surface.Handle);
    }
}
