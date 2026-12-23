using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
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
    private const int SlideMilliseconds = 400;
    private const int SlideFrameRate = 30;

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

    private static readonly FontFamily ChartFont = new("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI");
    private static readonly Typeface RegularTypeface = new(ChartFont, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface StrongTypeface = new(ChartFont, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    private readonly VisualCollection _layers;
    private readonly ContainerVisual _seriesClip = new();
    private readonly DrawingVisual _seriesLayer = new();
    private readonly TranslateTransform _seriesOffset = new();
    private readonly HeadMarker _readHead = new();
    private readonly HeadMarker _writeHead = new();
    private readonly DrawingVisual _hoverLayer = new();
    private readonly Dictionary<string, FormattedText> _labelCache = [];
    private double _labelCacheDpi;
    private ChartPalette? _palette;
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
            chart._labelCache.Clear();
        });

    private static void OnPointsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((ThroughputChartControl)d)._hasNewSample =
            e.OldValue is IReadOnlyList<ThroughputPoint> { Count: > 0 } before &&
            e.NewValue is IReadOnlyList<ThroughputPoint> { Count: > 1 } after &&
            after[^1].TimestampUtc > before[^1].TimestampUtc;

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

    protected override void OnRender(DrawingContext dc)
    {
        _plot = null;
        bool slide = _hasNewSample && IsVisible && Motion.IsEnabled;
        _hasNewSample = false;
        var bounds = new Rect(0, 0, ActualWidth, ActualHeight);

        // WPF 只对绘制过的区域做命中测试；铺一层透明底，鼠标停在曲线以外的空白处也能触发悬停读数
        dc.DrawRectangle(Brushes.Transparent, null, bounds);

        double plotWidth = bounds.Width - LeftPad - RightPad;
        double plotHeight = bounds.Height - TopPad - BottomPad;
        if (plotWidth >= 40 && plotHeight >= 20)
        {
            var palette = _palette ??= new ChartPalette(this);
            var points = Points ?? [];
            int windowSeconds = Math.Max(10, WindowSeconds);
            int windowStart = ThroughputTimeline.FindWindowStart(points, windowSeconds);
            var latest = points.Count > 0 ? points[^1].TimestampUtc : DateTimeOffset.UtcNow;
            var area = new Rect(LeftPad, TopPad, plotWidth, plotHeight);
            _plot = new PlotArea(area, GetCeiling(points, windowStart), UseLogScale, latest, windowSeconds);

            DrawAxes(dc, _plot, palette);
            if (points.Count == 0)
            {
                var empty = GetLabel("等待数据…");
                dc.DrawText(empty, new Point(LeftPad + (plotWidth - empty.Width) / 2, TopPad + (plotHeight - empty.Height) / 2));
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
                end = ThroughputTimeline.FindSegmentEnd(points, start);
                readHead = DrawSeries(dc, points, start, end, plot, palette.Read, static p => p.ReadBytesPerSec);
                writeHead = DrawSeries(dc, points, start, end, plot, palette.Write, static p => p.WriteBytesPerSec);
            }
        }

        // 断档之后的首个采样与之前的曲线不相连，直接出现即可
        double distance = slide ? readHead.Width : 0;
        SetOrAnimate(_seriesOffset, TranslateTransform.XProperty, distance > 0 ? CreateSlide(static (p, width) => width * (1 - p), distance) : null, 0);
        _readHead.Update(readHead, palette.Read.Brush, palette.Surface, distance > 0);
        _writeHead.Update(writeHead, palette.Write.Brush, palette.Surface, distance > 0);
    }

    /// <summary>
    /// 把“进度 → 数值”的函数转成关键帧。进度按三次缓出推进；曲线平移与端点圆点用同一组时刻，圆点因此始终贴在曲线上。
    /// </summary>
    private static DoubleAnimationUsingKeyFrames CreateSlide<TState>(Func<double, TState, double> getValue, TState state)
    {
        const int steps = 10;
        var animation = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(SlideMilliseconds) };
        for (int i = 0; i <= steps; i++)
        {
            double progress = (double)i / steps;
            double time = 1 - Math.Cbrt(1 - progress);
            animation.KeyFrames.Add(new LinearDoubleKeyFrame(getValue(progress, state), KeyTime.FromPercent(time)));
        }

        Timeline.SetDesiredFrameRate(animation, SlideFrameRate);
        return animation;
    }

    private static void SetOrAnimate(TranslateTransform target, DependencyProperty property, DoubleAnimationUsingKeyFrames? animation, double value)
    {
        // 动画从下一帧才开始生效，先把基准值设为起点，避免终点画面闪现一帧
        target.SetValue(property, animation is null ? value : animation.KeyFrames[0].Value);
        target.BeginAnimation(property, animation);
    }

    private void DrawAxes(DrawingContext dc, PlotArea plot, ChartPalette palette)
    {
        var area = plot.Area;
        foreach (double tick in RateAxis.GetTicks(plot.Ceiling, plot.LogScale))
        {
            double y = plot.MapY(tick);
            double snapped = Math.Round(y) + 0.5;
            dc.DrawLine(palette.GridPen, new Point(area.Left, snapped), new Point(area.Right, snapped));
            var label = GetLabel(tick == 0 ? "0" : ByteRateFormatter.FormatAxisRate(tick));
            dc.DrawText(label, new Point(area.Left - label.Width - 10, y - label.Height / 2));
        }

        dc.DrawText(GetLabel($"{plot.WindowSeconds / 60} 分钟前"), new Point(area.Left, area.Bottom + 4));
        var now = GetLabel(IsLive || Points is not { Count: > 0 } ? "现在" : FormatTime(plot.Latest));
        dc.DrawText(now, new Point(area.Right - now.Width, area.Bottom + 4));
    }

    /// <summary>绘制一段连续无断档的采样，返回其末端。</summary>
    private static CurveEnd DrawSeries(
        DrawingContext dc,
        IReadOnlyList<ThroughputPoint> points,
        int start,
        int end,
        PlotArea plot,
        SeriesStyle style,
        Func<ThroughputPoint, double> selector)
    {
        int count = end - start;
        Span<double> x = count <= 512 ? stackalloc double[count] : new double[count];
        Span<double> y = count <= 512 ? stackalloc double[count] : new double[count];
        for (int i = 0; i < count; i++)
        {
            x[i] = plot.MapX(points[start + i].TimestampUtc);
            y[i] = plot.MapY(selector(points[start + i]));
        }

        if (count == 1)
        {
            dc.DrawEllipse(style.Brush, null, new Point(x[0], y[0]), 3, 3);
            return new CurveEnd(x[0], y[0], y[0], 0, 0, 0);
        }

        Span<double> tangents = count <= 512 ? stackalloc double[count] : new double[count];
        MonotoneCurve.ComputeTangents(x, y, tangents);

        var line = new StreamGeometry();
        var area = new StreamGeometry();
        using (var lineContext = line.Open())
        using (var areaContext = area.Open())
        {
            var first = new Point(x[0], y[0]);
            lineContext.BeginFigure(first, isFilled: false, isClosed: false);
            areaContext.BeginFigure(new Point(first.X, plot.Area.Bottom), isFilled: true, isClosed: true);
            areaContext.LineTo(first, isStroked: false, isSmoothJoin: false);
            for (int i = 1; i < count; i++)
            {
                double third = (x[i] - x[i - 1]) / 3;
                var control1 = new Point(x[i - 1] + third, y[i - 1] + tangents[i - 1] * third);
                var control2 = new Point(x[i] - third, y[i] - tangents[i] * third);
                var target = new Point(x[i], y[i]);
                lineContext.BezierTo(control1, control2, target, isStroked: true, isSmoothJoin: true);
                areaContext.BezierTo(control1, control2, target, isStroked: false, isSmoothJoin: true);
            }

            areaContext.LineTo(new Point(x[^1], plot.Area.Bottom), isStroked: false, isSmoothJoin: false);
        }

        line.Freeze();
        area.Freeze();
        dc.DrawGeometry(style.Area, null, area);
        dc.DrawGeometry(null, style.Line, line);

        double width = x[^1] - x[^2];
        return new CurveEnd(x[^1], y[^2], y[^1], tangents[^2] * width, tangents[^1] * width, width);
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

        int nearest = ThroughputTimeline.FindNearest(points, plot.WindowSeconds, (hover.X - area.Left) / area.Width);
        if (nearest < 0)
        {
            return;
        }

        var point = points[nearest];
        double x = Math.Min(area.Right, plot.MapX(point.TimestampUtc));
        double snapped = Math.Round(x) + 0.5;
        dc.DrawLine(palette.CrosshairPen, new Point(snapped, area.Top), new Point(snapped, area.Bottom));
        foreach (var (brush, value) in new[] { (palette.Read.Brush, point.ReadBytesPerSec), (palette.Write.Brush, point.WriteBytesPerSec) })
        {
            var center = new Point(x, plot.MapY(value));
            dc.DrawEllipse(palette.Surface, null, center, 6, 6);
            dc.DrawEllipse(brush, null, center, 4, 4);
        }

        DrawReadout(dc, point, x, area, palette);
    }

    /// <summary>悬停读数卡片：数值在前、名称在后，短色条对应曲线颜色。</summary>
    private void DrawReadout(DrawingContext dc, ThroughputPoint point, double anchorX, Rect area, ChartPalette palette)
    {
        var time = CreateText(FormatTime(point.TimestampUtc), RegularTypeface, 11, LabelBrush);
        var rows = new (Brush? Key, FormattedText Value, FormattedText Name)[]
        {
            (palette.Read.Brush, CreateValue(ByteRateFormatter.FormatBytesPerSec(point.ReadBytesPerSec)), CreateName("读取")),
            (palette.Write.Brush, CreateValue(ByteRateFormatter.FormatBytesPerSec(point.WriteBytesPerSec)), CreateName("写入")),
            (null, CreateValue(ByteRateFormatter.FormatIops(point.TotalIops)), CreateName("每秒次数"))
        };

        const double padding = 10;
        const double keyWidth = 18;
        const double gap = 12;
        const double rowHeight = 18;
        double valueWidth = rows.Max(r => r.Value.Width);
        double width = padding * 2 + keyWidth + valueWidth + gap + rows.Max(r => r.Name.Width);
        double height = padding * 2 + rowHeight * (rows.Length + 1) - 2;

        double left = anchorX + 14 + width <= area.Right ? anchorX + 14 : anchorX - 14 - width;
        left = Math.Max(area.Left, left);
        double top = Math.Max(1, Math.Min(area.Top, ActualHeight - height - 1));
        dc.DrawRoundedRectangle(palette.Surface, palette.GridPen, new Rect(left + 0.5, top + 0.5, width, height), 8, 8);

        double y = top + padding;
        dc.DrawText(time, new Point(left + padding, y));
        foreach (var (key, value, name) in rows)
        {
            y += rowHeight;
            if (key is not null)
            {
                dc.DrawRoundedRectangle(key, null, new Rect(left + padding, y + value.Height / 2 - 1, 10, 2.5), 1.25, 1.25);
            }

            dc.DrawText(value, new Point(left + padding + keyWidth, y));
            dc.DrawText(name, new Point(left + padding + keyWidth + valueWidth + gap, y + value.Height - name.Height));
        }

        FormattedText CreateValue(string text) => CreateText(text, StrongTypeface, 12, TextBrush);
        FormattedText CreateName(string text) => CreateText(text, RegularTypeface, 11, LabelBrush);
    }

    private static string FormatTime(DateTimeOffset timestamp) =>
        timestamp.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    private FormattedText GetLabel(string text)
    {
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (dpi != _labelCacheDpi || _labelCache.Count > 64)
        {
            _labelCache.Clear();
            _labelCacheDpi = dpi;
        }

        if (!_labelCache.TryGetValue(text, out var label))
        {
            _labelCache[text] = label = CreateText(text, RegularTypeface, 11, LabelBrush);
        }

        return label;
    }

    private FormattedText CreateText(string text, Typeface typeface, double size, Brush brush) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, typeface, size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    /// <summary>绘图区的坐标映射：横轴按时间戳，纵轴按线性或对数刻度。</summary>
    private sealed record PlotArea(Rect Area, double Ceiling, bool LogScale, DateTimeOffset Latest, int WindowSeconds)
    {
        public double MapX(DateTimeOffset timestamp) =>
            Area.Left + ThroughputTimeline.GetPosition(timestamp, Latest, WindowSeconds) * Area.Width;

        public double MapY(double value) => Area.Bottom - RateAxis.GetPosition(value, Ceiling, LogScale) * Area.Height;
    }

    /// <summary>曲线的最后一小段：末端位置，以及从倒数第二个采样到最新采样的走势。</summary>
    private readonly record struct CurveEnd(double X, double PreviousY, double Y, double StartDelta, double EndDelta, double Width)
    {
        public static CurveEnd None { get; } = new(double.NaN, 0, 0, 0, 0, 0);

        public double GetY(double progress) => MonotoneCurve.Interpolate(progress, PreviousY, Y, StartDelta, EndDelta);
    }

    /// <summary>标出最新采样的圆点。横向固定在曲线末端，纵向随曲线移动。</summary>
    private sealed class HeadMarker : DrawingVisual
    {
        private readonly TranslateTransform _position = new();

        public HeadMarker() => Transform = _position;

        public void Update(CurveEnd end, Brush brush, Brush surface, bool animate)
        {
            using (var dc = RenderOpen())
            {
                if (double.IsNaN(end.X))
                {
                    return;
                }

                dc.DrawEllipse(surface, null, default, 5, 5);
                dc.DrawEllipse(brush, null, default, 3, 3);
            }

            _position.X = end.X;
            SetOrAnimate(_position, TranslateTransform.YProperty, animate ? CreateSlide(static (p, e) => e.GetY(p), end) : null, end.Y);
        }
    }

    private sealed record SeriesStyle(Brush Brush, Pen Line, Brush Area);

    /// <summary>由主题画刷派生的冻结画笔，仅在主题变化时重建。</summary>
    private sealed class ChartPalette(ThroughputChartControl chart)
    {
        public SeriesStyle Read { get; } = CreateSeries(chart.ReadBrush);
        public SeriesStyle Write { get; } = CreateSeries(chart.WriteBrush);
        public Brush Surface { get; } = chart.SurfaceBrush;
        public Pen GridPen { get; } = CreatePen(chart.GridLineBrush, 1);
        public Pen CrosshairPen { get; } = CreatePen(chart.LabelBrush, 1);

        private static SeriesStyle CreateSeries(Brush brush)
        {
            var color = (brush as SolidColorBrush)?.Color ?? Colors.Gray;
            var area = new LinearGradientBrush(
                Color.FromArgb(0x2C, color.R, color.G, color.B),
                Color.FromArgb(0x05, color.R, color.G, color.B),
                angle: 90);
            area.Freeze();
            return new SeriesStyle(brush, CreatePen(brush, 2), area);
        }

        private static Pen CreatePen(Brush brush, double thickness)
        {
            var pen = new Pen(brush, thickness)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round
            };
            if (pen.CanFreeze)
            {
                pen.Freeze();
            }

            return pen;
        }
    }
}
