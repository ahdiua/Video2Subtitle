using System.Globalization;
using System.ComponentModel;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Video2Subtitle.App.ViewModels;
using Video2Subtitle.Core.Audio;
using Video2Subtitle.Core.Editing;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;

namespace Video2Subtitle.App.Controls;

/// <summary>
/// 校对页的波形时间轴。只负责绘制和指针交互：拖动规则、吸附、推挤、撤销都在 ViewModel / Core 里。
/// 视窗（起点、跨度）存在 ViewModel，切页回来保持。
/// </summary>
public sealed partial class WaveformView : UserControl
{
    private const double EdgeGrabPx = 6, DragStartPx = 3, SnapPx = 8, ColumnPx = 2;
    private const int FollowPauseMs = 3000, DoubleClickMs = 450;

    private enum Gesture { None, PressedCue, PressedEmpty, Dragging, Panning }

    private readonly record struct Hit(TimelineCue Cue, TimelineEdge Edge);

    private sealed class CueVisual
    {
        public readonly Rectangle Block = new() { RadiusX = 3, RadiusY = 3 };
        public readonly Rectangle Issue = new() { Height = 3 };
        public readonly Rectangle LeftEdge = new() { Width = 2 }, RightEdge = new() { Width = 2 };
        public readonly Ellipse Edited = new() { Width = 5, Height = 5 };
        public readonly TextBlock Index = new() { FontSize = 11 }, Text = new() { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap };

        public UIElement[] Back => [Block, Issue];

        public UIElement[] Front => [LeftEdge, RightEdge, Edited, Index, Text];

        public void Hide()
        {
            foreach (var e in Back.Concat(Front)) e.Visibility = Visibility.Collapsed;
        }
    }

    private readonly List<CueVisual> _pool = [];
    private Dictionary<int, CueRowViewModel>? _rows;
    private EditorViewModel? _vm;
    private bool _attached, _renderQueued, _selectingHere;
    private Gesture _gesture;
    private Hit _pressed;
    private double _pressX, _lastX;
    private long _pressMs, _grabOffsetMs, _panStartMs, _manualUntil, _lastClickTick;
    private int _lastClickId = -1;
    private TimelinePreview? _preview;
    private InputSystemCursorShape _cursor = InputSystemCursorShape.Arrow;

    public WaveformView()
    {
        InitializeComponent();
        Loaded += (_, _) => Attach();
        Unloaded += (_, _) => Detach();
        ActualThemeChanged += (_, _) => QueueRender();
        KeyDown += OnKeyDown;
        KeyUp += OnKeyUp;
    }

    /// <summary>校对页的 ViewModel（单例），由页面在构造时设置。</summary>
    public EditorViewModel? ViewModel
    {
        get => _vm;
        set
        {
            Detach();
            _vm = value;
            if (IsLoaded) Attach();
        }
    }

    private void Attach()
    {
        if (_attached || _vm == null) return;
        _attached = true;
        _vm.PropertyChanged += Vm_PropertyChanged;
        _rows = null;
        QueueRender();
    }

    private void Detach()
    {
        if (!_attached || _vm == null) return;
        if (_gesture == Gesture.Dragging) _vm.CancelBoundaryDrag();
        _gesture = Gesture.None;
        _vm.PropertyChanged -= Vm_PropertyChanged;
        _attached = false;
    }

