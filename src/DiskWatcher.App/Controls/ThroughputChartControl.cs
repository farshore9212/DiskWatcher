using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using DiskWatcher.Core.Charting;
using DiskWatcher.Core.Formatting;
using DiskWatcher.Core.Models;

namespace DiskWatcher.App.Controls;

/// <summary>
/// 零临时数组分配的高性能 WPF 矢量实时读写速率折线/面积图控件：
/// - 双通道显示读取（Fluent 蓝）与写入（Fluent 琥珀橙）；
/// - 支持线性刻度与对数刻度切换（避免偶发单秒大峰值压扁其余时段波形）；
/// - 横轴按采样时间戳定位，暂停或停顿期间显示为断开；
/// - 支持 60 秒 / 5 分钟窗口及鼠标悬停十字线查看精确读数，所有画刷与画笔均冻结缓存。
/// </summary>
public sealed class ThroughputChartControl : FrameworkElement
{
    public static readonly DependencyProperty PointsProperty = DependencyProperty.Register(
        nameof(Points),
        typeof(IReadOnlyList<ThroughputPoint>),
        typeof(ThroughputChartControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty WindowSecondsProperty = DependencyProperty.Register(
        nameof(WindowSeconds),
        typeof(int),
        typeof(ThroughputChartControl),
        new FrameworkPropertyMetadata(60, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty UseLogScaleProperty = DependencyProperty.Register(
        nameof(UseLogScale),
        typeof(bool),
        typeof(ThroughputChartControl),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty LabelBrushProperty = DependencyProperty.Register(
        nameof(LabelBrush),
        typeof(Brush),
        typeof(ThroughputChartControl),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty GridLineBrushProperty = DependencyProperty.Register(
        nameof(GridLineBrush),
        typeof(Brush),
        typeof(ThroughputChartControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnGridLineBrushChanged));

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

    public Brush LabelBrush
    {
        get => (Brush)GetValue(LabelBrushProperty);
        set => SetValue(LabelBrushProperty, value);
    }

    public Brush? GridLineBrush
    {
        get => (Brush?)GetValue(GridLineBrushProperty);
        set => SetValue(GridLineBrushProperty, value);
    }

    private static readonly Color ReadColor = Color.FromRgb(0x00, 0x78, 0xD4);
    private static readonly Color WriteColor = Color.FromRgb(0xE0, 0x6C, 0x1B);

    private static readonly Pen ReadPen = CreateFrozenPen(ReadColor, 1.8);
    private static readonly Pen WritePen = CreateFrozenPen(WriteColor, 1.8);
    private static readonly Brush ReadAreaBrush = CreateAreaBrush(ReadColor);
    private static readonly Brush WriteAreaBrush = CreateAreaBrush(WriteColor);
    private static readonly Brush ReadDotBrush = CreateFrozenBrush(ReadColor);
    private static readonly Brush WriteDotBrush = CreateFrozenBrush(WriteColor);
    private static readonly Brush TooltipReadBrush = CreateFrozenBrush(Color.FromRgb(0x66, 0xBC, 0xFF));
    private static readonly Brush TooltipWriteBrush = CreateFrozenBrush(Color.FromRgb(0xFF, 0xAA, 0x66));
    private static readonly Pen DefaultGridPen = CreateFrozenPen(Color.FromArgb(0x28, 0x80, 0x80, 0x80), 1.0);
    private static readonly Pen CrosshairPen = CreateDashedPen(Color.FromArgb(0x88, 0x80, 0x80, 0x80));
    private static readonly Brush TooltipBgBrush = CreateFrozenBrush(Color.FromArgb(0xE6, 0x1F, 0x24, 0x2B));
    private static readonly Pen TooltipBorderPen = CreateFrozenPen(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF), 1.0);
    private static readonly Typeface ChartTypeface = new(new FontFamily("Segoe UI, Microsoft YaHei UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface BoldTypeface = new(new FontFamily("Segoe UI, Microsoft YaHei UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    private static readonly double[] NiceSteps = [1, 2, 5, 10, 20, 50, 100, 200, 500, 1024];

    private Pen _cachedGridPen = DefaultGridPen;
    private Point? _hoverPosition;

    public ThroughputChartControl()
    {
        ClipToBounds = true;
        SnapsToDevicePixels = true;
    }

    private static void OnGridLineBrushChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ThroughputChartControl chart)
        {
            if (e.NewValue is Brush brush)
            {
                var pen = new Pen(brush, 1.0);
                if (pen.CanFreeze) pen.Freeze();
                chart._cachedGridPen = pen;
            }
            else
            {
                chart._cachedGridPen = DefaultGridPen;
            }
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        _hoverPosition = e.GetPosition(this);
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _hoverPosition = null;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        double width = ActualWidth;
        double height = ActualHeight;
        if (width < 80 || height < 50)
        {
            return;
        }

        // WPF 只对绘制过的区域做命中测试；铺一层透明底，鼠标停在曲线以外的空白处也能触发悬停读数
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height));

        const double leftPad = 72;
        const double rightPad = 14;
        const double topPad = 12;
        const double bottomPad = 22;

        double plotLeft = leftPad;
        double plotTop = topPad;
        double plotWidth = Math.Max(10, width - leftPad - rightPad);
        double plotHeight = Math.Max(10, height - topPad - bottomPad);
        double plotBottom = plotTop + plotHeight;

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        int windowSeconds = Math.Max(10, WindowSeconds);
        bool logScale = UseLogScale;

        var points = Points ?? [];
        int startIndex = ThroughputTimeline.FindWindowStart(points, windowSeconds);

        double maxObserved = 0;
        for (int i = startIndex; i < points.Count; i++)
        {
            maxObserved = Math.Max(maxObserved, Math.Max(points[i].ReadBytesPerSec, points[i].WriteBytesPerSec));
        }

        double yMax = ComputeNiceCeiling(maxObserved);
        double logMax = Math.Log10(yMax + 1.0);

        // 水平网格线与纵轴刻度
        const int horizontalSteps = 4;
        for (int i = 0; i <= horizontalSteps; i++)
        {
            double ratio = (double)i / horizontalSteps;
            double y = plotBottom - ratio * plotHeight;
            dc.DrawLine(_cachedGridPen, new Point(plotLeft, y), new Point(plotLeft + plotWidth, y));

            double tickValue = logScale
                ? (i == 0 ? 0 : Math.Pow(10.0, ratio * logMax) - 1.0)
                : yMax * ratio;

            string label = ByteRateFormatter.FormatBytesPerSec(tickValue);
            var ft = new FormattedText(label, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, ChartTypeface, 10.5, LabelBrush, dpi);
            dc.DrawText(ft, new Point(Math.Max(2, plotLeft - ft.Width - 8), y - ft.Height / 2));
        }

        // 横轴时间标尺
        string leftAxisText = windowSeconds >= 60 ? $"-{windowSeconds / 60} 分钟" : $"-{windowSeconds} 秒";
        string scaleSuffix = logScale ? "（对数刻度）" : string.Empty;
        var leftTimeFt = new FormattedText(leftAxisText + scaleSuffix, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, ChartTypeface, 10, LabelBrush, dpi);
        var rightTimeFt = new FormattedText("现在", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, ChartTypeface, 10, LabelBrush, dpi);
        dc.DrawText(leftTimeFt, new Point(plotLeft, plotBottom + 4));
        dc.DrawText(rightTimeFt, new Point(plotLeft + plotWidth - rightTimeFt.Width, plotBottom + 4));

        if (points.Count == 0)
        {
            var emptyFt = new FormattedText("等待监控数据...", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, ChartTypeface, 12, LabelBrush, dpi);
            dc.DrawText(emptyFt, new Point(plotLeft + (plotWidth - emptyFt.Width) / 2, plotTop + (plotHeight - emptyFt.Height) / 2));
            return;
        }

        var plot = new PlotArea(plotLeft, plotBottom, plotWidth, plotHeight, yMax, logScale, logMax, points[^1].TimestampUtc, windowSeconds);

        for (int segmentStart = startIndex; segmentStart < points.Count;)
        {
            int segmentEnd = ThroughputTimeline.FindSegmentEnd(points, segmentStart);
            DrawSegment(dc, points, segmentStart, segmentEnd, in plot, isWrite: false, ReadAreaBrush, ReadPen);
            DrawSegment(dc, points, segmentStart, segmentEnd, in plot, isWrite: true, WriteAreaBrush, WritePen);
            segmentStart = segmentEnd;
        }

        // 鼠标悬停十字线与精确读数浮层
        if (_hoverPosition is { } hover &&
            hover.X >= plotLeft && hover.X <= plotLeft + plotWidth &&
            hover.Y >= plotTop && hover.Y <= plotBottom)
        {
            int nearest = ThroughputTimeline.FindNearest(points, windowSeconds, (hover.X - plotLeft) / plotWidth);
            if (nearest >= 0)
            {
                var pt = points[nearest];
                double x = plot.MapX(pt.TimestampUtc);

                dc.DrawLine(CrosshairPen, new Point(x, plotTop), new Point(x, plotBottom));
                dc.DrawEllipse(ReadDotBrush, null, new Point(x, plot.MapY(pt.ReadBytesPerSec)), 3.5, 3.5);
                dc.DrawEllipse(WriteDotBrush, null, new Point(x, plot.MapY(pt.WriteBytesPerSec)), 3.5, 3.5);

                DrawHoverTooltip(dc, pt, x, plotTop, plotLeft, plotWidth, dpi);
            }
        }
    }

    /// <summary>绘图区的坐标映射：横轴按时间戳，纵轴按线性或对数刻度。</summary>
    private readonly record struct PlotArea(
        double Left,
        double Bottom,
        double Width,
        double Height,
        double YMax,
        bool LogScale,
        double LogMax,
        DateTimeOffset Latest,
        int WindowSeconds)
    {
        public double MapX(DateTimeOffset timestamp) =>
            Left + ThroughputTimeline.GetPosition(timestamp, Latest, WindowSeconds) * Width;

        public double MapY(double value)
        {
            if (value <= 0)
            {
                return Bottom;
            }

            double ratio = LogScale
                ? Math.Clamp(Math.Log10(value + 1.0) / LogMax, 0, 1)
                : Math.Clamp(value / YMax, 0, 1);

            return Bottom - ratio * Height;
        }
    }

    /// <summary>绘制一段连续无断档的采样；孤立的单个采样点画成圆点。</summary>
    private static void DrawSegment(
        DrawingContext dc,
        IReadOnlyList<ThroughputPoint> points,
        int start,
        int end,
        in PlotArea plot,
        bool isWrite,
        Brush areaBrush,
        Pen linePen)
    {
        var first = MapPoint(points[start], in plot, isWrite);
        if (end - start == 1)
        {
            dc.DrawEllipse(linePen.Brush, null, first, 2.5, 2.5);
            return;
        }

        var lineGeo = new StreamGeometry();
        var areaGeo = new StreamGeometry();

        using (var lineCtx = lineGeo.Open())
        using (var areaCtx = areaGeo.Open())
        {
            lineCtx.BeginFigure(first, isFilled: false, isClosed: false);
            areaCtx.BeginFigure(new Point(first.X, plot.Bottom), isFilled: true, isClosed: true);
            areaCtx.LineTo(first, isStroked: false, isSmoothJoin: false);

            var last = first;
            for (int i = start + 1; i < end; i++)
            {
                last = MapPoint(points[i], in plot, isWrite);
                lineCtx.LineTo(last, isStroked: true, isSmoothJoin: true);
                areaCtx.LineTo(last, isStroked: false, isSmoothJoin: true);
            }

            areaCtx.LineTo(new Point(last.X, plot.Bottom), isStroked: false, isSmoothJoin: false);
        }

        lineGeo.Freeze();
        areaGeo.Freeze();
        dc.DrawGeometry(areaBrush, null, areaGeo);
        dc.DrawGeometry(null, linePen, lineGeo);
    }

    private static Point MapPoint(ThroughputPoint point, in PlotArea plot, bool isWrite) =>
        new(plot.MapX(point.TimestampUtc), plot.MapY(isWrite ? point.WriteBytesPerSec : point.ReadBytesPerSec));

    private static void DrawHoverTooltip(
        DrawingContext dc,
        ThroughputPoint pt,
        double anchorX,
        double plotTop,
        double plotLeft,
        double plotWidth,
        double dpi)
    {
        string timeLine = pt.TimestampUtc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        string readLine = $"读取：{ByteRateFormatter.FormatBytesPerSec(pt.ReadBytesPerSec)}";
        string writeLine = $"写入：{ByteRateFormatter.FormatBytesPerSec(pt.WriteBytesPerSec)}";
        string iopsLine = $"IOPS：{ByteRateFormatter.FormatIops(pt.TotalIops)}";

        var ftTime = new FormattedText(timeLine, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, BoldTypeface, 11, Brushes.White, dpi);
        var ftRead = new FormattedText(readLine, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, ChartTypeface, 11, TooltipReadBrush, dpi);
        var ftWrite = new FormattedText(writeLine, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, ChartTypeface, 11, TooltipWriteBrush, dpi);
        var ftIops = new FormattedText(iopsLine, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, ChartTypeface, 10.5, Brushes.LightGray, dpi);

        double boxWidth = Math.Max(Math.Max(ftTime.Width, ftRead.Width), Math.Max(ftWrite.Width, ftIops.Width)) + 18;
        double boxHeight = ftTime.Height + ftRead.Height + ftWrite.Height + ftIops.Height + 18;

        double boxX = anchorX + 12;
        if (boxX + boxWidth > plotLeft + plotWidth)
        {
            boxX = anchorX - boxWidth - 12;
        }
        boxX = Math.Max(plotLeft + 4, boxX);
        double boxY = plotTop + 6;

        dc.DrawRoundedRectangle(TooltipBgBrush, TooltipBorderPen, new Rect(boxX, boxY, boxWidth, boxHeight), 6, 6);

        double textY = boxY + 6;
        dc.DrawText(ftTime, new Point(boxX + 9, textY));
        textY += ftTime.Height + 2;
        dc.DrawText(ftRead, new Point(boxX + 9, textY));
        textY += ftRead.Height + 1;
        dc.DrawText(ftWrite, new Point(boxX + 9, textY));
        textY += ftWrite.Height + 1;
        dc.DrawText(ftIops, new Point(boxX + 9, textY));
    }

    private static double ComputeNiceCeiling(double maxObserved)
    {
        const double minCeiling = 64 * 1024; // 64 KB/s
        if (maxObserved <= minCeiling)
        {
            return minCeiling;
        }

        double target = maxObserved * 1.15;
        double exponent = Math.Floor(Math.Log(target, 1024.0));
        double unit = Math.Pow(1024.0, exponent);
        double normalized = target / unit;

        foreach (double step in NiceSteps)
        {
            if (normalized <= step)
            {
                return step * unit;
            }
        }

        return 1024 * unit;
    }

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Pen CreateFrozenPen(Color color, double thickness)
    {
        var pen = new Pen(CreateFrozenBrush(color), thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        pen.Freeze();
        return pen;
    }

    private static Pen CreateDashedPen(Color color)
    {
        var pen = new Pen(CreateFrozenBrush(color), 1.0)
        {
            DashStyle = DashStyles.Dash
        };
        pen.Freeze();
        return pen;
    }

    private static Brush CreateAreaBrush(Color color)
    {
        var brush = new LinearGradientBrush(
            Color.FromArgb(0x45, color.R, color.G, color.B),
            Color.FromArgb(0x04, color.R, color.G, color.B),
            new Point(0, 0),
            new Point(0, 1));
        brush.Freeze();
        return brush;
    }
}
