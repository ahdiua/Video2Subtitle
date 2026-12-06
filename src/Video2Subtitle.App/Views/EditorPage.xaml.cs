using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Video2Subtitle.App.ViewModels;
using Windows.System;

namespace Video2Subtitle.App.Views;

public sealed partial class EditorPage : Page
{
    public EditorPage()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            ViewModel.PropertyChanged += ViewModel_PropertyChanged;
            ViewModel.SplitAtCommand.CanExecuteChanged += SplitCanExecuteChanged;
            SyncSelection();
            UpdateSplitButton();
        };
        Unloaded += (_, _) =>
        {
            ViewModel.PropertyChanged -= ViewModel_PropertyChanged;
            ViewModel.SplitAtCommand.CanExecuteChanged -= SplitCanExecuteChanged;
        };
    }

    public EditorViewModel ViewModel { get; } = App.Get<EditorViewModel>();

    private bool _selectingFromList, _syncing;

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(EditorViewModel.SelectedRows) or nameof(EditorViewModel.SelectedCue))
        {
            SyncSelection();
        }
    }

    // VM 改了选中项（片轴跳转、下一处待处理、撤销等）时同步到表格；用户在表格里点的不滚动
    private void SyncSelection()
    {
        var wanted = ViewModel.SelectedRows;
        var current = CueList.SelectedItems.Cast<CueRowViewModel>().ToList();
        if (current.Count != wanted.Count || current.Except(wanted).Any())
        {
            _syncing = true;
            try
            {
                CueList.SelectedItems.Clear();
                foreach (var row in wanted)
                {
                    if (ViewModel.Cues.Contains(row))
                    {
                        CueList.SelectedItems.Add(row);
                    }
                }
            }
            finally
            {
                _syncing = false;
            }
        }

        if (!_selectingFromList && ViewModel.SelectedCue is { } cue && ViewModel.Cues.IndexOf(cue) is var index and >= 0)
        {
            // 选中行上方留 3 行上下文，校对时能看到前文
            CueList.ScrollIntoView(ViewModel.Cues[Math.Max(0, index - 3)], ScrollIntoViewAlignment.Leading);
        }

        UpdateSplitButton();
    }

    private void CueList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing)
        {
            return;
        }

        var selected = CueList.SelectedItems.Cast<CueRowViewModel>().ToList();
        // 主选中项放首位：刚点的那一条；范围选择时沿用原来的主项
        var primary = e.AddedItems.Count == 1 ? e.AddedItems[0] as CueRowViewModel
            : selected.Contains(ViewModel.SelectedCue!) ? ViewModel.SelectedCue : selected.FirstOrDefault();
        if (primary is not null)
        {
            selected.Remove(primary);
            selected.Insert(0, primary);
        }

        _selectingFromList = true;
        try
        {
            ViewModel.SetSelection(selected);
        }
        finally
        {
            _selectingFromList = false;
        }
    }

    private void Strip_SeekRequested(object? sender, long ms) => ViewModel.SeekToCommand.Execute(ms);

    // ---- 拆分：可用性取决于原文框的光标位置 ----
    private void SplitCanExecuteChanged(object? sender, EventArgs e) => UpdateSplitButton();

    private void SourceBox_SelectionChanged(object sender, RoutedEventArgs e) => UpdateSplitButton();

    private void UpdateSplitButton() => SplitButton.IsEnabled = ViewModel.SplitAtCommand.CanExecute(SourceBox.SelectionStart);

    private void SplitButton_Click(object sender, RoutedEventArgs e) => ViewModel.SplitAtCommand.Execute(SourceBox.SelectionStart);

    // ---- 时间框：回车立即生效，Esc 放弃输入 ----
    private void TimeBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (sender is not TextBox box)
        {
            return;
        }

        // 输入中暂停跟随播放，免得还没提交就被换到别的条目
        ViewModel.NotifyEditing();
        if (e.Key == VirtualKey.Enter)
        {
            if (box == StartBox)
            {
                ViewModel.EditStartText = box.Text;
            }
            else
            {
                ViewModel.EditEndText = box.Text;
            }

            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Escape)
        {
            box.Text = box == StartBox ? ViewModel.EditStartText : ViewModel.EditEndText;
            e.Handled = true;
        }
    }

    // ---- 快捷键 ----
    private void Undo_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) =>
        args.Handled = Run(ViewModel.UndoCommand);

    private void Redo_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) =>
        args.Handled = Run(ViewModel.RedoCommand);

    private void NextIssue_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) =>
        args.Handled = Run(ViewModel.NextIssueCommand);

    private void PreviousIssue_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) =>
        args.Handled = Run(ViewModel.PreviousIssueCommand);

    private void Delete_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) =>
        args.Handled = Run(ViewModel.DeleteCommand);

    private void NextCue_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) =>
        args.Handled = MoveCue(1);

    private void PreviousCue_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) =>
        args.Handled = MoveCue(-1);

    private static bool Run(System.Windows.Input.ICommand command)
    {
        if (!command.CanExecute(null))
        {
            return false;
        }

        command.Execute(null);
        return true;
    }

    /// <summary>Alt+↑/↓：在检查器里编辑时也能换到上一条、下一条。</summary>
    private bool MoveCue(int step)
    {
        if (ViewModel.Cues.Count == 0)
        {
            return false;
        }

        int index = ViewModel.SelectedCue is { } cue ? ViewModel.Cues.IndexOf(cue) + step : 0;
        index = Math.Clamp(index, 0, ViewModel.Cues.Count - 1);
        ViewModel.SetSelection([ViewModel.Cues[index]]);
        return true;
    }
}
