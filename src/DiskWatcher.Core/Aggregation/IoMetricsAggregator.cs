using DiskWatcher.Core.Filtering;
using DiskWatcher.Core.Models;

namespace DiskWatcher.Core.Aggregation;

/// <summary>
/// 实时高吞吐磁盘 I/O 指标聚合器：
/// - 按 (PID, ServiceName) 独立聚合每个应用与 Windows 服务的读写速率、IOPS、累计量、平均延迟及活跃文件排行；
/// - 同步维护全部物理硬盘/卷的轻量实时吞吐徽章（供左侧导航栏快速发现忙碌硬盘）；
/// - 维护 300 秒环形时间序列供实时折线图渲染。
/// </summary>
public sealed class IoMetricsAggregator
{
    private const int MaxFilesPerProcess = 150;
    private const int TopFilesPerSnapshot = 25;

    private sealed class FileAccumulator
    {
        public long ReadBytes;
        public long WriteBytes;
        public long ReadOps;
        public long WriteOps;
        public DateTimeOffset LastActiveUtc;
    }

    private sealed class ProcessAccumulator
    {
        public ProcessIdentity Identity;
        public long IntervalReadBytes;
        public long IntervalWriteBytes;
        public long IntervalReadOps;
        public long IntervalWriteOps;
        public double IntervalLatencySumMs;
        public long IntervalLatencySamples;

        public long CumulativeReadBytes;
        public long CumulativeWriteBytes;
        public long CumulativeReadOps;
        public long CumulativeWriteOps;
        public DateTimeOffset LastActiveUtc;
        public string LastFilePath = string.Empty;
        public readonly Dictionary<string, FileAccumulator> Files = new(StringComparer.OrdinalIgnoreCase);

        public ProcessAccumulator(ProcessIdentity identity)
        {
            Identity = identity;
        }
    }

    private sealed class SimpleCounter
    {
        public long ReadBytes;
        public long WriteBytes;
    }

    private readonly object _sync = new();
    private readonly int _maxHistoryPoints;
    private readonly Dictionary<ProcessKey, ProcessAccumulator> _processes = new();
    private readonly Dictionary<int, SimpleCounter> _diskIntervalCounters = new();
    private readonly Dictionary<string, SimpleCounter> _volumeIntervalCounters = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<ThroughputPoint> _history;

    private DateTimeOffset? _lastSnapshotUtc;
    private long _sessionCumulativeReadBytes;
    private long _sessionCumulativeWriteBytes;
    private long _totalCapturedEvents;

