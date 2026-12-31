using DiskWatcher.Core.Models;

namespace DiskWatcher.Core.Charting;

/// <summary>
/// 折线图的时间轴计算（与绘制无关，便于单元测试）：按采样时间戳而非序号定位，
/// 因此暂停监控或界面卡顿造成的空档会如实显示为断开，而不会把前后两段波形拼在一起。
/// </summary>
public static class ThroughputTimeline
{
    /// <summary>返回落在时间窗口内的首个采样点下标；窗口右边界为最新采样点。</summary>
    public static int FindWindowStart(IReadOnlyList<ThroughputPoint> points, HistoryWindow window)
    {
        ArgumentNullException.ThrowIfNull(points);
        ArgumentNullException.ThrowIfNull(window);
        if (points.Count == 0)
        {
            return 0;
        }

        var latest = points[^1].TimestampUtc;
        var earliest = latest - TimeSpan.FromSeconds(window.Seconds);
        int start = points.Count - 1;
        while (start > 0 && points[start - 1].TimestampUtc >= earliest && points[start - 1].TimestampUtc <= latest)
        {
            start--;
        }

        return start;
    }

    /// <summary>采样点在窗口内的横向位置，0 为窗口最左侧，1 为最新时刻。</summary>
    public static double GetPosition(DateTimeOffset timestamp, DateTimeOffset latest, HistoryWindow window)
    {
        ArgumentNullException.ThrowIfNull(window);
        return 1.0 - (latest - timestamp).TotalSeconds / window.Seconds;
    }

    /// <summary>从 <paramref name="start"/> 起连续无断档的采样段的结束下标（不含）。</summary>
    public static int FindSegmentEnd(IReadOnlyList<ThroughputPoint> points, int start, HistoryWindow window)
    {
        ArgumentNullException.ThrowIfNull(points);
        ArgumentNullException.ThrowIfNull(window);
        int end = start + 1;
        while (end < points.Count)
        {
            var gap = points[end].TimestampUtc - points[end - 1].TimestampUtc;
            if (gap < TimeSpan.Zero || gap > window.MaxContinuousGap)
            {
                break;
            }

            end++;
        }

        return end;
    }

    /// <summary>查找离指定横向位置最近的采样点；落在断档内时返回 -1。</summary>
    public static int FindNearest(IReadOnlyList<ThroughputPoint> points, HistoryWindow window, double position)
    {
        ArgumentNullException.ThrowIfNull(points);
        ArgumentNullException.ThrowIfNull(window);
        if (points.Count == 0)
        {
            return -1;
        }

        var target = points[^1].TimestampUtc - TimeSpan.FromSeconds((1.0 - position) * window.Seconds);
        int best = -1;
        var bestDistance = TimeSpan.MaxValue;
        for (int i = FindWindowStart(points, window); i < points.Count; i++)
        {
            var distance = (points[i].TimestampUtc - target).Duration();
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = i;
            }
        }

        return bestDistance <= window.MaxContinuousGap / 2 ? best : -1;
    }
}
