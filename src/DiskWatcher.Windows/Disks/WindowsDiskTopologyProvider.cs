using DiskWatcher.Core.Diagnostics;
using DiskWatcher.Core.Interfaces;
using DiskWatcher.Core.Models;
using DiskWatcher.Windows.Native;

namespace DiskWatcher.Windows.Disks;

/// <summary>枚举本机全部物理硬盘及其上的卷。只使用不惊醒休眠硬盘的查询方式，并保留 RAMDisk 等无物理区段的挂载卷。</summary>
public sealed class WindowsDiskTopologyProvider(IDiagnosticsSink? diagnostics = null) : IDiskTopologyProvider
{
    /// <summary>逐个尝试的硬盘编号数量。没有卷的硬盘（未初始化或原始分区）只能这样发现。</summary>
    private const int ProbedDiskCount = 32;

    private readonly VolumeEnumerator _volumeEnumerator = new(diagnostics);

    public IReadOnlyList<DiskInfo> GetDisks()
    {
        uint currentErrorMode = Kernel32Native.GetThreadErrorMode();
        bool errorModeChanged = Kernel32Native.SetThreadErrorMode(
            currentErrorMode | Kernel32Native.SEM_FAILCRITICALERRORS | Kernel32Native.SEM_NOOPENFILEERRORBOX,
            out uint previousErrorMode);

        try
        {
            return EnumerateDisksCore();
        }
        finally
        {
            if (errorModeChanged)
            {
                Kernel32Native.SetThreadErrorMode(previousErrorMode, out _);
            }
        }
    }

    private DiskInfo[] EnumerateDisksCore()
    {
        // 先探测物理硬盘供电状态，再枚举卷，确保不会对休眠盘上的卷执行会唤醒盘片的文件系统查询
        var probes = new Dictionary<int, PhysicalDiskProbe>();
        var probedDisks = new HashSet<int>();
        var sleepingDisks = new HashSet<int>();
        for (int number = 0; number < ProbedDiskCount; number++)
        {
            probedDisks.Add(number);
            if (PhysicalDiskProbe.TryProbe(number) is { } probe)
            {
                probes[number] = probe;
                if (probe.IsSleeping)
                {
                    sleepingDisks.Add(number);
                }
            }
        }

        var volumes = _volumeEnumerator.Enumerate(sleepingDisks, probedDisks);

        // 跨区卷会出现在它占用的每一块硬盘下
        var volumesByDisk = volumes
            .SelectMany(static volume => volume.Extents
                .Select(static extent => extent.DiskNumber)
                .Distinct()
                .Select(disk => (Disk: disk, Volume: volume)))
            .ToLookup(static pair => pair.Disk, static pair => pair.Volume);

        var disks = probes.Keys
            .Union(volumesByDisk.Select(static group => group.Key))
            .Order()
            .Select(number => TryDescribe(number, probes, volumesByDisk[number]))
            .OfType<DiskInfo>()
            .ToList();

        int physicalCount = disks.Count;
        AppendVirtualVolumesGroupIfNeeded(disks, volumes);

        diagnostics?.Log(DiagnosticSeverity.Info, "Topology", $"拓扑枚举完成：{physicalCount} 块物理硬盘，{volumes.Count} 个卷。");
        return [.. disks];
    }

    private static DiskInfo? TryDescribe(
        int diskNumber,
        Dictionary<int, PhysicalDiskProbe> probes,
        IEnumerable<VolumeInfo> volumes)
    {
        var ordered = OrderVolumes(volumes);
        if (!probes.TryGetValue(diskNumber, out var probe))
        {
            probe = PhysicalDiskProbe.TryProbe(diskNumber);
        }

        if (probe is null && ordered.Length == 0)
        {
            return null;
        }

        long sizeBytes = probe is { SizeBytes: > 0 }
            ? probe.SizeBytes
            : ordered.Sum(static volume => volume.TotalSizeBytes);

        return new DiskInfo
        {
            DiskNumber = diskNumber,
            Model = probe?.Model ?? string.Empty,
            SerialNumber = probe?.SerialNumber ?? string.Empty,
            BusType = probe?.BusType ?? "Unknown",
            SizeBytes = sizeBytes,
            IsSleeping = probe?.IsSleeping ?? false,
            Volumes = ordered
        };
    }

    private static void AppendVirtualVolumesGroupIfNeeded(List<DiskInfo> disks, List<VolumeInfo> volumes)
    {
        var virtualVolumes = OrderVolumes(volumes.Where(static v => v.Extents.Count == 0 && v.MountPaths.Count > 0));
        if (virtualVolumes.Length == 0)
        {
            return;
        }

        disks.Add(new DiskInfo
        {
            DiskNumber = -1,
            Model = "虚拟卷 / RAMDisk",
            BusType = "Virtual",
            SizeBytes = virtualVolumes.Sum(static v => v.TotalSizeBytes),
            Volumes = virtualVolumes
        });
    }

    private static VolumeInfo[] OrderVolumes(IEnumerable<VolumeInfo> volumes) => volumes
        .OrderBy(static volume => string.IsNullOrEmpty(volume.PrimaryMountPrefix))
        .ThenBy(static volume => volume.PrimaryMountPrefix, StringComparer.OrdinalIgnoreCase)
        .ThenBy(static volume => volume.NtDevicePath, StringComparer.OrdinalIgnoreCase)
        .ToArray();
}
