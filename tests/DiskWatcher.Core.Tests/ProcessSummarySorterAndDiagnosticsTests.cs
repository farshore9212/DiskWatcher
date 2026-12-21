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
        buffer.Warning("B", "m2");
        buffer.Error("C", "m3");
        buffer.Info("D", "m4");

        Assert.Equal(3, buffer.Count);
        var latest = buffer.GetLatest();
        Assert.Equal(["m4", "m3", "m2"], latest.Select(x => x.Message).ToArray());
        Assert.Equal(DiagnosticSeverity.Error, latest[1].Severity);
    }
}
