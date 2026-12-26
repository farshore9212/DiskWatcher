using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Media;
using DiskWatcher.App.Controls.Chart;
using DiskWatcher.App.Infrastructure;
using DiskWatcher.Core.Charting;
using DiskWatcher.Core.Formatting;
using DiskWatcher.Core.Models;

namespace DiskWatcher.App.Controls;

/// <summary>
/// 实时读写速率曲线：
/// - 横轴按采样时间戳定位，暂停或停顿期间显示为断开；
/// - 新采样到达时曲线平滑左移。曲线每秒只绘制一次并缓存为位图，动画期间仅平移图层，不逐帧重绘；
/// - 悬停读数画在独立的图层上，移动鼠标不会重绘整张图。
/// </summary>
public sealed class ThroughputChartControl : FrameworkElement
{
    private const double LeftPad = 68;
    private const double RightPad = 8;
    private const double TopPad = 10;
    private const double BottomPad = 20;

    public static readonly DependencyProperty PointsProperty = Register<IReadOnlyList<ThroughputPoint>?>(
        nameof(Points), null, FrameworkPropertyMetadataOptions.AffectsRender, OnPointsChanged);

    public static readonly DependencyProperty WindowSecondsProperty = Register(
        nameof(WindowSeconds), 60, FrameworkPropertyMetadataOptions.AffectsRender);

    public static readonly DependencyProperty UseLogScaleProperty = Register(
        nameof(UseLogScale), false, FrameworkPropertyMetadataOptions.AffectsRender);

    /// <summary>监控是否正在进行；暂停后横轴右端改为显示定格的时刻，而不是“现在”。</summary>
    public static readonly DependencyProperty IsLiveProperty = Register(
        nameof(IsLive), true, FrameworkPropertyMetadataOptions.AffectsRender);

    public static readonly DependencyProperty ReadBrushProperty = RegisterBrush(nameof(ReadBrush));
    public static readonly DependencyProperty WriteBrushProperty = RegisterBrush(nameof(WriteBrush));
    public static readonly DependencyProperty TextBrushProperty = RegisterBrush(nameof(TextBrush));
    public static readonly DependencyProperty LabelBrushProperty = RegisterBrush(nameof(LabelBrush));
    public static readonly DependencyProperty GridLineBrushProperty = RegisterBrush(nameof(GridLineBrush));
    public static readonly DependencyProperty SurfaceBrushProperty = RegisterBrush(nameof(SurfaceBrush));

    private readonly VisualCollection _layers;
    private readonly ContainerVisual _seriesClip = new();
    private readonly DrawingVisual _seriesLayer = new();
    private readonly TranslateTransform _seriesOffset = new();
    private readonly HeadMarker _readHead = new();
    private readonly HeadMarker _writeHead = new();
    private readonly DrawingVisual _hoverLayer = new();
    private ChartPalette? _palette;
    private ChartText? _text;
    private PlotArea? _plot;
    private Point? _hoverPosition;
    private double _seriesCacheScale;
    private bool _hasNewSample;

    public ThroughputChartControl()
    {
        ClipToBounds = true;
        _seriesLayer.Transform = _seriesOffset;
        _seriesClip.Children.Add(_seriesLayer);
        _layers = new VisualCollection(this) { _seriesClip, _readHead, _writeHead, _hoverLayer };
    }

    public IReadOnlyList<ThroughputPoint>? Points
    {
        get => (IReadOnlyList<ThroughputPoint>?)GetValue(PointsProperty);
        set => SetValue(PointsProperty, value);
    }

    public int WindowSeconds
    {
        get => (int)GetValue(WindowSecondsProperty);
        set => SetValue(WindowSecondsProperty, value);
    }

    public bool UseLogScale
    {
        get => (bool)GetValue(UseLogScaleProperty);
        set => SetValue(UseLogScaleProperty, value);
    }

    public bool IsLive
    {
        get => (bool)GetValue(IsLiveProperty);
        set => SetValue(IsLiveProperty, value);
    }

    public Brush ReadBrush
    {
        get => (Brush)GetValue(ReadBrushProperty);
        set => SetValue(ReadBrushProperty, value);
    }

