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
/// 管理监控会话与磁盘拓扑刷新，把每秒一次的快照分发给总览、硬盘列表、应用与服务、活动日志各子 ViewModel。
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly IDiskTopologyProvider _topologyProvider;
    private readonly DiskMonitorEngine _engine;
    private readonly DiagnosticsLogBuffer _diagnostics;
    private readonly IUiScheduler _uiScheduler;
    private readonly IUiTimer _refreshTimer;
    private bool _diskRefreshPending;

    public DiskSidebarViewModel Sidebar { get; } = new();
    public ProcessTableViewModel Processes { get; } = new();
    public ActivityLogViewModel ActivityLog { get; }
    public TrafficOverviewViewModel Overview { get; } = new();
    public ProcessActionsViewModel Actions { get; }
    public DiagnosticsLogBuffer Diagnostics => _diagnostics;

    // 视图层注入的 UI 交互回调
    public Func<string, string?>? PickSaveCsvPath { get; set; }
    public Action<DiagnosticsLogBuffer, long, long>? ShowDiagnostics { get; set; }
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
        _diagnostics = diagnostics;
        _uiScheduler = uiScheduler;

        ActivityLog = new ActivityLogViewModel(
            _engine.LogBuffer,
            () => Processes.CategoryFilter,
            () => Processes.SearchText,
            notification => Notification = notification,
            defaultName => PickSaveCsvPath?.Invoke(defaultName));

        Actions = new ProcessActionsViewModel(
            actionService,
            diagnostics,
            () => Processes.SelectedProcess,
            _engine.RefreshServiceCatalog,
            notification => Notification = notification);

        Sidebar.TargetSelected += OnTargetSelected;
        Processes.FiltersChanged += () =>
        {
            if (SelectedTabIndex == 1)
            {
                ActivityLog.Refresh();
            }
        };

        _engine.MonitorError += OnMonitoringFailed;
        _engine.MonitorStoppedUnexpectedly += OnMonitoringFailed;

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

    private void ClearUiCountersOnly()
    {
        Processes.Clear();
        ActivityLog.Clear();
        Overview.Clear();
    }

    public void ApplyPreferences(UiPreferences preferences)
    {
        Theme = preferences.Theme;
        Overview.ChartWindowSeconds = preferences.ChartWindowSeconds;
        Overview.UseLogScale = preferences.UseLogScale;
        Overview.IsChartExpanded = preferences.IsChartExpanded;
        IgnoreSelfIo = preferences.IgnoreSelfIo;
    }

    /// <summary>取当前偏好；窗口位置与列显示状态由视图补充。</summary>
    public UiPreferences CapturePreferences() => new()
    {
        Theme = Theme,
        ChartWindowSeconds = Overview.ChartWindowSeconds,
        UseLogScale = Overview.UseLogScale,
        IsChartExpanded = Overview.IsChartExpanded,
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
        ShowDiagnostics?.Invoke(_diagnostics, Overview.EtwEventsLost, Overview.QueueDroppedEvents);
    }

    /// <summary>导出用户当前正在看的那个列表。</summary>
    [RelayCommand]
    private Task ExportCurrentViewAsync() =>
        SelectedTabIndex == 1 ? ActivityLog.ExportCsvCommand.ExecuteAsync(null) : ExportProcessCsvAsync();

    private async Task ExportProcessCsvAsync()
    {
        string? filePath = PickSaveCsvPath?.Invoke(CsvExporter.CreateFileName("Processes", DateTime.Now));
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

    /// <summary>启动失败，或会话运行中意外中断。引擎在后台线程上通知。</summary>
    private void OnMonitoringFailed(string reason) => _uiScheduler.Post(() =>
    {
        ErrorBannerMessage = reason;
        SyncMonitoringState();
    });

    private void RefreshUiSnapshot()
    {
        // 会话切换期间暂不取快照，避免把切换过程中的空档记入历史曲线
        if (IsSessionChanging)
        {
            return;
        }

        var snapshot = _engine.TakeSnapshot(DateTimeOffset.UtcNow);
        Overview.Apply(snapshot);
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
        _engine.MonitorError -= OnMonitoringFailed;
        _engine.MonitorStoppedUnexpectedly -= OnMonitoringFailed;
        _engine.Dispose();
    }
}
