using DiskWatcher.Core.Filtering;
using DiskWatcher.Core.Models;

namespace DiskWatcher.Core.Aggregation;

/// <summary>
/// 实时高吞吐磁盘 I/O 指标聚合器：
/// - 采用可配置多周期滑动平均窗口（默认 2 秒）平滑 ETW 批处理刷新导致的锯齿抖动；
/// - 按 (PID, ProcessStartTimeTicks, ServiceName) 独立聚合，既拆分共享 svchost 服务，又防 PID 复用串行；
/// - 内置进程与文件条目有界淘汰上限，防止长时运行内存无限增长；
/// - 自动维护近期非 System 进程的文件访问线索，为 System (PID 4) 缓存刷写提供关联写入方提示。
/// </summary>
public sealed class IoMetricsAggregator
{
    private const int MaxFilesPerProcess = 150;
    private const int TopFilesPerSnapshot = 25;
    private const int MaxRecentFileOwners = 4096;

    private readonly record struct WindowBucket(
        double DurationSeconds,
        long ReadBytes,
        long WriteBytes,
        long ReadOps,
        long WriteOps,
        double LatencySumMs,
        long LatencySamples);

    private readonly record struct SidebarBucket(double DurationSeconds, long ReadBytes, long WriteBytes);

    private sealed class FileAccumulator
    {
        public long ReadBytes;
        public long WriteBytes;
        public long ReadOps;
        public long WriteOps;
        public DateTimeOffset LastActiveUtc;
        public string? AttributedOwnerHint;
    }

    private sealed class ProcessAccumulator
    {
        public ProcessIdentity Identity;
        public long PendingReadBytes;
        public long PendingWriteBytes;
        public long PendingReadOps;
        public long PendingWriteOps;
        public double PendingLatencySumMs;
        public long PendingLatencySamples;

        public readonly Queue<WindowBucket> RecentBuckets;

        public long CumulativeReadBytes;
        public long CumulativeWriteBytes;
        public long CumulativeReadOps;
        public long CumulativeWriteOps;
        public DateTimeOffset LastActiveUtc;
        public string LastFilePath = string.Empty;
        public readonly Dictionary<string, FileAccumulator> Files = new(StringComparer.OrdinalIgnoreCase);

        public ProcessAccumulator(ProcessIdentity identity, int windowSlots)
        {
            Identity = identity;
            RecentBuckets = new Queue<WindowBucket>(windowSlots);
        }
    }

    private sealed class SidebarAccumulator
    {
        public long PendingReadBytes;
        public long PendingWriteBytes;
        public readonly Queue<SidebarBucket> RecentBuckets;

        public SidebarAccumulator(int windowSlots)
        {
            RecentBuckets = new Queue<SidebarBucket>(windowSlots);
        }
    }

