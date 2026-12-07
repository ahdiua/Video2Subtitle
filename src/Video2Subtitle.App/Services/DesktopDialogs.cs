using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinRT.Interop;
using Video2Subtitle.Core.Workspace;
using Pickers = Microsoft.Windows.Storage.Pickers;

namespace Video2Subtitle.App.Services;

internal static class DesktopDialogs
{
    private static readonly SemaphoreSlim dialogs = new(1);
    private sealed class Confirmation { public Action? Accepted { get; set; } }
    private static Confirmation? latestConfirmation;

    // 窗口原有 Closing 处理器先发起确认，随后调用 FlushAsync。确认返回给窗口前冻结入口。
    public static void TrackWindowClosing(WorkspaceSettings settings, PipelineHost host)
    {
        void Freeze() => settings.SetClosing(true);
        settings.FlushRequested += Freeze;
        settings.ClosingChanged += closing =>
        {
            if (App.Window.Content is FrameworkElement root && root.FindName("RootFrame") is Frame frame)
                frame.IsEnabled = !closing;
        };
        App.Window.AppWindow.Closing += (_, args) =>
        {
            if (!args.Cancel) Freeze();
            else if (host.Active != null && latestConfirmation != null) latestConfirmation.Accepted = Freeze;
        };
    }

    public static async Task<string?> FileAsync(params string[] extensions)
    {
        try
        {
            var picker = new Pickers.FileOpenPicker(App.Window.AppWindow.Id);
            foreach (string extension in extensions) picker.FileTypeFilter.Add(extension);
            return (await picker.PickSingleFileAsync())?.Path;
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.Window));
            foreach (string extension in extensions) picker.FileTypeFilter.Add(extension);
            return (await picker.PickSingleFileAsync())?.Path;
        }
    }

    public static async Task<string?> FolderAsync()
    {
        try { return (await new Pickers.FolderPicker(App.Window.AppWindow.Id).PickSingleFolderAsync())?.Path; }
        catch (Exception ex) when (Unavailable(ex))
        {
            var picker = new Windows.Storage.Pickers.FolderPicker();
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.Window));
            picker.FileTypeFilter.Add("*");
            return (await picker.PickSingleFolderAsync())?.Path;
        }
    }

    private static bool Unavailable(Exception ex) => ex is TypeLoadException or MissingMethodException or NotImplementedException ||
        ex.HResult is unchecked((int)0x80040154) or unchecked((int)0x80004002);

    public static async Task<bool> ShowAsync(string title, string text, string? confirm = null)
    {
        var confirmation = confirm == null ? null : new Confirmation();
        if (confirmation != null) latestConfirmation = confirmation;
        await dialogs.WaitAsync();
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = App.Window.Content.XamlRoot, Title = title, Content = text,
                CloseButtonText = confirm == null ? AppText.Get("Close") : AppText.Get("Back"), PrimaryButtonText = confirm ?? "",
                DefaultButton = ContentDialogButton.Close
            };
            bool accepted = await dialog.ShowAsync() == ContentDialogResult.Primary;
            if (accepted) confirmation?.Accepted?.Invoke();
            return accepted;
        }
        finally
        {
            if (ReferenceEquals(latestConfirmation, confirmation)) latestConfirmation = null;
            dialogs.Release();
        }
    }
}