    public IoMetricsAggregator(int maxHistoryPoints = 300)
    {
        if (maxHistoryPoints <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxHistoryPoints));
        }

        _maxHistoryPoints = maxHistoryPoints;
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
                if (!_diskIntervalCounters.TryGetValue(match.ResolvedDiskNumber, out var diskCounter))
                {
                    diskCounter = new SimpleCounter();
                    _diskIntervalCounters[match.ResolvedDiskNumber] = diskCounter;
                }

                if (operation == IoOperation.Read)
                {
                    diskCounter.ReadBytes += bytes;
                }
                else
                {
                    diskCounter.WriteBytes += bytes;
                }
            }

            if (!string.IsNullOrWhiteSpace(match.ResolvedDriveLetter))
            {
                if (!_volumeIntervalCounters.TryGetValue(match.ResolvedDriveLetter, out var volCounter))
                {
                    volCounter = new SimpleCounter();
                    _volumeIntervalCounters[match.ResolvedDriveLetter] = volCounter;
                }

                if (operation == IoOperation.Read)
                {
                    volCounter.ReadBytes += bytes;
                }
                else
                {
                    volCounter.WriteBytes += bytes;
                }
            }
        }
    }

    /// <summary>
    /// 记录一条命中当前监控目标的 I/O 事件及其归属的进程/服务身份。
    /// </summary>
    public void RecordMatchedEvent(
        in DiskIoEvent ioEvent,
        in DiskMatchResult match,
        ProcessIdentity identity)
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

            if (!_processes.TryGetValue(key, out var acc))
            {
                acc = new ProcessAccumulator(identity);
                _processes[key] = acc;
            }
            else if (ShouldUpgradeIdentity(acc.Identity, identity))
            {
                acc.Identity = identity;
            }

            if (ioEvent.Operation == IoOperation.Read)
            {
                acc.IntervalReadBytes += bytes;
                acc.IntervalReadOps++;
                acc.CumulativeReadBytes += bytes;
                acc.CumulativeReadOps++;
            }
            else
            {
                acc.IntervalWriteBytes += bytes;
                acc.IntervalWriteOps++;
                acc.CumulativeWriteBytes += bytes;
                acc.CumulativeWriteOps++;
            }

            if (ioEvent.ElapsedTimeMs > 0 && !double.IsNaN(ioEvent.ElapsedTimeMs) && !double.IsInfinity(ioEvent.ElapsedTimeMs))
            {
                acc.IntervalLatencySumMs += ioEvent.ElapsedTimeMs;
                acc.IntervalLatencySamples++;
            }

            if (ioEvent.TimestampUtc >= acc.LastActiveUtc)
            {
                acc.LastActiveUtc = ioEvent.TimestampUtc;
            }

            if (!string.IsNullOrWhiteSpace(match.DisplayPath))
            {
                acc.LastFilePath = match.DisplayPath;
                RecordFileLocked(acc, match.DisplayPath, ioEvent.Operation, bytes, ioEvent.TimestampUtc);
            }
        }
    }

    /// <summary>
    /// 结算当前统计周期，输出完整快照并将单周期增量清零。
    /// </summary>
    public MetricsSnapshot TakeSnapshot(DateTimeOffset nowUtc)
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
                double readBps = acc.IntervalReadBytes / elapsedSeconds;
                double writeBps = acc.IntervalWriteBytes / elapsedSeconds;
                double readIops = acc.IntervalReadOps / elapsedSeconds;
                double writeIops = acc.IntervalWriteOps / elapsedSeconds;
                double avgLatency = acc.IntervalLatencySamples > 0
                    ? acc.IntervalLatencySumMs / acc.IntervalLatencySamples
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
                        kv.Value.LastActiveUtc))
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
                    ActiveFiles = activeFiles,
                    LastActiveUtc = acc.LastActiveUtc
                });

                // 清零本周期计数
                acc.IntervalReadBytes = 0;
                acc.IntervalWriteBytes = 0;
                acc.IntervalReadOps = 0;
                acc.IntervalWriteOps = 0;
                acc.IntervalLatencySumMs = 0;
                acc.IntervalLatencySamples = 0;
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

            var diskBadges = new Dictionary<int, DiskActivityBadge>(_diskIntervalCounters.Count);
            foreach (var (diskNum, counter) in _diskIntervalCounters)
            {
                diskBadges[diskNum] = new DiskActivityBadge(
                    counter.ReadBytes / elapsedSeconds,
                    counter.WriteBytes / elapsedSeconds);
                counter.ReadBytes = 0;
                counter.WriteBytes = 0;
            }

            var volumeBadges = new Dictionary<string, DiskActivityBadge>(_volumeIntervalCounters.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var (drive, counter) in _volumeIntervalCounters)
            {
                volumeBadges[drive] = new DiskActivityBadge(
                    counter.ReadBytes / elapsedSeconds,
                    counter.WriteBytes / elapsedSeconds);
                counter.ReadBytes = 0;
                counter.WriteBytes = 0;
            }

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
            _diskIntervalCounters.Clear();
            _volumeIntervalCounters.Clear();
            _lastSnapshotUtc = null;
            _sessionCumulativeReadBytes = 0;
            _sessionCumulativeWriteBytes = 0;
            _totalCapturedEvents = 0;
        }
    }

    private static void RecordFileLocked(
        ProcessAccumulator acc,
        string filePath,
        IoOperation operation,
        long bytes,
        DateTimeOffset timestampUtc)
    {
        if (!acc.Files.TryGetValue(filePath, out var fileAcc))
        {
            if (acc.Files.Count >= MaxFilesPerProcess)
            {
                // 淘汰最久未活跃的文件条目，防止全盘扫描时内存无上限增长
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
    }

    private static bool ShouldUpgradeIdentity(ProcessIdentity existing, ProcessIdentity incoming)
    {
        // 如果之前缺失可执行路径、命令行或服务显示名，而新解析拿到了更完整的信息，则更新
        if (string.IsNullOrWhiteSpace(existing.ExecutablePath) && !string.IsNullOrWhiteSpace(incoming.ExecutablePath))
            return true;
        if (string.IsNullOrWhiteSpace(existing.CommandLine) && !string.IsNullOrWhiteSpace(incoming.CommandLine))
            return true;
        if (string.IsNullOrWhiteSpace(existing.ServiceDisplayName) && !string.IsNullOrWhiteSpace(incoming.ServiceDisplayName))
            return true;
        return false;
    }
}
