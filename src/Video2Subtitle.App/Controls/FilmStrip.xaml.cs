using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace Video2Subtitle.App.Controls;

/// <summary>半开区间 [StartMs, EndMs) 的时间段。用只读属性而非 record：XAML 类型信息生成器会给 init 属性生成 setter 导致编译失败。</summary>
public readonly struct TimeRangeMs(long startMs, long endMs)
{
    public long StartMs { get; } = startMs;

    public long EndMs { get; } = endMs;
}

public sealed partial class FilmStrip : UserControl
{
    // 一根竖条 2px，间隔 1px
    private const double BarWidth = 2;
    private const double BarPitch = 3;
    private const double MinBarHeight = 2;

    private bool _dragging;

    public FilmStrip()
    {
        InitializeComponent();
        // 代码生成的刻度引用的是当前主题的画刷，切换主题后重画
        ActualThemeChanged += (_, _) => Render();
    }

    /// <summary>用户点击或拖动片轴时触发，参数为目标时间（毫秒）。</summary>
    public event EventHandler<long>? SeekRequested;

    public static readonly DependencyProperty DurationMsProperty = DependencyProperty.Register(
        nameof(DurationMs), typeof(long), typeof(FilmStrip), new PropertyMetadata(0L, OnDataChanged));

    public static readonly DependencyProperty SpeechProperty = DependencyProperty.Register(
        nameof(Speech), typeof(TimeRangeMs[]), typeof(FilmStrip), new PropertyMetadata(null, OnDataChanged));

    public static readonly DependencyProperty DensityProperty = DependencyProperty.Register(
        nameof(Density), typeof(byte[]), typeof(FilmStrip), new PropertyMetadata(null, OnDataChanged));

    public static readonly DependencyProperty DensityFrameMsProperty = DependencyProperty.Register(
        nameof(DensityFrameMs), typeof(int), typeof(FilmStrip), new PropertyMetadata(32, OnDataChanged));

    public static readonly DependencyProperty TranscribedProperty = DependencyProperty.Register(
        nameof(Transcribed), typeof(TimeRangeMs[]), typeof(FilmStrip), new PropertyMetadata(null, OnDataChanged));

    public static readonly DependencyProperty TranslatedProperty = DependencyProperty.Register(
        nameof(Translated), typeof(TimeRangeMs[]), typeof(FilmStrip), new PropertyMetadata(null, OnDataChanged));

    public static readonly DependencyProperty PlayheadMsProperty = DependencyProperty.Register(
        nameof(PlayheadMs), typeof(long), typeof(FilmStrip), new PropertyMetadata(-1L, OnPlayheadChanged));

    public static readonly DependencyProperty ShowRulerProperty = DependencyProperty.Register(
        nameof(ShowRuler), typeof(bool), typeof(FilmStrip), new PropertyMetadata(true, OnDataChanged));

    public static readonly DependencyProperty IsSeekEnabledProperty = DependencyProperty.Register(
        nameof(IsSeekEnabled), typeof(bool), typeof(FilmStrip), new PropertyMetadata(false));

    public static readonly DependencyProperty ViewportStartMsProperty = DependencyProperty.Register(
        nameof(ViewportStartMs), typeof(long), typeof(FilmStrip), new PropertyMetadata(0L, OnPlayheadChanged));

    public static readonly DependencyProperty ViewportSpanMsProperty = DependencyProperty.Register(
        nameof(ViewportSpanMs), typeof(long), typeof(FilmStrip), new PropertyMetadata(0L, OnPlayheadChanged));

    /// <summary>波形时间轴视窗的起点（毫秒）。</summary>
    public long ViewportStartMs { get => (long)GetValue(ViewportStartMsProperty); set => SetValue(ViewportStartMsProperty, value); }

    /// <summary>波形时间轴视窗的跨度（毫秒），0 表示不显示视窗框。</summary>
    public long ViewportSpanMs { get => (long)GetValue(ViewportSpanMsProperty); set => SetValue(ViewportSpanMsProperty, value); }

    public long DurationMs { get => (long)GetValue(DurationMsProperty); set => SetValue(DurationMsProperty, value); }

    /// <summary>VAD 检出的人声区间。</summary>
    public TimeRangeMs[]? Speech { get => (TimeRangeMs[]?)GetValue(SpeechProperty); set => SetValue(SpeechProperty, value); }

    /// <summary>VAD 逐帧人声概率（0–255，即 vad.json 的 probabilities）。提供时按格取均值作为竖条高度，否则用 Speech 的覆盖率。</summary>
    public byte[]? Density { get => (byte[]?)GetValue(DensityProperty); set => SetValue(DensityProperty, value); }

