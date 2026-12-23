using DiskWatcher.Core.Models;

namespace DiskWatcher.Core.Aggregation;

public enum ProcessSortColumn
{
    TotalBytesPerSec = 0,
    ReadBytesPerSec = 1,
    WriteBytesPerSec = 2,
    TotalIops = 3,
    CumulativeReadBytes = 4,
    CumulativeWriteBytes = 5,
    AverageLatencyMs = 6,
    ProcessId = 7,
    DisplayName = 8,
    Category = 9,
    CumulativeTotalBytes = 10
}

/// <summary>
/// 纯 .NET 核心排序器，保证 DataGrid 列头排序与实时 1 秒刷新完全一致、不打架。
/// </summary>
public static class ProcessSummarySorter
{
    public static void Sort(List<ProcessActivitySummary> list, ProcessSortColumn column, bool descending)
    {
        ArgumentNullException.ThrowIfNull(list);

        list.Sort((a, b) =>
        {
            int cmp = column switch
            {
                ProcessSortColumn.ReadBytesPerSec => a.ReadBytesPerSec.CompareTo(b.ReadBytesPerSec),
                ProcessSortColumn.WriteBytesPerSec => a.WriteBytesPerSec.CompareTo(b.WriteBytesPerSec),
                ProcessSortColumn.TotalIops => a.TotalIops.CompareTo(b.TotalIops),
                ProcessSortColumn.CumulativeReadBytes => a.CumulativeReadBytes.CompareTo(b.CumulativeReadBytes),
                ProcessSortColumn.CumulativeWriteBytes => a.CumulativeWriteBytes.CompareTo(b.CumulativeWriteBytes),
                ProcessSortColumn.CumulativeTotalBytes => a.CumulativeTotalBytes.CompareTo(b.CumulativeTotalBytes),
                ProcessSortColumn.AverageLatencyMs => a.AverageLatencyMs.CompareTo(b.AverageLatencyMs),
                ProcessSortColumn.ProcessId => a.Identity.ProcessId.CompareTo(b.Identity.ProcessId),
                ProcessSortColumn.DisplayName => StringComparer.OrdinalIgnoreCase.Compare(a.Identity.DisplayName, b.Identity.DisplayName),
                ProcessSortColumn.Category => a.Identity.Category.CompareTo(b.Identity.Category),
                _ => a.TotalBytesPerSec.CompareTo(b.TotalBytesPerSec)
            };

            if (descending)
            {
                cmp = -cmp;
            }

            if (cmp != 0) return cmp;

            // 稳定次级排序：总速率降序 -> 最近活跃时间降序 -> PID 升序
            cmp = b.TotalBytesPerSec.CompareTo(a.TotalBytesPerSec);
            if (cmp != 0) return cmp;
            cmp = b.LastActiveUtc.CompareTo(a.LastActiveUtc);
            if (cmp != 0) return cmp;
            return a.Identity.ProcessId.CompareTo(b.Identity.ProcessId);
        });
    }

    public static ProcessSortColumn ParseColumnName(string? sortMemberPath) => sortMemberPath switch
    {
        "ReadBytesPerSec" => ProcessSortColumn.ReadBytesPerSec,
        "WriteBytesPerSec" => ProcessSortColumn.WriteBytesPerSec,
        "TotalIops" => ProcessSortColumn.TotalIops,
        "CumulativeReadBytes" => ProcessSortColumn.CumulativeReadBytes,
        "CumulativeWriteBytes" => ProcessSortColumn.CumulativeWriteBytes,
        "CumulativeTotalBytes" => ProcessSortColumn.CumulativeTotalBytes,
        "AverageLatencyMs" => ProcessSortColumn.AverageLatencyMs,
        "ProcessId" => ProcessSortColumn.ProcessId,
        "DisplayName" => ProcessSortColumn.DisplayName,
        "Category" => ProcessSortColumn.Category,
        _ => ProcessSortColumn.TotalBytesPerSec
    };
}
