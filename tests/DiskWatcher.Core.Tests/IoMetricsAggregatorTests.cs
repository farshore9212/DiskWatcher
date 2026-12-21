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
        var aggregator = new IoMetricsAggregator(smoothingWindowSlots: 1);
        var t0 = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);

        var wuauserv = new ProcessIdentity
        {
            ProcessId = 1280,
            ProcessName = "svchost.exe",
            ProcessStartTimeTicks = 1000,
            Category = ProcessCategory.WindowsService,
            ServiceName = "wuauserv",
            ServiceDisplayName = "Windows Update"
        };

        var bits = new ProcessIdentity
        {
            ProcessId = 1280,
            ProcessName = "svchost.exe",
            ProcessStartTimeTicks = 1000,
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

        Assert.Equal(250_000, snap.DiskBadges[1].ReadBytesPerSec, precision: 1);
        Assert.Equal(1_000_000, snap.DiskBadges[1].WriteBytesPerSec, precision: 1);
        Assert.Equal(1_250_000, snap.VolumeBadges["D:"].TotalBytesPerSec, precision: 1);
    }

    [Fact]
    public void TakeSnapshot_AppliesTwoSecondSlidingWindowSmoothingAndEventuallyDecaysToZero()
    {
        var aggregator = new IoMetricsAggregator(smoothingWindowSlots: 2);
        var t0 = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);
        var app = new ProcessIdentity
        {
            ProcessId = 4321,
            ProcessName = "BackupTool.exe",
            ProcessStartTimeTicks = 5555,
            Category = ProcessCategory.Application
        };
        var match = new DiskMatchResult(true, 1, "D:", @"\Device\HarddiskVolume4", @"D:\archive.zip");
        var ev = new DiskIoEvent(t0, 1, 0, 1_000_000, IoOperation.Read, IoEventSource.PhysicalDisk, 4321, 4322, match.DisplayPath, 0.8);

        aggregator.RecordMatchedEvent(in ev, in match, app);

        // 第 1 秒：仅 1 个桶，速率 1,000,000 B/s
        var snap1 = aggregator.TakeSnapshot(t0.AddSeconds(1));
        Assert.Equal(1_000_000, snap1.TotalReadBytesPerSec, precision: 1);

        // 第 2 秒（无新事件）：2 秒滑动平均 -> 500,000 B/s，消除 ETW 批处理锯齿归零
        var snap2 = aggregator.TakeSnapshot(t0.AddSeconds(2));
        Assert.Equal(500_000, snap2.TotalReadBytesPerSec, precision: 1);
        Assert.Equal(1, snap2.ActiveProcessCount);

        // 第 3 秒（仍无新事件）：两桶均为空，平滑归零但保留累计读量
        var snap3 = aggregator.TakeSnapshot(t0.AddSeconds(3));
        Assert.Equal(0, snap3.TotalReadBytesPerSec);
        Assert.Equal(0, snap3.ActiveProcessCount);
        Assert.Equal(1_000_000, snap3.SessionCumulativeReadBytes);
        Assert.Equal(1_000_000, snap3.Processes[0].CumulativeReadBytes);
        Assert.False(snap3.Processes[0].IsActiveInCurrentWindow);
    }

    [Fact]
    public void RecordMatchedEvent_IsolatesReusedPidByProcessStartTimeTicks()
    {
        var aggregator = new IoMetricsAggregator(smoothingWindowSlots: 1);
        var t0 = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);

        var oldProc = new ProcessIdentity
        {
            ProcessId = 8420,
            ProcessName = "BuildTool.exe",
            ProcessStartTimeTicks = 100_000,
            ExecutablePath = @"C:\Tools\BuildTool.exe",
            Category = ProcessCategory.Application
        };

        var newProcSamePid = new ProcessIdentity
        {
            ProcessId = 8420,
            ProcessName = "Notepad.exe",
            ProcessStartTimeTicks = 200_000,
            ExecutablePath = @"C:\Windows\Notepad.exe",
            Category = ProcessCategory.Application
        };

        var match = new DiskMatchResult(true, 1, "D:", @"\Device\HarddiskVolume4", @"D:\work.txt");
        var ev1 = new DiskIoEvent(t0, 1, 0, 4096, IoOperation.Write, IoEventSource.PhysicalDisk, 8420, 1, match.DisplayPath, 0.5);
        var ev2 = new DiskIoEvent(t0.AddMilliseconds(500), 1, 4096, 8192, IoOperation.Write, IoEventSource.PhysicalDisk, 8420, 2, match.DisplayPath, 0.5);

        aggregator.RecordMatchedEvent(in ev1, in match, oldProc);
        aggregator.RecordMatchedEvent(in ev2, in match, newProcSamePid);

        var snap = aggregator.TakeSnapshot(t0.AddSeconds(1));
        Assert.Equal(2, snap.Processes.Count);
        Assert.Contains(snap.Processes, p => p.Identity.ProcessName == "BuildTool.exe" && p.CumulativeWriteBytes == 4096);
        Assert.Contains(snap.Processes, p => p.Identity.ProcessName == "Notepad.exe" && p.CumulativeWriteBytes == 8192);
    }

    [Fact]
    public void RecordMatchedEvent_AttributesSystemLazyWriterToRecentFileOwner()
    {
        var aggregator = new IoMetricsAggregator(smoothingWindowSlots: 1);
        var t0 = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);

        var chrome = new ProcessIdentity
        {
            ProcessId = 8120,
            ProcessName = "chrome.exe",
            ProcessStartTimeTicks = 123,
            Category = ProcessCategory.Application
        };
        var system = new ProcessIdentity
        {
            ProcessId = 4,
            ProcessName = "System",
            Category = ProcessCategory.SystemKernel,
            IsCriticalSystemProcess = true
        };

        var match = new DiskMatchResult(true, 1, "D:", @"\Device\HarddiskVolume4", @"D:\Downloads\iso.bin");
        var appEvent = new DiskIoEvent(t0, 1, 0, 4096, IoOperation.Write, IoEventSource.PhysicalDisk, 8120, 10, match.DisplayPath, 0.2);
        var sysFlush = new DiskIoEvent(t0.AddMilliseconds(200), 1, 4096, 1_048_576, IoOperation.Write, IoEventSource.PhysicalDisk, 4, 20, match.DisplayPath, 1.0);

        aggregator.RecordMatchedEvent(in appEvent, in match, chrome);
        aggregator.RecordMatchedEvent(in sysFlush, in match, system);

        var snap = aggregator.TakeSnapshot(t0.AddSeconds(1));
        var sysRow = snap.Processes.Single(p => p.Identity.ProcessId == 4);
        Assert.Equal("chrome.exe (PID 8120)", sysRow.PrimaryFileOwnerHint);
        Assert.Equal("chrome.exe (PID 8120)", sysRow.ActiveFiles[0].AttributedOwnerHint);
    }

    [Fact]
    public void RecordMatchedEvent_EvictsOldestIdleProcessWhenCapacityReached()
    {
        var aggregator = new IoMetricsAggregator(maxHistoryPoints: 10, smoothingWindowSlots: 1, maxTrackedProcesses: 3);
        var t0 = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);
        var match = new DiskMatchResult(true, 1, "D:", @"\Device\HarddiskVolume4", @"D:\a.tmp");

        for (int i = 1; i <= 3; i++)
        {
            var id = new ProcessIdentity { ProcessId = 100 + i, ProcessName = $"App{i}.exe", ProcessStartTimeTicks = i, Category = ProcessCategory.Application };
            var ev = new DiskIoEvent(t0.AddMilliseconds(i * 10), 1, 0, 1024, IoOperation.Read, IoEventSource.PhysicalDisk, id.ProcessId, 1, match.DisplayPath, 0.1);
            aggregator.RecordMatchedEvent(in ev, in match, id);
        }

        // 结算两个周期使其变为空闲
        aggregator.TakeSnapshot(t0.AddSeconds(1));
        aggregator.TakeSnapshot(t0.AddSeconds(2));

        // 插入第 4 个进程，应淘汰最老的 App1.exe
        var app4 = new ProcessIdentity { ProcessId = 104, ProcessName = "App4.exe", ProcessStartTimeTicks = 4, Category = ProcessCategory.Application };
        var ev4 = new DiskIoEvent(t0.AddSeconds(2.5), 1, 0, 2048, IoOperation.Write, IoEventSource.PhysicalDisk, 104, 1, match.DisplayPath, 0.1);
        aggregator.RecordMatchedEvent(in ev4, in match, app4);

        var snap = aggregator.TakeSnapshot(t0.AddSeconds(3));
        Assert.Equal(3, snap.Processes.Count);
        Assert.DoesNotContain(snap.Processes, p => p.Identity.ProcessName == "App1.exe");
        Assert.Contains(snap.Processes, p => p.Identity.ProcessName == "App4.exe");
    }

    [Fact]
    public void TakeSnapshot_EnforcesHistoryRingCapacity()
    {
        var aggregator = new IoMetricsAggregator(maxHistoryPoints: 5, smoothingWindowSlots: 1);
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