    public int DensityFrameMs { get => (int)GetValue(DensityFrameMsProperty); set => SetValue(DensityFrameMsProperty, value); }

    /// <summary>已转写的时间段（按块）。</summary>
    public TimeRangeMs[]? Transcribed { get => (TimeRangeMs[]?)GetValue(TranscribedProperty); set => SetValue(TranscribedProperty, value); }

    /// <summary>已翻译的时间段（按批）。</summary>
    public TimeRangeMs[]? Translated { get => (TimeRangeMs[]?)GetValue(TranslatedProperty); set => SetValue(TranslatedProperty, value); }

    /// <summary>播放头位置（毫秒），小于 0 时隐藏。</summary>
    public long PlayheadMs { get => (long)GetValue(PlayheadMsProperty); set => SetValue(PlayheadMsProperty, value); }

    public bool ShowRuler { get => (bool)GetValue(ShowRulerProperty); set => SetValue(ShowRulerProperty, value); }

    public bool IsSeekEnabled { get => (bool)GetValue(IsSeekEnabledProperty); set => SetValue(IsSeekEnabledProperty, value); }

    private static void OnDataChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((FilmStrip)d).Render();

    private static void OnPlayheadChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((FilmStrip)d).PlacePlayhead();

    private void Track_SizeChanged(object sender, SizeChangedEventArgs e) => Render();

    private void Render()
    {
        var width = Track.ActualWidth;
        var height = Track.ActualHeight;
        var duration = DurationMs;
        PendingPath.Data = null;
        DonePath.Data = null;
        TranslatedPath.Data = null;
        if (width <= 0 || height <= 0 || duration <= 0)
        {
            RenderRuler(width, duration);
            PlacePlayhead();
            return;
        }

        var pending = new GeometryGroup();
        var done = new GeometryGroup();
        var translated = new GeometryGroup();
        var speech = Speech ?? [];
        var density = Density;
        var frameMs = Math.Max(1, DensityFrameMs);
        var bins = (int)Math.Floor((width + BarPitch - BarWidth) / BarPitch);
        var msPerBin = (double)duration / bins;
        var cursor = 0;

        for (var i = 0; i < bins; i++)
        {
            var t0 = (long)(i * msPerBin);
            var t1 = (long)((i + 1) * msPerBin);
            var fraction = density is { Length: > 0 }
                ? MeanDensity(density, frameMs, t0, t1)
                : SpeechFraction(speech, ref cursor, t0, t1);
            if (fraction <= 0)
            {
                continue;
            }

            // 线性映射：对白密集处高、零碎处矮，条码才有起伏
            var h = Math.Max(MinBarHeight, Math.Round(fraction * height));
            var rect = new RectangleGeometry { Rect = new Rect(i * BarPitch, Math.Round((height - h) / 2), BarWidth, h) };
            var mid = (t0 + t1) / 2;
            var target = Contains(Translated, mid) ? translated : Contains(Transcribed, mid) ? done : pending;
            target.Children.Add(rect);
        }

        PendingPath.Data = pending;
        DonePath.Data = done;
        TranslatedPath.Data = translated;
        RenderRuler(width, duration);
        PlacePlayhead();
    }

    /// <summary>[t0, t1) 内逐帧人声概率的均值，低于噪声底（约 0.1）的视为静音。</summary>
    private static double MeanDensity(byte[] density, int frameMs, long t0, long t1)
    {
        var first = (int)Math.Min(density.Length, t0 / frameMs);
        var last = (int)Math.Min(density.Length, Math.Max(first + 1, (t1 + frameMs - 1) / frameMs));
        if (last <= first)
        {
            return 0;
        }

        long sum = 0;
        for (var i = first; i < last; i++)
        {
            sum += density[i];
        }

        var mean = sum / 255.0 / (last - first);
        return mean < 0.1 ? 0 : mean;
    }

    /// <summary>[t0, t1) 内人声的占比。speech 按起点有序，cursor 单调前进。</summary>
    private static double SpeechFraction(IReadOnlyList<TimeRangeMs> speech, ref int cursor, long t0, long t1)
    {
        if (t1 <= t0)
        {
            return 0;
        }

        while (cursor < speech.Count && speech[cursor].EndMs <= t0)
        {
            cursor++;
        }

        long covered = 0;
        for (var j = cursor; j < speech.Count && speech[j].StartMs < t1; j++)
        {
            covered += Math.Min(speech[j].EndMs, t1) - Math.Max(speech[j].StartMs, t0);
        }

        return Math.Clamp((double)covered / (t1 - t0), 0, 1);
    }

