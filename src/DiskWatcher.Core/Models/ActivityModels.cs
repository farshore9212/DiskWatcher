namespace DiskWatcher.Core.Models;

public enum ProcessCategory
{
    Application = 0,
    WindowsService = 1,
    SystemKernel = 2
}

public static class ProcessCategoryExtensions
{
    /// <summary>界面与导出文件中使用的分类名称。</summary>
    public static string ToLabel(this ProcessCategory category) => category switch
    {
        ProcessCategory.WindowsService => "服务",
        ProcessCategory.SystemKernel => "系统",
        _ => "应用"
    };
}

/// <summary>
/// 聚合主键：(PID, ProcessStartTimeTicks, ServiceName)。
/// 既允许共享 svchost.exe 中的多个 Windows 服务独立成行，也能在 PID 被系统复用时自动隔离新旧进程。
/// </summary>
public readonly struct ProcessKey : IEquatable<ProcessKey>
{
    public int ProcessId { get; }
    public string ServiceKey { get; }
    public long ProcessStartTimeTicks { get; }

    public ProcessKey(int processId, string? serviceKey = null, long processStartTimeTicks = 0)
    {
        ProcessId = processId;
        ServiceKey = string.IsNullOrWhiteSpace(serviceKey) ? string.Empty : serviceKey.Trim();
        ProcessStartTimeTicks = processStartTimeTicks;
    }

    public bool Equals(ProcessKey other) =>
        ProcessId == other.ProcessId &&
        ProcessStartTimeTicks == other.ProcessStartTimeTicks &&
        string.Equals(ServiceKey, other.ServiceKey, StringComparison.OrdinalIgnoreCase);

    public override bool Equals(object? obj) => obj is ProcessKey other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(ProcessId);
        hash.Add(ProcessStartTimeTicks);
        hash.Add(ServiceKey, StringComparer.OrdinalIgnoreCase);
        return hash.ToHashCode();
    }

    public static bool operator ==(ProcessKey left, ProcessKey right) => left.Equals(right);
    public static bool operator !=(ProcessKey left, ProcessKey right) => !left.Equals(right);

    public override string ToString() =>
        string.IsNullOrEmpty(ServiceKey)
            ? $"PID:{ProcessId}@{ProcessStartTimeTicks}"
            : $"PID:{ProcessId}@{ProcessStartTimeTicks}/{ServiceKey}";
}

/// <summary>
/// 解析后的应用 / Windows 服务 / 系统内核身份信息。
/// </summary>
public sealed record ProcessIdentity
{
    public required int ProcessId { get; init; }
    public required string ProcessName { get; init; }
    public required ProcessCategory Category { get; init; }

    /// <summary>进程创建时间戳（Windows FILETIME / UTC ticks），用于防止 PID 复用导致的误归因与误杀。</summary>
    public long ProcessStartTimeTicks { get; init; }

    public string? ServiceName { get; init; }
    public string? ServiceDisplayName { get; init; }
    public string? ExecutablePath { get; init; }
    public string? CommandLine { get; init; }
    public string? FileDescription { get; init; }
    public bool IsCriticalSystemProcess { get; init; }

    /// <summary>
    /// 该进程同时承载多个 Windows 服务时，列出全部服务名（以逗号分隔）；否则为 null。
    /// 终止这类进程会连带停掉其它服务，因此一律禁止直接终止。
    /// </summary>
    public string? SharedHostServices { get; init; }

    public bool IsSharedServiceHost => !string.IsNullOrEmpty(SharedHostServices);

    /// <summary>是否允许直接终止该进程（系统关键进程与共享服务宿主除外）。</summary>
    public bool CanBeTerminated => ProcessId > 4 && !IsCriticalSystemProcess && !IsSharedServiceHost;

    public ProcessKey Key => new(ProcessId, ServiceName, ProcessStartTimeTicks);

