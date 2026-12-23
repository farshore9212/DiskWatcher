using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskWatcher.Core.Diagnostics;
using DiskWatcher.Core.Engine;
using DiskWatcher.Core.Export;
using DiskWatcher.Core.Interfaces;
using DiskWatcher.Core.Models;

namespace DiskWatcher.Presentation.ViewModels;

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
    private readonly IUiScheduler _uiScheduler;
    private readonly IUiTimer _refreshTimer;
    private bool _diskRefreshPending;

    public DiskSidebarViewModel Sidebar { get; } = new();
    public ProcessTableViewModel Processes { get; } = new();
    public ActivityLogViewModel ActivityLog { get; }
    public DiagnosticsLogBuffer Diagnostics => _diagnostics;

    // 视图层注入的 UI 交互回调
    public Func<ConfirmationRequest, bool>? ConfirmAction { get; set; }
    public Func<string, string?>? PickSaveCsvPath { get; set; }
    public Action<ProcessRowViewModel>? ShowProcessDetails { get; set; }
    public Action<DiagnosticsLogBuffer, long, long>? ShowDiagnostics { get; set; }

    /// <summary>写入剪贴板；剪贴板被其他程序占用等原因导致失败时返回 false。</summary>
    public Func<string, bool>? CopyToClipboard { get; set; }
    public Action<ThemePreference>? ApplyTheme { get; set; }

    [ObservableProperty]
    private string _currentTargetTitle = "全部硬盘";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SessionCaption))]
    private bool _isMonitoring;

    /// <summary>正在后台启动、停止监控或切换模式；期间禁用相关操作，避免重复触发。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChangeSession))]
    [NotifyPropertyChangedFor(nameof(SessionCaption))]
    [NotifyCanExecuteChangedFor(nameof(ToggleMonitoringCommand))]
    private bool _isSessionChanging;

    /// <summary>会话变更期间显示的进度文字，例如“正在启动监控...”。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SessionCaption))]
    private string _sessionProgress = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SessionCaption))]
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

    /// <summary>最近一次操作的反馈，由视图短暂展示。持续性的问题使用 <see cref="ErrorBannerMessage"/>。</summary>
    [ObservableProperty]
    private Notification? _notification;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SessionCaption))]
    private string? _errorBannerMessage;

    [ObservableProperty]
    private ThemePreference _theme;

    public bool CanChangeSession => !IsSessionChanging;

    /// <summary>标题下方的会话状态说明。</summary>
    public string SessionCaption => this switch
    {
        { IsSessionChanging: true } => SessionProgress,
        { IsMonitoring: true, SelectedIoSource: IoEventSource.LogicalFile } => "正在监控程序发起的读写，包括由内存缓存完成的部分",
        { IsMonitoring: true } => "正在监控真正到达硬盘的读写",
        { ErrorBannerMessage: not null } => "监控未运行",
        _ => "监控已暂停"
    };

    public MainViewModel(
        IDiskTopologyProvider topologyProvider,
        DiskMonitorEngine engine,
        IProcessActionService actionService,
        DiagnosticsLogBuffer diagnostics,
        IUiScheduler uiScheduler)
    {
        _topologyProvider = topologyProvider;
        _engine = engine;
        _actionService = actionService;
        _diagnostics = diagnostics;
        _uiScheduler = uiScheduler;

        ActivityLog = new ActivityLogViewModel(
            _engine.LogBuffer,
            () => Processes.CategoryFilter,
            () => Processes.SearchText,
            notification => Notification = notification,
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

        _refreshTimer = _uiScheduler.CreateTimer(TimeSpan.FromSeconds(1), RefreshUiSnapshot);
    }

    public async Task InitializeAsync()
    {
        await RefreshDisksAsync();
        await StartMonitoringAsync();
    }

    /// <summary>扫描磁盘拓扑。扫描期间再次请求（例如又插入了一块硬盘）不会丢失，会在本轮结束后补扫一次。</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    public async Task RefreshDisksAsync()
    {
        if (Sidebar.IsRefreshing)
        {
            _diskRefreshPending = true;
            return;
        }

        Sidebar.IsRefreshing = true;
        bool isFirstScan = Sidebar.Targets.Count == 0;
        try
        {
            do
            {
                _diskRefreshPending = false;
                var disks = await Task.Run(() => _topologyProvider.GetDisks());
                _engine.UpdateTopology(disks);
                var target = Sidebar.ApplyDisks(disks);
                CurrentTargetTitle = target.DisplayName;
                if (!isFirstScan)
                {
                    Notify($"磁盘列表已更新，共 {disks.Count} 块硬盘");
                }
            }
            while (_diskRefreshPending);
        }
        catch (Exception ex)
        {
            _diagnostics.Error("Topology", $"扫描磁盘失败：{ex.Message}");
            Notify($"扫描磁盘失败：{ex.Message}", NotificationKind.Error);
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
        }
    }

    partial void OnSelectedIoSourceChanged(IoEventSource value) => _ = SwitchIoSourceAsync(value);

    private Task SwitchIoSourceAsync(IoEventSource source) => ChangeSessionAsync("正在切换监控模式...", async () =>
    {
        await _engine.SetIoSourceAsync(source);
        ClearUiCountersOnly();
    });

    partial void OnIgnoreSelfIoChanged(bool value) => _engine.IgnoreSelfIo = value;

    partial void OnThemeChanged(ThemePreference value) => ApplyTheme?.Invoke(value);

    partial void OnSelectedTabIndexChanged(int value)
    {
        if (value == 1)
        {
            ActivityLog.Refresh();
        }
    }

    [RelayCommand(CanExecute = nameof(CanChangeSession))]
    private Task ToggleMonitoringAsync() => IsMonitoring ? StopMonitoringAsync() : StartMonitoringAsync();

    public Task StartMonitoringAsync() => ChangeSessionAsync("正在启动监控...", async () =>
    {
        ErrorBannerMessage = null;
        await _engine.StartAsync();
    });

    private Task StopMonitoringAsync() => ChangeSessionAsync("正在暂停监控...", () => _engine.StopAsync());

    /// <summary>执行一次会话变更：会话操作在后台线程运行，结束后按引擎的实际状态同步界面。</summary>
    private async Task ChangeSessionAsync(string progressMessage, Func<Task> change)
    {
        if (IsSessionChanging)
        {
            return;
        }

        SessionProgress = progressMessage;
        IsSessionChanging = true;
        bool succeeded = false;
        try
        {
            await change();
            succeeded = true;
        }
        catch (Exception ex)
        {
            _diagnostics.Error("Engine", $"变更监控会话失败：{ex}");
            ErrorBannerMessage = $"变更监控会话失败：{ex.Message}";
        }
        finally
        {
            IsSessionChanging = false;
            SyncMonitoringState();
        }

        // 会话变更期间用户又选了另一种模式：补做一次切换，保证界面与引擎一致
        if (succeeded && SelectedIoSource != _engine.ActiveSource)
        {
            await SwitchIoSourceAsync(SelectedIoSource);
        }
    }

    private void SyncMonitoringState()
    {
        IsMonitoring = _engine.IsRunning;
        if (IsMonitoring)
        {
            _refreshTimer.Start();
        }
        else
        {
            _refreshTimer.Stop();
        }
    }

    [RelayCommand]
    private void ClearStatistics()
    {
        _engine.ClearStatistics();
        ClearUiCountersOnly();
        Notify("已清空统计与活动日志", NotificationKind.Success);
    }

    private void Notify(string message, NotificationKind kind = NotificationKind.Info) => Notification = new Notification(message, kind);

    private void Notify(ActionResult result) => Notify(result.Message, result.Success ? NotificationKind.Success : NotificationKind.Error);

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

    public void ApplyPreferences(UiPreferences preferences)
    {
        Theme = preferences.Theme;
        ChartWindowSeconds = preferences.ChartWindowSeconds;
        UseLogScale = preferences.UseLogScale;
        IsChartExpanded = preferences.IsChartExpanded;
        IgnoreSelfIo = preferences.IgnoreSelfIo;
    }

    /// <summary>取当前偏好；窗口位置与列显示状态由视图补充。</summary>
    public UiPreferences CapturePreferences() => new()
    {
        Theme = Theme,
        ChartWindowSeconds = ChartWindowSeconds,
        UseLogScale = UseLogScale,
        IsChartExpanded = IsChartExpanded,
        IgnoreSelfIo = IgnoreSelfIo
    };

    [RelayCommand]
    private void SetTheme(ThemePreference theme) => Theme = theme;

    /// <summary>清除两个列表的全部筛选条件，供“没有匹配结果”时一键恢复。</summary>
    [RelayCommand]
    private void ClearFilters()
    {
        ActivityLog.OperationFilter = LogOperationFilterOption.All;
        Processes.ClearFiltersCommand.Execute(null);
    }

    [RelayCommand]
    private void OpenDiagnostics()
    {
        ShowDiagnostics?.Invoke(_diagnostics, EtwEventsLost, QueueDroppedEvents);
    }

    /// <summary>导出用户当前正在看的那个列表。</summary>
    [RelayCommand]
    private Task ExportCurrentViewAsync() =>
        SelectedTabIndex == 1 ? ActivityLog.ExportCsvCommand.ExecuteAsync(null) : ExportProcessCsvAsync();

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
            Notify($"已导出 {data.Count} 条统计：{filePath}", NotificationKind.Success);
        }
        catch (Exception ex)
        {
            Notify($"导出失败：{ex.Message}", NotificationKind.Error);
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
            Notify("该条目没有可定位的程序路径");
            return;
        }

        ReportOpenResult(_actionService.OpenFileLocation(target.ExecutablePath));
    }

    /// <summary>
    /// 打开指定文件所在文件夹。路径为空说明原条目已从列表中移除，此时绝不能改用其他条目的路径，否则会打开错误的文件夹。
    /// </summary>
    [RelayCommand]
    private void OpenActiveFileFolder(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || filePath.Contains('<'))
        {
            Notify("该条目暂无具体的文件路径");
            return;
        }

        ReportOpenResult(_actionService.OpenFileLocation(filePath));
    }

    /// <summary>资源管理器窗口弹出本身就是反馈，只有失败时才需要提示。</summary>
    private void ReportOpenResult(ActionResult result)
    {
        if (!result.Success)
        {
            Notify(result);
        }
    }

    [RelayCommand]
    private void CopyText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        if (CopyToClipboard?.Invoke(text) == true)
        {
            Notify("已复制到剪贴板", NotificationKind.Success);
        }
        else
        {
            Notify("复制失败：剪贴板正被其他程序占用，请稍后重试", NotificationKind.Error);
        }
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
            Notify(
                target.Identity.IsSharedServiceHost
                    ? $"无法终止 {target.DisplayName}：该进程同时承载多个 Windows 服务（{target.SharedHostServices}），请改用“停止服务”"
                    : $"无法终止受保护的系统关键进程：{target.DisplayName}",
                NotificationKind.Error);
            return;
        }

        string prompt = target.Category == ProcessCategory.WindowsService
            ? $"将强行终止 {target.ProcessName} (PID {target.ProcessId})，它承载着服务“{target.DisplayName}”。\n建议优先使用“停止服务”。"
            : $"将终止 {target.DisplayName} (PID {target.ProcessId})，其中未保存的数据可能会丢失。";

        // 确认框打开期间该行仍会刷新，必须终止用户确认时看到的那个进程
        var identity = target.Identity;
        if (ConfirmAction is not null && !ConfirmAction(new ConfirmationRequest("终止这个进程？", prompt, "终止进程")))
        {
            return;
        }

        Notify(_actionService.TerminateProcess(identity));
    }

    [RelayCommand]
    private Task StopServiceAsync(ProcessRowViewModel? row) => ControlServiceAsync(
        row,
        "停止",
        dependents => $"以下正在运行的服务依赖它，将一并停止：\n{dependents}",
        serviceName => _actionService.StopServiceAsync(serviceName));

    [RelayCommand]
    private Task RestartServiceAsync(ProcessRowViewModel? row) => ControlServiceAsync(
        row,
        "重启",
        dependents => $"以下正在运行的服务依赖它，将先停止、重启完成后再自动恢复：\n{dependents}",
        serviceName => _actionService.RestartServiceAsync(serviceName));

    private async Task ControlServiceAsync(
        ProcessRowViewModel? row,
        string action,
        Func<string, string> describeDependents,
        Func<string, Task<ActionResult>> operation)
    {
        var target = row ?? Processes.SelectedProcess;
        if (target is null || !target.CanControlService || string.IsNullOrWhiteSpace(target.ServiceName))
        {
            Notify("选中的条目不是可独立控制的 Windows 服务");
            return;
        }

        string serviceName = target.ServiceName;
        string prompt = $"将{action}“{target.DisplayName}”。";
        try
        {
            var dependents = await _actionService.GetActiveDependentServicesAsync(serviceName);
            if (dependents.Count > 0)
            {
                string list = string.Join('\n', dependents.Select(d => $"  • {d.DisplayName} ({d.ServiceName})"));
                prompt += $"\n\n{describeDependents(list)}";
            }
        }
        catch (Exception ex)
        {
            _diagnostics.Error("Actions", $"查询服务 {serviceName} 的依赖关系失败：{ex.Message}");
            Notify($"无法确认哪些服务依赖 {serviceName}，已取消{action}：{ex.Message}", NotificationKind.Error);
            return;
        }

        if (ConfirmAction is not null && !ConfirmAction(new ConfirmationRequest($"{action}这个服务？", prompt, $"{action}服务")))
        {
            return;
        }

        Notify($"正在{action}服务 {serviceName}...");
        var result = await operation(serviceName);
        await Task.Run(_engine.RefreshServiceCatalog);
        Notify(result);
    }

    private void OnEngineError(string message)
    {
        _uiScheduler.Post(() =>
        {
            ErrorBannerMessage = message;
            SyncMonitoringState();
        });
    }

    private void OnEngineStoppedUnexpectedly(string reason)
    {
        _uiScheduler.Post(() =>
        {
            ErrorBannerMessage = reason;
            SyncMonitoringState();
        });
    }

    private void RefreshUiSnapshot()
    {
        // 会话切换期间暂不取快照，避免把切换过程中的空档记入历史曲线
        if (IsSessionChanging)
        {
            return;
        }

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

        if (ActivityLog.IsAutoRefresh && !ActivityLog.IsContextMenuOpen && SelectedTabIndex == 1)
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
