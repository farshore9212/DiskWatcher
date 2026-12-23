using DiskWatcher.Core.Charting;
using DiskWatcher.Core.Models;
using Xunit;

namespace DiskWatcher.Core.Tests;

public sealed class ThroughputTimelineTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static ThroughputPoint[] PointsAt(params int[] seconds) =>
        seconds.Select(s => new ThroughputPoint(T0.AddSeconds(s), 0, 0, 0, 0)).ToArray();

    [Fact]
    public void WindowIsMeasuredInTime_NotInPointCount()
    {
        // 暂停了 10 分钟：旧采样虽然只隔了一个序号，但早已超出 60 秒窗口
        var points = PointsAt(0, 1, 2, 602, 603, 604);

        Assert.Equal(3, ThroughputTimeline.FindWindowStart(points, 60));
        Assert.Equal(0, ThroughputTimeline.FindWindowStart(points, 3600));
        Assert.Equal(0, ThroughputTimeline.FindWindowStart([], 60));
    }

    [Fact]
    public void Position_MapsWindowToUnitRange()
    {
        Assert.Equal(1.0, ThroughputTimeline.GetPosition(T0, T0, 60));
        Assert.Equal(0.5, ThroughputTimeline.GetPosition(T0.AddSeconds(-30), T0, 60));
        Assert.Equal(0.0, ThroughputTimeline.GetPosition(T0.AddSeconds(-60), T0, 60));
    }

    [Fact]
    public void GapsSplitTheLineIntoSegments()
    {
        var points = PointsAt(0, 1, 2, 20, 21, 40);

        Assert.Equal(3, ThroughputTimeline.FindSegmentEnd(points, 0));
        Assert.Equal(5, ThroughputTimeline.FindSegmentEnd(points, 3));
        Assert.Equal(6, ThroughputTimeline.FindSegmentEnd(points, 5));
    }

    [Theory]
    [InlineData(1.0, 5)]          // 最右侧：最新点
    [InlineData(39.0 / 60, 3)]    // t = 19 秒，离 t = 20 最近
    [InlineData(30.0 / 60, -1)]   // t = 10 秒，落在断档内
    [InlineData(0.0, -1)]         // 窗口起点之前没有采样
    public void FindNearest_IgnoresGaps(double position, int expected) =>
        Assert.Equal(expected, ThroughputTimeline.FindNearest(PointsAt(0, 1, 2, 20, 21, 40), 60, position));
}