    private void Vm_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(EditorViewModel.PlayheadMs):
            case nameof(EditorViewModel.PlayerPositionMs):
                FollowPlayhead();
                PlacePlayhead();
                break;
            case nameof(EditorViewModel.SelectedCue):
                FollowSelection();
                break;
            case nameof(EditorViewModel.TimelineCues):
            case nameof(EditorViewModel.Cues):
                _rows = null;
                QueueRender();
                break;
            case nameof(EditorViewModel.TimelineStartMs):
            case nameof(EditorViewModel.TimelineSpanMs):
            case nameof(EditorViewModel.Waveform):
            case nameof(EditorViewModel.WaveformStatus):
            case nameof(EditorViewModel.WaveformStatusText):
            case nameof(EditorViewModel.DurationMs):
            case nameof(EditorViewModel.IsEditable):
                QueueRender();
                break;
        }
    }

    // ---- 坐标换算 ----
    private double Width0 => Math.Max(1, Track.ActualWidth);

    private long Span => Math.Max(1, _vm?.TimelineSpanMs ?? 15_000);

    private double X(long ms) => (ms - (_vm?.TimelineStartMs ?? 0)) * Width0 / Span;

    private long MsAt(double x) => (_vm?.TimelineStartMs ?? 0) + (long)Math.Round(x * Span / Width0);

    // ---- 绘制 ----
    private void QueueRender()
    {
        if (_renderQueued) return;
        _renderQueued = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            _renderQueued = false;
            Render();
        });
    }

    private void Track_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        Track.Clip = new RectangleGeometry { Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height) };
        Render();
    }

    private void Render()
    {
        var vm = _vm;
        double width = Track.ActualWidth, height = Track.ActualHeight;
        if (vm == null || width <= 0 || height <= 0)
        {
            return;
        }

        RenderWaveform(vm.Waveform, width, height);
        StatusText.Text = vm.Waveform == null ? vm.WaveformStatusText : "";
        RenderCues(vm, width, height);
        RenderRuler(vm, width);
        PlacePlayhead();
        PlaceDragOverlay();
    }

    private void RenderWaveform(WaveformData? data, double width, double height)
    {
        // 波形画在编号行和译文行之间，不压住文字
        const double top = 18, bottom = 22;
        double mid = Math.Round((top + height - bottom) / 2), amp = Math.Max(1, (height - top - bottom) / 2 - 2);
        Midline.Margin = new Thickness(0, mid, 0, 0);
        var visibility = data == null ? Visibility.Collapsed : Visibility.Visible;
        PeakShape.Visibility = RmsShape.Visibility = visibility;
        if (data == null)
        {
            return;
        }

        int columns = Math.Max(1, (int)Math.Ceiling(width / ColumnPx));
        long start = _vm!.TimelineStartMs;
        var samples = data.Sample(start, start + Span, columns);
        var peak = new PointCollection();
        var rms = new PointCollection();
        for (int i = 0; i < columns; i++)
        {
            double x = (i + 0.5) * width / columns;
            peak.Add(new Point(x, mid - samples[i].Peak * amp));
            rms.Add(new Point(x, mid - samples[i].Rms * amp));
        }

        for (int i = columns - 1; i >= 0; i--)
        {
            double x = (i + 0.5) * width / columns;
            peak.Add(new Point(x, mid + samples[i].Peak * amp));
            rms.Add(new Point(x, mid + samples[i].Rms * amp));
        }

        PeakShape.Points = peak;
        RmsShape.Points = rms;
    }

    private void RenderCues(EditorViewModel vm, double width, double height)
    {
        _rows ??= vm.Cues.ToDictionary(r => r.Id);
        long start = vm.TimelineStartMs, end = start + Span;
        bool editable = vm.IsEditable;
        int used = 0;
        foreach (var c in vm.TimelineCues)
        {
            if (c.EndMs <= start || c.StartMs >= end)
            {
                continue;
            }

            var v = GetVisual(used++);
            double x0 = X(c.StartMs), x1 = X(c.EndMs);
            double left = Math.Max(-4, x0), right = Math.Min(width + 4, x1), w = Math.Max(1, right - left);
            int z = c.IsPrimary ? 2 : c.IsSelected ? 1 : 0;

            Show(v.Block, left, 0, z);
            v.Block.Width = w;
            v.Block.Height = height;
            v.Block.Fill = SwBlock.Fill;
            v.Block.Opacity = c.IsSelected ? 1 : 0.6;
            v.Block.Stroke = c.IsSelected ? SwInkTertiary.Fill : null;
            v.Block.StrokeThickness = 1;

            if (c.HasIssue)
            {
                Show(v.Issue, left, 0, z);
                v.Issue.Width = w;
                v.Issue.Fill = SwCoral.Fill;
            }
            else
            {
                v.Issue.Visibility = Visibility.Collapsed;
            }

            // 边缘：正在拖的边用琥珀（此刻的动作），主选中最亮，其余按选中程度变暗
            var edge = c.IsPrimary ? SwInkPrimary.Fill : c.IsSelected ? SwInkSecondary.Fill : SwInkTertiary.Fill;
            bool draggingThis = _gesture == Gesture.Dragging && _pressed.Cue.Id == c.Id;
            PlaceEdge(v.LeftEdge, x0, height, z,
                draggingThis && _pressed.Edge is TimelineEdge.Start or TimelineEdge.Body ? SwAmber.Fill : edge, editable || c.IsSelected);
            PlaceEdge(v.RightEdge, x1 - 2, height, z,
                draggingThis && _pressed.Edge is TimelineEdge.End or TimelineEdge.Body ? SwAmber.Fill : edge, editable || c.IsSelected);

            double labelLeft = Math.Max(left, 0) + 5;
            if (w >= 22)
            {
                v.Index.Text = c.Index.ToString(CultureInfo.CurrentUICulture);
                v.Index.Foreground = c.IsPrimary ? SwInkPrimary.Fill : SwInkSecondary.Fill;
                Show(v.Index, labelLeft, 4, z);
            }
            else
            {
                v.Index.Visibility = Visibility.Collapsed;
            }

            if (c.IsEdited && w >= 22)
            {
                v.Edited.Fill = SwInkSecondary.Fill;
                Show(v.Edited, Math.Min(right, width) - 10, 8, z);
            }
            else
            {
                v.Edited.Visibility = Visibility.Collapsed;
            }

            if (w >= 44 && _rows.TryGetValue(c.Id, out var row))
            {
                bool translated = !string.IsNullOrWhiteSpace(row.Translation);
                v.Text.Text = translated ? row.Translation : row.Source;
                v.Text.Foreground = translated ? SwCyan.Fill : SwInkSecondary.Fill;
                v.Text.Width = Math.Min(w, width - labelLeft + 5) - 10;
                Show(v.Text, labelLeft, height - 20, z);
            }
            else
            {
                v.Text.Visibility = Visibility.Collapsed;
            }
        }

        for (int i = used; i < _pool.Count; i++)
        {
            _pool[i].Hide();
        }
    }

    private static void PlaceEdge(Rectangle edge, double x, double height, int z, Brush? fill, bool visible)
    {
        edge.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        edge.Height = height;
        edge.Fill = fill;
        Canvas.SetLeft(edge, Math.Round(x));
        Canvas.SetZIndex(edge, z);
    }

    private static void Show(FrameworkElement element, double left, double top, int z)
    {
        element.Visibility = Visibility.Visible;
        Canvas.SetLeft(element, left);
        Canvas.SetTop(element, top);
        Canvas.SetZIndex(element, z);
    }

    private CueVisual GetVisual(int index)
    {
        if (index < _pool.Count)
        {
            return _pool[index];
        }

        var v = new CueVisual();
        v.Index.Style = (Style)Application.Current.Resources["V2sTimecodeTextStyle"];
        v.Index.FontSize = 11;
        foreach (var e in v.Back) BlockLayer.Children.Add(e);
        foreach (var e in v.Front) EdgeLayer.Children.Add(e);
        _pool.Add(v);
        return v;
    }

    private void RenderRuler(EditorViewModel vm, double width)
    {
        Ruler.Children.Clear();
        long start = vm.TimelineStartMs, span = Span;
        // 刻度间距不小于 72px
        long[] steps = [500, 1_000, 2_000, 5_000, 10_000, 15_000, 30_000, 60_000];
        long step = steps.FirstOrDefault(s => s * width / span >= 72, steps[^1]);
        var style = (Style)Application.Current.Resources["V2sTimecodeTextStyle"];
        bool hours = vm.DurationMs >= 3_600_000;
        for (long t = (start + step - 1) / step * step; t <= start + span; t += step)
        {
            double x = Math.Round((t - start) * width / span);
            var tick = new Rectangle { Width = 1, Height = 4, Fill = SwInkTertiary.Fill };
            Canvas.SetLeft(tick, x);
            Ruler.Children.Add(tick);

            var label = new TextBlock { Text = Clock(t, step, hours), Style = style, FontSize = 11 };
            label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double left = Math.Clamp(x - label.DesiredSize.Width / 2, 0, Math.Max(0, width - label.DesiredSize.Width));
            Canvas.SetLeft(label, left);
            Canvas.SetTop(label, 3);
            Ruler.Children.Add(label);
        }
    }

    private static string Clock(long ms, long step, bool hours)
    {
        var t = TimeSpan.FromMilliseconds(ms);
        string clock = hours ?
            string.Create(CultureInfo.CurrentUICulture, $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}") :
            string.Create(CultureInfo.CurrentUICulture, $"{(int)t.TotalMinutes:00}:{t.Seconds:00}");
        return step < 1_000 ?
            string.Create(CultureInfo.CurrentUICulture, $"{clock}.{t.Milliseconds / 100}") : clock;
    }

    private void PlacePlayhead()
    {
        var vm = _vm;
        long ms = vm?.PlayheadMs ?? -1;
        double x = X(ms);
        if (vm == null || ms < 0 || Track.ActualWidth <= 0 || x < -2 || x > Track.ActualWidth + 2)
        {
            Playhead.Visibility = Visibility.Collapsed;
            return;
        }

        Playhead.Visibility = Visibility.Visible;
        Playhead.Height = Track.ActualHeight;
        Canvas.SetLeft(Playhead, Math.Round(x - 1));
    }

    /// <summary>拖动中：吸附处画虚线，被拖的边旁边标出时间和吸附到的参考。</summary>
    private void PlaceDragOverlay()
    {
        if (_gesture != Gesture.Dragging || _preview is not { } p)
        {
            SnapLine.Visibility = Visibility.Collapsed;
            DragBadge.Visibility = Visibility.Collapsed;
            return;
        }

        double height = Track.ActualHeight, width = Track.ActualWidth;
        if (p.Snap is { } snap)
        {
            double sx = Math.Round(X(snap.PositionMs)) + 0.5;
            SnapLine.X1 = SnapLine.X2 = sx;
            SnapLine.Y1 = 0;
            SnapLine.Y2 = height;
            SnapLine.Visibility = Visibility.Visible;
        }
        else
        {
            SnapLine.Visibility = Visibility.Collapsed;
        }

        bool end = _pressed.Edge == TimelineEdge.End || _pressed.Edge == TimelineEdge.Body && p.Snap?.Edge == TimelineEdge.End;
        long ms = end ? p.Cue.EndMs : p.Cue.StartMs;
        DragText.Text = Timecode.Format(ms) + (p.Snap is { } s ? " · " + SnapName(s.Kind) : "");
        DragBadge.Visibility = Visibility.Visible;
        DragBadge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double bw = DragBadge.DesiredSize.Width, x = X(ms);
        // 结束边的标签放在边的左侧，开始边放右侧，都不出界
        double left = end ? x - bw - 6 : x + 6;
        Canvas.SetLeft(DragBadge, Math.Clamp(left, 0, Math.Max(0, width - bw)));
        Canvas.SetTop(DragBadge, 22);
    }

    private static string SnapName(TimelineSnapKind kind) => kind switch
    {
        TimelineSnapKind.Neighbor => AppText.Get("AdjacentCue"),
        TimelineSnapKind.Token => AppText.Get("WordBoundary"),
        TimelineSnapKind.Speech => AppText.Get("SpeechBoundary"),
        TimelineSnapKind.Playhead => AppText.Get("Playhead"),
        _ => ""
    };

    // ---- 自动跟随 ----
    private void FollowSelection()
    {
        if (_vm?.SelectedCue is not { } cue || _gesture == Gesture.Dragging || _selectingHere)
        {
            return;
        }

        long start = _vm.TimelineStartMs, span = Span;
        if (cue.StartMs >= start && cue.EndMs <= start + span)
        {
            return;
        }

        long length = cue.EndMs - cue.StartMs;
        _vm.TimelineStartMs = length <= span * 4 / 5 ? (cue.StartMs + cue.EndMs) / 2 - span / 2 : cue.StartMs - span / 10;
    }

    /// <summary>播放中播放头走到视窗右侧时翻页；手动平移或缩放后暂停跟随几秒。</summary>
    private void FollowPlayhead()
    {
        var vm = _vm;
        if (vm == null || !vm.IsMpvConnected || vm.IsPlayerPaused || _gesture != Gesture.None || Environment.TickCount64 < _manualUntil)
        {
            return;
        }

        long p = vm.PlayheadMs, start = vm.TimelineStartMs, span = Span;
        if (p >= 0 && (p < start || p > start + span * 23 / 25))
        {
            vm.TimelineStartMs = p - span / 12;
        }
    }

    // ---- 命中测试 ----
    private Hit? HitTest(double x)
    {
        var vm = _vm;
        if (vm == null)
        {
            return null;
        }

        double width = Track.ActualWidth;
        Hit? edgeHit = null, bodyHit = null;
        double edgeDistance = double.MaxValue;
        int edgeRank = int.MaxValue, bodyRank = int.MaxValue;
        foreach (var c in vm.TimelineCues)
        {
            double x0 = X(c.StartMs), x1 = X(c.EndMs);
            if (x1 < -EdgeGrabPx || x0 > width + EdgeGrabPx)
            {
                continue;
            }

            int rank = c.IsPrimary ? 0 : c.IsSelected ? 1 : 2;
            // 很窄的块：边缘热区缩小，中间留给整块拖动
            double grab = Math.Min(EdgeGrabPx, (x1 - x0) / 3);
            foreach (var (edge, ex) in new[] { (TimelineEdge.Start, x0), (TimelineEdge.End, x1) })
            {
                double d = Math.Abs(x - ex);
                if (d <= grab && (d < edgeDistance - 0.5 || Math.Abs(d - edgeDistance) <= 0.5 && rank < edgeRank))
                {
                    edgeHit = new(c, edge);
                    edgeDistance = d;
                    edgeRank = rank;
                }
            }

            if (x > x0 && x < x1 && rank <= bodyRank)
            {
                bodyHit = new(c, TimelineEdge.Body);
                bodyRank = rank;
            }
        }

        return edgeHit ?? bodyHit;
    }

    // ---- 指针 ----
    private void Track_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var vm = _vm;
        var point = e.GetCurrentPoint(Track);
        if (vm == null || !point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        Focus(FocusState.Pointer);
        double x = point.Position.X;
        _pressX = _lastX = x;
        _pressMs = MsAt(x);
        _panStartMs = vm.TimelineStartMs;
        if (HitTest(x) is { } hit)
        {
            if ((e.KeyModifiers & VirtualKeyModifiers.Control) != 0)
            {
                Select(hit.Cue.Id, true);
                e.Handled = true;
                return;
            }

            if (!hit.Cue.IsPrimary)
            {
                Select(hit.Cue.Id, false);
            }

            _pressed = hit;
            _grabOffsetMs = (hit.Edge == TimelineEdge.End ? hit.Cue.EndMs : hit.Cue.StartMs) - _pressMs;
            _gesture = Gesture.PressedCue;
        }
        else
        {
            _gesture = Gesture.PressedEmpty;
        }

        Track.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void Track_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var vm = _vm;
        if (vm == null)
        {
            return;
        }

        double x = e.GetCurrentPoint(Track).Position.X;
        _lastX = x;
        switch (_gesture)
        {
            case Gesture.None:
                UpdateCursor(HitTest(x));
                return;
            case Gesture.PressedCue when Math.Abs(x - _pressX) >= DragStartPx:
                if (vm.BeginBoundaryDrag(_pressed.Cue.Id, _pressed.Edge))
                {
                    _gesture = Gesture.Dragging;
                    SetCursor(_pressed.Edge == TimelineEdge.Body ? InputSystemCursorShape.SizeAll : InputSystemCursorShape.SizeWestEast);
                    UpdateDrag(e.KeyModifiers);
                }
                else
                {
                    // 只读时拖字幕块就当平移视窗
                    StartPan(x);
                }

                break;
            case Gesture.PressedEmpty when Math.Abs(x - _pressX) >= DragStartPx:
                StartPan(x);
                break;
            case Gesture.Dragging:
                UpdateDrag(e.KeyModifiers);
                break;
            case Gesture.Panning:
                Pan(x);
                break;
        }

        e.Handled = true;
    }

    private void Track_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        var vm = _vm;
        var gesture = _gesture;
        _gesture = Gesture.None;
        Track.ReleasePointerCapture(e.Pointer);
        if (vm == null)
        {
            return;
        }

        switch (gesture)
        {
            case Gesture.Dragging:
                _preview = null;
                vm.CommitBoundaryDrag();
                PlaceDragOverlay();
                QueueRender();
                break;
            case Gesture.PressedCue:
                Click(vm, _pressed.Cue);
                break;
            case Gesture.PressedEmpty:
                if (vm.SeekToCommand.CanExecute(_pressMs)) vm.SeekToCommand.Execute(_pressMs);
                break;
        }

        UpdateCursor(HitTest(e.GetCurrentPoint(Track).Position.X));
        e.Handled = true;
    }

    /// <summary>没拖动就松手：同一条两次点击够近算双击，播放这一条；单击多选中的主项则只留它。</summary>
    private void Click(EditorViewModel vm, TimelineCue cue)
    {
        long now = Environment.TickCount64;
        bool twice = cue.Id == _lastClickId && now - _lastClickTick <= DoubleClickMs;
        _lastClickId = twice ? -1 : cue.Id;
        _lastClickTick = now;
        if (twice)
        {
            Select(cue.Id, false);
            if (vm.PlaySelectedCommand.CanExecute(null)) vm.PlaySelectedCommand.Execute(null);
        }
        else if (cue.IsPrimary && vm.SelectedRows.Count > 1)
        {
            Select(cue.Id, false);
        }
    }

    private void Track_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_gesture == Gesture.Dragging)
        {
            _preview = null;
            _vm?.CancelBoundaryDrag();
            PlaceDragOverlay();
            QueueRender();
        }

        _gesture = Gesture.None;
    }

    private void Track_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (_gesture == Gesture.None) SetCursor(InputSystemCursorShape.Arrow);
    }

    private void Track_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var vm = _vm;
        var point = e.GetCurrentPoint(Track);
        int delta = point.Properties.MouseWheelDelta;
        if (vm == null || delta == 0 || Track.ActualWidth <= 0)
        {
            return;
        }

        if ((e.KeyModifiers & VirtualKeyModifiers.Control) != 0)
        {
            // 以指针所在时刻为中心缩放
            long anchor = MsAt(point.Position.X);
            vm.TimelineSpanMs = (long)Math.Round(Span * Math.Pow(0.8, delta / 120.0));
            vm.TimelineStartMs = anchor - (long)Math.Round(point.Position.X * Span / Width0);
        }
        else
        {
            int direction = point.Properties.IsHorizontalMouseWheel ? delta : -delta;
            vm.TimelineStartMs += (long)Math.Round(direction / 120.0 * Span * 0.15);
        }

        _manualUntil = Environment.TickCount64 + FollowPauseMs;
        if (_gesture == Gesture.Dragging) UpdateDrag(e.KeyModifiers);
        e.Handled = true;
    }

    private void StartPan(double x)
    {
        _gesture = Gesture.Panning;
        SetCursor(InputSystemCursorShape.Hand);
        Pan(x);
    }

    private void Pan(double x)
    {
        _vm!.TimelineStartMs = _panStartMs - (long)Math.Round((x - _pressX) * Span / Width0);
        _manualUntil = Environment.TickCount64 + FollowPauseMs;
    }

    private void UpdateDrag(VirtualKeyModifiers modifiers)
    {
        var vm = _vm!;
        long target = MsAt(_lastX) + _grabOffsetMs;
        long threshold = (long)Math.Round(SnapPx * Span / Width0);
        _preview = vm.UpdateBoundaryDrag(target, (modifiers & VirtualKeyModifiers.Menu) == 0,
            (modifiers & VirtualKeyModifiers.Shift) != 0, threshold);
        if (_preview == null)
        {
            // ViewModel 取消了拖动（例如刚变成只读）
            _gesture = Gesture.None;
            Track.ReleasePointerCaptures();
        }

        PlaceDragOverlay();
    }

    // ---- 键盘：Esc 取消；拖动中按下或松开 Shift、Alt 立即重算 ----
    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_gesture != Gesture.Dragging)
        {
            return;
        }

        if (e.Key == VirtualKey.Escape)
        {
            _gesture = Gesture.None;
            _preview = null;
            _vm?.CancelBoundaryDrag();
            Track.ReleasePointerCaptures();
            PlaceDragOverlay();
            QueueRender();
            e.Handled = true;
        }
        else if (IsModifier(e.Key))
        {
            UpdateDrag(CurrentModifiers());
            e.Handled = true;
        }
    }

    private void OnKeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (_gesture == Gesture.Dragging && IsModifier(e.Key))
        {
            UpdateDrag(CurrentModifiers());
            e.Handled = true;
        }
    }

    private static bool IsModifier(VirtualKey key) => key is VirtualKey.Shift or VirtualKey.LeftShift or VirtualKey.RightShift
        or VirtualKey.Menu or VirtualKey.LeftMenu or VirtualKey.RightMenu;

    private static VirtualKeyModifiers CurrentModifiers()
    {
        static bool Down(VirtualKey key) => InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);
        var modifiers = VirtualKeyModifiers.None;
        if (Down(VirtualKey.Shift)) modifiers |= VirtualKeyModifiers.Shift;
        if (Down(VirtualKey.Menu)) modifiers |= VirtualKeyModifiers.Menu;
        return modifiers;
    }

    private void Select(int id, bool add)
    {
        _selectingHere = true;
        try
        {
            _vm?.SelectCue(id, add);
        }
        finally
        {
            _selectingHere = false;
        }
    }

    private void UpdateCursor(Hit? hit) =>
        SetCursor(hit is { Edge: not TimelineEdge.Body } && _vm?.IsEditable == true ? InputSystemCursorShape.SizeWestEast : InputSystemCursorShape.Arrow);

    private void SetCursor(InputSystemCursorShape shape)
    {
        if (_cursor == shape)
        {
            return;
        }

        _cursor = shape;
        ProtectedCursor = InputSystemCursor.Create(shape);
    }
}
