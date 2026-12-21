using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskWatcher.Core.Diagnostics;
using DiskWatcher.Core.Engine;
using DiskWatcher.Core.Export;
using DiskWatcher.Core.Interfaces;
using DiskWatcher.Core.Models;

namespace DiskWatcher.App.ViewModels;

/// <summary>
/// 主界面轻量化协调 ViewModel：
/// 编排 DiskMonitorEngine 与 Sidebar / ProcessTable / ActivityLog 三个子 ViewModel，
/// 并负责异步磁盘拓扑刷新、异步 CSV 导出、置顶窗口、诊断日志查看及进程/服务管理操作。
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly IDiskTopologyProvider _topologyProvider;
    private readonly DiskMonitorEngine _engine;
    private readonly IProcessActionService _actionService;
    private readonly DiagnosticsLogBuffer _diagnostics;
    private readonly Dispatcher _uiDispatcher;
    private readonly DispatcherTimer _refreshTimer;

    public DiskSidebarViewModel Sidebar { get; } = new();
    public ProcessTableViewModel Processes { get; } = new();
    public ActivityLogViewModel ActivityLog { get; }
    public DiagnosticsLogBuffer Diagnostics => _diagnostics;

    // 视图层注入的 UI 交互回调
    public Func<string, string, bool>? ConfirmAction { get; set; }
    public Func<string, string?>? PickSaveCsvPath { get; set; }
    public Action<ProcessRowViewModel>? ShowProcessDetails { get; set; }
    public Action<DiagnosticsLogBuffer, long, long>? ShowDiagnostics { get; set; }
    public Action<string>? CopyToClipboard { get; set; }
    public Action<string>? ApplyThemeMode { get; set; }

    [ObservableProperty]
    private string _currentTargetTitle = "全部硬盘";

    [ObservableProperty]
    private bool _isMonitoring;

    [ObservableProperty]
    private IoEventSource _selectedIoSource = IoEventSource.PhysicalDisk;

    [ObservableProperty]
    private bool _ignoreSelfIo = true;

    [ObservableProperty]
    private bool _isTopmost;

    [ObservableProperty]
    private int _chartWindowSeconds = 60;

    [ObservableProperty]
    private bool _useLogScale;

    [ObservableProperty]
    private IReadOnlyList<ThroughputPoint> _chartPoints = [];

    [ObservableProperty]
    private bool _isChartExpanded = true;

    [ObservableProperty]
    private double _totalReadBytesPerSec;

    [ObservableProperty]
    private double _totalWriteBytesPerSec;

    [ObservableProperty]
    private double _totalIops;

    [ObservableProperty]
    private long _sessionCumulativeReadBytes;

    [ObservableProperty]
    private long _sessionCumulativeWriteBytes;

    [ObservableProperty]
    private int _activeProcessCount;

    [ObservableProperty]
    private int _totalObservedProcessCount;

    [ObservableProperty]
    private long _totalCapturedEvents;

    [ObservableProperty]
    private long _etwEventsLost;

    [ObservableProperty]
    private long _queueDroppedEvents;

    [ObservableProperty]
    private bool _hasDroppedEvents;

    [ObservableProperty]
    private int _selectedTabIndex;

    [ObservableProperty]
    private string _statusMessage = "准备就绪";

    [ObservableProperty]
    private string? _errorBannerMessage;

    [ObservableProperty]
    private string _themeLabel = "主题：跟随系统";

    private int _themeCycleIndex; // 0=System, 1=Light, 2=Dark

    public MainViewModel(
        IDiskTopologyProvider topologyProvider,
        DiskMonitorEngine engine,
        IProcessActionService actionService,
        DiagnosticsLogBuffer diagnostics,
        Dispatcher? uiDispatcher = null)
    {
        _topologyProvider = topologyProvider;
        _engine = engine;
        _actionService = actionService;
        _diagnostics = diagnostics;
        _uiDispatcher = uiDispatcher ?? Dispatcher.CurrentDispatcher;

        ActivityLog = new ActivityLogViewModel(
            _engine.LogBuffer,
            () => Processes.CategoryFilter,
            () => Processes.SearchText,
            msg => StatusMessage = msg,
            defaultName => PickSaveCsvPath?.Invoke(defaultName));

        Sidebar.TargetSelected += OnTargetSelected;
        Processes.FiltersChanged += () =>
        {
            if (SelectedTabIndex == 1)
            {
                ActivityLog.Refresh();
            }
        };

        _engine.MonitorError += OnEngineError;
        _engine.MonitorStoppedUnexpectedly += OnEngineStoppedUnexpectedly;

        _refreshTimer = new DispatcherTimer(DispatcherPriority.Normal, _uiDispatcher)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _refreshTimer.Tick += (_, _) => RefreshUiSnapshot();
    }

    public async Task InitializeAsync()
    {
        await RefreshDisksAsync();
        StartMonitoring();
    }

    [RelayCommand]
    public async Task RefreshDisksAsync()
    {
        if (Sidebar.IsRefreshing)
        {
            return;
        }

        Sidebar.IsRefreshing = true;
        StatusMessage = "正在扫描本机物理硬盘与卷区段...";
        try
        {
            var disks = await Task.Run(() => _topologyProvider.GetDisks());
            _engine.UpdateTopology(disks);
            var target = Sidebar.ApplyDisks(disks);
            CurrentTargetTitle = target.DisplayName;
            StatusMessage = $"已发现 {disks.Count} 块物理硬盘（点击左侧任意物理盘、盘符或挂载卷即可单独监控）";
        }
        catch (Exception ex)
        {
            _diagnostics.Error("Topology", $"扫描磁盘失败：{ex.Message}");
            StatusMessage = $"扫描磁盘失败：{ex.Message}";
        }
        finally
        {
            Sidebar.IsRefreshing = false;
        }
    }

    private void OnTargetSelected(MonitorTarget target)
    {
        bool changed = _engine.SetTarget(target);
        CurrentTargetTitle = target.DisplayName;

        if (changed)
        {
            ClearUiCountersOnly();
            StatusMessage = $"已切换监控目标：{target.DisplayName}";
        }
    }

    partial void OnSelectedIoSourceChanged(IoEventSource value)
    {
        _engine.SetIoSource(value);
        ClearUiCountersOnly();
        IsMonitoring = _engine.IsRunning;

        StatusMessage = value == IoEventSource.LogicalFile
            ? "当前模式：逻辑文件 I/O（含系统文件缓存读写，适合排查命中内存缓存的读取/写入）"
            : "当前模式：物理磁盘 I/O（真实硬件落盘读写，低开销且与系统资源监视器一致）";
    }

    partial void OnIgnoreSelfIoChanged(bool value)
    {
        _engine.IgnoreSelfIo = value;
        StatusMessage = value ? "已开启：忽略 DiskWatcher 自身 I/O" : "已关闭：显示 DiskWatcher 自身 I/O";
    }

    partial void OnSelectedTabIndexChanged(int value)
    {
        if (value == 1)
        {
            ActivityLog.Refresh();
        }
    }

    [RelayCommand]
    private void ToggleMonitoring()
    {
        if (IsMonitoring)
        {
            _refreshTimer.Stop();
            _engine.Stop();
            IsMonitoring = false;
            StatusMessage = "监控已暂停";
        }
        else
        {
            StartMonitoring();
        }
    }

    public void StartMonitoring()
    {
        ErrorBannerMessage = null;
        IsMonitoring = _engine.Start();

        if (IsMonitoring)
        {
            _refreshTimer.Start();
            StatusMessage = $"正在实时监控：{_engine.ActiveTarget.DisplayName}";
        }
    }

    [RelayCommand]
    private void ClearStatistics()
    {
        _engine.ClearStatistics();
        ClearUiCountersOnly();
        StatusMessage = "已清空当前统计与历史日志。";
    }

    private void ClearUiCountersOnly()
    {
        Processes.Clear();
        ActivityLog.Clear();
        ChartPoints = [];
        TotalReadBytesPerSec = 0;
        TotalWriteBytesPerSec = 0;
        TotalIops = 0;
        SessionCumulativeReadBytes = 0;
        SessionCumulativeWriteBytes = 0;
        ActiveProcessCount = 0;
        TotalObservedProcessCount = 0;
        TotalCapturedEvents = 0;
        EtwEventsLost = 0;
        QueueDroppedEvents = 0;
        HasDroppedEvents = false;
    }

    [RelayCommand]
    private void CycleTheme()
    {
        _themeCycleIndex = (_themeCycleIndex + 1) % 3;
        var (modeKey, label) = _themeCycleIndex switch
        {
            1 => ("Light", "主题：浅色"),
            2 => ("Dark", "主题：深色"),
            _ => ("System", "主题：跟随系统")
        };

        ThemeLabel = label;
        ApplyThemeMode?.Invoke(modeKey);
    }

    [RelayCommand]
    private void OpenDiagnostics()
    {
        ShowDiagnostics?.Invoke(_diagnostics, EtwEventsLost, QueueDroppedEvents);
    }

    [RelayCommand]
    private async Task ExportProcessCsvAsync()
    {
        string defaultName = $"DiskWatcher_Processes_{DateTime.Now:yyyyMMdd_HHmmss}.csv";
        string? filePath = PickSaveCsvPath?.Invoke(defaultName);
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        try
        {
            var data = Processes.GetVisibleSummaries();
            await CsvExporter.WriteProcessSummariesToFileAsync(filePath, data);
            StatusMessage = $"已导出 {data.Count} 条进程/服务统计到：{filePath}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"导出 CSV 失败：{ex.Message}";
        }
    }

    [RelayCommand]
    private void OpenDetails(ProcessRowViewModel? row)
    {
        var target = row ?? Processes.SelectedProcess;
        if (target is not null)
        {
            target.SyncActiveFilesInPlace();
            ShowProcessDetails?.Invoke(target);
        }
    }

    [RelayCommand]
    private void OpenExecutableFolder(ProcessRowViewModel? row)
    {
        var target = row ?? Processes.SelectedProcess;
        if (target is null || string.IsNullOrWhiteSpace(target.ExecutablePath))
        {
            StatusMessage = "该条目没有可定位的程序路径。";
            return;
        }

        StatusMessage = _actionService.OpenFileLocation(target.ExecutablePath).Message;
    }

    [RelayCommand]
    private void OpenActiveFileFolder(string? filePath)
    {
        string? path = !string.IsNullOrWhiteSpace(filePath)
            ? filePath
            : Processes.SelectedProcess?.PrimaryFilePath;

        if (string.IsNullOrWhiteSpace(path) || path.Contains('<'))
        {
            StatusMessage = "当前条目暂无具体的文件路径可打开。";
            return;
        }

        StatusMessage = _actionService.OpenFileLocation(path).Message;
    }

    [RelayCommand]
    private void CopyText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        CopyToClipboard?.Invoke(text);
        StatusMessage = "已复制到剪贴板。";
    }

    [RelayCommand]
    private void FilterByLogProcess(ActivityLogEntry? entry)
    {
        var target = entry ?? ActivityLog.SelectedEntry;
        if (target is null)
        {
            return;
        }

        Processes.SearchText = target.ServiceName ?? target.ProcessName;
        SelectedTabIndex = 0;
    }

    [RelayCommand]
    private void TerminateProcess(ProcessRowViewModel? row)
    {
        var target = row ?? Processes.SelectedProcess;
        if (target is null)
        {
            return;
        }

        if (!target.CanTerminateProcess)
        {
            StatusMessage = $"无法终止受保护的系统关键进程：{target.DisplayName}";
            return;
        }

        string prompt = target.Category == ProcessCategory.WindowsService
            ? $"确定要强行终止承载服务 \"{target.DisplayName}\" 的进程 {target.ProcessName} (PID {target.ProcessId}) 吗？\n建议优先使用“停止服务”。"
            : $"确定要终止进程 \"{target.DisplayName}\" (PID {target.ProcessId}) 吗？\n未保存的数据可能会丢失。";

        if (ConfirmAction is not null && !ConfirmAction("确认终止进程", prompt))
        {
            return;
        }

        StatusMessage = _actionService.TerminateProcess(target.Identity).Message;
    }

    [RelayCommand]
    private async Task StopServiceAsync(ProcessRowViewModel? row)
    {
        var target = row ?? Processes.SelectedProcess;
        if (target is null || !target.CanControlService || string.IsNullOrWhiteSpace(target.ServiceName))
        {
            StatusMessage = "当前选中的条目不是可独立控制的单个 Windows 服务。";
            return;
        }

        if (ConfirmAction is not null &&
            !ConfirmAction("确认停止 Windows 服务", $"确定要停止 Windows 服务 \"{target.DisplayName}\" ({target.ServiceName}) 吗？"))
        {
            return;
        }

        StatusMessage = $"正在停止服务 {target.ServiceName}...";
        var result = await _actionService.StopServiceAsync(target.ServiceName);
        _engine.RefreshServiceCatalog();
        StatusMessage = result.Message;
    }

    [RelayCommand]
    private async Task RestartServiceAsync(ProcessRowViewModel? row)
    {
        var target = row ?? Processes.SelectedProcess;
        if (target is null || !target.CanControlService || string.IsNullOrWhiteSpace(target.ServiceName))
        {
            StatusMessage = "当前选中的条目不是可独立控制的单个 Windows 服务。";
            return;
        }

        if (ConfirmAction is not null &&
            !ConfirmAction("确认重启 Windows 服务", $"确定要重启 Windows 服务 \"{target.DisplayName}\" ({target.ServiceName}) 吗？"))
        {
            return;
        }

        StatusMessage = $"正在重启服务 {target.ServiceName}...";
        var result = await _actionService.RestartServiceAsync(target.ServiceName);
        _engine.RefreshServiceCatalog();
        StatusMessage = result.Message;
    }

    private void OnEngineError(string message)
    {
        _uiDispatcher.BeginInvoke(() =>
        {
            ErrorBannerMessage = message;
            IsMonitoring = _engine.IsRunning;
            if (!IsMonitoring)
            {
                _refreshTimer.Stop();
            }
            StatusMessage = message;
        });
    }

    private void OnEngineStoppedUnexpectedly(string reason)
    {
        _uiDispatcher.BeginInvoke(() =>
        {
            _refreshTimer.Stop();
            IsMonitoring = false;
            ErrorBannerMessage = reason;
            StatusMessage = reason;
        });
    }

    private void RefreshUiSnapshot()
    {
        var snapshot = _engine.TakeSnapshot(DateTimeOffset.UtcNow);

        TotalReadBytesPerSec = snapshot.TotalReadBytesPerSec;
        TotalWriteBytesPerSec = snapshot.TotalWriteBytesPerSec;
        TotalIops = snapshot.TotalReadIops + snapshot.TotalWriteIops;
        SessionCumulativeReadBytes = snapshot.SessionCumulativeReadBytes;
        SessionCumulativeWriteBytes = snapshot.SessionCumulativeWriteBytes;
        ActiveProcessCount = snapshot.ActiveProcessCount;
        TotalObservedProcessCount = snapshot.TotalObservedProcessCount;
        TotalCapturedEvents = snapshot.TotalCapturedEvents;
        EtwEventsLost = snapshot.EtwEventsLost;
        QueueDroppedEvents = snapshot.QueueDroppedEvents;
        HasDroppedEvents = snapshot.EtwEventsLost > 0 || snapshot.QueueDroppedEvents > 0;

        if (IsChartExpanded)
        {
            ChartPoints = snapshot.History;
        }

        Sidebar.UpdateBadges(snapshot);
        Processes.ApplySnapshot(snapshot.Processes);

        if (ActivityLog.IsAutoRefresh && SelectedTabIndex == 1)
        {
            ActivityLog.Refresh();
        }
    }

    public void Dispose()
    {
        _refreshTimer.Stop();
        Sidebar.TargetSelected -= OnTargetSelected;
        _engine.MonitorError -= OnEngineError;
        _engine.MonitorStoppedUnexpectedly -= OnEngineStoppedUnexpectedly;
        _engine.Dispose();
    }
}