    public Brush WriteBrush
    {
        get => (Brush)GetValue(WriteBrushProperty);
        set => SetValue(WriteBrushProperty, value);
    }

    public Brush TextBrush
    {
        get => (Brush)GetValue(TextBrushProperty);
        set => SetValue(TextBrushProperty, value);
    }

    public Brush LabelBrush
    {
        get => (Brush)GetValue(LabelBrushProperty);
        set => SetValue(LabelBrushProperty, value);
    }

    public Brush GridLineBrush
    {
        get => (Brush)GetValue(GridLineBrushProperty);
        set => SetValue(GridLineBrushProperty, value);
    }

    /// <summary>图表所在卡片的不透明底色，用作标记描边与悬停读数的背景。</summary>
    public Brush SurfaceBrush
    {
        get => (Brush)GetValue(SurfaceBrushProperty);
        set => SetValue(SurfaceBrushProperty, value);
    }

    /// <summary>自绘控件默认不出现在辅助功能树中，读屏软件会完全忽略它。</summary>
    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);

    protected override int VisualChildrenCount => _layers.Count;

    protected override Visual GetVisualChild(int index) => _layers[index];

    private static DependencyProperty Register<T>(
        string name, T defaultValue, FrameworkPropertyMetadataOptions options, PropertyChangedCallback? onChanged = null) =>
        DependencyProperty.Register(name, typeof(T), typeof(ThroughputChartControl), new FrameworkPropertyMetadata(defaultValue, options, onChanged));

    private static DependencyProperty RegisterBrush(string name) => Register<Brush>(
        name,
        Brushes.Gray,
        FrameworkPropertyMetadataOptions.AffectsRender,
        static (d, _) =>
        {
            var chart = (ThroughputChartControl)d;
            chart._palette = null;
            chart._text = null;
        });

    /// <summary>只有恰好多出一个采样时才平移曲线；切换时间范围，或只是更新了末尾尚未满时长的采样，都应直接换成新画面。</summary>
    private static void OnPointsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((ThroughputChartControl)d)._hasNewSample =
            e.OldValue is IReadOnlyList<ThroughputPoint> { Count: > 0 } before &&
            e.NewValue is IReadOnlyList<ThroughputPoint> { Count: > 1 } after &&
            after[^2].TimestampUtc == before[^1].TimestampUtc;

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        _hoverPosition = e.GetPosition(this);
        RenderHoverLayer();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _hoverPosition = null;
        RenderHoverLayer();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        _plot = null;
        bool slide = _hasNewSample && IsVisible && Motion.IsEnabled;
        _hasNewSample = false;
        var bounds = new Rect(0, 0, ActualWidth, ActualHeight);

        // WPF 只对绘制过的区域做命中测试；铺一层透明底，鼠标停在曲线以外的空白处也能触发悬停读数
        drawingContext.DrawRectangle(Brushes.Transparent, null, bounds);

        double plotWidth = bounds.Width - LeftPad - RightPad;
        double plotHeight = bounds.Height - TopPad - BottomPad;
        if (plotWidth >= 40 && plotHeight >= 20)
        {
            var palette = _palette ??= new ChartPalette(this);
            var points = Points ?? [];
            var window = HistoryWindow.FromSeconds(WindowSeconds);
            int windowStart = ThroughputTimeline.FindWindowStart(points, window);
            var latest = points.Count > 0 ? points[^1].TimestampUtc : DateTimeOffset.UtcNow;
            var area = new Rect(LeftPad, TopPad, plotWidth, plotHeight);
            _plot = new PlotArea(area, GetCeiling(points, windowStart), UseLogScale, latest, window);

            var text = GetText();
            DrawAxes(drawingContext, _plot, palette, text);
            if (points.Count == 0)
            {
                var empty = text.GetLabel("等待数据…");
                drawingContext.DrawText(empty, new Point(LeftPad + (plotWidth - empty.Width) / 2, TopPad + (plotHeight - empty.Height) / 2));
            }

            RenderSeriesLayer(points, windowStart, _plot, palette, slide);
        }

        RenderHoverLayer();
    }

    private static double GetCeiling(IReadOnlyList<ThroughputPoint> points, int windowStart)
    {
        double max = 0;
        for (int i = windowStart; i < points.Count; i++)
        {
            max = Math.Max(max, Math.Max(points[i].ReadBytesPerSec, points[i].WriteBytesPerSec));
        }

        return RateAxis.GetCeiling(max);
    }

    private void RenderSeriesLayer(IReadOnlyList<ThroughputPoint> points, int windowStart, PlotArea plot, ChartPalette palette, bool slide)
    {
        // 位图缓存不会自动适配显示缩放，精度不足时曲线在高 DPI 屏幕上会发虚
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        if (scale != _seriesCacheScale)
        {
            _seriesCacheScale = scale;
            _seriesLayer.CacheMode = new BitmapCache(scale);
        }

        // 滑出窗口左缘的部分要裁掉；上下留出线宽的余量
        _seriesClip.Clip = new RectangleGeometry(new Rect(plot.Area.Left, 0, plot.Area.Width, plot.Area.Bottom + 2));
        var (readHead, writeHead) = (CurveEnd.None, CurveEnd.None);
        using (var dc = _seriesLayer.RenderOpen())
        {
            // 平移开始时左缘还能看到更早一秒的曲线，因此多画两个采样
            int start = Math.Max(0, windowStart - 2);
            for (int end; start < points.Count; start = end)
            {
                end = ThroughputTimeline.FindSegmentEnd(points, start, plot.Window);
                readHead = SeriesRenderer.Draw(dc, points, start, end, plot, palette.Read, static p => p.ReadBytesPerSec);
                writeHead = SeriesRenderer.Draw(dc, points, start, end, plot, palette.Write, static p => p.WriteBytesPerSec);
            }
        }

        // 断档之后的首个采样与之前的曲线不相连，直接出现即可
        double distance = slide ? readHead.Width : 0;
        SlideAnimation.Apply(_seriesOffset, TranslateTransform.XProperty, distance > 0 ? SlideAnimation.Create(static (p, width) => width * (1 - p), distance) : null, 0);
        _readHead.Update(readHead, palette.Read.Brush, palette.Surface, distance > 0);
        _writeHead.Update(writeHead, palette.Write.Brush, palette.Surface, distance > 0);
    }

    private void DrawAxes(DrawingContext dc, PlotArea plot, ChartPalette palette, ChartText text)
    {
        var area = plot.Area;
        foreach (double tick in RateAxis.GetTicks(plot.Ceiling, plot.LogScale))
        {
            double y = plot.MapY(tick);
            double snapped = Math.Round(y) + 0.5;
            dc.DrawLine(palette.GridPen, new Point(area.Left, snapped), new Point(area.Right, snapped));
            var label = text.GetLabel(tick == 0 ? "0" : ByteRateFormatter.FormatAxisRate(tick));
            dc.DrawText(label, new Point(area.Left - label.Width - 10, y - label.Height / 2));
        }

        dc.DrawText(text.GetLabel($"{plot.Window.Label}前"), new Point(area.Left, area.Bottom + 4));
        var now = text.GetLabel(IsLive || Points is not { Count: > 0 } ? "现在" : ChartText.FormatTime(plot.Latest, plot.Window));
        dc.DrawText(now, new Point(area.Right - now.Width, area.Bottom + 4));
    }

    private void RenderHoverLayer()
    {
        using var dc = _hoverLayer.RenderOpen();
        if (_plot is not { } plot || _hoverPosition is not { } hover || _palette is not { } palette || Points is not { Count: > 0 } points)
        {
            return;
        }

        var area = plot.Area;
        if (hover.X < area.Left || hover.X > area.Right)
        {
            return;
        }

        int nearest = ThroughputTimeline.FindNearest(points, plot.Window, (hover.X - area.Left) / area.Width);
        if (nearest < 0)
        {
            return;
        }

        new HoverReadout(palette, GetText()).Draw(dc, points[nearest], plot, maxBottom: ActualHeight);
    }

    private ChartText GetText()
    {
        double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        return _text?.PixelsPerDip == pixelsPerDip ? _text : _text = new ChartText(pixelsPerDip, TextBrush, LabelBrush);
    }
}
