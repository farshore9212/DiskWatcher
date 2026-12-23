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
        Assert.Equal("未获取到管理员权限", _viewModel.StatusMessage);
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

        _viewModel.OpenActiveFileFolderCommand.Execute(null);
        Assert.Empty(_actions.OpenedPaths);

        _viewModel.OpenActiveFileFolderCommand.Execute(@"D:\data.bin");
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
        _viewModel.ConfirmAction = (_, _) => true;

        Assert.False(_viewModel.Processes.SelectedProcess!.CanTerminateProcess);
        _viewModel.TerminateProcessCommand.Execute(null);

        Assert.Empty(_actions.Terminated);
        Assert.Contains("RpcEptMapper", _viewModel.StatusMessage);
    }

    [Fact]
    public async Task OrdinaryProcess_IsTerminatedOnlyAfterConfirmation()
    {
        await _viewModel.InitializeAsync();
        await ShowProcessAsync(FakeResolver.CreateIdentity(100));

        _viewModel.ConfirmAction = (_, _) => false;
        _viewModel.TerminateProcessCommand.Execute(null);
        Assert.Empty(_actions.Terminated);

        _viewModel.ConfirmAction = (_, _) => true;
        _viewModel.TerminateProcessCommand.Execute(null);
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
        _viewModel.ConfirmAction = (_, message) =>
        {
            prompt = message;
            return confirmed;
        };

        await _viewModel.RestartServiceCommand.ExecuteAsync(null);

        Assert.Contains("叶子服务 (Leaf)", prompt);
        Assert.Equal(confirmed ? ["restart Base"] : [], _actions.ServiceOperations);
    }

    [Fact]
    public async Task ServiceStop_IsCancelledWhenDependentsAreUnknown()
    {
        await _viewModel.InitializeAsync();
        await ShowProcessAsync(FakeResolver.CreateIdentity(300) with { Category = ProcessCategory.WindowsService, ServiceName = "Base" });
        _actions.DependentsError = new InvalidOperationException("拒绝访问");
        _viewModel.ConfirmAction = (_, _) => true;

        await _viewModel.StopServiceCommand.ExecuteAsync(null);

        Assert.Empty(_actions.ServiceOperations);
        Assert.Contains("拒绝访问", _viewModel.StatusMessage);
    }

    [Theory]
    [InlineData(true, "已复制")]
    [InlineData(false, "复制失败")]
    public void CopyText_ReportsWhetherItWorked(bool succeeds, string expected)
    {
        _viewModel.CopyToClipboard = _ => succeeds;
        _viewModel.CopyTextCommand.Execute("text");
        Assert.Contains(expected, _viewModel.StatusMessage);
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

        public IReadOnlyList<DiskInfo> GetDisks()
        {
            Interlocked.Increment(ref _scanCount);
            BeforeReturn?.Invoke();
            return [SampleData.CreateDisk()];
        }
    }

    private sealed class FakeActions : IProcessActionService
    {
        public List<string> OpenedPaths { get; } = [];
        public List<ProcessIdentity> Terminated { get; } = [];
        public List<string> ServiceOperations { get; } = [];
        public IReadOnlyList<DependentService> Dependents { get; set; } = [];
        public Exception? DependentsError { get; set; }

        public ActionResult OpenFileLocation(string path)
        {
            OpenedPaths.Add(path);
            return new ActionResult(true, "已打开");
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
}
