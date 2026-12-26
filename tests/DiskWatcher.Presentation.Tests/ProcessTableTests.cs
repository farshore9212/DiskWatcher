using DiskWatcher.Core.Models;
using DiskWatcher.Presentation.ViewModels;
using Xunit;

namespace DiskWatcher.Presentation.Tests;

public sealed class ProcessTableTests
{
    private readonly ProcessTableViewModel _table = new();

    private static readonly ProcessActivitySummary Service = Create(new ProcessIdentity
    {
        ProcessId = 4321,
        ProcessName = "svchost.exe",
        Category = ProcessCategory.WindowsService,
        ServiceName = "wuauserv",
        ServiceDisplayName = "Windows 更新",
        ExecutablePath = @"C:\Windows\System32\svchost.exe",
        CommandLine = "svchost.exe -k netsvcs"
    }) with
    {
        PrimaryFilePath = @"C:\Windows\WindowsUpdate.log",
        PrimaryFileOwnerHint = "写入方：TiWorker",
        ActiveFiles =
        [
            new FileActivityEntry(@"C:\Windows\WindowsUpdate.log", 1, 1, 1, 1, default),
            new FileActivityEntry(@"D:\cache\DataStore.edb", 1, 1, 1, 1, default, "写入方：esentutl")
        ]
    };

    private static ProcessActivitySummary Create(ProcessIdentity identity, double rate = 0) =>
        new() { Key = identity.Key, Identity = identity, ReadBytesPerSec = rate };

    private static ProcessActivitySummary CreateApp(int id, double rate = 0) => Create(new ProcessIdentity
    {
        ProcessId = id,
        ProcessName = $"app{id}.exe",
        ProcessStartTimeTicks = id,
        Category = ProcessCategory.Application
    }, rate);

    [Theory]
    [InlineData("4321")]
    [InlineData("SVCHOST")]
    [InlineData("wuauserv")]
    [InlineData("更新")]
    [InlineData("system32")]
    [InlineData("netsvcs")]
    [InlineData("windowsupdate.log")]
    [InlineData("TiWorker")]
    [InlineData("datastore")]
    [InlineData("esentutl")]
    [InlineData("  wuauserv  ")]
    public void Search_CoversEverythingShownForAProcess(string text)
    {
        _table.ApplySnapshot([Service, CreateApp(1)]);
        _table.SearchText = text;
        Assert.Equal(4321, Assert.Single(_table.VisibleProcesses).ProcessId);
    }

    [Fact]
    public void CategoryAndActivityFilters_Combine()
    {
        _table.ApplySnapshot([Service, CreateApp(1), CreateApp(2, rate: 10)]);
        Assert.Equal(3, _table.VisibleProcesses.Count);

        _table.CategoryFilter = CategoryFilterOption.Application;
        Assert.Equal([2, 1], _table.VisibleProcesses.Select(row => row.ProcessId));

        _table.ShowOnlyActiveInWindow = true;
        Assert.Equal([2], _table.VisibleProcesses.Select(row => row.ProcessId));

        _table.CategoryFilter = CategoryFilterOption.SystemKernel;
        Assert.True(_table.IsEmpty);
        Assert.True(_table.HasActiveFilter);

        _table.ClearFiltersCommand.Execute(null);
        Assert.Equal(3, _table.VisibleProcesses.Count);
        Assert.False(_table.HasActiveFilter);
    }

    [Fact]
    public void SelectedRow_SurvivesRefresh_AndKeepsItsFilesUpToDate()
    {
        _table.ApplySnapshot([Service, CreateApp(1)]);
        _table.SelectedProcess = _table.VisibleProcesses.Single(row => row.ProcessId == 4321);
        Assert.Equal(2, _table.SelectedProcess.ActiveFiles.Count);
        var selected = _table.SelectedProcess;

        _table.ApplySnapshot([CreateApp(1, rate: 99), Service with { ActiveFiles = [Service.ActiveFiles[1]] }]);
        Assert.Same(selected, _table.VisibleProcesses[1]);
        Assert.Equal(@"D:\cache\DataStore.edb", Assert.Single(selected.ActiveFiles).FilePath);

        _table.ClearSelectionCommand.Execute(null);
        Assert.Null(_table.SelectedProcess);
    }

    [Fact]
    public void RowsOfEvictedProcesses_AreForgotten()
    {
        _table.ApplySnapshot([.. Enumerable.Range(1, 200).Select(id => CreateApp(id))]);
        var first = _table.VisibleProcesses.Single(row => row.ProcessId == 1);

        _table.ApplySnapshot([CreateApp(500)]);
        Assert.Equal(500, Assert.Single(_table.VisibleProcesses).ProcessId);

        _table.ApplySnapshot([CreateApp(1)]);
        Assert.NotSame(first, Assert.Single(_table.VisibleProcesses));
    }

    [Fact]
    public void ExportedSummaries_MatchTheVisibleRows()
    {
        _table.ApplySnapshot([Service, CreateApp(1), CreateApp(2, rate: 10)]);
        _table.CategoryFilter = CategoryFilterOption.Application;
        Assert.Equal([2, 1], _table.GetVisibleSummaries().Select(summary => summary.Identity.ProcessId));

        _table.Clear();
        Assert.Empty(_table.GetVisibleSummaries());
        Assert.True(_table.IsEmpty);
    }
}
