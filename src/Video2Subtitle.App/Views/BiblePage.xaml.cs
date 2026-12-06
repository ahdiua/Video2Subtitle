using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Video2Subtitle.App.ViewModels;

namespace Video2Subtitle.App.Views;

public sealed partial class BiblePage : Page
{
    public BiblePage()
    {
        InitializeComponent();
    }

    public BibleViewModel ViewModel { get; } = App.Get<BibleViewModel>();

    // ItemsRepeater 会把行数据设为 DataContext，删除按钮从这里取行
    private void RemoveCharacter_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is CharacterRow row)
        {
            ViewModel.RemoveCharacterCommand.Execute(row);
        }
    }

    private void ShowInEditor_Click(object sender, RoutedEventArgs e) =>
        ViewModel.ShowInEditorCommand.Execute((sender as FrameworkElement)?.DataContext);

    private void RemoveTerm_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TermRow row)
        {
            ViewModel.RemoveTermCommand.Execute(row);
        }
    }
}
