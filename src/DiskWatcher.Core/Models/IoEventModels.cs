namespace DiskWatcher.Core.Models;

public enum MonitorTargetKind
{
    AllDisks = 0,
    PhysicalDisk = 1,
    Volume = 2
}

/// <summary>
/// 当前选中的监控目标（全部硬盘、某块物理硬盘、或某个逻辑卷/盘符/挂载点）。
/// </summary>
public sealed record MonitorTarget
{
    public required MonitorTargetKind Kind { get; init; }
    public int? DiskNumber { get; init; }
    public string? DriveLetter { get; init; }
    public string? NtDevicePath { get; init; }
    public required string DisplayName { get; init; }

    /// <summary>逻辑卷的吞吐徽章键：优先挂载前缀，无盘符且未挂载的卷使用 NT 设备路径。</summary>
    public string? VolumeKey => !string.IsNullOrWhiteSpace(DriveLetter)
        ? DriveLetter
        : string.IsNullOrWhiteSpace(NtDevicePath) ? null : NtDevicePath;

    /// <summary>
    /// 判断两个监控目标是否指向同一块硬盘或同一个卷（用于刷新磁盘列表时避免误清统计）。
    /// </summary>
    public bool IsSameTargetAs(MonitorTarget? other)
    {
        if (other is null || Kind != other.Kind)
        {
            return false;
        }

        return Kind switch
        {
            MonitorTargetKind.AllDisks => true,
            MonitorTargetKind.PhysicalDisk => DiskNumber == other.DiskNumber,
            MonitorTargetKind.Volume =>
                (!string.IsNullOrWhiteSpace(NtDevicePath) &&
                 !string.IsNullOrWhiteSpace(other.NtDevicePath) &&
                 string.Equals(NtDevicePath.TrimEnd('\\'), other.NtDevicePath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(DriveLetter) &&
                 !string.IsNullOrWhiteSpace(other.DriveLetter) &&
                 string.Equals(DriveLetter.TrimEnd('\\'), other.DriveLetter.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)),
            _ => false
        };
    }

    public static MonitorTarget All() => new()
    {
        Kind = MonitorTargetKind.AllDisks,
        DisplayName = "全部硬盘"
    };

    public static MonitorTarget ForPhysicalDisk(DiskInfo disk) => new()
    {
        Kind = MonitorTargetKind.PhysicalDisk,
        DiskNumber = disk.DiskNumber,
        DisplayName = $"{disk.DisplayTitle} ({disk.DriveSummary})"
    };

    public static MonitorTarget ForVolume(VolumeInfo volume) => new()
    {
        Kind = MonitorTargetKind.Volume,
        DiskNumber = volume.Extents.Count > 0 ? volume.Extents[0].DiskNumber : null,
        DriveLetter = volume.PrimaryMountPrefix,
        NtDevicePath = volume.NtDevicePath,
        DisplayName = volume.DisplayTitle
    };
}

public enum IoOperation
{
    Read = 0,
    Write = 1
}

public enum IoEventSource
{
    /// <summary>ETW Kernel DiskIO：真实落盘/硬件物理磁盘读写。</summary>
    PhysicalDisk = 0,

    /// <summary>ETW Kernel FileIO：逻辑文件读写（包含命中系统文件缓存的请求）。</summary>
    LogicalFile = 1
}

/// <summary>
/// 标准化单条磁盘/文件 I/O 事件。
/// </summary>
public readonly record struct DiskIoEvent(
    DateTimeOffset TimestampUtc,
    int DiskNumber,
    long ByteOffset,
    long TransferSizeBytes,
    IoOperation Operation,
    IoEventSource Source,
    int ProcessId,
    int ThreadId,
    string RawFilePath,
    double ElapsedTimeMs,
    ulong FileKey = 0,
    int HintOwnerProcessId = -1,
    FileAccessRole HintOwnerRole = FileAccessRole.Unknown);
