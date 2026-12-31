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

    [Fact]
    public void OpenDetailsRow_KeepsUpdatingWhenFilteredOut_AndStaysBoundAcrossClear()
    {
        _table.ApplySnapshot([CreateApp(1, rate: 500) with { CumulativeReadBytes = 9000 }, CreateApp(2, rate: 10)]);
        var row = _table.VisibleProcesses.Single(r => r.ProcessId == 1);
        _table.NotifyDetailsOpened(row);

        // 筛选掉 app1 后，详情弹窗持有的行仍应继续收到最新快照（而非定格在 500 B/s）
        _table.SearchText = "app2";
        Assert.DoesNotContain(row, _table.VisibleProcesses);

        _table.ApplySnapshot([CreateApp(1, rate: 1200) with { CumulativeReadBytes = 12_000 }, CreateApp(2, rate: 10)]);
        Assert.Equal(1200, row.ReadBytesPerSec);
        Assert.Equal(12_000, row.CumulativeReadBytes);

        // 清空统计后，详情弹窗瞬时速率与累计统计均应归零，且后续重新出现时仍复用同一实例
        _table.Clear();
        Assert.Equal(0, row.ReadBytesPerSec);
        Assert.Equal(0, row.CumulativeReadBytes);

        _table.SearchText = string.Empty;
        _table.ApplySnapshot([CreateApp(1, rate: 640) with { CumulativeReadBytes = 640 }]);
        Assert.Same(row, Assert.Single(_table.VisibleProcesses));
        Assert.Equal(640, row.ReadBytesPerSec);

        _table.NotifyDetailsClosed(row);
        Assert.False(row.IsDetailsOpen);
    }

    [Fact]
    public void ContextMenuOpen_PinsSelectedRowUnderActiveOnlyFilter()
    {
        _table.ShowOnlyActiveInWindow = true;
        _table.ApplySnapshot([CreateApp(1, rate: 100), CreateApp(2, rate: 200)]);
        var row1 = _table.VisibleProcesses.Single(r => r.ProcessId == 1);
        _table.SelectedProcess = row1;

        // 右键菜单打开期间 app1 变为 0 B/s，仍应保留在可见列表中直至菜单关闭
        _table.IsContextMenuOpen = true;
        _table.ApplySnapshot([CreateApp(1, rate: 0), CreateApp(2, rate: 200)]);
        Assert.Contains(row1, _table.VisibleProcesses);

        _table.IsContextMenuOpen = false;
        Assert.DoesNotContain(row1, _table.VisibleProcesses);
    }

    [Fact]
    public void DiskSidebar_DisplaysSleepingStatus_AvoidsFakeZeroFreeSpace_AndClearsSleepingOnTraffic()
    {
        var sidebar = new DiskSidebarViewModel();
        var sleepingVol = new VolumeInfo
        {
            DriveLetter = "E:",
            NtDevicePath = @"\Device\HarddiskVolume5",
            TotalSizeBytes = 4_000_000_000_000,
            FreeSpaceBytes = 0,
            IsSpaceKnown = false
        };
        var sleepingHdd = new DiskInfo
        {
            DiskNumber = 0,
            Model = "WD Red 4TB",
            BusType = "SATA",
            SizeBytes = 4_000_000_000_000,
            IsSleeping = true,
            Volumes = [sleepingVol]
        };
        var virtualGroup = new DiskInfo
        {
            DiskNumber = -1,
            Model = "虚拟卷 / RAMDisk",
            BusType = "Virtual",
            SizeBytes = 1024 * 1024 * 512
        };

        sidebar.ApplyDisks([sleepingHdd, virtualGroup]);

        Assert.Equal("共 1 块", sidebar.Targets[0].Subtitle);
        Assert.StartsWith("休眠中", sidebar.Targets[1].Subtitle, StringComparison.Ordinal);
        // 休眠卷不应展示误导性的“可用 0 B”，应回退展示总容量并在悬停说明中标注休眠
        Assert.StartsWith("共 ", sidebar.Targets[2].Subtitle, StringComparison.Ordinal);
        Assert.DoesNotContain("可用 0 B", sidebar.Targets[2].Subtitle);
        Assert.Contains("休眠中", sidebar.Targets[2].Description);
        Assert.True(sidebar.Targets[3].IsVirtual);
        Assert.Contains("虚拟磁盘", sidebar.Targets[3].Subtitle);

        // 捕获到该盘真实流量后，自动清除“休眠中”状态，且全部硬盘徽标直接采用 AllDisksBadge（避免跨盘卷翻倍）
        var snapshot = new MetricsSnapshot
        {
            TimestampUtc = DateTimeOffset.UtcNow,
            AllDisksBadge = new DiskActivityBadge(4096, 0),
            DiskBadges = new Dictionary<int, DiskActivityBadge>
            {
                [0] = new DiskActivityBadge(4096, 0)
            },
            VolumeBadges = new Dictionary<string, DiskActivityBadge>(StringComparer.OrdinalIgnoreCase)
            {
                ["E:"] = new DiskActivityBadge(4096, 0)
            }
        };
        sidebar.UpdateBadges(snapshot);

        Assert.DoesNotContain("休眠中", sidebar.Targets[1].Subtitle);
        Assert.DoesNotContain("休眠中", sidebar.Targets[2].Subtitle);
        Assert.Equal("4.00 KB/s", sidebar.Targets[0].LiveRateLabel);
    }
}
