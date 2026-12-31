using DiskWatcher.Core.Models;

namespace DiskWatcher.Core.Filtering;

public readonly record struct DiskMatchResult(
    bool IsTargetMatch,
    int ResolvedDiskNumber,
    string? ResolvedDriveLetter,
    string? ResolvedNtDevicePath,
    string DisplayPath,
    IReadOnlyList<int>? SpannedDiskNumbers = null)
{
    /// <summary>逻辑卷的吞吐徽章键，规则与 <see cref="MonitorTarget.VolumeKey"/> 保持一致。</summary>
    public string? VolumeKey => !string.IsNullOrWhiteSpace(ResolvedDriveLetter)
        ? ResolvedDriveLetter
        : string.IsNullOrWhiteSpace(ResolvedNtDevicePath) ? null : ResolvedNtDevicePath;

    public string DriveOrDiskLabel =>
        !string.IsNullOrWhiteSpace(ResolvedDriveLetter)
            ? ResolvedDriveLetter
            : ResolvedDiskNumber >= 0
                ? $"磁盘 {ResolvedDiskNumber}"
                : "-";
}

/// <summary>
/// 结合物理硬盘区段（DiskNumber + ByteOffset）、跨区卷多盘映射与 NT 设备路径前缀，将每条 ETW I/O 事件精准归属到物理硬盘与逻辑卷。
/// </summary>
public sealed class DiskExtentMatcher
{
    private readonly record struct ExtentEntry(DiskExtent Extent, VolumeInfo Volume);

    private readonly Dictionary<int, ExtentEntry[]> _extentsByDisk;
    private readonly NtPathTranslator _pathTranslator;

    public DiskExtentMatcher(IEnumerable<DiskInfo> disks)
    {
        ArgumentNullException.ThrowIfNull(disks);

        var seenVolumes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allVolumes = new List<VolumeInfo>();
        var extentBuckets = new Dictionary<int, List<ExtentEntry>>();

        foreach (var disk in disks)
        {
            foreach (var volume in disk.Volumes)
            {
                string volKey = !string.IsNullOrWhiteSpace(volume.NtDevicePath)
                    ? volume.NtDevicePath
                    : $"{disk.DiskNumber}:{volume.PrimaryMountPrefix}";

                if (seenVolumes.Add(volKey))
                {
                    allVolumes.Add(volume);
                }

                foreach (var extent in volume.Extents)
                {
                    if (!extentBuckets.TryGetValue(extent.DiskNumber, out var list))
                    {
                        list = [];
                        extentBuckets[extent.DiskNumber] = list;
                    }

                    if (!list.Any(e => e.Extent == extent))
                    {
                        list.Add(new ExtentEntry(extent, volume));
                    }
                }
            }
        }

        _extentsByDisk = new Dictionary<int, ExtentEntry[]>(extentBuckets.Count);
        foreach (var (diskNum, list) in extentBuckets)
        {
            list.Sort((a, b) => a.Extent.StartingOffset.CompareTo(b.Extent.StartingOffset));
            _extentsByDisk[diskNum] = list.ToArray();
        }

        _pathTranslator = new NtPathTranslator(allVolumes);
    }

    public DiskMatchResult Match(in DiskIoEvent ioEvent, MonitorTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);

        var volumeFromExtent = ioEvent.DiskNumber >= 0 && ioEvent.ByteOffset >= 0
            ? FindVolumeByExtent(ioEvent.DiskNumber, ioEvent.ByteOffset)
            : null;

        _pathTranslator.TryMatchVolume(ioEvent.RawFilePath, out var volumeFromPath, out var translatedFromPath);

        var resolvedVolume = volumeFromExtent ?? volumeFromPath;
        int resolvedDiskNumber = ResolveDiskNumber(ioEvent.DiskNumber, resolvedVolume);
        IReadOnlyList<int>? spannedDisks = ResolveSpannedDisks(ioEvent.DiskNumber, resolvedVolume);

        string? resolvedMount = string.IsNullOrWhiteSpace(resolvedVolume?.PrimaryMountPrefix)
            ? null
            : resolvedVolume.PrimaryMountPrefix;

        string? resolvedNtDevicePath = string.IsNullOrWhiteSpace(resolvedVolume?.NtDevicePath)
            ? null
            : resolvedVolume.NtDevicePath;

        string displayPath = BuildDisplayPath(ioEvent.RawFilePath, volumeFromPath, translatedFromPath, resolvedMount, resolvedDiskNumber);

        bool isTargetMatch = target.Kind switch
        {
            MonitorTargetKind.AllDisks => resolvedDiskNumber >= 0 || resolvedVolume is not null,
            MonitorTargetKind.PhysicalDisk => MatchesPhysicalDiskTarget(target, ioEvent.DiskNumber, resolvedDiskNumber, resolvedVolume),
            MonitorTargetKind.Volume => MatchesVolumeTarget(target, resolvedVolume),
            _ => false
        };

