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

    private static readonly DateTimeOffset T0 = new(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);
    private static readonly DiskMatchResult SampleMatch = new(true, 1, "D:", @"\Device\HarddiskVolume4", @"D:\data\movie.mp4");

    private static ProcessIdentity Identity(int pid, string? service = null, string? sharedServices = null) => new()
    {
        ProcessId = pid,
        ProcessName = pid == 4 ? "System" : service is null ? $"App{pid}.exe" : "svchost.exe",
        ProcessStartTimeTicks = pid == 4 ? 0 : pid,
        Category = pid == 4 ? ProcessCategory.SystemKernel : service is null ? ProcessCategory.Application : ProcessCategory.WindowsService,
        ServiceName = service,
        SharedHostServices = sharedServices
    };

    private static string? Record(IoMetricsAggregator aggregator, ProcessIdentity identity, IoOperation operation, FileOwnerHint? hint = null, long bytes = 4096)
    {
        var ev = new DiskIoEvent(T0, 1, 100, bytes, operation, IoEventSource.PhysicalDisk, identity.ProcessId, 1, SampleMatch.DisplayPath, 0.1);
        return aggregator.RecordMatchedEvent(in ev, in SampleMatch, identity, hint);
    }

    [Fact]
    public void SystemWrites_AreAttributedToTheWriter_EvenIfAnotherProcessReadLater()
    {
        var aggregator = new IoMetricsAggregator();
        Record(aggregator, Identity(100), IoOperation.Write);
        Record(aggregator, Identity(200), IoOperation.Read);

        Assert.Equal("App100.exe (PID 100)", Record(aggregator, Identity(4), IoOperation.Write));
        Assert.Equal("App200.exe (PID 200)", Record(aggregator, Identity(4), IoOperation.Read));
    }

    [Fact]
    public void SystemWrites_WithOnlyAReaderKnown_SaySoExplicitly()
    {
        var aggregator = new IoMetricsAggregator();
        Record(aggregator, Identity(200), IoOperation.Read);

        Assert.Equal("App200.exe (PID 200，仅见读取)", Record(aggregator, Identity(4), IoOperation.Write));
    }

    [Fact]
    public void OwnerHints_FromEtwAndPath_AreComparedByReliability()
    {
        var aggregator = new IoMetricsAggregator();
        Record(aggregator, Identity(100), IoOperation.Write);

        // ETW 层只见过读者时，应采用按路径找到的写入方；反之 ETW 层的写入方优先于路径上的读者
        Assert.Equal("App100.exe (PID 100)", Record(aggregator, Identity(4), IoOperation.Write, new FileOwnerHint(Identity(300), FileAccessRole.Reader)));

        var readerOnly = new IoMetricsAggregator();
        Record(readerOnly, Identity(200), IoOperation.Read);
        Assert.Equal("App300.exe (PID 300)", Record(readerOnly, Identity(4), IoOperation.Write, new FileOwnerHint(Identity(300), FileAccessRole.Writer)));
    }

    [Fact]
    public void ServiceRecognisedLate_TakesOverTheExistingRow()
    {
        var aggregator = new IoMetricsAggregator(smoothingWindowSlots: 1);
        Record(aggregator, Identity(500), IoOperation.Write, bytes: 1000);
        Record(aggregator, Identity(500, service: "NewService"), IoOperation.Write, bytes: 500);

        var row = Assert.Single(aggregator.TakeSnapshot(T0.AddSeconds(1)).Processes);
        Assert.Equal("NewService", row.Identity.ServiceName);
        Assert.Equal(ProcessCategory.WindowsService, row.Identity.Category);
        Assert.Equal(1500, row.CumulativeWriteBytes);
    }

    [Fact]
    public void SharedHostRows_StaySeparate()
    {
        var aggregator = new IoMetricsAggregator(smoothingWindowSlots: 1);
        Record(aggregator, Identity(500), IoOperation.Write);
        Record(aggregator, Identity(500, service: "A", sharedServices: "A, B"), IoOperation.Write);
        Record(aggregator, Identity(500, service: "B", sharedServices: "A, B"), IoOperation.Write);

        Assert.Equal(3, aggregator.TakeSnapshot(T0.AddSeconds(1)).Processes.Count);
    }

    [Fact]
    public void HostThatStartsSharing_UpdatesExistingRow_AndBlocksTermination()
    {
        var aggregator = new IoMetricsAggregator(smoothingWindowSlots: 1);
        Record(aggregator, Identity(500, service: "A"), IoOperation.Write);
        Assert.True(Assert.Single(aggregator.TakeSnapshot(T0.AddSeconds(1)).Processes).Identity.CanBeTerminated);

        Record(aggregator, Identity(500, service: "A", sharedServices: "A, B"), IoOperation.Write);
        Assert.False(Assert.Single(aggregator.TakeSnapshot(T0.AddSeconds(2)).Processes).Identity.CanBeTerminated);
    }

    [Theory]
    [InlineData(100, false, null, true)]
    [InlineData(100, true, null, false)]
    [InlineData(100, false, "RpcEptMapper, RpcSs", false)]
    [InlineData(4, false, null, false)]
    public void CanBeTerminated_ExcludesCriticalAndSharedHosts(int pid, bool critical, string? sharedServices, bool expected) =>
        Assert.Equal(expected, (Identity(pid) with { IsCriticalSystemProcess = critical, SharedHostServices = sharedServices }).CanBeTerminated);

    [Fact]
    public void VolumesWithoutDriveLetter_GetTheirOwnBadge()
    {
        var aggregator = new IoMetricsAggregator(smoothingWindowSlots: 1);
        var volume = new VolumeInfo { DriveLetter = "", NtDevicePath = @"\Device\HarddiskVolume9" };
        var match = new DiskMatchResult(true, 1, null, volume.NtDevicePath, "磁盘 1 <原始扇区 / 未挂载分区>");

        aggregator.RecordSidebarTraffic(in match, IoOperation.Read, 2048);

        string key = Assert.IsType<string>(MonitorTarget.ForVolume(volume).VolumeKey);
        Assert.True(aggregator.TakeSnapshot(T0).VolumeBadges[key].ReadBytesPerSec > 0);
    }

    [Fact]
    public void BeginMeasurement_KeepsTotalsButRestartsTheRateWindow()
    {
        var aggregator = new IoMetricsAggregator(smoothingWindowSlots: 2);
        aggregator.BeginMeasurement(T0);
        Record(aggregator, Identity(100), IoOperation.Write, bytes: 1_000_000);
        aggregator.TakeSnapshot(T0.AddSeconds(1));

        var resumedAt = T0.AddMinutes(10);
        aggregator.BeginMeasurement(resumedAt);
        Record(aggregator, Identity(100), IoOperation.Write, bytes: 5_000_000);
        var snap = aggregator.TakeSnapshot(resumedAt.AddSeconds(1));

        Assert.Equal(5_000_000, snap.TotalWriteBytesPerSec, tolerance: 1);
        Assert.Equal(6_000_000, snap.SessionCumulativeWriteBytes);
        Assert.Equal(2, snap.History.Count);
    }

    [Fact]
    public void TakeSnapshot_GuardsAgainstBackwardNtpStepAndSleepGap()
    {
        var aggregator = new IoMetricsAggregator(smoothingWindowSlots: 2);
        aggregator.BeginMeasurement(T0);
        Record(aggregator, Identity(100), IoOperation.Write, bytes: 1_000_000);
        var snap1 = aggregator.TakeSnapshot(T0.AddSeconds(1));
        Assert.Equal(1_000_000, snap1.TotalWriteBytesPerSec, tolerance: 1);

        // NTP 校时回跳 30 秒：不应夹紧到 0.1s 造成 10 倍虚假峰值，而应回退到标准 1 秒步长
        Record(aggregator, Identity(100), IoOperation.Write, bytes: 1_000_000);
        var snapBackward = aggregator.TakeSnapshot(T0.AddSeconds(-29));
        Assert.Equal(1_000_000, snapBackward.TotalWriteBytesPerSec, tolerance: 1);

        // 模拟电脑休眠 2 小时后唤醒：清空旧槽位但保留当前 Pending，不被 7200 秒稀释
        Record(aggregator, Identity(100), IoOperation.Write, bytes: 2_000_000);
        var snapWake = aggregator.TakeSnapshot(T0.AddHours(2));
        Assert.Equal(2_000_000, snapWake.TotalWriteBytesPerSec, tolerance: 1);
    }

    [Fact]
    public void RecordSidebarTraffic_UpdatesAllSpannedDisksAndVirtualVolumeGroupOnlyWhenMapped()
    {
        var aggregator = new IoMetricsAggregator(smoothingWindowSlots: 1);
        var spannedMatch = new DiskMatchResult(true, 1, "P:", @"\Device\HarddiskVolume9", @"P:\data.bin", SpannedDiskNumbers: [1, 2]);
        var virtualMatch = new DiskMatchResult(true, -1, "R:", @"\Device\ImDisk0", @"R:\cache.tmp");
        var unmappedMatch = new DiskMatchResult(false, -1, null, null, "<未知路径>");

        aggregator.RecordSidebarTraffic(in spannedMatch, IoOperation.Write, 4096);
        aggregator.RecordSidebarTraffic(in virtualMatch, IoOperation.Read, 8192);
        aggregator.RecordSidebarTraffic(in unmappedMatch, IoOperation.Read, 16384);

        var snap = aggregator.TakeSnapshot(T0.AddSeconds(1));
        Assert.Equal(4096, snap.DiskBadges[1].WriteBytesPerSec, tolerance: 1);
        Assert.Equal(4096, snap.DiskBadges[2].WriteBytesPerSec, tolerance: 1);
        Assert.Equal(8192, snap.DiskBadges[-1].ReadBytesPerSec, tolerance: 1);
        Assert.Equal(8192, snap.VolumeBadges["R:"].ReadBytesPerSec, tolerance: 1);
        // 跨盘卷不应在“全部硬盘”徽标里按盘数重复累加，且未映射事件不计入
        Assert.Equal(4096, snap.AllDisksBadge.WriteBytesPerSec, tolerance: 1);
        Assert.Equal(8192, snap.AllDisksBadge.ReadBytesPerSec, tolerance: 1);
    }

    [Fact]
    public void TakeSnapshot_WithMonotonicClock_SealsCoarseHistoryOnNtpRollbackAndSleepGap()
    {
        var clock = new FakeMonotonicTimeProvider();
        var aggregator = new IoMetricsAggregator(smoothingWindowSlots: 1, monotonicClock: clock);
        aggregator.BeginMeasurement(T0);

        Record(aggregator, Identity(100), IoOperation.Write, bytes: 1_000_000);
        clock.Advance(TimeSpan.FromSeconds(1));
        var beforeRollback = aggregator.TakeSnapshot(T0.AddSeconds(1));
        Assert.Empty(beforeRollback.LastHour); // 1h 桶满 10s 才输出
        Assert.Single(beforeRollback.LastDay); // 24h 实时发布未满槽位

        // NTP 将墙钟向后回拨 2 分钟，但单调时钟只前进了 1 秒：未满槽位应立即封存，新采样开启新槽位而非冻结曲线
        Record(aggregator, Identity(100), IoOperation.Write, bytes: 2_000_000);
        clock.Advance(TimeSpan.FromSeconds(1));
        var afterRollback = aggregator.TakeSnapshot(T0.AddMinutes(-2));
        Assert.Equal(2_000_000, afterRollback.TotalWriteBytesPerSec, tolerance: 1);
        Assert.Single(afterRollback.LastHour);
        Assert.Equal(1_000_000, afterRollback.LastHour[0].WriteBytesPerSec, tolerance: 1);
        Assert.Equal(2, afterRollback.LastDay.Count);
        Assert.Equal(2_000_000, afterRollback.LastDay[^1].WriteBytesPerSec, tolerance: 1);

        // 休眠 2 小时后唤醒：同样应封存旧槽位并清零历史平滑槽，不与休眠前混算
        Record(aggregator, Identity(100), IoOperation.Write, bytes: 3_000_000);
        clock.Advance(TimeSpan.FromHours(2));
        var afterSleep = aggregator.TakeSnapshot(T0.AddHours(2));
        Assert.Equal(3_000_000, afterSleep.TotalWriteBytesPerSec, tolerance: 1);
        Assert.Equal(2, afterSleep.LastHour.Count);
        Assert.Equal(2_000_000, afterSleep.LastHour[^1].WriteBytesPerSec, tolerance: 1);
        Assert.Equal(3, afterSleep.LastDay.Count);
        Assert.Equal(3_000_000, afterSleep.LastDay[^1].WriteBytesPerSec, tolerance: 1);
    }

    private sealed class FakeMonotonicTimeProvider : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan delta) => _ticks += delta.Ticks;
    }
}
