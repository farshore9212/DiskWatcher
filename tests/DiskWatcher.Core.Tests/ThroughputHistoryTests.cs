using DiskWatcher.Core.Aggregation;
using DiskWatcher.Core.Models;
using Xunit;

namespace DiskWatcher.Core.Tests;

public sealed class ThroughputHistoryTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly ThroughputHistory _history = new(maxRecentPoints: 300);
    private DateTimeOffset _now = T0;

    /// <summary>以固定速率持续若干秒；每个程序给出名称与每秒字节数。</summary>
    private void Run(int seconds, params (string Program, double BytesPerSec)[] programs)
    {
        for (int i = 0; i < seconds; i++)
        {
            _now += TimeSpan.FromSeconds(1);
            var summaries = programs
                .OrderByDescending(static p => p.BytesPerSec)
                .Select(static p => new ProcessActivitySummary
                {
                    Key = default,
                    Identity = new ProcessIdentity { ProcessId = 1, ProcessName = p.Program, Category = ProcessCategory.Application },
                    WriteBytesPerSec = p.BytesPerSec
                })
                .ToArray();
            _history.Append(new ThroughputPoint(_now, 0, programs.Sum(static p => p.BytesPerSec), 0, 10), 1, summaries);
        }
    }

    [Fact]
    public void HourHistory_AveragesTenSeconds_AndNamesTheBusiestProgram()
    {
        Run(6, ("backup.exe", 100));
        Run(4, ("backup.exe", 100), ("game.exe", 400));

        var point = Assert.Single(_history.TakeSnapshot().LastHour);
        Assert.Equal((100 * 6 + 500 * 4) / 10.0, point.WriteBytesPerSec, 6);
        Assert.Equal(10, point.WriteIops, 6);
        Assert.Equal("game.exe", point.TopProgram);
        Assert.Equal(1600.0 / 2600, point.TopProgramShare, 6);
        Assert.Equal(_now, point.TimestampUtc);
    }

    [Fact]
    public void DayHistory_ShowsTheUnfinishedPeriodToo()
    {
        Run(250, ("a.exe", 100));

        var day = _history.TakeSnapshot().LastDay;
        Assert.Equal(2, day.Count); // 一个完整的 4 分钟，加上尚未满时长的最新一段
        Assert.Equal(T0.AddMinutes(4), day[0].TimestampUtc);
        Assert.Equal(_now, day[1].TimestampUtc);
        Assert.Equal(100, day[1].WriteBytesPerSec, 6);
    }

    [Fact]
    public void Points_StayTheSameInstance_UntilThereIsSomethingNew()
    {
        Run(21, ("a.exe", 100));
        var before = _history.TakeSnapshot();
        Run(1, ("a.exe", 100));
        var after = _history.TakeSnapshot();

        Assert.Same(before.LastHour, after.LastHour);
        Assert.Same(before.LastDay, after.LastDay);
        Assert.Equal(22, after.Recent.Count);
    }

    [Fact]
    public void MemoryIsBounded_ByTheLengthOfTheWindow()
    {
        Run(86400 + 7200);

        var (recent, lastHour, lastDay) = _history.TakeSnapshot();
        Assert.Equal(300, recent.Count);
        Assert.Equal(360, lastHour.Count);
        Assert.Equal(360, lastDay.Count);
        Assert.True(_now - lastDay[0].TimestampUtc < TimeSpan.FromHours(24));
        Assert.Null(lastDay[^1].TopProgram);
        Assert.Equal(0, lastDay[^1].TopProgramShare);
    }

    [Fact]
    public void Clear_StartsOver()
    {
        Run(500, ("a.exe", 100));
        _history.Clear();
        var (recent, lastHour, lastDay) = _history.TakeSnapshot();
        Assert.Empty(recent);
        Assert.Empty(lastHour);
        Assert.Empty(lastDay);

        Run(10, ("b.exe", 50));
        Assert.Equal("b.exe", Assert.Single(_history.TakeSnapshot().LastHour).TopProgram);
    }
}
