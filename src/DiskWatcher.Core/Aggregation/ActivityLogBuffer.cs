using System.Globalization;
using DiskWatcher.Core.Collections;
using DiskWatcher.Core.Models;

namespace DiskWatcher.Core.Aggregation;

/// <summary>
/// 线程安全的有界历史活动日志缓冲区，支持按关键字、主体类型和 I/O 方向筛选。
/// </summary>
public sealed class ActivityLogBuffer(int capacity = 10_000)
{
    private readonly object _sync = new();
    private readonly RingBuffer<ActivityLogEntry> _entries = new(capacity);
    private long _nextSequence;

    public int Capacity => _entries.Capacity;

    public int Count
    {
        get
        {
            lock (_sync)
            {
                return _entries.Count;
            }
        }
    }

    public void Add(ActivityLogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        lock (_sync)
        {
            entry.Sequence = ++_nextSequence;
            _entries.Add(entry);
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _entries.Clear();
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
        string search = searchText?.Trim() ?? string.Empty;
        var results = new List<ActivityLogEntry>();

        lock (_sync)
        {
            for (int i = _entries.Count - 1; i >= 0 && results.Count < maxCount; i--)
            {
                var entry = _entries[i];
                if ((categoryFilter is null || entry.Category == categoryFilter) &&
                    (operationFilter is null || entry.Operation == operationFilter) &&
                    (search.Length == 0 || MatchesSearch(entry, search)))
                {
                    results.Add(entry);
                }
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
            var result = new ActivityLogEntry[_entries.Count];
            for (int i = 0; i < result.Length; i++)
            {
                result[i] = _entries[i];
            }

            return result;
        }
    }

    private static bool MatchesSearch(ActivityLogEntry entry, string search) =>
        entry.DisplayName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
        entry.ProcessName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
        entry.FilePath.Contains(search, StringComparison.OrdinalIgnoreCase) ||
        entry.DriveOrDisk.Contains(search, StringComparison.OrdinalIgnoreCase) ||
        (entry.ServiceName?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false) ||
        (entry.ProcessId >= 0 && entry.ProcessId.ToString(CultureInfo.InvariantCulture).Contains(search, StringComparison.Ordinal));
}
