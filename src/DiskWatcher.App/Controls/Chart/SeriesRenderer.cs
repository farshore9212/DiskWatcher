using System.Windows;
using System.Windows.Media;
using DiskWatcher.Core.Charting;
using DiskWatcher.Core.Models;

namespace DiskWatcher.App.Controls.Chart;

/// <summary>绘制平滑曲线及其下方的渐变填充。</summary>
internal static class SeriesRenderer
{
    /// <summary>绘制一段连续无断档的采样，返回其末端。</summary>
    public static CurveEnd Draw(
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
}
