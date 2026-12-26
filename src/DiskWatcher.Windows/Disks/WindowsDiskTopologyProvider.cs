using DiskWatcher.Core.Diagnostics;
using DiskWatcher.Core.Interfaces;
using DiskWatcher.Core.Models;

namespace DiskWatcher.Windows.Disks;

/// <summary>枚举本机全部物理硬盘及其上的卷。只使用不惊醒休眠硬盘的查询方式。</summary>
public sealed class WindowsDiskTopologyProvider(IDiagnosticsSink? diagnostics = null) : IDiskTopologyProvider
{
    /// <summary>逐个尝试的硬盘编号数量。没有卷的硬盘（未初始化或原始分区）只能这样发现。</summary>
    private const int ProbedDiskCount = 32;

    private readonly VolumeEnumerator _volumeEnumerator = new(diagnostics);

    public IReadOnlyList<DiskInfo> GetDisks()
    {
        var volumes = _volumeEnumerator.Enumerate();

        // 跨区卷会出现在它占用的每一块硬盘下
        var volumesByDisk = volumes
            .SelectMany(static volume => volume.Extents
                .Select(static extent => extent.DiskNumber)
                .Distinct()
                .Select(disk => (Disk: disk, Volume: volume)))
            .ToLookup(static pair => pair.Disk, static pair => pair.Volume);

        var disks = Enumerable.Range(0, ProbedDiskCount)
            .Union(volumesByDisk.Select(static group => group.Key))
            .Order()
            .Select(number => TryDescribe(number, volumesByDisk[number]))
            .OfType<DiskInfo>()
            .ToArray();

        diagnostics?.Log(DiagnosticSeverity.Info, "Topology", $"拓扑枚举完成：{disks.Length} 块物理硬盘，{volumes.Count} 个卷。");
        return disks;
    }

    private static DiskInfo? TryDescribe(int diskNumber, IEnumerable<VolumeInfo> volumes)
    {
        var ordered = volumes
            .OrderBy(static volume => string.IsNullOrEmpty(volume.PrimaryMountPrefix))
            .ThenBy(static volume => volume.PrimaryMountPrefix, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static volume => volume.NtDevicePath, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var probe = PhysicalDiskProbe.TryProbe(diskNumber);
        if (probe is null && ordered.Length == 0)
        {
            return null;
        }

        return new DiskInfo
        {
            DiskNumber = diskNumber,
            Model = probe?.Model ?? string.Empty,
            SerialNumber = probe?.SerialNumber ?? string.Empty,
            BusType = probe?.BusType ?? "Unknown",
            SizeBytes = probe?.SizeBytes ?? ordered.Sum(static volume => volume.TotalSizeBytes),
            Volumes = ordered
        };
    }
}
