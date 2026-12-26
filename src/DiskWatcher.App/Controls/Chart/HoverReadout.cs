using System.Windows;
using System.Windows.Media;
using DiskWatcher.Core.Formatting;
using DiskWatcher.Core.Models;

namespace DiskWatcher.App.Controls.Chart;

/// <summary>悬停读数：十字线、曲线上的圆点，以及列出当时数值的卡片。</summary>
internal sealed class HoverReadout(ChartPalette palette, ChartText text)
{
    private const double Padding = 10;
    private const double KeyWidth = 18;
    private const double Gap = 12;
    private const double RowHeight = 18;
    private const double AnchorDistance = 14;

    public void Draw(DrawingContext dc, ThroughputPoint point, PlotArea plot, double maxBottom)
    {
        var area = plot.Area;
        double x = Math.Min(area.Right, plot.MapX(point.TimestampUtc));
        double snapped = Math.Round(x) + 0.5;
        dc.DrawLine(palette.CrosshairPen, new Point(snapped, area.Top), new Point(snapped, area.Bottom));
        DrawMarker(dc, new Point(x, plot.MapY(point.ReadBytesPerSec)), palette.Read.Brush);
        DrawMarker(dc, new Point(x, plot.MapY(point.WriteBytesPerSec)), palette.Write.Brush);
        DrawCard(dc, point, x, area, maxBottom);
    }

    private void DrawMarker(DrawingContext dc, Point center, Brush brush)
    {
        dc.DrawEllipse(palette.Surface, null, center, 6, 6);
        dc.DrawEllipse(brush, null, center, 4, 4);
    }

    /// <summary>数值在前、名称在后，短色条对应曲线颜色。</summary>
    private void DrawCard(DrawingContext dc, ThroughputPoint point, double anchorX, Rect area, double maxBottom)
    {
        var rows = new (Brush? Key, FormattedText Value, FormattedText Name)[]
        {
            (palette.Read.Brush, text.CreateValue(ByteRateFormatter.FormatBytesPerSec(point.ReadBytesPerSec)), text.CreateCaption("读取")),
            (palette.Write.Brush, text.CreateValue(ByteRateFormatter.FormatBytesPerSec(point.WriteBytesPerSec)), text.CreateCaption("写入")),
            (null, text.CreateValue(ByteRateFormatter.FormatIops(point.TotalIops)), text.CreateCaption("每秒次数"))
        };
        double valueWidth = rows.Max(static row => row.Value.Width);
        double width = Padding * 2 + KeyWidth + valueWidth + Gap + rows.Max(static row => row.Name.Width);
        double height = Padding * 2 + RowHeight * (rows.Length + 1) - 2;

        bool fitsRight = anchorX + AnchorDistance + width <= area.Right;
        double left = Math.Max(area.Left, fitsRight ? anchorX + AnchorDistance : anchorX - AnchorDistance - width);
        double top = Math.Max(1, Math.Min(area.Top, maxBottom - height - 1));
        dc.DrawRoundedRectangle(palette.Surface, palette.GridPen, new Rect(left + 0.5, top + 0.5, width, height), 8, 8);

        double y = top + Padding;
        dc.DrawText(text.CreateCaption(ChartText.FormatTime(point.TimestampUtc)), new Point(left + Padding, y));
        foreach (var (key, value, name) in rows)
        {
            y += RowHeight;
            if (key is not null)
            {
                dc.DrawRoundedRectangle(key, null, new Rect(left + Padding, y + value.Height / 2 - 1, 10, 2.5), 1.25, 1.25);
            }

            dc.DrawText(value, new Point(left + Padding + KeyWidth, y));
            dc.DrawText(name, new Point(left + Padding + KeyWidth + valueWidth + Gap, y + value.Height - name.Height));
        }
    }
}
