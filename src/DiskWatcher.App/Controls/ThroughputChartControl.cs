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
/// - 新采样到达时曲线平滑左移、纵轴量程平滑过渡，动画只持续约半秒，其余时间不重绘；
/// - 悬停读数画在独立的图层上，移动鼠标不会重绘整张图。
/// </summary>
public sealed class ThroughputChartControl : FrameworkElement
{
    private const double LeftPad = 68;
    private const double RightPad = 8;
    private const double TopPad = 10;
    private const double BottomPad = 20;
    private const int TransitionMilliseconds = 500;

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

    /// <summary>从上一次采样过渡到最新采样的进度，由动画驱动。</summary>
    private static readonly DependencyProperty TransitionProperty = Register(
        "Transition", 1.0, FrameworkPropertyMetadataOptions.AffectsRender);

    private static readonly FontFamily ChartFont = new("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI");
    private static readonly Typeface RegularTypeface = new(ChartFont, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface StrongTypeface = new(ChartFont, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    private readonly DrawingVisual _hoverLayer = new();
    private readonly Dictionary<string, FormattedText> _labelCache = [];
    private double _labelCacheDpi;
    private ChartPalette? _palette;
    private PlotArea? _plot;
    private Point? _hoverPosition;
    private double _ceilingFrom;
    private double _ceilingTo;

    public ThroughputChartControl()
    {
        ClipToBounds = true;
        AddVisualChild(_hoverLayer);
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

    protected override int VisualChildrenCount => 1;

    protected override Visual GetVisualChild(int index) => _hoverLayer;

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

    private static void OnPointsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var chart = (ThroughputChartControl)d;
        bool hasNewSample =
            e.OldValue is IReadOnlyList<ThroughputPoint> { Count: > 0 } before &&
            e.NewValue is IReadOnlyList<ThroughputPoint> { Count: > 1 } after &&
            after[^1].TimestampUtc > before[^1].TimestampUtc;

        if (hasNewSample && chart.IsVisible && Motion.IsContinuousEnabled)
        {
            var animation = Motion.CreateAnimation(0, 1, TransitionMilliseconds);
            Timeline.SetDesiredFrameRate(animation, 30);
            chart.BeginAnimation(TransitionProperty, animation);
        }
        else
        {
            chart.BeginAnimation(TransitionProperty, null);
        }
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
        var bounds = new Rect(0, 0, ActualWidth, ActualHeight);

        // WPF 只对绘制过的区域做命中测试；铺一层透明底，鼠标停在曲线以外的空白处也能触发悬停读数
        dc.DrawRectangle(Brushes.Transparent, null, bounds);

        double plotWidth = bounds.Width - LeftPad - RightPad;
        double plotHeight = bounds.Height - TopPad - BottomPad;
        if (plotWidth < 40 || plotHeight < 20)
        {
            RenderHoverLayer();
            return;
        }

        var palette = _palette ??= new ChartPalette(this);
        var points = Points ?? [];
        int windowSeconds = Math.Max(10, WindowSeconds);
        double transition = (double)GetValue(TransitionProperty);

        int windowStart = ThroughputTimeline.FindWindowStart(points, windowSeconds);
        double ceiling = GetAnimatedCeiling(points, windowStart, transition);
        var latest = points.Count > 0 ? points[^1].TimestampUtc : DateTimeOffset.UtcNow;
        bool headIsMoving = transition < 1 && points.Count > 1 && ThroughputTimeline.FindSegmentEnd(points, points.Count - 2) == points.Count;
        if (headIsMoving)
        {
            var previous = points[^2].TimestampUtc;
            latest = previous + (latest - previous) * transition;
        }

        var plot = new PlotArea(new Rect(LeftPad, TopPad, plotWidth, plotHeight), ceiling, UseLogScale, latest, windowSeconds);
        DrawAxes(dc, plot, palette);

        if (points.Count == 0)
        {
            var empty = GetLabel("等待数据…");
            dc.DrawText(empty, new Point(LeftPad + (plotWidth - empty.Width) / 2, TopPad + (plotHeight - empty.Height) / 2));
        }
        else
        {
            // 左侧滑出窗口的部分要裁掉；上下和右侧留出线宽与端点圆点的余量
            dc.PushClip(new RectangleGeometry(new Rect(LeftPad, 0, plotWidth + RightPad, TopPad + plotHeight + 2)));
            int start = Math.Max(0, windowStart - 1);
            for (int end; start < points.Count; start = end)
            {
                end = ThroughputTimeline.FindSegmentEnd(points, start);
                double headProgress = headIsMoving && end == points.Count ? transition : 1;
                DrawSeries(dc, points, start, end, plot, palette.Read, palette.Surface, static p => p.ReadBytesPerSec, headProgress);
                DrawSeries(dc, points, start, end, plot, palette.Write, palette.Surface, static p => p.WriteBytesPerSec, headProgress);
            }

            dc.Pop();
        }

        _plot = plot;
        RenderHoverLayer();
    }

    /// <summary>纵轴量程在过渡期间从旧上限渐变到新上限，避免整条曲线突然跳变。</summary>
    private double GetAnimatedCeiling(IReadOnlyList<ThroughputPoint> points, int windowStart, double transition)
    {
        double max = 0;
        for (int i = windowStart; i < points.Count; i++)
        {
            max = Math.Max(max, Math.Max(points[i].ReadBytesPerSec, points[i].WriteBytesPerSec));
        }

        double target = RateAxis.GetCeiling(max);
        if (target != _ceilingTo)
        {
            _ceilingFrom = _ceilingTo > 0 ? _ceilingTo : target;
            _ceilingTo = target;
        }

        if (transition >= 1)
        {
            _ceilingFrom = target;
        }

        return _ceilingFrom + (target - _ceilingFrom) * transition;
    }

    private void DrawAxes(DrawingContext dc, PlotArea plot, ChartPalette palette)
    {
        var area = plot.Area;
        foreach (double tick in RateAxis.GetTicks(_ceilingTo, plot.LogScale))
        {
            double y = plot.MapY(tick);
            if (y < area.Top - 0.5)
            {
                continue;
            }

            double snapped = Math.Round(y) + 0.5;
            dc.DrawLine(palette.GridPen, new Point(area.Left, snapped), new Point(area.Right, snapped));
            var label = GetLabel(tick == 0 ? "0" : ByteRateFormatter.FormatAxisRate(tick));
            dc.DrawText(label, new Point(area.Left - label.Width - 10, y - label.Height / 2));
        }

        dc.DrawText(GetLabel($"{plot.WindowSeconds / 60} 分钟前"), new Point(area.Left, area.Bottom + 4));
        var now = GetLabel(IsLive || Points is not { Count: > 0 } ? "现在" : FormatTime(plot.Latest));
        dc.DrawText(now, new Point(area.Right - now.Width, area.Bottom + 4));
    }

    /// <summary>
    /// 绘制一段连续无断档的采样。<paramref name="headProgress"/> 小于 1 时，末端从倒数第二个采样滑向最新采样。
    /// </summary>
    private static void DrawSeries(
        DrawingContext dc,
        IReadOnlyList<ThroughputPoint> points,
        int start,
        int end,
        PlotArea plot,
        SeriesStyle style,
        Brush surface,
        Func<ThroughputPoint, double> selector,
        double headProgress)
    {
        int count = end - start;
        Span<double> x = count <= 512 ? stackalloc double[count] : new double[count];
        Span<double> y = count <= 512 ? stackalloc double[count] : new double[count];
        for (int i = 0; i < count; i++)
        {
            x[i] = plot.MapX(points[start + i].TimestampUtc);
            y[i] = plot.MapY(selector(points[start + i]));
        }

        if (headProgress < 1 && count > 1)
        {
            x[count - 1] = x[count - 2] + (x[count - 1] - x[count - 2]) * headProgress;
            y[count - 1] = y[count - 2] + (y[count - 1] - y[count - 2]) * headProgress;
            if (x[count - 1] - x[count - 2] < 0.01)
            {
                count--;
            }
        }

        var head = new Point(x[count - 1], y[count - 1]);
        if (count > 1)
        {
            Span<double> tangents = count <= 512 ? stackalloc double[count] : new double[count];
            MonotoneCurve.ComputeTangents(x[..count], y[..count], tangents);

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

                areaContext.LineTo(new Point(head.X, plot.Area.Bottom), isStroked: false, isSmoothJoin: false);
            }

            line.Freeze();
            area.Freeze();
            dc.DrawGeometry(style.Area, null, area);
            dc.DrawGeometry(null, style.Line, line);
        }

        bool isLiveHead = end == points.Count;
        if (isLiveHead || count == 1)
        {
            dc.DrawEllipse(surface, null, head, 5, 5);
            dc.DrawEllipse(style.Brush, null, head, 3, 3);
        }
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
