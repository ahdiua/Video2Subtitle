using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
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
        Wave.ViewModel = ViewModel;
        Loaded += (_, _) =>
        {
            ViewModel.PropertyChanged += ViewModel_PropertyChanged;
            ViewModel.SplitAtCommand.CanExecuteChanged += SplitCanExecuteChanged;
            ViewModel.GenerateAnnotationCommand.CanExecuteChanged += GenerateAnnotationCanExecuteChanged;
            SyncSelection();
            UpdateSplitButton();
            UpdateGenerateAnnotationButton();
            ApplyVideoSize();
        };
        Unloaded += (_, _) =>
        {
            ViewModel.PropertyChanged -= ViewModel_PropertyChanged;
            ViewModel.SplitAtCommand.CanExecuteChanged -= SplitCanExecuteChanged;
            ViewModel.GenerateAnnotationCommand.CanExecuteChanged -= GenerateAnnotationCanExecuteChanged;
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
        else if (e.PropertyName is nameof(EditorViewModel.IsEmbeddedPlayer))
        {
            ApplyVideoSize();
        }
        else if (e.PropertyName is nameof(EditorViewModel.VideoAspectRatio))
        {
            UpdateVideoHeight();
        }
    }

    // ---- 内嵌视频：高度跟片源比例走；放大时右栏按比例分宽度，离开再回来保持 ----
    private static bool _largeVideo;

    private void Enlarge_Click(object sender, RoutedEventArgs e)
    {
        _largeVideo = !_largeVideo;
        ApplyVideoSize();
    }

    private void ApplyVideoSize()
    {
        bool large = _largeVideo && ViewModel.IsEmbeddedPlayer;
        InspectorColumn.Width = large ? new GridLength(0.8, GridUnitType.Star) : new GridLength(440);
        EnlargeIcon.Glyph = large ? "" : "";
        string label = large ? AppText.Get("RestoreVideoSize") : AppText.Get("EnlargeVideo");
        AutomationProperties.SetName(EnlargeButton, label);
        ToolTipService.SetToolTip(EnlargeButton, label);
    }

    private void VideoFrame_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.PreviousSize.Width != e.NewSize.Width)
        {
            UpdateVideoHeight();
        }
    }

    private void UpdateVideoHeight()
    {
        double ratio = ViewModel.VideoAspectRatio > 0 ? ViewModel.VideoAspectRatio : 16d / 9;
        double width = VideoFrame.ActualWidth;
        if (width > 0)
        {
            // 竖屏片源不能把检查器挤没：最多占右栏六成高度，多出的由 mpv 加黑边
            double limit = ActualHeight > 0 ? ActualHeight * 0.6 : double.PositiveInfinity;
            VideoFrame.Height = Math.Round(Math.Min(width / ratio, limit));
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

    private void Strip_SeekRequested(object? sender, long ms)
    {
        ViewModel.SeekToCommand.Execute(ms);
        // 点整片概览：波形视窗跟着移过去，以点击处为中心
        ViewModel.TimelineStartMs = ms - ViewModel.TimelineSpanMs / 2;
    }

    // ---- 拆分：可用性取决于原文框的光标位置 ----
    private void SplitCanExecuteChanged(object? sender, EventArgs e) => UpdateSplitButton();

    private void SourceBox_SelectionChanged(object sender, RoutedEventArgs e) => UpdateSplitButton();

    private void UpdateSplitButton() => SplitButton.IsEnabled = ViewModel.SplitAtCommand.CanExecute(SourceBox.SelectionStart);

    private void SplitButton_Click(object sender, RoutedEventArgs e) => ViewModel.SplitAtCommand.Execute(SourceBox.SelectionStart);

    // ---- 译注：生成时把原文框里选中的词交给模型，没选就让模型自己挑 ----
    private void GenerateAnnotationCanExecuteChanged(object? sender, EventArgs e) => UpdateGenerateAnnotationButton();

    private void UpdateGenerateAnnotationButton() =>
        GenerateAnnotationButton.IsEnabled = ViewModel.GenerateAnnotationCommand.CanExecute(null);

    private void GenerateAnnotation_Click(object sender, RoutedEventArgs e)
    {
        string? focus = string.IsNullOrWhiteSpace(SourceBox.SelectedText) ? null : SourceBox.SelectedText.Trim();
        if (ViewModel.GenerateAnnotationCommand.CanExecute(focus))
        {
            ViewModel.GenerateAnnotationCommand.Execute(focus);
        }
    }

    // 译注时间：空值跟随台词（起点）或自动计算（终点）；与显示文字相同时保留原毫秒，免得百分秒取整改动数据
    private void CommitAnnotationTime(TextBox box)
    {
        if (ViewModel.SelectedCue is not { } cue || box.IsReadOnly)
        {
            return;
        }

        bool start = box == AnnotationStartBox;
        long? current = start ? cue.AnnotationStartMs : cue.AnnotationEndMs;
        string text = box.Text.Trim();
        if (text == Ui.OptionalTimecode(current))
        {
            return;
        }

        long? value = null;
        if (text.Length > 0)
        {
            if (!Core.Editing.EditorTime.TryParse(text, out long ms))
            {
                ViewModel.TimingError = AppText.Get("EnterMmSsFfHhMmSsFf");
                return;
            }

            value = ms;
        }

        if (start)
        {
            cue.AnnotationStartMs = value;
        }
        else
        {
            cue.AnnotationEndMs = value;
        }

        // VM 拒绝时会回滚行数据，输入框跟着显示回原值
        box.Text = Ui.OptionalTimecode(start ? cue.AnnotationStartMs : cue.AnnotationEndMs);
    }

    private void AnnotationTimeBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox box)
        {
            CommitAnnotationTime(box);
        }
    }

    private void AnnotationTimeBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (sender is not TextBox box)
        {
            return;
        }

        ViewModel.NotifyEditing();
        if (e.Key == VirtualKey.Enter)
        {
            CommitAnnotationTime(box);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Escape)
        {
            box.Text = Ui.OptionalTimecode(box == AnnotationStartBox ? ViewModel.SelectedCue?.AnnotationStartMs : ViewModel.SelectedCue?.AnnotationEndMs);
            e.Handled = true;
        }
    }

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

    private void TogglePause_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) =>
        args.Handled = Run(ViewModel.TogglePauseCommand);

    private void PlaySelected_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) =>
        args.Handled = Run(ViewModel.PlaySelectedCommand);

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
        ViewModel.SetSelection(new[] { ViewModel.Cues[index] });
        return true;
    }
}