    public string DisplayName
    {
        get
        {
            if (Category == ProcessCategory.WindowsService && !string.IsNullOrWhiteSpace(ServiceName))
            {
                return string.IsNullOrWhiteSpace(ServiceDisplayName) ||
                       string.Equals(ServiceDisplayName, ServiceName, StringComparison.OrdinalIgnoreCase)
                    ? ServiceName
                    : $"{ServiceDisplayName} ({ServiceName})";
            }

            if (ProcessId == 4)
            {
                return "System (内核 / 缓存刷写)";
            }

            if (ProcessId == 0)
            {
                return "System Idle";
            }

            if (ProcessId < 0)
            {
                return string.IsNullOrWhiteSpace(ProcessName) ? "未知 / 已退出进程" : ProcessName;
            }

            return string.IsNullOrWhiteSpace(ProcessName) ? PlaceholderName(ProcessId) : ProcessName;
        }
    }

    /// <summary>进程已退出或不允许查询名称时使用的代称。</summary>
    public static string PlaceholderName(int processId) => processId < 0 ? "未知 / 已退出进程" : $"PID {processId}";

    /// <summary>是否查到了真正的进程名，而不是用 PID 代称。</summary>
    public bool HasKnownName => ProcessId >= 0 && !string.IsNullOrWhiteSpace(ProcessName) && ProcessName != PlaceholderName(ProcessId);

    /// <summary>显示名称加 PID，用于需要明确指出是哪个进程的文案，例如 "chrome.exe (PID 8120)"。</summary>
    /// <param name="note">附在 PID 之后的补充说明。</param>
    public string DisplayNameWithId(string? note = null) => WithId(DisplayName, note);

    /// <summary>进程名加 PID；服务的显示名称是服务名，需要指明宿主进程时用它。</summary>
    public string ProcessNameWithId() => WithId(ProcessName, note: null);

    private string WithId(string name, string? note)
    {
        if (ProcessId < 0)
        {
            string unknownName = string.IsNullOrWhiteSpace(name) ? "未知 / 已退出进程" : name;
            return note is null ? unknownName : $"{unknownName} ({note})";
        }

        string id = PlaceholderName(ProcessId);
        if (string.IsNullOrWhiteSpace(name) || name == id)
        {
            // 名称本身就是 PID 代称，不再重复一遍
            return note is null ? id : $"{id} ({note})";
        }

        return note is null ? $"{name} ({id})" : $"{name} ({id}，{note})";
    }

    public string CategoryLabel => Category.ToLabel();
}

/// <summary>
/// 单个进程/服务访问某个文件的明细统计（含针对 System 缓存刷写的关联写入方提示）。
/// </summary>
public sealed record FileActivityEntry(
    string FilePath,
    long ReadBytes,
    long WriteBytes,
    long ReadOps,
    long WriteOps,
    DateTimeOffset LastActiveUtc,
    string? AttributedOwnerHint = null)
{
    public long TotalBytes => ReadBytes + WriteBytes;
}

/// <summary>
/// 聚合后的单个进程/服务实时与累计 I/O 统计快照。
/// </summary>
public sealed record ProcessActivitySummary
{
    public required ProcessKey Key { get; init; }
    public required ProcessIdentity Identity { get; init; }
    public double ReadBytesPerSec { get; init; }
    public double WriteBytesPerSec { get; init; }
    public double TotalBytesPerSec => ReadBytesPerSec + WriteBytesPerSec;
    public double ReadIops { get; init; }
    public double WriteIops { get; init; }
    public double TotalIops => ReadIops + WriteIops;
    public long CumulativeReadBytes { get; init; }
    public long CumulativeWriteBytes { get; init; }
    public long CumulativeTotalBytes => CumulativeReadBytes + CumulativeWriteBytes;
    public long CumulativeOperations { get; init; }
    public double AverageLatencyMs { get; init; }
    public string PrimaryFilePath { get; init; } = string.Empty;
    public string? PrimaryFileOwnerHint { get; init; }
    public IReadOnlyList<FileActivityEntry> ActiveFiles { get; init; } = [];
    public DateTimeOffset LastActiveUtc { get; init; }
    public bool IsActiveInCurrentWindow => TotalBytesPerSec > 0 || TotalIops > 0;
}

