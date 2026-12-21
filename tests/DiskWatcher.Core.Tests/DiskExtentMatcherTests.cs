using DiskWatcher.Core.Filtering;
using DiskWatcher.Core.Models;
using Xunit;

namespace DiskWatcher.Core.Tests;

public sealed class DiskExtentMatcherTests
{
    private static readonly VolumeInfo VolC = new()
    {
        DriveLetter = "C:",
        VolumeLabel = "System",
        FileSystem = "NTFS",
        NtDevicePath = @"\Device\HarddiskVolume2",
        Extents = [new DiskExtent(0, 100_000, 500_000)]
    };

    private static readonly VolumeInfo VolD = new()
    {
        DriveLetter = "D:",
        VolumeLabel = "Games",
        FileSystem = "NTFS",
        NtDevicePath = @"\Device\HarddiskVolume4",
        Extents = [new DiskExtent(1, 1_048_576, 2_000_000)]
    };

    private static readonly VolumeInfo VolE = new()
    {
        DriveLetter = "E:",
        VolumeLabel = "Archive",
        FileSystem = "exFAT",
        NtDevicePath = @"\Device\HarddiskVolume5",
        Extents = [new DiskExtent(1, 3_048_576, 4_000_000)]
    };

    private static readonly DiskInfo Disk0 = new()
    {
        DiskNumber = 0,
        Model = "Samsung 990 PRO",
        BusType = "NVMe",
        Volumes = [VolC]
    };

    private static readonly DiskInfo Disk1 = new()
    {
        DiskNumber = 1,
        Model = "WD Black 4TB",
        BusType = "SATA",
        Volumes = [VolD, VolE]
    };

    private static DiskExtentMatcher CreateMatcher() => new([Disk0, Disk1]);

    [Fact]
    public void Match_PhysicalDiskTarget_MatchesBothPartitionsAndUnmountedSectorsOnDisk1()
    {
        var matcher = CreateMatcher();
        var target = MonitorTarget.ForPhysicalDisk(Disk1);

        // 命中 D: 卷区段
        var evD = new DiskIoEvent(DateTimeOffset.UtcNow, 1, 1_048_576, 4096, IoOperation.Read, IoEventSource.PhysicalDisk, 100, 200, @"\Steam\game.pak", 1.2);
        var matchD = matcher.Match(in evD, target);
        Assert.True(matchD.IsTargetMatch);
        Assert.Equal("D:", matchD.ResolvedDriveLetter);
        Assert.Equal(@"D:\Steam\game.pak", matchD.DisplayPath);

        // 命中 Disk 1 上未分配盘符的起始扇区（如 GPT/保留区）
        var evRaw = new DiskIoEvent(DateTimeOffset.UtcNow, 1, 512, 4096, IoOperation.Write, IoEventSource.PhysicalDisk, 4, 8, string.Empty, 0.5);
        var matchRaw = matcher.Match(in evRaw, target);
        Assert.True(matchRaw.IsTargetMatch);
        Assert.Equal(1, matchRaw.ResolvedDiskNumber);
        Assert.Null(matchRaw.ResolvedDriveLetter);

        // Disk 0 的事件不应命中 Disk 1
        var evDisk0 = new DiskIoEvent(DateTimeOffset.UtcNow, 0, 120_000, 4096, IoOperation.Read, IoEventSource.PhysicalDisk, 100, 200, @"\Windows\win.ini", 0.3);
        Assert.False(matcher.Match(in evDisk0, target).IsTargetMatch);
    }

    [Fact]
    public void Match_VolumeTarget_RespectsExactExtentBoundaries()
    {
        var matcher = CreateMatcher();
        var targetD = MonitorTarget.ForVolume(VolD);

        // D: 区段为 [1_048_576, 3_048_576)
        var startEdge = new DiskIoEvent(DateTimeOffset.UtcNow, 1, 1_048_576, 4096, IoOperation.Read, IoEventSource.PhysicalDisk, 10, 20, "", 0);
        var lastByte = new DiskIoEvent(DateTimeOffset.UtcNow, 1, 3_048_575, 4096, IoOperation.Read, IoEventSource.PhysicalDisk, 10, 20, "", 0);
        var nextVolumeStart = new DiskIoEvent(DateTimeOffset.UtcNow, 1, 3_048_576, 4096, IoOperation.Read, IoEventSource.PhysicalDisk, 10, 20, "", 0);

        Assert.True(matcher.Match(in startEdge, targetD).IsTargetMatch);
        Assert.True(matcher.Match(in lastByte, targetD).IsTargetMatch);

        var matchE = matcher.Match(in nextVolumeStart, targetD);
        Assert.False(matchE.IsTargetMatch);
        Assert.Equal("E:", matchE.ResolvedDriveLetter);
    }

    [Fact]
    public void Match_LogicalFileEventWithoutDiskNumber_ResolvesViaNtDevicePath()
    {
        var matcher = CreateMatcher();
        var targetDisk1 = MonitorTarget.ForPhysicalDisk(Disk1);
        var targetE = MonitorTarget.ForVolume(VolE);

        var ev = new DiskIoEvent(
            DateTimeOffset.UtcNow,
            DiskNumber: -1,
            ByteOffset: 0,
            TransferSizeBytes: 65536,
            Operation: IoOperation.Write,
            Source: IoEventSource.LogicalFile,
            ProcessId: 500,
            ThreadId: 501,
            RawFilePath: @"\Device\HarddiskVolume5\Backup\db.bak",
            ElapsedTimeMs: 0);

        var resDisk = matcher.Match(in ev, targetDisk1);
        Assert.True(resDisk.IsTargetMatch);
        Assert.Equal(1, resDisk.ResolvedDiskNumber);
        Assert.Equal("E:", resDisk.ResolvedDriveLetter);
        Assert.Equal(@"E:\Backup\db.bak", resDisk.DisplayPath);

        Assert.True(matcher.Match(in ev, targetE).IsTargetMatch);
    }
}
