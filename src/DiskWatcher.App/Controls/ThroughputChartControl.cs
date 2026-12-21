using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using DiskWatcher.Core.Formatting;
using DiskWatcher.Core.Models;

namespace DiskWatcher.App.Controls;

/// <summary>
/// 轻量级高性能 WPF 矢量实时读写速率折线/面积图控件。
/// 双通道显示读取（Fluent 蓝）与写入（Fluent 琥珀橙），自动缩放纵轴刻度并支持鼠标悬停十字线查看精确读数。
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

    public static readonly DependencyProperty LabelBrushProperty = DependencyProperty.Register(
        nameof(LabelBrush),
        typeof(Brush),
        typeof(ThroughputChartControl),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty GridLineBrushProperty = DependencyProperty.Register(
        nameof(GridLineBrush),
        typeof(Brush),
        typeof(ThroughputChartControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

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
    private static readonly Pen CrosshairPen = CreateDashedPen(Color.FromArgb(0x88, 0x80, 0x80, 0x80));
    private static readonly Brush TooltipBgBrush = CreateFrozenBrush(Color.FromArgb(0xE6, 0x1F, 0x24, 0x2B));
    private static readonly Pen TooltipBorderPen = CreateFrozenPen(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF), 1.0);
    private static readonly Typeface ChartTypeface = new(new FontFamily("Segoe UI, Microsoft YaHei UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface BoldTypeface = new(new FontFamily("Segoe UI, Microsoft YaHei UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    private Point? _hoverPosition;

    public ThroughputChartControl()
    {
        ClipToBounds = true;
        SnapsToDevicePixels = true;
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

        const double leftPad = 68;
        const double rightPad = 14;
        const double topPad = 12;
        const double bottomPad = 22;

        double plotLeft = leftPad;
        double plotTop = topPad;
        double plotWidth = Math.Max(10, width - leftPad - rightPad);
        double plotHeight = Math.Max(10, height - topPad - bottomPad);
        double plotBottom = plotTop + plotHeight;

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        int windowCount = Math.Max(10, WindowSeconds);

        var allPoints = Points;
        ReadOnlySpan<ThroughputPoint> visible = [];
        ThroughputPoint[]? sliceArray = null;
        if (allPoints is { Count: > 0 })
        {
            int take = Math.Min(allPoints.Count, windowCount);
            int start = allPoints.Count - take;
            sliceArray = new ThroughputPoint[take];
            for (int i = 0; i < take; i++)
            {
                sliceArray[i] = allPoints[start + i];
            }
            visible = sliceArray;
        }

        double maxObserved = 0;
        for (int i = 0; i < visible.Length; i++)
        {
            double peak = Math.Max(visible[i].ReadBytesPerSec, visible[i].WriteBytesPerSec);
            if (peak > maxObserved)
            {
                maxObserved = peak;
            }
        }

        double yMax = ComputeNiceCeiling(maxObserved);

        // 水平网格线与纵轴刻度
        var gridPen = new Pen(GridLineBrush ?? new SolidColorBrush(Color.FromArgb(0x28, 0x80, 0x80, 0x80)), 1.0);
        gridPen.Freeze();

        const int horizontalSteps = 4;
        for (int i = 0; i <= horizontalSteps; i++)
        {
            double ratio = (double)i / horizontalSteps;
            double y = plotBottom - ratio * plotHeight;
            dc.DrawLine(gridPen, new Point(plotLeft, y), new Point(plotLeft + plotWidth, y));

            string label = ByteRateFormatter.FormatBytesPerSec(yMax * ratio);
            var ft = new FormattedText(label, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, ChartTypeface, 10.5, LabelBrush, dpi);
            dc.DrawText(ft, new Point(Math.Max(2, plotLeft - ft.Width - 8), y - ft.Height / 2));
        }

        // 横轴时间标尺
        string leftAxisText = windowCount >= 60 ? $"-{windowCount / 60} 分钟" : $"-{windowCount} 秒";
        var leftTimeFt = new FormattedText(leftAxisText, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, ChartTypeface, 10, LabelBrush, dpi);
        var rightTimeFt = new FormattedText("现在", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, ChartTypeface, 10, LabelBrush, dpi);
        dc.DrawText(leftTimeFt, new Point(plotLeft, plotBottom + 4));
        dc.DrawText(rightTimeFt, new Point(plotLeft + plotWidth - rightTimeFt.Width, plotBottom + 4));

        if (visible.Length == 0)
        {
            var emptyFt = new FormattedText("等待监控数据...", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, ChartTypeface, 12, LabelBrush, dpi);
            dc.DrawText(emptyFt, new Point(plotLeft + (plotWidth - emptyFt.Width) / 2, plotTop + (plotHeight - emptyFt.Height) / 2));
            return;
        }

        // 将采样点右对齐到时间窗口右侧（最新点在最右边）
        double xStep = plotWidth / Math.Max(1, windowCount - 1);
        int offsetSlots = windowCount - visible.Length;

        DrawSeries(dc, visible, offsetSlots, xStep, plotLeft, plotBottom, plotHeight, yMax, isWrite: false, ReadAreaBrush, ReadPen);
        DrawSeries(dc, visible, offsetSlots, xStep, plotLeft, plotBottom, plotHeight, yMax, isWrite: true, WriteAreaBrush, WritePen);

        // 鼠标悬停十字线与精确读数浮层
        if (_hoverPosition is { } hover &&
            hover.X >= plotLeft && hover.X <= plotLeft + plotWidth &&
            hover.Y >= plotTop && hover.Y <= plotBottom)
        {
            int slotIndex = (int)Math.Round((hover.X - plotLeft) / xStep);
            int pointIndex = slotIndex - offsetSlots;
            if (pointIndex >= 0 && pointIndex < visible.Length)
            {
                var pt = visible[pointIndex];
                double x = plotLeft + slotIndex * xStep;
                double yRead = plotBottom - Math.Clamp(pt.ReadBytesPerSec / yMax, 0, 1) * plotHeight;
                double yWrite = plotBottom - Math.Clamp(pt.WriteBytesPerSec / yMax, 0, 1) * plotHeight;

                dc.DrawLine(CrosshairPen, new Point(x, plotTop), new Point(x, plotBottom));
                dc.DrawEllipse(ReadDotBrush, null, new Point(x, yRead), 3.5, 3.5);
                dc.DrawEllipse(WriteDotBrush, null, new Point(x, yWrite), 3.5, 3.5);

                DrawHoverTooltip(dc, pt, x, plotTop, plotLeft, plotWidth, dpi);
            }
        }
    }

    private static void DrawSeries(
        DrawingContext dc,
        ReadOnlySpan<ThroughputPoint> points,
        int offsetSlots,
        double xStep,
        double plotLeft,
        double plotBottom,
        double plotHeight,
        double yMax,
        bool isWrite,
        Brush areaBrush,
        Pen linePen)
    {
        if (points.Length == 1)
        {
            double x = plotLeft + offsetSlots * xStep;
            double val = isWrite ? points[0].WriteBytesPerSec : points[0].ReadBytesPerSec;
            double y = plotBottom - Math.Clamp(val / yMax, 0, 1) * plotHeight;
            dc.DrawEllipse(linePen.Brush, null, new Point(x, y), 2.5, 2.5);
            return;
        }

        var lineGeo = new StreamGeometry();
        var areaGeo = new StreamGeometry();

        using (var lineCtx = lineGeo.Open())
        using (var areaCtx = areaGeo.Open())
        {
            double firstX = plotLeft + offsetSlots * xStep;
            double firstVal = isWrite ? points[0].WriteBytesPerSec : points[0].ReadBytesPerSec;
            double firstY = plotBottom - Math.Clamp(firstVal / yMax, 0, 1) * plotHeight;

            lineCtx.BeginFigure(new Point(firstX, firstY), isFilled: false, isClosed: false);
            areaCtx.BeginFigure(new Point(firstX, plotBottom), isFilled: true, isClosed: true);
            areaCtx.LineTo(new Point(firstX, firstY), isStroked: false, isSmoothJoin: false);

            double lastX = firstX;
            for (int i = 1; i < points.Length; i++)
            {
                double x = plotLeft + (offsetSlots + i) * xStep;
                double val = isWrite ? points[i].WriteBytesPerSec : points[i].ReadBytesPerSec;
                double y = plotBottom - Math.Clamp(val / yMax, 0, 1) * plotHeight;
                var p = new Point(x, y);
                lineCtx.LineTo(p, isStroked: true, isSmoothJoin: true);
                areaCtx.LineTo(p, isStroked: false, isSmoothJoin: true);
                lastX = x;
            }

            areaCtx.LineTo(new Point(lastX, plotBottom), isStroked: false, isSmoothJoin: false);
        }

        lineGeo.Freeze();
        areaGeo.Freeze();
        dc.DrawGeometry(areaBrush, null, areaGeo);
        dc.DrawGeometry(null, linePen, lineGeo);
    }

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
        var ftRead = new FormattedText(readLine, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, ChartTypeface, 11, CreateFrozenBrush(Color.FromRgb(0x66, 0xBC, 0xFF)), dpi);
        var ftWrite = new FormattedText(writeLine, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, ChartTypeface, 11, CreateFrozenBrush(Color.FromRgb(0xFF, 0xAA, 0x66)), dpi);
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

    /// <summary>
    /// 按 1 / 2 / 5 阶梯计算自然美观的纵轴上限（最低 64 KB/s，避免空闲噪点放大过度）。
    /// </summary>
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

        double[] steps = [1, 2, 5, 10, 20, 50, 100, 200, 500, 1024];
        foreach (double step in steps)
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
