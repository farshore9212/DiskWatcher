using System.Diagnostics.CodeAnalysis;
using DiskWatcher.Core.Filtering;
using DiskWatcher.Core.Models;

namespace DiskWatcher.Core.Aggregation;

/// <summary>
/// 实时高吞吐磁盘 I/O 指标聚合器：
/// - 采用可配置多周期滑动平均窗口（默认 2 秒）平滑 ETW 批处理刷新导致的锯齿抖动；
/// - 按 (PID, ProcessStartTimeTicks, ServiceName) 独立聚合，既拆分共享 svchost 服务，又防 PID 复用串行；
/// - 内置进程与文件条目有界淘汰上限，防止长时运行内存无限增长。
/// </summary>
public sealed class IoMetricsAggregator
{
    private const double MinElapsedSeconds = 0.1;
    private const double DefaultIntervalSeconds = 1.0;
    private const double MaxNormalIntervalSeconds = 15.0;

    private readonly object _sync = new();
    private readonly int _smoothingWindowSlots;
    private readonly int _maxTrackedProcesses;
    private readonly TimeProvider? _monotonicClock;
    private readonly Dictionary<ProcessKey, ProcessActivityTracker> _processes = [];
    private readonly RateWindow _allDisksTraffic;
    private readonly Dictionary<int, RateWindow> _diskTraffic = [];
    private readonly Dictionary<string, RateWindow> _volumeTraffic = new(StringComparer.OrdinalIgnoreCase);
    private readonly RecentFileOwners _recentFileOwners = new();
    private readonly ThroughputHistory _history;

    private DateTimeOffset? _lastSnapshotUtc;
    private long? _lastSnapshotTimestamp;
    private long _sessionCumulativeReadBytes;
    private long _sessionCumulativeWriteBytes;
    private long _totalCapturedEvents;
    private int _snapshotWaiting;

