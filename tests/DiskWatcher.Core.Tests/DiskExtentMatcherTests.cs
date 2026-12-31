using DiskWatcher.Core.Filtering;
using DiskWatcher.Core.Models;
using Xunit;

namespace DiskWatcher.Core.Tests;

public sealed class DiskExtentMatcherTests
{
    private static readonly VolumeInfo VolC = new()
    {
        DriveLetter = "C:",
        MountPaths = [@"C:\"],
        VolumeLabel = "System",
        FileSystem = "NTFS",
        NtDevicePath = @"\Device\HarddiskVolume2",
        Extents = [new DiskExtent(0, 100_000, 500_000)]
    };

    private static readonly VolumeInfo VolD = new()
    {
        DriveLetter = "D:",
        MountPaths = [@"D:\"],
        VolumeLabel = "Games",
        FileSystem = "NTFS",
        NtDevicePath = @"\Device\HarddiskVolume4",
        Extents = [new DiskExtent(1, 1_048_576, 2_000_000)]
    };

    private static readonly VolumeInfo VolE = new()
    {
        DriveLetter = "E:",
        MountPaths = [@"E:\"],
        VolumeLabel = "Archive",
        FileSystem = "exFAT",
        NtDevicePath = @"\Device\HarddiskVolume5",
        Extents = [new DiskExtent(1, 3_048_576, 4_000_000)]
    };

    // 挂载到 NTFS 文件夹且跨 Disk 1 与 Disk 2 的跨区卷
    private static readonly VolumeInfo VolSpannedMount = new()
    {
        DriveLetter = string.Empty,
        MountPaths = [@"C:\Mounts\Pool\"],
        VolumeLabel = "Pool",
        FileSystem = "NTFS",
        NtDevicePath = @"\Device\HarddiskVolume9",
        Extents =
        [
            new DiskExtent(1, 8_000_000, 1_000_000),
            new DiskExtent(2, 1_048_576, 2_000_000)
        ]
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
        Volumes = [VolD, VolE, VolSpannedMount]
    };

    private static readonly DiskInfo Disk2 = new()
    {
        DiskNumber = 2,
        Model = "Seagate Exos 8TB",
        BusType = "SATA",
        Volumes = [VolSpannedMount]
    };

    private static DiskExtentMatcher CreateMatcher() => new([Disk0, Disk1, Disk2]);

    [Fact]
    public void Match_PhysicalDiskTarget_MatchesBothPartitionsAndUnmountedSectorsOnDisk1()
    {
        var matcher = CreateMatcher();
        var target = MonitorTarget.ForPhysicalDisk(Disk1);

        var evD = new DiskIoEvent(DateTimeOffset.UtcNow, 1, 1_048_576, 4096, IoOperation.Read, IoEventSource.PhysicalDisk, 100, 200, @"\Steam\game.pak", 1.2);
        var matchD = matcher.Match(in evD, target);
        Assert.True(matchD.IsTargetMatch);
        Assert.Equal("D:", matchD.ResolvedDriveLetter);
        Assert.Equal(@"D:\Steam\game.pak", matchD.DisplayPath);

        var evRaw = new DiskIoEvent(DateTimeOffset.UtcNow, 1, 512, 4096, IoOperation.Write, IoEventSource.PhysicalDisk, 4, 8, string.Empty, 0.5);
        var matchRaw = matcher.Match(in evRaw, target);
        Assert.True(matchRaw.IsTargetMatch);
        Assert.Equal(1, matchRaw.ResolvedDiskNumber);
        Assert.Null(matchRaw.ResolvedDriveLetter);

        var evDisk0 = new DiskIoEvent(DateTimeOffset.UtcNow, 0, 120_000, 4096, IoOperation.Read, IoEventSource.PhysicalDisk, 100, 200, @"\Windows\win.ini", 0.3);
        Assert.False(matcher.Match(in evDisk0, target).IsTargetMatch);
    }

    [Fact]
    public void Match_VolumeTarget_RespectsExactExtentBoundaries()
    {
        var matcher = CreateMatcher();
        var targetD = MonitorTarget.ForVolume(VolD);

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
            ByteOffset: -1,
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

    [Fact]
    public void Match_SpannedFolderMountVolume_MatchesBothPhysicalDisksAndBeatsParentCDrive()
    {
        var matcher = CreateMatcher();
        var targetDisk2 = MonitorTarget.ForPhysicalDisk(Disk2);
        var targetPool = MonitorTarget.ForVolume(VolSpannedMount);
        var targetC = MonitorTarget.ForVolume(VolC);

        // 逻辑文件事件访问挂载在 C:\Mounts\Pool 下的跨区卷
        var evLogical = new DiskIoEvent(
            DateTimeOffset.UtcNow,
            DiskNumber: -1,
            ByteOffset: -1,
            TransferSizeBytes: 16384,
            Operation: IoOperation.Read,
            Source: IoEventSource.LogicalFile,
            ProcessId: 700,
            ThreadId: 701,
            RawFilePath: @"C:\Mounts\Pool\video.mkv",
            ElapsedTimeMs: 0);

        Assert.True(matcher.Match(in evLogical, targetPool).IsTargetMatch);
        Assert.True(matcher.Match(in evLogical, targetDisk2).IsTargetMatch);
        Assert.False(matcher.Match(in evLogical, targetC).IsTargetMatch);

        // 物理事件落在该卷位于 Disk 2 的区段上，卷相对路径应补全为 C:\Mounts\Pool\...
        var evDisk2 = new DiskIoEvent(
            DateTimeOffset.UtcNow,
            DiskNumber: 2,
            ByteOffset: 1_500_000,
            TransferSizeBytes: 4096,
            Operation: IoOperation.Write,
            Source: IoEventSource.PhysicalDisk,
            ProcessId: 700,
            ThreadId: 701,
            RawFilePath: @"\video.mkv",
            ElapsedTimeMs: 0.7);

        var res = matcher.Match(in evDisk2, targetPool);
        Assert.True(res.IsTargetMatch);
        Assert.Equal(@"C:\Mounts\Pool\video.mkv", res.DisplayPath);
    }

    [Fact]
    public void Match_LogicalEventOnSpannedVolume_PopulatesAllSpannedDiskNumbers()
    {
        var matcher = CreateMatcher();
        var evLogical = new DiskIoEvent(
            DateTimeOffset.UtcNow,
            DiskNumber: -1,
            ByteOffset: -1,
            TransferSizeBytes: 8192,
            Operation: IoOperation.Write,
            Source: IoEventSource.LogicalFile,
            ProcessId: 700,
            ThreadId: 701,
            RawFilePath: @"\Device\HarddiskVolume9\pool.dat",
            ElapsedTimeMs: 0);

        var res = matcher.Match(in evLogical, MonitorTarget.All());
        Assert.True(res.IsTargetMatch);
        Assert.NotNull(res.SpannedDiskNumbers);
        Assert.Equal([1, 2], res.SpannedDiskNumbers);
    }

    [Fact]
    public void Match_VirtualRamDiskGroup_MatchesVirtualTargetAndAllDisksOnly()
    {
        var ramVolume = new VolumeInfo
        {
            DriveLetter = "R:",
            MountPaths = [@"R:\"],
            VolumeLabel = "RamDisk",
            FileSystem = "NTFS",
            NtDevicePath = @"\Device\ImDisk0",
            Extents = []
        };
        var virtualGroup = new DiskInfo
        {
            DiskNumber = -1,
            Model = "虚拟卷 / RAMDisk",
            BusType = "Virtual",
            Volumes = [ramVolume]
        };

        var matcher = new DiskExtentMatcher([Disk0, virtualGroup]);
        var ev = new DiskIoEvent(
            DateTimeOffset.UtcNow,
            DiskNumber: -1,
            ByteOffset: -1,
            TransferSizeBytes: 4096,
            Operation: IoOperation.Read,
            Source: IoEventSource.LogicalFile,
            ProcessId: 900,
            ThreadId: 901,
            RawFilePath: @"\Device\ImDisk0\temp.cache",
            ElapsedTimeMs: 0);

        var matchVirtual = matcher.Match(in ev, MonitorTarget.ForPhysicalDisk(virtualGroup));
        Assert.True(matchVirtual.IsTargetMatch);
        Assert.Equal(-1, matchVirtual.ResolvedDiskNumber);
        Assert.Equal("R:", matchVirtual.ResolvedDriveLetter);
        Assert.Equal(@"R:\temp.cache", matchVirtual.DisplayPath);

        Assert.True(matcher.Match(in ev, MonitorTarget.All()).IsTargetMatch);
        Assert.True(matcher.Match(in ev, MonitorTarget.ForVolume(ramVolume)).IsTargetMatch);
        Assert.False(matcher.Match(in ev, MonitorTarget.ForPhysicalDisk(Disk0)).IsTargetMatch);
    }
}
