using System.Windows;
using DiskWatcher.Core.Charting;

namespace DiskWatcher.App.Controls.Chart;

/// <summary>绘图区的坐标映射：横轴按时间戳，纵轴按线性或对数刻度。</summary>
internal sealed record PlotArea(Rect Area, double Ceiling, bool LogScale, DateTimeOffset Latest, int WindowSeconds)
{
    public double MapX(DateTimeOffset timestamp) =>
        Area.Left + ThroughputTimeline.GetPosition(timestamp, Latest, WindowSeconds) * Area.Width;

    public double MapY(double value) => Area.Bottom - RateAxis.GetPosition(value, Ceiling, LogScale) * Area.Height;
}
