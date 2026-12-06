using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Video2Subtitle.App.ViewModels;

namespace Video2Subtitle.App.Views;

public sealed partial class EditorPage : Page
{
    public EditorPage()
    {
        InitializeComponent();
        Loaded += (_, _) => { ViewModel.PropertyChanged += ViewModel_PropertyChanged; SyncSelection(); };
        Unloaded += (_, _) => ViewModel.PropertyChanged -= ViewModel_PropertyChanged;
    }

    public EditorViewModel ViewModel { get; } = App.Get<EditorViewModel>();

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(EditorViewModel.SelectedCue))
        {
            SyncSelection();
        }
    }

    private bool _selectingFromList;

    // VM 改了选中项（如片轴跳转）时同步到表格；用户在表格里点的不滚动
    private void SyncSelection()
    {
        if (!ReferenceEquals(CueList.SelectedItem, ViewModel.SelectedCue))
        {
            CueList.SelectedItem = ViewModel.SelectedCue;
        }

        if (!_selectingFromList && ViewModel.SelectedCue is { } cue)
        {
            // 选中行上方留 3 行上下文，校对时能看到前文
            var index = ViewModel.Cues.IndexOf(cue);
            CueList.ScrollIntoView(ViewModel.Cues[Math.Max(0, index - 3)], ScrollIntoViewAlignment.Leading);
        }
    }

    private void CueList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CueList.SelectedItem is CueRowViewModel cue && !ReferenceEquals(cue, ViewModel.SelectedCue))
        {
            _selectingFromList = true;
            try
            {
                ViewModel.SelectedCue = cue;
            }
            finally
            {
                _selectingFromList = false;
            }
        }
    }

    private void Strip_SeekRequested(object? sender, long ms) => ViewModel.SeekToCommand.Execute(ms);

    private void SplitButton_Click(object sender, RoutedEventArgs e) => ViewModel.SplitAtCommand.Execute(SourceBox.SelectionStart);
}
