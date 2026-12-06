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
    }

    // 接入 DI 之前先用样例数据，codex 接入时改为从容器取同一实例
    public ProjectViewModel ViewModel { get; } = SampleData.Project();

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