/// <summary>
/// 速率曲线的采样点。
/// </summary>
public readonly record struct ThroughputPoint(
    DateTimeOffset TimestampUtc,
    double ReadBytesPerSec,
    double WriteBytesPerSec,
    double ReadIops,
    double WriteIops)
{
    /// <summary>该时段内读写最多的程序；没有读写时为 null。</summary>
    public string? TopProgram { get; init; }

    /// <summary><see cref="TopProgram"/> 占全部读写量的比例（0–1）。</summary>
    public double TopProgramShare { get; init; }

    public double TotalBytesPerSec => ReadBytesPerSec + WriteBytesPerSec;
    public double TotalIops => ReadIops + WriteIops;
}

/// <summary>
/// 左侧硬盘/卷列表的轻量实时吞吐徽章。
/// </summary>
public readonly record struct DiskActivityBadge(double ReadBytesPerSec, double WriteBytesPerSec)
{
    public double TotalBytesPerSec => ReadBytesPerSec + WriteBytesPerSec;
}

/// <summary>
/// 历史活动日志单条记录。
/// </summary>
public sealed record ActivityLogEntry(
    DateTimeOffset TimestampUtc,
    ProcessCategory Category,
    string DisplayName,
    string ProcessName,
    int ProcessId,
    string? ServiceName,
    IoOperation Operation,
    IoEventSource Source,
    long Bytes,
    double ElapsedTimeMs,
    string DriveOrDisk,
    string FilePath,
    string? AttributedOwnerHint = null)
{
    /// <summary>
    /// 写入日志缓冲区时分配的递增序号。内容完全相同的两条 I/O 也因此互不相等，
    /// 否则界面列表会把它们当作同一行而同时选中。
    /// </summary>
    public long Sequence { get; internal set; }
}

/// <summary>
/// 单次周期快照，供 UI 批量增量刷新。
/// </summary>
public sealed record MetricsSnapshot
{
    public required DateTimeOffset TimestampUtc { get; init; }
    public double TotalReadBytesPerSec { get; init; }
    public double TotalWriteBytesPerSec { get; init; }
    public double TotalReadIops { get; init; }
    public double TotalWriteIops { get; init; }
    public long SessionCumulativeReadBytes { get; init; }
    public long SessionCumulativeWriteBytes { get; init; }
    public int ActiveProcessCount { get; init; }
    public int TotalObservedProcessCount { get; init; }
    public long TotalCapturedEvents { get; init; }
    public long EtwEventsLost { get; init; }
    public long QueueDroppedEvents { get; init; }
    public IReadOnlyList<ProcessActivitySummary> Processes { get; init; } = [];
    /// <summary>最近 5 分钟的逐秒采样。</summary>
    public IReadOnlyList<ThroughputPoint> History { get; init; } = [];

    /// <summary>最近 1 小时，每 10 秒一个采样。</summary>
    public IReadOnlyList<ThroughputPoint> LastHour { get; init; } = [];

    /// <summary>最近 24 小时，每 4 分钟一个采样。</summary>
    public IReadOnlyList<ThroughputPoint> LastDay { get; init; } = [];
    public DiskActivityBadge AllDisksBadge { get; init; }
    public IReadOnlyDictionary<int, DiskActivityBadge> DiskBadges { get; init; } =
        new Dictionary<int, DiskActivityBadge>();
    public IReadOnlyDictionary<string, DiskActivityBadge> VolumeBadges { get; init; } =
        new Dictionary<string, DiskActivityBadge>(StringComparer.OrdinalIgnoreCase);
}
