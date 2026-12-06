using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Video2Subtitle.App.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace Video2Subtitle.App.Views;

public sealed partial class ProjectPage : Page
{
    public ProjectPage()
    {
        InitializeComponent();
        // VM 是单例，页面每次导航都会重建，订阅随页面加载和卸载成对出现
        Loaded += (_, _) =>
        {
            ViewModel.Log.CollectionChanged += Log_CollectionChanged;
            UpdateLogPlaceholder();
        };
        Unloaded += (_, _) => ViewModel.Log.CollectionChanged -= Log_CollectionChanged;
    }

    public ProjectViewModel ViewModel { get; } = App.Get<ProjectViewModel>();

    private void Log_CollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => UpdateLogPlaceholder();

    private void UpdateLogPlaceholder()
    {
        var empty = ViewModel.Log.Count == 0;
        LogPlaceholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        LogList.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void Recent_ItemClick(object sender, ItemClickEventArgs args)
    {
        if (args.ClickedItem is RecentProjectItem item) await ViewModel.OpenVideoCommand.ExecuteAsync(item.VideoPath);
    }

    private void Page_DragOver(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }

        e.AcceptedOperation = DataPackageOperation.Link;
        e.DragUIOverride.IsCaptionVisible = false;
        e.DragUIOverride.IsGlyphVisible = false;
        DropHint.Visibility = Visibility.Visible;
    }

    private void Page_DragLeave(object sender, DragEventArgs e) => DropHint.Visibility = Visibility.Collapsed;

    private async void Page_Drop(object sender, DragEventArgs e)
    {
        DropHint.Visibility = Visibility.Collapsed;
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }

        var items = await e.DataView.GetStorageItemsAsync();
        if (items.OfType<StorageFile>().FirstOrDefault() is { } file)
        {
            await ViewModel.OpenVideoCommand.ExecuteAsync(file.Path);
        }
    }
}
