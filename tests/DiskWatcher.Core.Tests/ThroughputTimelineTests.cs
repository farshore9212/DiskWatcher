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

        Assert.Equal(3, ThroughputTimeline.FindWindowStart(points, HistoryWindow.Minute));
        Assert.Equal(0, ThroughputTimeline.FindWindowStart(points, HistoryWindow.Hour));
        Assert.Equal(0, ThroughputTimeline.FindWindowStart([], HistoryWindow.Minute));
    }

    [Fact]
    public void Position_MapsWindowToUnitRange()
    {
        Assert.Equal(1.0, ThroughputTimeline.GetPosition(T0, T0, HistoryWindow.Minute));
        Assert.Equal(0.5, ThroughputTimeline.GetPosition(T0.AddSeconds(-30), T0, HistoryWindow.Minute));
        Assert.Equal(0.0, ThroughputTimeline.GetPosition(T0.AddSeconds(-60), T0, HistoryWindow.Minute));
    }

    [Fact]
    public void GapsSplitTheLineIntoSegments()
    {
        var points = PointsAt(0, 1, 2, 20, 21, 40);

        Assert.Equal(3, ThroughputTimeline.FindSegmentEnd(points, 0, HistoryWindow.Minute));
        Assert.Equal(5, ThroughputTimeline.FindSegmentEnd(points, 3, HistoryWindow.Minute));
        Assert.Equal(6, ThroughputTimeline.FindSegmentEnd(points, 5, HistoryWindow.Minute));
    }

    [Theory]
    [InlineData(1.0, 5)]          // 最右侧：最新点
    [InlineData(39.0 / 60, 3)]    // t = 19 秒，离 t = 20 最近
    [InlineData(30.0 / 60, -1)]   // t = 10 秒，落在断档内
    [InlineData(0.0, -1)]         // 窗口起点之前没有采样
    public void FindNearest_IgnoresGaps(double position, int expected) =>
        Assert.Equal(expected, ThroughputTimeline.FindNearest(PointsAt(0, 1, 2, 20, 21, 40), HistoryWindow.Minute, position));

    [Fact]
    public void LongWindows_TolerateTheirOwnSampleInterval()
    {
        // 24 小时曲线每 4 分钟一个采样：相邻采样不算断档，漏掉两个以上才算
        var points = PointsAt(0, 240, 480, 1200, 1440);

        Assert.Equal(3, ThroughputTimeline.FindSegmentEnd(points, 0, HistoryWindow.Day));
        Assert.Equal(1, ThroughputTimeline.FindSegmentEnd(points, 0, HistoryWindow.Minute));
    }

    [Theory]
    [InlineData(60, "1 分钟")]
    [InlineData(300, "5 分钟")]
    [InlineData(3600, "1 小时")]
    [InlineData(86400, "24 小时")]
    [InlineData(7, "1 分钟")]
    public void WindowIsFoundByItsLength(int seconds, string expected) =>
        Assert.Equal(expected, HistoryWindow.FromSeconds(seconds).Label);

    [Fact]
    public void BackwardTimestampJump_SplitsSegmentsAndExcludesPointsAfterLatest()
    {
        // t=100,101 后墙钟回拨到 t=20,21：回拨点应拆段，且窗口起点应从回拨后的新段起算，避免画出折返曲线
        var points = PointsAt(100, 101, 20, 21);

        Assert.Equal(2, ThroughputTimeline.FindSegmentEnd(points, 0, HistoryWindow.Minute));
        Assert.Equal(4, ThroughputTimeline.FindSegmentEnd(points, 2, HistoryWindow.Minute));
        Assert.Equal(2, ThroughputTimeline.FindWindowStart(points, HistoryWindow.Minute));
    }
}