    private static bool Contains(IReadOnlyList<TimeRangeMs>? ranges, long t)
    {
        if (ranges is null)
        {
            return false;
        }

        foreach (var r in ranges)
        {
            if (t >= r.StartMs && t < r.EndMs)
            {
                return true;
            }
        }

        return false;
    }

    private void RenderRuler(double width, long duration)
    {
        Ruler.Children.Clear();
        Ruler.Visibility = ShowRuler ? Visibility.Visible : Visibility.Collapsed;
        if (!ShowRuler || width <= 0 || duration <= 0)
        {
            return;
        }

        // 选一个让刻度间距不小于 96px 的步长
        long[] steps = [60_000, 120_000, 300_000, 600_000, 900_000, 1_800_000, 3_600_000];
        var step = steps.FirstOrDefault(s => s * width / duration >= 96, steps[^1]);
        var tickBrush = Midline.Fill;
        var labelStyle = (Style)Application.Current.Resources["V2sTimecodeTextStyle"];
        for (long t = 0; t <= duration; t += step)
        {
            var x = Math.Round(t * width / duration);
            var label = new TextBlock { Text = FormatClock(t, duration), Style = labelStyle };
            label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            // 第一个刻度左对齐，其余居中；放不下的最后一个刻度不画
            var left = t == 0 ? x : x - label.DesiredSize.Width / 2;
            if (left + label.DesiredSize.Width > width + 0.5)
            {
                break;
            }

            var tick = new Rectangle { Width = 1, Height = 4, Fill = tickBrush };
            Canvas.SetLeft(tick, x);
            Ruler.Children.Add(tick);
            Canvas.SetLeft(label, left);
            Canvas.SetTop(label, 6);
            Ruler.Children.Add(label);
        }
    }

    private static string FormatClock(long ms, long duration)
    {
        var t = TimeSpan.FromMilliseconds(ms);
        return duration >= 3_600_000 ?
            string.Create(CultureInfo.CurrentUICulture, $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}") :
            string.Create(CultureInfo.CurrentUICulture, $"{(int)t.TotalMinutes:00}:{t.Seconds:00}");
    }

    private void PlaceViewport()
    {
        var width = Track.ActualWidth;
        if (ViewportSpanMs <= 0 || DurationMs <= 0 || width <= 0)
        {
            Viewport.Visibility = Visibility.Collapsed;
            return;
        }

        // 至少 6px 宽，整片很长时也看得见
        var left = Math.Round(Math.Clamp((double)ViewportStartMs / DurationMs, 0, 1) * width);
        var w = Math.Max(6, Math.Round((double)ViewportSpanMs / DurationMs * width));
        Viewport.Visibility = Visibility.Visible;
        Viewport.Width = Math.Min(w, Math.Max(6, width - left));
        Viewport.Height = Track.ActualHeight;
        Canvas.SetLeft(Viewport, Math.Min(left, width - Viewport.Width));
    }

    private void PlacePlayhead()
    {
        PlaceViewport();
        var width = Track.ActualWidth;
        if (PlayheadMs < 0 || DurationMs <= 0 || width <= 0)
        {
            Playhead.Visibility = Visibility.Collapsed;
            return;
        }

        Playhead.Visibility = Visibility.Visible;
        Playhead.Height = Track.ActualHeight;
        var x = Math.Clamp((double)PlayheadMs / DurationMs, 0, 1) * width;
        PlayheadTransform.X = Math.Round(x - Playhead.Width / 2);
    }

    private void Track_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!IsSeekEnabled || DurationMs <= 0)
        {
            return;
        }

        _dragging = Track.CapturePointer(e.Pointer);
        SeekTo(e.GetCurrentPoint(Track).Position.X);
        e.Handled = true;
    }

    private void Track_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_dragging)
        {
            SeekTo(e.GetCurrentPoint(Track).Position.X);
        }
    }

    private void Track_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        _dragging = false;
        Track.ReleasePointerCapture(e.Pointer);
    }

    private void Track_PointerCaptureLost(object sender, PointerRoutedEventArgs e) => _dragging = false;

    private void SeekTo(double x)
    {
        var width = Track.ActualWidth;
        if (width <= 0)
        {
            return;
        }

        var ms = (long)(Math.Clamp(x / width, 0, 1) * DurationMs);
        PlayheadMs = ms;
        SeekRequested?.Invoke(this, ms);
    }
}
