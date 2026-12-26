using System.Windows.Media;

namespace DiskWatcher.App.Controls.Chart;

internal sealed record SeriesStyle(Brush Brush, Pen Line, Brush Area);

/// <summary>由主题画刷派生的冻结画笔，仅在主题变化时重建。</summary>
internal sealed class ChartPalette(ThroughputChartControl chart)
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
