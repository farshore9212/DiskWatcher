using DiskWatcher.Core.Aggregation;
using DiskWatcher.Core.Diagnostics;
using DiskWatcher.Core.Models;
using Xunit;

namespace DiskWatcher.Core.Tests;

public sealed class ProcessSummarySorterAndDiagnosticsTests
{
    private static ProcessActivitySummary MakeSummary(int pid, string name, double readBps, double writeBps, long cumWrite) => new()
    {
        Key = new ProcessKey(pid, null, pid),
        Identity = new ProcessIdentity
        {
            ProcessId = pid,
            ProcessName = name,
            ProcessStartTimeTicks = pid,
            Category = ProcessCategory.Application
        },
        ReadBytesPerSec = readBps,
        WriteBytesPerSec = writeBps,
        CumulativeWriteBytes = cumWrite,
        LastActiveUtc = DateTimeOffset.UtcNow
    };

    [Fact]
    public void ProcessSummarySorter_SortsDeterministicallyBySelectedColumnAndDirection()
    {
        var items = new List<ProcessActivitySummary>
        {
            MakeSummary(300, "Zeta.exe", readBps: 500, writeBps: 100, cumWrite: 9000),
            MakeSummary(100, "Alpha.exe", readBps: 100, writeBps: 900, cumWrite: 2000),
            MakeSummary(200, "Beta.exe", readBps: 300, writeBps: 200, cumWrite: 5000)
        };

        ProcessSummarySorter.Sort(items, ProcessSortColumn.CumulativeWriteBytes, descending: true);
        Assert.Equal([300, 200, 100], items.Select(x => x.Identity.ProcessId).ToArray());

        ProcessSummarySorter.Sort(items, ProcessSortColumn.DisplayName, descending: false);
        Assert.Equal(["Alpha.exe", "Beta.exe", "Zeta.exe"], items.Select(x => x.Identity.ProcessName).ToArray());

        ProcessSummarySorter.Sort(items, ProcessSortColumn.ProcessId, descending: false);
        Assert.Equal([100, 200, 300], items.Select(x => x.Identity.ProcessId).ToArray());
    }

    [Fact]
    public void DiagnosticsLogBuffer_KeepsBoundedRingNewestFirst()
    {
        var buffer = new DiagnosticsLogBuffer(capacity: 3);
        buffer.Info("A", "m1");
        buffer.Log(DiagnosticSeverity.Warning, "B", "m2");
        buffer.Error("C", "m3");
        buffer.Info("D", "m4");

        Assert.Equal(3, buffer.Count);
        var latest = buffer.GetLatest();
        Assert.Equal(["m4", "m3", "m2"], latest.Select(x => x.Message).ToArray());
        Assert.Equal(DiagnosticSeverity.Error, latest[1].Severity);
    }

    /// <summary>列表列头传来的 SortMemberPath 必须都能识别，否则点击该列会悄悄按总速率排序。</summary>
    [Theory]
    [InlineData("TotalBytesPerSec")]
    [InlineData("ReadBytesPerSec")]
    [InlineData("WriteBytesPerSec")]
    [InlineData("TotalIops")]
    [InlineData("CumulativeReadBytes")]
    [InlineData("CumulativeWriteBytes")]
    [InlineData("CumulativeTotalBytes")]
    [InlineData("AverageLatencyMs")]
    [InlineData("ProcessId")]
    [InlineData("DisplayName")]
    [InlineData("Category")]
    public void EverySortableColumn_OrdersBySameNamedValue(string columnName)
    {
        // 只有被测的那一列值较大，其余列都相反，排序用错列就会失败
        var expectedFirst = CreateRow(1, columnName, larger: true);
        var expectedLast = CreateRow(2, columnName, larger: false);
        var column = ProcessSummarySorter.ParseColumnName(columnName);
        Assert.Equal(columnName, column.ToString());

        var items = new List<ProcessActivitySummary> { expectedLast, expectedFirst };
        ProcessSummarySorter.Sort(items, column, descending: true);
        Assert.Same(expectedFirst, items[0]);

        ProcessSummarySorter.Sort(items, column, descending: false);
        Assert.Same(expectedLast, items[0]);
    }

    private static ProcessActivitySummary CreateRow(int id, string column, bool larger)
    {
        long Value(string name, long low = 1, long high = 1000) => (name == column) == larger ? high : low;
        int pid = (int)Value("ProcessId", 100 + id, 5000 + id);
        return new ProcessActivitySummary
        {
            Key = new ProcessKey(pid),
            Identity = new ProcessIdentity
            {
                ProcessId = pid,
                ProcessName = Value("DisplayName") > 1 ? "z.exe" : "a.exe",
                Category = Value("Category") > 1 ? ProcessCategory.SystemKernel : ProcessCategory.Application
            },
            ReadBytesPerSec = column == "TotalBytesPerSec" ? (larger ? 900 : 1) : Value("ReadBytesPerSec"),
            WriteBytesPerSec = column == "TotalBytesPerSec" ? (larger ? 900 : 1) : Value("WriteBytesPerSec"),
            ReadIops = Value("TotalIops"),
            CumulativeReadBytes = column == "CumulativeTotalBytes" ? (larger ? 900 : 1) : Value("CumulativeReadBytes"),
            CumulativeWriteBytes = column == "CumulativeTotalBytes" ? (larger ? 900 : 1) : Value("CumulativeWriteBytes"),
            AverageLatencyMs = Value("AverageLatencyMs")
        };
    }

    [Fact]
    public void EqualRows_KeepStableOrder()
    {
        var now = DateTimeOffset.UtcNow;
        ProcessActivitySummary Row(int pid, double rate, int secondsAgo) =>
            MakeSummary(pid, "same.exe", rate, 0, 0) with { LastActiveUtc = now.AddSeconds(-secondsAgo) };

        var items = new List<ProcessActivitySummary> { Row(4, 1, 9), Row(3, 1, 0), Row(2, 1, 0), Row(1, 5, 9) };
        ProcessSummarySorter.Sort(items, ProcessSortColumn.DisplayName, descending: false);

        Assert.Equal([1, 2, 3, 4], items.Select(x => x.Identity.ProcessId));
    }

    [Fact]
    public void DiagnosticsLogBuffer_IgnoresBlankMessages_AndCanBeCleared()
    {
        var buffer = new DiagnosticsLogBuffer();
        buffer.Info("A", " ");
        Assert.Equal(0, buffer.Count);

        buffer.Info("A", "m1");
        Assert.Empty(buffer.GetLatest(0));
        buffer.Clear();
        Assert.Empty(buffer.GetLatest());
    }
}