        return new DiskMatchResult(
            IsTargetMatch: isTargetMatch,
            ResolvedDiskNumber: resolvedDiskNumber,
            ResolvedDriveLetter: resolvedMount,
            ResolvedNtDevicePath: resolvedNtDevicePath,
            DisplayPath: displayPath,
            SpannedDiskNumbers: spannedDisks);
    }

    private static int ResolveDiskNumber(int eventDiskNumber, VolumeInfo? resolvedVolume) =>
        eventDiskNumber >= 0
            ? eventDiskNumber
            : resolvedVolume is { Extents.Count: > 0 }
                ? resolvedVolume.Extents[0].DiskNumber
                : -1;

    private static int[]? ResolveSpannedDisks(int eventDiskNumber, VolumeInfo? resolvedVolume)
    {
        if (eventDiskNumber >= 0 || resolvedVolume is not { Extents.Count: > 1 })
        {
            return null;
        }

        int first = resolvedVolume.Extents[0].DiskNumber;
        bool hasMultipleDisks = false;
        for (int i = 1; i < resolvedVolume.Extents.Count; i++)
        {
            if (resolvedVolume.Extents[i].DiskNumber != first)
            {
                hasMultipleDisks = true;
                break;
            }
        }

        return hasMultipleDisks
            ? resolvedVolume.Extents.Select(static e => e.DiskNumber).Distinct().ToArray()
            : null;
    }

    private string BuildDisplayPath(
        string rawFilePath,
        VolumeInfo? volumeFromPath,
        string translatedFromPath,
        string? resolvedMount,
        int resolvedDiskNumber)
    {
        if (string.IsNullOrWhiteSpace(rawFilePath))
        {
            return !string.IsNullOrWhiteSpace(resolvedMount)
                ? $"{resolvedMount}\\<原始扇区 / 文件系统元数据>"
                : resolvedDiskNumber >= 0
                    ? $"磁盘 {resolvedDiskNumber} <原始扇区 / 未挂载分区>"
                    : "<未知路径>";
        }

        return volumeFromPath is not null
            ? translatedFromPath
            : _pathTranslator.Translate(rawFilePath, resolvedMount);
    }

    private VolumeInfo? FindVolumeByExtent(int diskNumber, long byteOffset)
    {
        if (!_extentsByDisk.TryGetValue(diskNumber, out var entries) || entries.Length == 0)
        {
            return null;
        }

        // 二分查找按 StartingOffset 排序的区段表
        int low = 0;
        int high = entries.Length - 1;
        while (low <= high)
        {
            int mid = low + ((high - low) >> 1);
            var extent = entries[mid].Extent;
            if (byteOffset < extent.StartingOffset)
            {
                high = mid - 1;
            }
            else if (extent.Contains(diskNumber, byteOffset))
            {
                return entries[mid].Volume;
            }
            else
            {
                low = mid + 1;
            }
        }

        return null;
    }

    private static bool MatchesPhysicalDiskTarget(
        MonitorTarget target,
        int eventDiskNumber,
        int resolvedDiskNumber,
        VolumeInfo? resolvedVolume)
    {
        if (!target.DiskNumber.HasValue)
        {
            return false;
        }

        int desiredDisk = target.DiskNumber.Value;

        // 虚拟卷分组（DiskNumber == -1）匹配所有无物理区段的逻辑卷
        if (desiredDisk < 0)
        {
            return eventDiskNumber < 0 && resolvedVolume is { Extents.Count: 0 };
        }

        // 物理事件已有明确 DiskNumber 时，严格以事件所在物理盘为准
        if (eventDiskNumber >= 0)
        {
            return eventDiskNumber == desiredDisk;
        }

        // 逻辑文件事件无物理盘号时，检查所属卷的任意跨区 Extents 是否落在该物理盘上
        if (resolvedVolume is { Extents.Count: > 0 })
        {
            for (int i = 0; i < resolvedVolume.Extents.Count; i++)
            {
                if (resolvedVolume.Extents[i].DiskNumber == desiredDisk)
                {
                    return true;
                }
            }

            return false;
        }

        return resolvedDiskNumber == desiredDisk;
    }

    private static bool MatchesVolumeTarget(MonitorTarget target, VolumeInfo? resolvedVolume)
    {
        if (resolvedVolume is null)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(target.NtDevicePath) &&
            !string.IsNullOrWhiteSpace(resolvedVolume.NtDevicePath) &&
            string.Equals(target.NtDevicePath.TrimEnd('\\'), resolvedVolume.NtDevicePath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(target.DriveLetter))
        {
            string desired = target.DriveLetter.TrimEnd('\\');
            if (!string.IsNullOrWhiteSpace(resolvedVolume.PrimaryMountPrefix) &&
                string.Equals(desired, resolvedVolume.PrimaryMountPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            for (int i = 0; i < resolvedVolume.MountPaths.Count; i++)
            {
                if (string.Equals(desired, resolvedVolume.MountPaths[i].TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