    private readonly object _sync = new();
    private readonly int _maxHistoryPoints;
    private readonly int _smoothingWindowSlots;
    private readonly int _maxTrackedProcesses;
    private readonly Dictionary<ProcessKey, ProcessAccumulator> _processes = new();
    private readonly Dictionary<int, SidebarAccumulator> _diskCounters = new();
    private readonly Dictionary<string, SidebarAccumulator> _volumeCounters = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string OwnerHint, DateTimeOffset LastSeenUtc)> _recentFileOwners = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<ThroughputPoint> _history;

    private DateTimeOffset? _lastSnapshotUtc;
    private long _sessionCumulativeReadBytes;
    private long _sessionCumulativeWriteBytes;
    private long _totalCapturedEvents;

    public IoMetricsAggregator(
        int maxHistoryPoints = 300,
        int smoothingWindowSlots = 2,
        int maxTrackedProcesses = 1000)
    {
        if (maxHistoryPoints <= 0) throw new ArgumentOutOfRangeException(nameof(maxHistoryPoints));
        if (smoothingWindowSlots <= 0) throw new ArgumentOutOfRangeException(nameof(smoothingWindowSlots));
        if (maxTrackedProcesses <= 0) throw new ArgumentOutOfRangeException(nameof(maxTrackedProcesses));

        _maxHistoryPoints = maxHistoryPoints;
        _smoothingWindowSlots = smoothingWindowSlots;
        _maxTrackedProcesses = maxTrackedProcesses;
        _history = new Queue<ThroughputPoint>(maxHistoryPoints);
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

        lock (_sync)
        {
            if (match.ResolvedDiskNumber >= 0)
            {
                if (!_diskCounters.TryGetValue(match.ResolvedDiskNumber, out var diskCounter))
                {
                    diskCounter = new SidebarAccumulator(_smoothingWindowSlots);
                    _diskCounters[match.ResolvedDiskNumber] = diskCounter;
                }

                if (operation == IoOperation.Read) diskCounter.PendingReadBytes += bytes;
                else diskCounter.PendingWriteBytes += bytes;
            }

            if (!string.IsNullOrWhiteSpace(match.ResolvedDriveLetter))
            {
                if (!_volumeCounters.TryGetValue(match.ResolvedDriveLetter, out var volCounter))
                {
                    volCounter = new SidebarAccumulator(_smoothingWindowSlots);
                    _volumeCounters[match.ResolvedDriveLetter] = volCounter;
                }

                if (operation == IoOperation.Read) volCounter.PendingReadBytes += bytes;
                else volCounter.PendingWriteBytes += bytes;
            }
        }
    }

    /// <summary>
    /// 记录一条命中当前监控目标的 I/O 事件及其归属的进程/服务身份。
    /// </summary>
    public void RecordMatchedEvent(
        in DiskIoEvent ioEvent,
        in DiskMatchResult match,
        ProcessIdentity identity,
        string? explicitOwnerHint = null)
    {
        ArgumentNullException.ThrowIfNull(identity);

        long bytes = Math.Max(0, ioEvent.TransferSizeBytes);
        var key = identity.Key;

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

            // 记录非 System 进程对具体文件的访问，供后续 System (PID 4) 缓存刷写反查归属
            string? resolvedOwnerHint = explicitOwnerHint;
            if (!string.IsNullOrWhiteSpace(match.DisplayPath) && !match.DisplayPath.Contains('<'))
            {
                if (identity.ProcessId > 4)
                {
                    RecordFileOwnerLocked(match.DisplayPath, $"{identity.DisplayName} (PID {identity.ProcessId})", ioEvent.TimestampUtc);
                }
                else if (identity.ProcessId == 4 && string.IsNullOrWhiteSpace(resolvedOwnerHint))
                {
                    if (_recentFileOwners.TryGetValue(match.DisplayPath, out var recentOwner) &&
                        (ioEvent.TimestampUtc - recentOwner.LastSeenUtc) <= TimeSpan.FromMinutes(10))
                    {
                        resolvedOwnerHint = recentOwner.OwnerHint;
                    }
                }
            }

            if (!_processes.TryGetValue(key, out var acc))
            {
                EvictStaleProcessIfNeededLocked();
                acc = new ProcessAccumulator(identity, _smoothingWindowSlots);
                _processes[key] = acc;
            }
            else if (ShouldUpgradeIdentity(acc.Identity, identity))
            {
                acc.Identity = identity;
            }

            if (ioEvent.Operation == IoOperation.Read)
            {
                acc.PendingReadBytes += bytes;
                acc.PendingReadOps++;
                acc.CumulativeReadBytes += bytes;
                acc.CumulativeReadOps++;
            }
            else
            {
                acc.PendingWriteBytes += bytes;
                acc.PendingWriteOps++;
                acc.CumulativeWriteBytes += bytes;
                acc.CumulativeWriteOps++;
            }

            if (ioEvent.ElapsedTimeMs > 0 && !double.IsNaN(ioEvent.ElapsedTimeMs) && !double.IsInfinity(ioEvent.ElapsedTimeMs))
            {
                acc.PendingLatencySumMs += ioEvent.ElapsedTimeMs;
                acc.PendingLatencySamples++;
            }

            if (ioEvent.TimestampUtc >= acc.LastActiveUtc)
            {
                acc.LastActiveUtc = ioEvent.TimestampUtc;
            }

            if (!string.IsNullOrWhiteSpace(match.DisplayPath))
            {
                acc.LastFilePath = match.DisplayPath;
                RecordFileLocked(acc, match.DisplayPath, ioEvent.Operation, bytes, ioEvent.TimestampUtc, resolvedOwnerHint);
            }
        }
    }

    /// <summary>
    /// 结算当前统计周期并推进滑动窗口，输出平滑后的完整快照。
    /// </summary>
    public MetricsSnapshot TakeSnapshot(DateTimeOffset nowUtc, long etwEventsLost = 0, long queueDroppedEvents = 0)
    {
        lock (_sync)
        {
            double elapsedSeconds = _lastSnapshotUtc.HasValue
                ? Math.Max(0.1, (nowUtc - _lastSnapshotUtc.Value).TotalSeconds)
                : 1.0;
            _lastSnapshotUtc = nowUtc;

            double totalReadBps = 0;
            double totalWriteBps = 0;
            double totalReadIops = 0;
            double totalWriteIops = 0;
            int activeProcessCount = 0;

            var summaries = new List<ProcessActivitySummary>(_processes.Count);

            foreach (var (key, acc) in _processes)
            {
                var bucket = new WindowBucket(
                    elapsedSeconds,
                    acc.PendingReadBytes,
                    acc.PendingWriteBytes,
                    acc.PendingReadOps,
                    acc.PendingWriteOps,
                    acc.PendingLatencySumMs,
                    acc.PendingLatencySamples);

                if (acc.RecentBuckets.Count >= _smoothingWindowSlots)
                {
                    acc.RecentBuckets.Dequeue();
                }
                acc.RecentBuckets.Enqueue(bucket);

                acc.PendingReadBytes = 0;
                acc.PendingWriteBytes = 0;
                acc.PendingReadOps = 0;
                acc.PendingWriteOps = 0;
                acc.PendingLatencySumMs = 0;
                acc.PendingLatencySamples = 0;

                double windowDuration = 0;
                long windowReadBytes = 0;
                long windowWriteBytes = 0;
                long windowReadOps = 0;
                long windowWriteOps = 0;
                double windowLatencySum = 0;
                long windowLatencySamples = 0;

                foreach (var b in acc.RecentBuckets)
                {
                    windowDuration += b.DurationSeconds;
                    windowReadBytes += b.ReadBytes;
                    windowWriteBytes += b.WriteBytes;
                    windowReadOps += b.ReadOps;
                    windowWriteOps += b.WriteOps;
                    windowLatencySum += b.LatencySumMs;
                    windowLatencySamples += b.LatencySamples;
                }

                windowDuration = Math.Max(0.1, windowDuration);
                double readBps = windowReadBytes / windowDuration;
                double writeBps = windowWriteBytes / windowDuration;
                double readIops = windowReadOps / windowDuration;
                double writeIops = windowWriteOps / windowDuration;
                double avgLatency = windowLatencySamples > 0
                    ? windowLatencySum / windowLatencySamples
                    : 0;

                if (readBps > 0 || writeBps > 0 || readIops > 0 || writeIops > 0)
                {
                    activeProcessCount++;
                }

                totalReadBps += readBps;
                totalWriteBps += writeBps;
                totalReadIops += readIops;
                totalWriteIops += writeIops;

                var activeFiles = acc.Files
                    .OrderByDescending(kv => kv.Value.LastActiveUtc)
                    .ThenByDescending(kv => kv.Value.ReadBytes + kv.Value.WriteBytes)
                    .Take(TopFilesPerSnapshot)
                    .Select(kv => new FileActivityEntry(
                        kv.Key,
                        kv.Value.ReadBytes,
                        kv.Value.WriteBytes,
                        kv.Value.ReadOps,
                        kv.Value.WriteOps,
                        kv.Value.LastActiveUtc,
                        kv.Value.AttributedOwnerHint))
                    .ToArray();

                summaries.Add(new ProcessActivitySummary
                {
                    Key = key,
                    Identity = acc.Identity,
                    ReadBytesPerSec = readBps,
                    WriteBytesPerSec = writeBps,
                    ReadIops = readIops,
                    WriteIops = writeIops,
                    CumulativeReadBytes = acc.CumulativeReadBytes,
                    CumulativeWriteBytes = acc.CumulativeWriteBytes,
                    CumulativeOperations = acc.CumulativeReadOps + acc.CumulativeWriteOps,
                    AverageLatencyMs = avgLatency,
                    PrimaryFilePath = activeFiles.Length > 0 ? activeFiles[0].FilePath : acc.LastFilePath,
                    PrimaryFileOwnerHint = activeFiles.Length > 0 ? activeFiles[0].AttributedOwnerHint : null,
                    ActiveFiles = activeFiles,
                    LastActiveUtc = acc.LastActiveUtc
                });
            }

            summaries.Sort((a, b) =>
            {
                int cmp = b.TotalBytesPerSec.CompareTo(a.TotalBytesPerSec);
                if (cmp != 0) return cmp;
                cmp = b.TotalIops.CompareTo(a.TotalIops);
                if (cmp != 0) return cmp;
                cmp = b.LastActiveUtc.CompareTo(a.LastActiveUtc);
                if (cmp != 0) return cmp;
                return b.CumulativeTotalBytes.CompareTo(a.CumulativeTotalBytes);
            });

            var point = new ThroughputPoint(nowUtc, totalReadBps, totalWriteBps, totalReadIops, totalWriteIops);
            if (_history.Count >= _maxHistoryPoints)
            {
                _history.Dequeue();
            }
            _history.Enqueue(point);

            var diskBadges = ComputeSidebarBadgesLocked(_diskCounters, elapsedSeconds);
            var volumeBadges = ComputeSidebarBadgesLocked(_volumeCounters, elapsedSeconds, StringComparer.OrdinalIgnoreCase);

            return new MetricsSnapshot
            {
                TimestampUtc = nowUtc,
                TotalReadBytesPerSec = totalReadBps,
                TotalWriteBytesPerSec = totalWriteBps,
                TotalReadIops = totalReadIops,
                TotalWriteIops = totalWriteIops,
                SessionCumulativeReadBytes = _sessionCumulativeReadBytes,
                SessionCumulativeWriteBytes = _sessionCumulativeWriteBytes,
                ActiveProcessCount = activeProcessCount,
                TotalObservedProcessCount = summaries.Count,
                TotalCapturedEvents = _totalCapturedEvents,
                EtwEventsLost = etwEventsLost,
                QueueDroppedEvents = queueDroppedEvents,
                Processes = summaries,
                History = _history.ToArray(),
                DiskBadges = diskBadges,
                VolumeBadges = volumeBadges
            };
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            _processes.Clear();
            _history.Clear();
            _diskCounters.Clear();
            _volumeCounters.Clear();
            _recentFileOwners.Clear();
            _lastSnapshotUtc = null;
            _sessionCumulativeReadBytes = 0;
            _sessionCumulativeWriteBytes = 0;
            _totalCapturedEvents = 0;
        }
    }

    private Dictionary<TKey, DiskActivityBadge> ComputeSidebarBadgesLocked<TKey>(
        Dictionary<TKey, SidebarAccumulator> counters,
        double elapsedSeconds,
        IEqualityComparer<TKey>? comparer = null)
        where TKey : notnull
    {
        var result = comparer is null
            ? new Dictionary<TKey, DiskActivityBadge>(counters.Count)
            : new Dictionary<TKey, DiskActivityBadge>(counters.Count, comparer);

        foreach (var (key, acc) in counters)
        {
            if (acc.RecentBuckets.Count >= _smoothingWindowSlots)
            {
                acc.RecentBuckets.Dequeue();
            }

            acc.RecentBuckets.Enqueue(new SidebarBucket(elapsedSeconds, acc.PendingReadBytes, acc.PendingWriteBytes));
            acc.PendingReadBytes = 0;
            acc.PendingWriteBytes = 0;

            double duration = 0;
            long read = 0;
            long write = 0;
            foreach (var b in acc.RecentBuckets)
            {
                duration += b.DurationSeconds;
                read += b.ReadBytes;
                write += b.WriteBytes;
            }

            duration = Math.Max(0.1, duration);
            result[key] = new DiskActivityBadge(read / duration, write / duration);
        }

        return result;
    }

    private void EvictStaleProcessIfNeededLocked()
    {
        if (_processes.Count < _maxTrackedProcesses)
        {
            return;
        }

        // 优先淘汰已空闲且最久未活跃的进程，防止长时间运行内存无限增长
        ProcessKey? victimKey = null;
        DateTimeOffset oldestTime = DateTimeOffset.MaxValue;
        bool victimIsActive = true;

        foreach (var (key, acc) in _processes)
        {
            bool isActive = acc.PendingReadBytes > 0 || acc.PendingWriteBytes > 0 ||
                            acc.RecentBuckets.Any(b => b.ReadBytes > 0 || b.WriteBytes > 0);

            if (!victimKey.HasValue ||
                (victimIsActive && !isActive) ||
                (victimIsActive == isActive && acc.LastActiveUtc < oldestTime))
            {
                victimKey = key;
                victimIsActive = isActive;
                oldestTime = acc.LastActiveUtc;
            }
        }

        if (victimKey.HasValue)
        {
            _processes.Remove(victimKey.Value);
        }
    }

    private void RecordFileOwnerLocked(string filePath, string ownerHint, DateTimeOffset timestampUtc)
    {
        if (_recentFileOwners.Count >= MaxRecentFileOwners && !_recentFileOwners.ContainsKey(filePath))
        {
            _recentFileOwners.Clear();
        }

        _recentFileOwners[filePath] = (ownerHint, timestampUtc);
    }

    private static void RecordFileLocked(
        ProcessAccumulator acc,
        string filePath,
        IoOperation operation,
        long bytes,
        DateTimeOffset timestampUtc,
        string? ownerHint)
    {
        if (!acc.Files.TryGetValue(filePath, out var fileAcc))
        {
            if (acc.Files.Count >= MaxFilesPerProcess)
            {
                string? oldestKey = null;
                DateTimeOffset oldestTime = DateTimeOffset.MaxValue;
                foreach (var kv in acc.Files)
                {
                    if (kv.Value.LastActiveUtc < oldestTime)
                    {
                        oldestTime = kv.Value.LastActiveUtc;
                        oldestKey = kv.Key;
                    }
                }

                if (oldestKey is not null)
                {
                    acc.Files.Remove(oldestKey);
                }
            }

            fileAcc = new FileAccumulator();
            acc.Files[filePath] = fileAcc;
        }

        if (operation == IoOperation.Read)
        {
            fileAcc.ReadBytes += bytes;
            fileAcc.ReadOps++;
        }
        else
        {
            fileAcc.WriteBytes += bytes;
            fileAcc.WriteOps++;
        }

        if (timestampUtc >= fileAcc.LastActiveUtc)
        {
            fileAcc.LastActiveUtc = timestampUtc;
        }

        if (!string.IsNullOrWhiteSpace(ownerHint))
        {
            fileAcc.AttributedOwnerHint = ownerHint;
        }
    }

    private static bool ShouldUpgradeIdentity(ProcessIdentity existing, ProcessIdentity incoming)
    {
        if (string.IsNullOrWhiteSpace(existing.ExecutablePath) && !string.IsNullOrWhiteSpace(incoming.ExecutablePath))
            return true;
        if (string.IsNullOrWhiteSpace(existing.CommandLine) && !string.IsNullOrWhiteSpace(incoming.CommandLine))
            return true;
        if (string.IsNullOrWhiteSpace(existing.ServiceDisplayName) && !string.IsNullOrWhiteSpace(incoming.ServiceDisplayName))
            return true;
        if (existing.ProcessStartTimeTicks == 0 && incoming.ProcessStartTimeTicks != 0)
            return true;
        return false;
    }
}
