using DiskWatcher.Core.Models;

namespace DiskWatcher.Core.Aggregation;

/// <summary>
/// 线程安全的有界环形历史活动日志缓冲区，支持按关键字、主体类型和 I/O 方向筛选。
/// </summary>
public sealed class ActivityLogBuffer
{
    private readonly object _sync = new();
    private readonly ActivityLogEntry[] _ring;
    private int _head;
    private int _count;
    private long _nextSequence;

    public int Capacity => _ring.Length;

    public ActivityLogBuffer(int capacity = 10_000)
    {
        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "日志缓冲区容量必须大于 0。");
        }

        _ring = new ActivityLogEntry[capacity];
    }

    public int Count
    {
        get
        {
            lock (_sync)
            {
                return _count;
            }
        }
    }

    public void Add(ActivityLogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        lock (_sync)
        {
            entry.Sequence = ++_nextSequence;
            int writeIndex = (_head + _count) % _ring.Length;
            _ring[writeIndex] = entry;

            if (_count == _ring.Length)
            {
                _head = (_head + 1) % _ring.Length;
            }
            else
            {
                _count++;
            }
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            Array.Clear(_ring, 0, _ring.Length);
            _head = 0;
            _count = 0;
        }
    }

    /// <summary>
    /// 按时间倒序（最新在前）返回满足筛选条件的活动日志。
    /// </summary>
    public IReadOnlyList<ActivityLogEntry> QueryLatest(
        int maxCount = 500,
        string? searchText = null,
        ProcessCategory? categoryFilter = null,
        IoOperation? operationFilter = null)
    {
        if (maxCount <= 0)
        {
            return [];
        }

        var normalizedSearch = string.IsNullOrWhiteSpace(searchText) ? null : searchText.Trim();
        var results = new List<ActivityLogEntry>(Math.Min(maxCount, 512));

        lock (_sync)
        {
            for (int i = _count - 1; i >= 0 && results.Count < maxCount; i--)
            {
                int index = (_head + i) % _ring.Length;
                var entry = _ring[index];

                if (categoryFilter.HasValue && entry.Category != categoryFilter.Value)
                {
                    continue;
                }

                if (operationFilter.HasValue && entry.Operation != operationFilter.Value)
                {
                    continue;
                }

                if (normalizedSearch is not null && !MatchesSearch(entry, normalizedSearch))
                {
                    continue;
                }

                results.Add(entry);
            }
        }

        return results;
    }

    /// <summary>
    /// 按时间正序导出所有已缓存日志（供 CSV 导出使用）。
    /// </summary>
    public IReadOnlyList<ActivityLogEntry> GetAllChronological()
    {
        lock (_sync)
        {
            var result = new ActivityLogEntry[_count];
            for (int i = 0; i < _count; i++)
            {
                result[i] = _ring[(_head + i) % _ring.Length];
            }

            return result;
        }
    }

    private static bool MatchesSearch(ActivityLogEntry entry, string search)
    {
        return entry.DisplayName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
               entry.ProcessName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
               entry.FilePath.Contains(search, StringComparison.OrdinalIgnoreCase) ||
               entry.DriveOrDisk.Contains(search, StringComparison.OrdinalIgnoreCase) ||
               (entry.ServiceName?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false) ||
               entry.ProcessId.ToString().Contains(search, StringComparison.Ordinal);
    }
}