    public IoMetricsAggregator(
        int maxHistoryPoints = 300,
        int smoothingWindowSlots = 2,
        int maxTrackedProcesses = 1000,
        TimeProvider? monotonicClock = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxHistoryPoints);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(smoothingWindowSlots);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTrackedProcesses);

        _smoothingWindowSlots = smoothingWindowSlots;
        _maxTrackedProcesses = maxTrackedProcesses;
        _monotonicClock = monotonicClock;
        _allDisksTraffic = new RateWindow(smoothingWindowSlots);
        _history = new ThroughputHistory(maxHistoryPoints);
    }

    /// <summary>
    /// 记录侧边栏全盘轻量吞吐统计（不触发进程解析，可在匹配前对所有事件调用）。
    /// </summary>
    public void RecordSidebarTraffic(in DiskMatchResult match, IoOperation operation, long bytes)
    {
        if (bytes <= 0)
        {
            return;
        }

        if (Volatile.Read(ref _snapshotWaiting) > 0)
        {
            Thread.Sleep(0);
        }

        lock (_sync)
        {
            bool countedForDisks = false;
            if (match.SpannedDiskNumbers is { Count: > 0 } spannedDisks)
            {
                for (int i = 0; i < spannedDisks.Count; i++)
                {
                    AddTrafficLocked(_diskTraffic, spannedDisks[i], operation, bytes);
                }

                countedForDisks = true;
            }
            else if (match.ResolvedDiskNumber >= 0 || (match.ResolvedDiskNumber == -1 && match.VolumeKey is not null))
            {
                AddTrafficLocked(_diskTraffic, match.ResolvedDiskNumber, operation, bytes);
                countedForDisks = true;
            }

            if (countedForDisks)
            {
                // “全部硬盘”汇总只计一次，避免跨区卷在多块物理盘之间被重复累加 N 倍
                _allDisksTraffic.Pending.AddTransfer(operation, bytes);
            }

            if (match.VolumeKey is { } volumeKey)
            {
                AddTrafficLocked(_volumeTraffic, volumeKey, operation, bytes);
            }
        }
    }

    /// <summary>
    /// 记录一条命中当前监控目标的 I/O 事件及其归属的进程/服务身份。
    /// </summary>
    /// <param name="ownerHint">ETW 层按 FileKey 找到的关联进程；会与按路径找到的线索比较，取更可信者。</param>
    /// <returns>System (PID 4) I/O 最终采用的关联进程文案；没有线索时为 null。</returns>
    public string? RecordMatchedEvent(
        in DiskIoEvent ioEvent,
        in DiskMatchResult match,
        ProcessIdentity identity,
        FileOwnerHint? ownerHint = null)
    {
        ArgumentNullException.ThrowIfNull(identity);

        if (Volatile.Read(ref _snapshotWaiting) > 0)
        {
            Thread.Sleep(0);
        }

        long bytes = Math.Max(0, ioEvent.TransferSizeBytes);
        lock (_sync)
        {
            _totalCapturedEvents++;
            if (ioEvent.Operation == IoOperation.Read)
            {
                _sessionCumulativeReadBytes += bytes;
            }
            else
            {
                _sessionCumulativeWriteBytes += bytes;
            }

            string? resolvedOwnerHint = CorrelateOwnerLocked(in ioEvent, match.DisplayPath, identity, ownerHint)?.Format(ioEvent.Operation);
            GetTrackerLocked(identity).Record(in ioEvent, bytes, match.DisplayPath, resolvedOwnerHint);
            return resolvedOwnerHint;
        }
    }

    /// <summary>
    /// 以给定时刻作为新一段连续测量的起点。首次启动或暂停后恢复时调用，避免把暂停时长计入速率分母；累计值与历史曲线保留。
    /// </summary>
    public void BeginMeasurement(DateTimeOffset nowUtc)
    {
        lock (_sync)
        {
            _lastSnapshotUtc = nowUtc;
            _lastSnapshotTimestamp = _monotonicClock?.GetTimestamp();
            foreach (var window in EnumerateAllWindowsLocked())
            {
                window.Clear();
            }
        }
    }

    /// <summary>后台读取到文件描述后，补全已在列表中的进程身份。</summary>
    public void ApplyFileDescription(string executablePath, string fileDescription)
    {
        lock (_sync)
        {
            foreach (var process in _processes.Values)
            {
                if (string.IsNullOrWhiteSpace(process.Identity.FileDescription) &&
                    string.Equals(process.Identity.ExecutablePath, executablePath, StringComparison.OrdinalIgnoreCase))
                {
                    process.Identity = process.Identity with { FileDescription = fileDescription };
                }
            }
        }
    }

    /// <summary>
    /// 结算当前统计周期并推进滑动窗口，输出平滑后的完整快照。
    /// </summary>
    public MetricsSnapshot TakeSnapshot(DateTimeOffset nowUtc, long etwEventsLost = 0, long queueDroppedEvents = 0)
    {
        Interlocked.Increment(ref _snapshotWaiting);
        try
        {
            lock (_sync)
            {
                double elapsedSeconds = ComputeElapsedSecondsLocked(nowUtc);

                int activeProcessCount = 0;
                var point = new ThroughputPoint(nowUtc, 0, 0, 0, 0);
                var summaries = new List<ProcessActivitySummary>(_processes.Count);
                foreach (var (key, process) in _processes)
                {
                    var rates = process.Window.Advance(elapsedSeconds);
                    activeProcessCount += rates.IsActive ? 1 : 0;
                    point = new ThroughputPoint(
                        nowUtc,
                        point.ReadBytesPerSec + rates.ReadBytesPerSec,
                        point.WriteBytesPerSec + rates.WriteBytesPerSec,
                        point.ReadIops + rates.ReadIops,
                        point.WriteIops + rates.WriteIops);
                    summaries.Add(process.CreateSummary(key, rates));
                }

                summaries.Sort(CompareByActivity);
                _history.Append(point, elapsedSeconds, summaries);
                var (recent, lastHour, lastDay) = _history.TakeSnapshot();
                var allDisksRates = _allDisksTraffic.Advance(elapsedSeconds);

                return new MetricsSnapshot
                {
                    TimestampUtc = nowUtc,
                    TotalReadBytesPerSec = point.ReadBytesPerSec,
                    TotalWriteBytesPerSec = point.WriteBytesPerSec,
                    TotalReadIops = point.ReadIops,
                    TotalWriteIops = point.WriteIops,
                    SessionCumulativeReadBytes = _sessionCumulativeReadBytes,
                    SessionCumulativeWriteBytes = _sessionCumulativeWriteBytes,
                    ActiveProcessCount = activeProcessCount,
                    TotalObservedProcessCount = summaries.Count,
                    TotalCapturedEvents = _totalCapturedEvents,
                    EtwEventsLost = etwEventsLost,
                    QueueDroppedEvents = queueDroppedEvents,
                    Processes = summaries,
                    History = recent,
                    LastHour = lastHour,
                    LastDay = lastDay,
                    AllDisksBadge = new DiskActivityBadge(allDisksRates.ReadBytesPerSec, allDisksRates.WriteBytesPerSec),
                    DiskBadges = TakeBadges(_diskTraffic, elapsedSeconds),
                    VolumeBadges = TakeBadges(_volumeTraffic, elapsedSeconds)
                };
            }
        }
        finally
        {
            Interlocked.Decrement(ref _snapshotWaiting);
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            _processes.Clear();
            _history.Clear();
            _allDisksTraffic.Clear();
            _diskTraffic.Clear();
            _volumeTraffic.Clear();
            _recentFileOwners.Clear();
            _lastSnapshotUtc = null;
            _lastSnapshotTimestamp = null;
            _sessionCumulativeReadBytes = 0;
            _sessionCumulativeWriteBytes = 0;
            _totalCapturedEvents = 0;
        }
    }

    private double ComputeElapsedSecondsLocked(DateTimeOffset nowUtc)
    {
        var (wallElapsed, rawElapsed) = MeasureIntervalsLocked(nowUtc);

        // 墙钟发生回跳（NTP 校时）或长时间断档（休眠唤醒）时，先封存 1h/24h 未满历史槽位，防止时间倒流冻结曲线或混算唤醒前后流量
        bool wallBackward = wallElapsed < 0;
        bool longGap = wallElapsed > MaxNormalIntervalSeconds || rawElapsed > MaxNormalIntervalSeconds;
        if (wallBackward || longGap)
        {
            _history.NotifyDiscontinuity();
        }

        if (longGap)
        {
            ClearCompletedWindowsLocked();
            return DefaultIntervalSeconds;
        }

        // 防御 NTP 校时回跳或重复时间戳：回退为标准 1 秒步长，避免被夹紧到 0.1 秒导致 10 倍虚假峰值
        if (!double.IsFinite(rawElapsed) || rawElapsed <= 0)
        {
            return DefaultIntervalSeconds;
        }

        return Math.Max(MinElapsedSeconds, rawElapsed);
    }

    private (double WallElapsed, double RawElapsed) MeasureIntervalsLocked(DateTimeOffset nowUtc)
    {
        double wallElapsed = _lastSnapshotUtc.HasValue
            ? (nowUtc - _lastSnapshotUtc.Value).TotalSeconds
            : double.NaN;

        double rawElapsed = _monotonicClock is not null && _lastSnapshotTimestamp.HasValue
            ? _monotonicClock.GetElapsedTime(_lastSnapshotTimestamp.Value).TotalSeconds
            : wallElapsed;

        _lastSnapshotUtc = nowUtc;
        _lastSnapshotTimestamp = _monotonicClock?.GetTimestamp();
        return (wallElapsed, rawElapsed);
    }

    private IEnumerable<RateWindow> EnumerateAllWindowsLocked() =>
        _processes.Values.Select(static process => process.Window)
            .Append(_allDisksTraffic)
            .Concat(_diskTraffic.Values)
            .Concat(_volumeTraffic.Values);

    private void ClearCompletedWindowsLocked()
    {
        foreach (var window in EnumerateAllWindowsLocked())
        {
            window.ClearCompleted();
        }
    }

    private void AddTrafficLocked<TKey>(Dictionary<TKey, RateWindow> traffic, TKey key, IoOperation operation, long bytes)
        where TKey : notnull
    {
        if (!traffic.TryGetValue(key, out var window))
        {
            traffic[key] = window = new RateWindow(_smoothingWindowSlots);
        }

        window.Pending.AddTransfer(operation, bytes);
    }

    private static Dictionary<TKey, DiskActivityBadge> TakeBadges<TKey>(Dictionary<TKey, RateWindow> traffic, double elapsedSeconds)
        where TKey : notnull
    {
        var badges = new Dictionary<TKey, DiskActivityBadge>(traffic.Count, traffic.Comparer);
        foreach (var (key, window) in traffic)
        {
            var rates = window.Advance(elapsedSeconds);
            badges[key] = new DiskActivityBadge(rates.ReadBytesPerSec, rates.WriteBytesPerSec);
        }

        return badges;
    }

    private static int CompareByActivity(ProcessActivitySummary a, ProcessActivitySummary b)
    {
        int result = b.TotalBytesPerSec.CompareTo(a.TotalBytesPerSec);
        result = result != 0 ? result : b.TotalIops.CompareTo(a.TotalIops);
        result = result != 0 ? result : b.LastActiveUtc.CompareTo(a.LastActiveUtc);
        return result != 0 ? result : b.CumulativeTotalBytes.CompareTo(a.CumulativeTotalBytes);
    }

    /// <summary>普通进程的访问记入路径归属表；System (PID 4) 或未知 PID 的缓存刷写则反查，与 ETW 层给出的线索比较后取更可信者。</summary>
    private FileOwnerHint? CorrelateOwnerLocked(in DiskIoEvent ioEvent, string path, ProcessIdentity identity, FileOwnerHint? ownerHint)
    {
        // “<原始扇区>” 之类的占位说明不是真正的文件
        if (string.IsNullOrWhiteSpace(path) || path.Contains('<'))
        {
            return ownerHint;
        }

        if (identity.ProcessId is 4 or < 0)
        {
            var pathHint = _recentFileOwners.Find(path, ioEvent.Operation, ioEvent.TimestampUtc);
            return FileOwnerHint.Choose(ioEvent.Operation, ownerHint, pathHint);
        }

        if (identity.ProcessId > 4)
        {
            _recentFileOwners.Record(path, identity, ioEvent.Operation, ioEvent.TimestampUtc);
        }

        return ownerHint;
    }

    private ProcessActivityTracker GetTrackerLocked(ProcessIdentity identity)
    {
        var key = identity.Key;
        if (_processes.TryGetValue(key, out var process))
        {
            process.UpgradeIdentity(identity);
            return process;
        }

        if (!TryAdoptUnresolvedServiceRowLocked(key, identity, out process))
        {
            EvictStaleProcessIfNeededLocked();
            _processes[key] = process = new ProcessActivityTracker(identity, _smoothingWindowSlots);
        }

        return process;
    }

    /// <summary>优先淘汰已空闲且最久未活跃的进程，防止长时间运行内存无限增长。</summary>
    private void EvictStaleProcessIfNeededLocked()
    {
        if (_processes.Count >= _maxTrackedProcesses)
        {
            _processes.Remove(_processes.MinBy(static p => (p.Value.Window.HasTraffic, p.Value.LastActiveUtc)).Key);
        }
    }

    /// <summary>
    /// 刚启动的服务在服务目录刷新前会先被记为普通应用；一旦识别出服务名，就把原有行并入服务行，避免同一进程分裂成两行。
    /// 共享宿主除外：其未识别线程本就需要单独成行。
    /// </summary>
    private bool TryAdoptUnresolvedServiceRowLocked(
        ProcessKey serviceKey,
        ProcessIdentity identity,
        [NotNullWhen(true)] out ProcessActivityTracker? process)
    {
        process = null;
        if (string.IsNullOrEmpty(serviceKey.ServiceKey) || identity.IsSharedServiceHost || identity.ProcessStartTimeTicks == 0)
        {
            return false;
        }

        var unresolvedKey = new ProcessKey(identity.ProcessId, null, identity.ProcessStartTimeTicks);
        if (!_processes.TryGetValue(unresolvedKey, out var unresolved) ||
            unresolved.Identity.Category == ProcessCategory.WindowsService)
        {
            return false;
        }

        _processes.Remove(unresolvedKey);
        unresolved.Identity = identity;
        _processes[serviceKey] = process = unresolved;
        return true;
    }
}
