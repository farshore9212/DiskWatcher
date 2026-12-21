using DiskWatcher.Core.Aggregation;
using DiskWatcher.Core.Filtering;
using DiskWatcher.Core.Models;
using Xunit;

namespace DiskWatcher.Core.Tests;

public sealed class IoMetricsAggregatorTests
{
    [Fact]
    public void TakeSnapshot_SeparatesSharedSvchostServicesByServiceName()
    {
        var aggregator = new IoMetricsAggregator();
        var t0 = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);

        // 两个不同 Windows 服务共享同一个 svchost.exe PID (1280)
        var wuauserv = new ProcessIdentity
        {
            ProcessId = 1280,
            ProcessName = "svchost.exe",
            Category = ProcessCategory.WindowsService,
            ServiceName = "wuauserv",
            ServiceDisplayName = "Windows Update"
        };

        var bits = new ProcessIdentity
        {
            ProcessId = 1280,
            ProcessName = "svchost.exe",
            Category = ProcessCategory.WindowsService,
            ServiceName = "BITS",
            ServiceDisplayName = "Background Intelligent Transfer Service"
        };

        var match1 = new DiskMatchResult(true, 1, "D:", @"\Device\HarddiskVolume4", @"D:\SoftwareDistribution\pkg.cab");
        var match2 = new DiskMatchResult(true, 1, "D:", @"\Device\HarddiskVolume4", @"D:\Temp\bits.tmp");

        var ev1 = new DiskIoEvent(t0, 1, 1024, 1_000_000, IoOperation.Write, IoEventSource.PhysicalDisk, 1280, 10, match1.DisplayPath, 2.5);
        var ev2 = new DiskIoEvent(t0, 1, 2048, 250_000, IoOperation.Read, IoEventSource.PhysicalDisk, 1280, 11, match2.DisplayPath, 1.5);

        aggregator.RecordSidebarTraffic(in match1, ev1.Operation, ev1.TransferSizeBytes);
        aggregator.RecordMatchedEvent(in ev1, in match1, wuauserv);
        aggregator.RecordSidebarTraffic(in match2, ev2.Operation, ev2.TransferSizeBytes);
        aggregator.RecordMatchedEvent(in ev2, in match2, bits);

        var snap = aggregator.TakeSnapshot(t0.AddSeconds(1));

        Assert.Equal(2, snap.Processes.Count);
        Assert.Equal(2, snap.ActiveProcessCount);
        Assert.Equal("wuauserv", snap.Processes[0].Identity.ServiceName);
        Assert.Equal(1_000_000, snap.Processes[0].WriteBytesPerSec, precision: 1);
        Assert.Equal(2.5, snap.Processes[0].AverageLatencyMs, precision: 2);
        Assert.Equal("BITS", snap.Processes[1].Identity.ServiceName);
        Assert.Equal(250_000, snap.Processes[1].ReadBytesPerSec, precision: 1);

        // 验证侧边栏按物理盘与盘符聚合徽章
        Assert.Equal(250_000, snap.DiskBadges[1].ReadBytesPerSec, precision: 1);
        Assert.Equal(1_000_000, snap.DiskBadges[1].WriteBytesPerSec, precision: 1);
        Assert.Equal(1_250_000, snap.VolumeBadges["D:"].TotalBytesPerSec, precision: 1);
    }

    [Fact]
    public void TakeSnapshot_DecaysRatesToZeroNextIntervalWhilePreservingCumulativeTotals()
    {
        var aggregator = new IoMetricsAggregator();
        var t0 = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);
        var app = new ProcessIdentity
        {
            ProcessId = 4321,
            ProcessName = "BackupTool.exe",
            Category = ProcessCategory.Application
        };
        var match = new DiskMatchResult(true, 1, "D:", @"\Device\HarddiskVolume4", @"D:\archive.zip");
        var ev = new DiskIoEvent(t0, 1, 0, 512_000, IoOperation.Read, IoEventSource.PhysicalDisk, 4321, 4322, match.DisplayPath, 0.8);

        aggregator.RecordMatchedEvent(in ev, in match, app);

        var snap1 = aggregator.TakeSnapshot(t0.AddSeconds(1));
        Assert.Equal(512_000, snap1.TotalReadBytesPerSec, precision: 1);
        Assert.Equal(512_000, snap1.SessionCumulativeReadBytes);
        Assert.Equal(1, snap1.ActiveProcessCount);

        // 下 1 秒没有任何新 I/O 事件
        var snap2 = aggregator.TakeSnapshot(t0.AddSeconds(2));
        Assert.Equal(0, snap2.TotalReadBytesPerSec);
        Assert.Equal(0, snap2.ActiveProcessCount);
        Assert.Equal(1, snap2.TotalObservedProcessCount);
        Assert.Equal(512_000, snap2.SessionCumulativeReadBytes);
        Assert.Equal(512_000, snap2.Processes[0].CumulativeReadBytes);
        Assert.False(snap2.Processes[0].IsActiveInCurrentWindow);
        Assert.Equal(2, snap2.History.Count);
    }

    [Fact]
    public void TakeSnapshot_EnforcesHistoryRingCapacity()
    {
        var aggregator = new IoMetricsAggregator(maxHistoryPoints: 5);
        var start = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);

        MetricsSnapshot? last = null;
        for (int i = 1; i <= 8; i++)
        {
            last = aggregator.TakeSnapshot(start.AddSeconds(i));
        }

        Assert.NotNull(last);
        Assert.Equal(5, last!.History.Count);
        Assert.Equal(start.AddSeconds(4), last.History[0].TimestampUtc);
        Assert.Equal(start.AddSeconds(8), last.History[^1].TimestampUtc);
    }
}
