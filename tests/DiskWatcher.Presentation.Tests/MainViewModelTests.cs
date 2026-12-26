using DiskWatcher.Core.Aggregation;
using DiskWatcher.Core.Diagnostics;
using DiskWatcher.Core.Engine;
using DiskWatcher.Core.Interfaces;
using DiskWatcher.Core.Models;
using DiskWatcher.Core.Services;
using DiskWatcher.Presentation.ViewModels;
using DiskWatcher.Tests.Shared;
using Xunit;

namespace DiskWatcher.Presentation.Tests;

public sealed class MainViewModelTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly FakeMonitor _monitor = new();
    private readonly FakeResolver _resolver = new();
    private readonly FakeActions _actions = new();
    private readonly FakeTopology _topology = new();
    private readonly ImmediateScheduler _scheduler = new();
    private readonly DiskMonitorEngine _engine;
    private readonly MainViewModel _viewModel;

    public MainViewModelTests()
    {
        _engine = new DiskMonitorEngine(_monitor, _resolver, new IoMetricsAggregator(smoothingWindowSlots: 1), selfProcessId: 9999);
        _viewModel = new MainViewModel(_topology, _engine, _actions, new DiagnosticsLogBuffer(), _scheduler);
    }

    public void Dispose() => _viewModel.Dispose();

    private async Task ShowProcessAsync(ProcessIdentity identity, string path = @"\Device\HarddiskVolume4\data.bin")
    {
        _resolver.OnResolve = _ => identity;
        _monitor.Emit(SampleData.CreateEvent(identity.ProcessId, path: path));
        Assert.True(await _engine.DrainAsync(Timeout));
        _scheduler.Tick();
        _viewModel.Processes.SelectedProcess = _viewModel.Processes.VisibleProcesses.Single(p => p.ProcessId == identity.ProcessId);
    }

    [Fact]
    public async Task Toggling_RunsInBackground_AndBlocksRepeatedClicks()
    {
        using var release = new ManualResetEventSlim();
        _monitor.OnStarting = release.Wait;

        var toggling = _viewModel.ToggleMonitoringCommand.ExecuteAsync(null);

        Assert.False(toggling.IsCompleted);
        Assert.True(_viewModel.IsSessionChanging);
        Assert.False(_viewModel.ToggleMonitoringCommand.CanExecute(null));

        release.Set();
        await toggling.WaitAsync(Timeout);

        Assert.True(_viewModel.IsMonitoring);
        Assert.True(_scheduler.IsTimerRunning);
        Assert.True(_viewModel.ToggleMonitoringCommand.CanExecute(null));

        await _viewModel.ToggleMonitoringCommand.ExecuteAsync(null);
        Assert.False(_viewModel.IsMonitoring);
        Assert.False(_scheduler.IsTimerRunning);
    }

    [Fact]
    public async Task StartFailure_ShowsBannerAndStaysStopped()
    {
        _monitor.StartError = "未获取到管理员权限";

        await _viewModel.StartMonitoringAsync();

        Assert.False(_viewModel.IsMonitoring);
        Assert.Equal("未获取到管理员权限", _viewModel.ErrorBannerMessage);
        Assert.Equal("监控未运行", _viewModel.SessionCaption);
    }

    [Fact]
    public async Task UnexpectedStop_ShowsBanner_AndCanBeRestarted()
    {
        await _viewModel.StartMonitoringAsync();
        _monitor.SimulateUnexpectedStop("会话被外部中止");

        Assert.False(_viewModel.IsMonitoring);
        Assert.False(_scheduler.IsTimerRunning);
        Assert.Equal("会话被外部中止", _viewModel.ErrorBannerMessage);

        await _viewModel.ToggleMonitoringCommand.ExecuteAsync(null);
        Assert.True(_viewModel.IsMonitoring);
        Assert.Null(_viewModel.ErrorBannerMessage);
    }

    [Fact]
    public async Task ModeSelectedWhileSessionIsChanging_IsAppliedAfterwards()
    {
        using var release = new ManualResetEventSlim();
        _monitor.OnStarting = release.Wait;
        var starting = _viewModel.StartMonitoringAsync();

        _viewModel.SelectedIoSource = IoEventSource.LogicalFile;
        release.Set();
        await starting.WaitAsync(Timeout);

        Assert.Equal(IoEventSource.LogicalFile, _monitor.ActiveSource);
        Assert.True(_viewModel.IsMonitoring);
    }

    [Fact]
    public async Task DiskChangeDuringScan_TriggersAnotherScan()
    {
        using var release = new ManualResetEventSlim();
        _topology.BeforeReturn = release.Wait;

        var first = _viewModel.RefreshDisksAsync();
        await _viewModel.RefreshDisksAsync().WaitAsync(Timeout); // 扫描期间的热插拔通知
        release.Set();
        await first.WaitAsync(Timeout);

        Assert.Equal(2, _topology.ScanCount);
        Assert.False(_viewModel.Sidebar.IsRefreshing);
    }

    [Fact]
    public async Task VolumeWithoutDriveLetter_ShowsLiveTraffic()
    {
        await _viewModel.InitializeAsync();
        _monitor.Emit(SampleData.CreateEvent(100, path: "", offset: 15_000_000));
        Assert.True(await _engine.DrainAsync(Timeout));
        _scheduler.Tick();

        var volumes = _viewModel.Sidebar.Targets.Where(t => t.IsVolumeChild).ToArray();
        Assert.Equal([false, true], volumes.Select(v => v.HasLiveTraffic));
    }

    [Fact]
    public async Task OpenFileFolder_NeverFallsBackToAnotherRow()
    {
        await _viewModel.InitializeAsync();
        await ShowProcessAsync(FakeResolver.CreateIdentity(100));
        Assert.True(_viewModel.Processes.SelectedProcess!.HasPrimaryFilePath);

        _viewModel.Actions.OpenActiveFileFolderCommand.Execute(null);
        Assert.Empty(_actions.OpenedPaths);

        _viewModel.Actions.OpenActiveFileFolderCommand.Execute(@"D:\data.bin");
        Assert.Equal([@"D:\data.bin"], _actions.OpenedPaths);
    }

    [Fact]
    public async Task LogRefresh_IsSuspendedWhileContextMenuIsOpen()
    {
        await _viewModel.InitializeAsync();
        await ShowProcessAsync(FakeResolver.CreateIdentity(100));
        _viewModel.SelectedTabIndex = 1;
        Assert.Single(_viewModel.ActivityLog.VisibleLogs);

        _viewModel.ActivityLog.IsContextMenuOpen = true;
        await ShowProcessAsync(FakeResolver.CreateIdentity(100));
        Assert.Single(_viewModel.ActivityLog.VisibleLogs);

        _viewModel.ActivityLog.IsContextMenuOpen = false;
        _scheduler.Tick();
        Assert.Equal(2, _viewModel.ActivityLog.VisibleLogs.Count);
    }

    [Fact]
    public async Task SharedServiceHost_CannotBeTerminated()
    {
        await _viewModel.InitializeAsync();
        await ShowProcessAsync(new ProcessIdentity
        {
            ProcessId = 900,
            ProcessName = "svchost.exe",
            ProcessStartTimeTicks = 1,
            Category = ProcessCategory.WindowsService,
            ServiceName = "RpcSs",
            SharedHostServices = "RpcEptMapper, RpcSs"
        });
        _viewModel.Actions.ConfirmAction = _ => true;

        Assert.False(_viewModel.Processes.SelectedProcess!.CanTerminateProcess);
        _viewModel.Actions.TerminateProcessCommand.Execute(null);

        Assert.Empty(_actions.Terminated);
        Assert.Contains("RpcEptMapper", _viewModel.Notification?.Message);
    }

    [Fact]
    public async Task OrdinaryProcess_IsTerminatedOnlyAfterConfirmation()
    {
        await _viewModel.InitializeAsync();
        await ShowProcessAsync(FakeResolver.CreateIdentity(100));

        _viewModel.Actions.ConfirmAction = _ => false;
        _viewModel.Actions.TerminateProcessCommand.Execute(null);
        Assert.Empty(_actions.Terminated);

        _viewModel.Actions.ConfirmAction = _ => true;
        _viewModel.Actions.TerminateProcessCommand.Execute(null);
        Assert.Equal(100, Assert.Single(_actions.Terminated).ProcessId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ServiceRestart_WarnsAboutDependents(bool confirmed)
    {
        await _viewModel.InitializeAsync();
        await ShowProcessAsync(FakeResolver.CreateIdentity(300) with { Category = ProcessCategory.WindowsService, ServiceName = "Base" });
        _actions.Dependents = [new DependentService("Leaf", "叶子服务")];
        string? prompt = null;
        _viewModel.Actions.ConfirmAction = request =>
        {
            prompt = request.Message;
            return confirmed;
        };

        await _viewModel.Actions.RestartServiceCommand.ExecuteAsync(null);

        Assert.Contains("叶子服务 (Leaf)", prompt);
        Assert.Equal(confirmed ? ["restart Base"] : [], _actions.ServiceOperations);
    }

    [Fact]
    public async Task ServiceStop_IsCancelledWhenDependentsAreUnknown()
    {
        await _viewModel.InitializeAsync();
        await ShowProcessAsync(FakeResolver.CreateIdentity(300) with { Category = ProcessCategory.WindowsService, ServiceName = "Base" });
        _actions.DependentsError = new InvalidOperationException("拒绝访问");
        _viewModel.Actions.ConfirmAction = _ => true;

        await _viewModel.Actions.StopServiceCommand.ExecuteAsync(null);

        Assert.Empty(_actions.ServiceOperations);
        Assert.Contains("拒绝访问", _viewModel.Notification?.Message);
    }

    [Theory]
    [InlineData(true, "已复制")]
    [InlineData(false, "复制失败")]
    public void CopyText_ReportsWhetherItWorked(bool succeeds, string expected)
    {
        _viewModel.Actions.CopyToClipboard = _ => succeeds;
        _viewModel.Actions.CopyTextCommand.Execute("text");
        Assert.Contains(expected, _viewModel.Notification?.Message);
    }

    private sealed class ImmediateScheduler : IUiScheduler
    {
        private Action _onTick = () => { };
        private readonly ManualTimer _timer = new();

        public bool IsTimerRunning => _timer.IsRunning;

        public void Post(Action action) => action();

        public IUiTimer CreateTimer(TimeSpan interval, Action onTick)
        {
            _onTick = onTick;
            return _timer;
        }

        public void Tick()
        {
            Assert.True(IsTimerRunning);
            _onTick();
        }

        private sealed class ManualTimer : IUiTimer
        {
            public bool IsRunning { get; private set; }
            public void Start() => IsRunning = true;
            public void Stop() => IsRunning = false;
        }
    }

    private sealed class FakeTopology : IDiskTopologyProvider
    {
        private int _scanCount;

        public int ScanCount => _scanCount;
        public Action? BeforeReturn { get; set; }
        public Exception? Error { get; set; }

        public IReadOnlyList<DiskInfo> GetDisks()
        {
            Interlocked.Increment(ref _scanCount);
            BeforeReturn?.Invoke();
            return Error is null ? [SampleData.CreateDisk()] : throw Error;
        }
    }

    private sealed class FakeActions : IProcessActionService
    {
        public List<string> OpenedPaths { get; } = [];
        public List<ProcessIdentity> Terminated { get; } = [];
        public List<string> ServiceOperations { get; } = [];
        public IReadOnlyList<DependentService> Dependents { get; set; } = [];
        public Exception? DependentsError { get; set; }

        public ActionResult OpenResult { get; set; } = new(true, "已打开");

        public ActionResult OpenFileLocation(string path)
        {
            OpenedPaths.Add(path);
            return OpenResult;
        }

        public ActionResult TerminateProcess(ProcessIdentity identity)
        {
            Terminated.Add(identity);
            return new ActionResult(true, "已终止");
        }

        public Task<IReadOnlyList<DependentService>> GetActiveDependentServicesAsync(string serviceName, CancellationToken cancellationToken = default) =>
            DependentsError is null ? Task.FromResult(Dependents) : Task.FromException<IReadOnlyList<DependentService>>(DependentsError);

        public Task<ActionResult> StopServiceAsync(string serviceName, CancellationToken cancellationToken = default) => RecordOperation("stop", serviceName);
        public Task<ActionResult> RestartServiceAsync(string serviceName, CancellationToken cancellationToken = default) => RecordOperation("restart", serviceName);

        private Task<ActionResult> RecordOperation(string operation, string serviceName)
        {
            ServiceOperations.Add($"{operation} {serviceName}");
            return Task.FromResult(new ActionResult(true, "完成"));
        }
    }

    private async Task EmitAsync(int processId, int bytes)
    {
        _monitor.Emit(SampleData.CreateEvent(processId, path: @"\Device\HarddiskVolume4\data.bin", bytes: bytes));
        Assert.True(await _engine.DrainAsync(Timeout));
    }

    [Fact]
    public async Task HeldOrder_KeepsRowsInPlaceUntilReleased_ButHonoursExplicitSorting()
    {
        await _viewModel.InitializeAsync();
        int[] Order() => [.. _viewModel.Processes.VisibleProcesses.Select(p => p.ProcessId)];
        _viewModel.Processes.ApplyColumnSort("CumulativeTotalBytes", descending: true);

        await EmitAsync(100, 8_000);
        await EmitAsync(200, 4_000);
        _scheduler.Tick();
        Assert.Equal([100, 200], Order());

        _viewModel.Processes.IsOrderHeld = true;
        await EmitAsync(200, 64_000);
        await EmitAsync(300, 128_000);
        _scheduler.Tick();
        Assert.Equal([100, 200, 300], Order()); // 数值已变，已有的行不动，新行排在末尾
        Assert.Equal(68_000, _viewModel.Processes.VisibleProcesses[1].CumulativeTotalBytes);

        _viewModel.Processes.ApplyColumnSort("ProcessId", descending: true);
        Assert.Equal([300, 200, 100], Order());

        _viewModel.Processes.ApplyColumnSort("CumulativeTotalBytes", descending: true);
        _viewModel.Processes.IsOrderHeld = false;
        _scheduler.Tick();
        Assert.Equal([300, 200, 100], Order());
    }

    [Fact]
    public async Task ClearingFilters_RestoresBothLists()
    {
        await _viewModel.InitializeAsync();
        await EmitAsync(100, 4_096);
        _scheduler.Tick();
        Assert.False(_viewModel.Processes.HasActiveFilter);

        _viewModel.Processes.SearchText = "不存在的程序";
        _viewModel.Processes.CategoryFilter = CategoryFilterOption.SystemKernel;
        _viewModel.SelectedTabIndex = 1;
        _viewModel.ActivityLog.OperationFilter = LogOperationFilterOption.WriteOnly;
        _viewModel.ActivityLog.RefreshCommand.Execute(null);

        Assert.True(_viewModel.Processes.IsEmpty);
        Assert.True(_viewModel.Processes.HasActiveFilter);
        Assert.True(_viewModel.ActivityLog.IsEmpty);
        Assert.True(_viewModel.ActivityLog.HasActiveFilter);

        _viewModel.ClearFiltersCommand.Execute(null);

        Assert.False(_viewModel.Processes.IsEmpty);
        Assert.False(_viewModel.Processes.HasActiveFilter);
        Assert.False(_viewModel.ActivityLog.IsEmpty);
        Assert.False(_viewModel.ActivityLog.HasActiveFilter);
    }

    [Fact]
    public void Preferences_AreAppliedAndCaptured()
    {
        var applied = new List<ThemePreference>();
        _viewModel.ApplyTheme = applied.Add;

        _viewModel.ApplyPreferences(new UiPreferences { Theme = ThemePreference.Dark, ChartWindowSeconds = 300, UseLogScale = true });
        _viewModel.SetThemeCommand.Execute(ThemePreference.Light);
        var captured = _viewModel.CapturePreferences();

        Assert.Equal(ThemePreference.Light, applied[^1]);
        Assert.Contains(ThemePreference.Dark, applied);
        Assert.Equal(ThemePreference.Light, captured.Theme);
        Assert.Equal(300, captured.ChartWindowSeconds);
        Assert.True(captured.UseLogScale);
    }

    [Fact]
    public async Task Export_FollowsTheVisibleTab()
    {
        await _viewModel.InitializeAsync();
        await EmitAsync(100, 4_096);
        _scheduler.Tick();
        var suggestedNames = new List<string>();
        _viewModel.PickSaveCsvPath = name =>
        {
            suggestedNames.Add(name);
            return null; // 用户取消
        };

        await _viewModel.ExportCurrentViewCommand.ExecuteAsync(null);
        _viewModel.SelectedTabIndex = 1;
        await _viewModel.ExportCurrentViewCommand.ExecuteAsync(null);

        Assert.Equal(2, suggestedNames.Distinct().Count());
        Assert.Null(_viewModel.Notification);
    }

    [Fact]
    public async Task Export_WritesTheVisibleRows_AndReportsTheOutcome()
    {
        await _viewModel.InitializeAsync();
        await EmitAsync(100, 4_096);
        _scheduler.Tick();
        string path = Path.Combine(Path.GetTempPath(), $"diskwatcher_test_{Guid.NewGuid():N}.csv");
        _viewModel.PickSaveCsvPath = _ => path;
        try
        {
            await _viewModel.ExportCurrentViewCommand.ExecuteAsync(null);
            Assert.Equal(NotificationKind.Success, _viewModel.Notification?.Kind);
            Assert.Contains("App100.exe", await File.ReadAllTextAsync(path));

            _viewModel.SelectedTabIndex = 1;
            await _viewModel.ExportCurrentViewCommand.ExecuteAsync(null);
            Assert.Contains(@"D:\data.bin", await File.ReadAllTextAsync(path));
        }
        finally
        {
            File.Delete(path);
        }

        _viewModel.PickSaveCsvPath = _ => Path.Combine(path, "目录不存在", "a.csv");
        await _viewModel.ExportCurrentViewCommand.ExecuteAsync(null);
        Assert.Equal(NotificationKind.Error, _viewModel.Notification?.Kind);
        _viewModel.SelectedTabIndex = 0;
        await _viewModel.ExportCurrentViewCommand.ExecuteAsync(null);
        Assert.Contains("导出失败", _viewModel.Notification?.Message);
    }

    [Fact]
    public async Task DiskScanFailure_IsReported_AndMonitoringStillStarts()
    {
        _topology.Error = new IOException("设备未就绪");
        await _viewModel.InitializeAsync();

        Assert.Contains("设备未就绪", _viewModel.Notification?.Message);
        Assert.False(_viewModel.Sidebar.IsRefreshing);
        Assert.True(_viewModel.IsMonitoring);

        _topology.Error = null;
        await _viewModel.RefreshDisksCommand.ExecuteAsync(null);
        Assert.Equal(4, _viewModel.Sidebar.Targets.Count); // 全部 + 1 块硬盘 + 2 个卷

        await _viewModel.RefreshDisksCommand.ExecuteAsync(null);
        Assert.Contains("磁盘列表已更新", _viewModel.Notification?.Message);
    }

    [Fact]
    public async Task SelectingADisk_RestartsTheStatistics()
    {
        await _viewModel.InitializeAsync();
        await EmitAsync(100, 4_096);
        _scheduler.Tick();
        Assert.Equal(4_096, _viewModel.Overview.SessionCumulativeWriteBytes);
        Assert.Single(_viewModel.Overview.ChartPoints);
        Assert.False(_viewModel.Overview.HasDroppedEvents);

        _viewModel.Sidebar.SelectedItem = _viewModel.Sidebar.Targets[1];

        Assert.Equal(1, _engine.ActiveTarget.DiskNumber);
        Assert.Equal(_engine.ActiveTarget.DisplayName, _viewModel.CurrentTargetTitle);
        Assert.Equal(0, _viewModel.Overview.SessionCumulativeWriteBytes);
        Assert.Empty(_viewModel.Overview.ChartPoints);
        Assert.Empty(_viewModel.Processes.VisibleProcesses);
    }

    [Fact]
    public async Task LostEvents_AreFlagged_AndPassedToDiagnostics()
    {
        await _viewModel.InitializeAsync();
        _monitor.EventsLost = 12;
        _scheduler.Tick();
        Assert.True(_viewModel.Overview.HasDroppedEvents);

        (long EtwLost, long Dropped)? shown = null;
        _viewModel.ShowDiagnostics = (_, etwLost, dropped) => shown = (etwLost, dropped);
        _viewModel.OpenDiagnosticsCommand.Execute(null);
        Assert.Equal((12, 0), shown);

        _viewModel.ClearStatisticsCommand.Execute(null);
        Assert.False(_viewModel.Overview.HasDroppedEvents);
        Assert.Equal(NotificationKind.Success, _viewModel.Notification?.Kind);
    }

    [Fact]
    public async Task CollapsedChart_KeepsItsOldPoints_WhileNumbersStayLive()
    {
        await _viewModel.InitializeAsync();
        _viewModel.Overview.IsChartExpanded = false;
        await EmitAsync(100, 4_096);
        _scheduler.Tick();

        Assert.Empty(_viewModel.Overview.ChartPoints);
        Assert.Equal(4_096, _viewModel.Overview.SessionCumulativeWriteBytes);
    }

    [Fact]
    public async Task Details_AreOpenedForTheSelectedRow()
    {
        var opened = new List<int>();
        _viewModel.Actions.ShowProcessDetails = row => opened.Add(row.ProcessId);
        _viewModel.Actions.OpenDetailsCommand.Execute(null); // 没有选中行
        Assert.Empty(opened);

        await _viewModel.InitializeAsync();
        await ShowProcessAsync(FakeResolver.CreateIdentity(100));
        _viewModel.Actions.OpenDetailsCommand.Execute(null);
        Assert.Equal([100], opened);
    }

    [Fact]
    public async Task ExecutableFolder_IsOpened_AndFailuresAreShown()
    {
        await _viewModel.InitializeAsync();
        await ShowProcessAsync(FakeResolver.CreateIdentity(100));
        _viewModel.Actions.OpenExecutableFolderCommand.Execute(null);
        Assert.Empty(_actions.OpenedPaths);
        Assert.Contains("没有可定位的程序路径", _viewModel.Notification?.Message);

        await ShowProcessAsync(FakeResolver.CreateIdentity(200) with { ExecutablePath = @"C:\app.exe" });
        _actions.OpenResult = new ActionResult(false, "找不到文件");
        _viewModel.Actions.OpenExecutableFolderCommand.Execute(null);
        Assert.Equal([@"C:\app.exe"], _actions.OpenedPaths);
        Assert.Equal("找不到文件", _viewModel.Notification?.Message);
    }

    [Fact]
    public async Task LogEntry_CanFilterTheProcessList()
    {
        await _viewModel.InitializeAsync();
        await EmitAsync(100, 4_096);
        await EmitAsync(200, 4_096);
        _scheduler.Tick();
        _viewModel.SelectedTabIndex = 1;
        _viewModel.FilterByLogProcessCommand.Execute(null);
        Assert.Equal(1, _viewModel.SelectedTabIndex); // 没有选中日志

        _viewModel.ActivityLog.SelectedEntry = _viewModel.ActivityLog.VisibleLogs.Single(log => log.ProcessId == 100);
        _viewModel.FilterByLogProcessCommand.Execute(null);

        Assert.Equal(0, _viewModel.SelectedTabIndex);
        Assert.Equal(100, Assert.Single(_viewModel.Processes.VisibleProcesses).ProcessId);
    }

    [Fact]
    public async Task ServiceControl_IsRefusedForOrdinaryPrograms()
    {
        await _viewModel.InitializeAsync();
        await ShowProcessAsync(FakeResolver.CreateIdentity(100));
        await _viewModel.Actions.StopServiceCommand.ExecuteAsync(null);

        Assert.Empty(_actions.ServiceOperations);
        Assert.Contains("不是可独立控制的 Windows 服务", _viewModel.Notification?.Message);
    }

    [Fact]
    public async Task SessionChangeFailure_ShowsTheReason()
    {
        _monitor.OnStarting = () => throw new InvalidOperationException("驱动异常");
        await _viewModel.StartMonitoringAsync();

        Assert.False(_viewModel.IsMonitoring);
        Assert.Contains("驱动异常", _viewModel.ErrorBannerMessage);
        Assert.False(_viewModel.IsSessionChanging);
    }
}
