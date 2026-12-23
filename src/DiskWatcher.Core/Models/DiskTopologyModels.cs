namespace DiskWatcher.Core.Models;

/// <summary>
/// 表示卷在某一物理硬盘上的连续字节区段（对应 Win32 DISK_EXTENT）。
/// </summary>
public readonly record struct DiskExtent(int DiskNumber, long StartingOffset, long ExtentLength)
{
    public long EndOffset => StartingOffset + ExtentLength;

    /// <summary>
    /// 判断给定物理硬盘编号与字节偏移是否落在该区段范围内（防整数溢出）。
    /// </summary>
    public bool Contains(int diskNumber, long byteOffset)
    {
        if (diskNumber != DiskNumber || ExtentLength <= 0 || byteOffset < StartingOffset)
        {
            return false;
        }

        return (byteOffset - StartingOffset) < ExtentLength;
    }
}

/// <summary>
/// 逻辑卷/盘符元数据与物理区段映射（支持盘符、NTFS 目录挂载点以及无盘符分区）。
/// </summary>
public sealed record VolumeInfo
{
    /// <summary>标准化主盘符，例如 "D:"；若仅挂载于目录或无盘符则为空字符串。</summary>
    public required string DriveLetter { get; init; }

    /// <summary>卷的所有挂载路径（含主盘符如 "D:\" 以及 NTFS 目录挂载点如 "C:\Mounts\Data\"）。</summary>
    public IReadOnlyList<string> MountPaths { get; init; } = [];

    /// <summary>卷标名称，例如 "Data"、"系统"。</summary>
    public string VolumeLabel { get; init; } = string.Empty;

    /// <summary>文件系统类型，例如 "NTFS"、"exFAT"、"FAT32"、"ReFS"。</summary>
    public string FileSystem { get; init; } = string.Empty;

    /// <summary>NT 内核设备路径，例如 "\Device\HarddiskVolume3"。</summary>
    public string NtDevicePath { get; init; } = string.Empty;

    /// <summary>卷总容量（字节）。</summary>
    public long TotalSizeBytes { get; init; }

    /// <summary>卷可用空间（字节）。没有挂载点的卷不会去查询，此值为 0，不代表空间已满。</summary>
    public long FreeSpaceBytes { get; init; }

    /// <summary>该卷所映射的物理硬盘区段列表（支持跨区卷/动态卷跨多块物理硬盘）。</summary>
    public IReadOnlyList<DiskExtent> Extents { get; init; } = [];

    /// <summary>用于路径转换与展示的首选挂载前缀（优先盘符，其次目录挂载点）。</summary>
    public string PrimaryMountPrefix
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(DriveLetter))
            {
                return DriveLetter.TrimEnd('\\');
            }

            if (MountPaths.Count > 0 && !string.IsNullOrWhiteSpace(MountPaths[0]))
            {
                return MountPaths[0].TrimEnd('\\');
            }

            return string.Empty;
        }
    }

    public string DisplayTitle
    {
        get
        {
            string label = VolumeLabel;
            if (!string.IsNullOrWhiteSpace(PrimaryMountPrefix))
            {
                return string.IsNullOrWhiteSpace(label) ? PrimaryMountPrefix : $"{PrimaryMountPrefix} ({label})";
            }

            // EFI、恢复等隐藏分区通常没有卷标，用设备名区分它们
            if (string.IsNullOrWhiteSpace(label))
            {
                label = NtDevicePath[(NtDevicePath.LastIndexOf('\\') + 1)..];
            }

            return string.IsNullOrWhiteSpace(label) ? "无盘符" : $"无盘符 ({label})";
        }
    }
}

/// <summary>
/// 物理硬盘信息及其下属逻辑卷。
/// </summary>
public sealed record DiskInfo
{
    public required int DiskNumber { get; init; }
    public string Model { get; init; } = string.Empty;
    public string SerialNumber { get; init; } = string.Empty;
    public string BusType { get; init; } = "Unknown";
    public long SizeBytes { get; init; }
    public IReadOnlyList<VolumeInfo> Volumes { get; init; } = [];

    public string DriveSummary
    {
        get
        {
            var anchors = Volumes
                .Select(v => v.PrimaryMountPrefix)
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            return anchors.Length > 0 ? string.Join(", ", anchors) : "无盘符";
        }
    }

    public string DisplayTitle =>
        string.IsNullOrWhiteSpace(Model)
            ? $"磁盘 {DiskNumber}"
            : $"磁盘 {DiskNumber} - {Model}";
}
