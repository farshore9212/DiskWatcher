using System.ComponentModel;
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
/// 管理磁盘拓扑刷新，把每秒一次的快照分发给总览、硬盘列表、应用与服务、活动日志各子 ViewModel。
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly IDiskTopologyProvider _topologyProvider;
    private readonly DiskMonitorEngine _engine;
    private readonly DiagnosticsLogBuffer _diagnostics;
    private readonly IUiTimer _refreshTimer;
    private readonly Action _onProcessFiltersChanged;
    private bool _diskRefreshPending;
    private bool _isInBackground;
    private volatile bool _disposed;

    /// <summary>窗口隐藏期间最近一次未显示到列表的快照，窗口重新出现时立即补上。</summary>
    private MetricsSnapshot? _skippedSnapshot;

    public MonitoringSessionViewModel Session { get; }
    public DiskSidebarViewModel Sidebar { get; } = new();
    public ProcessTableViewModel Processes { get; } = new();
    public ActivityLogViewModel ActivityLog { get; }
    public TrafficOverviewViewModel Overview { get; } = new();
    public ProcessActionsViewModel Actions { get; }
    public DiagnosticsLogBuffer Diagnostics => _diagnostics;

    // 视图层注入的 UI 交互回调
    public Func<string, string?>? PickSaveCsvPath { get; set; }
    public Action<DiagnosticsLogBuffer, Func<(long EtwLost, long QueueDropped)>>? ShowDiagnostics { get; set; }
    public Action? ShowAbout { get; set; }
    public Action<ThemePreference>? ApplyTheme { get; set; }

    [ObservableProperty]
    private string _currentTargetTitle = "全部硬盘";

    [ObservableProperty]
    private bool _ignoreSelfIo = true;

    /// <summary>关闭窗口时不退出，而是留在通知区域继续监控。</summary>
    [ObservableProperty]
    private bool _keepRunningInBackground;

    [ObservableProperty]
    private bool _isTopmost;

    [ObservableProperty]
    private int _selectedTabIndex;

    /// <summary>最近一次操作的反馈，由视图短暂展示。持续性的问题见 <see cref="MonitoringSessionViewModel.ErrorMessage"/>。</summary>
    [ObservableProperty]
    private Notification? _notification;

    [ObservableProperty]
    private ThemePreference _theme;

    /// <summary>窗口已隐藏：继续累计统计与历史曲线，但不再逐行刷新看不见的列表。</summary>
    public bool IsInBackground
    {
        get => _isInBackground;
        set
        {
            _isInBackground = value;
            if (!value && !_disposed && _skippedSnapshot is { } snapshot)
            {
                ApplyToLists(snapshot);
            }
        }
    }

    public MainViewModel(
        IDiskTopologyProvider topologyProvider,
        DiskMonitorEngine engine,
        IProcessActionService actionService,
        DiagnosticsLogBuffer diagnostics,
        IUiScheduler uiScheduler,
        TimeProvider? timeProvider = null)
    {
        _topologyProvider = topologyProvider;
        _engine = engine;
        _diagnostics = diagnostics;
        _refreshTimer = uiScheduler.CreateTimer(TimeSpan.FromSeconds(1), RefreshUiSnapshot);

        Session = new MonitoringSessionViewModel(engine, diagnostics, uiScheduler, timeProvider ?? TimeProvider.System, notification => Notification = notification);
        Session.SourceSwitched += ClearUiCountersOnly;
        Session.PropertyChanged += OnSessionPropertyChanged;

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
        _onProcessFiltersChanged = () =>
        {
            if (SelectedTabIndex == 1)
            {
                ActivityLog.Refresh();
            }
        };
        Processes.FiltersChanged += _onProcessFiltersChanged;
    }

    public async Task InitializeAsync()
    {
        await RefreshDisksAsync();
        if (_disposed)
        {
            return;
        }

        await Session.StartAsync();
    }

    /// <summary>扫描磁盘拓扑。扫描期间再次请求（例如又插入了一块硬盘）不会丢失，会在本轮结束后补扫一次。</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    public async Task RefreshDisksAsync()
    {
        if (_disposed)
        {
            return;
        }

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
                if (_disposed)
                {
                    return;
                }

                _engine.UpdateTopology(disks);
                var target = Sidebar.ApplyDisks(disks);
                CurrentTargetTitle = target.DisplayName;
                if (!isFirstScan)
                {
                    int physicalCount = disks.Count(static d => !d.IsVirtualGroup);
                    Notify($"磁盘列表已更新，共 {physicalCount} 块硬盘");
                }

                isFirstScan = false;
            }
            while (_diskRefreshPending && !_disposed);
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                _diagnostics.Error("Topology", $"扫描磁盘失败：{ex.Message}");
                Notify($"扫描磁盘失败：{ex.Message}", NotificationKind.Error);
            }
        }
        finally
        {
            if (!_disposed)
            {
                Sidebar.IsRefreshing = false;
            }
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

    partial void OnIgnoreSelfIoChanged(bool value) => _engine.IgnoreSelfIo = value;

    partial void OnThemeChanged(ThemePreference value) => ApplyTheme?.Invoke(value);

    partial void OnSelectedTabIndexChanged(int value)
    {
        if (value == 1)
        {
            ActivityLog.Refresh();
        }
    }

    private void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MonitoringSessionViewModel.IsMonitoring))
        {
            return;
        }

        if (Session.IsMonitoring)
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
        _skippedSnapshot = null;
    }

    public void ApplyPreferences(UiPreferences preferences)
    {
        Theme = preferences.Theme;
        Overview.ChartWindowSeconds = preferences.ChartWindowSeconds;
        Overview.UseLogScale = preferences.UseLogScale;
        Overview.IsChartExpanded = preferences.IsChartExpanded;
        IgnoreSelfIo = preferences.IgnoreSelfIo;
        KeepRunningInBackground = preferences.KeepRunningInBackground;
    }

    /// <summary>取当前偏好；窗口位置与列显示状态由视图补充。</summary>
    public UiPreferences CapturePreferences() => new()
    {
        Theme = Theme,
        ChartWindowSeconds = Overview.ChartWindowSeconds,
        UseLogScale = Overview.UseLogScale,
        IsChartExpanded = Overview.IsChartExpanded,
        IgnoreSelfIo = IgnoreSelfIo,
        KeepRunningInBackground = KeepRunningInBackground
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
        ShowDiagnostics?.Invoke(_diagnostics, () => (Overview.EtwEventsLost, Overview.QueueDroppedEvents));
    }

    [RelayCommand]
    private void OpenAbout() => ShowAbout?.Invoke();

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

    private void RefreshUiSnapshot()
    {
        // 会话切换期间暂不取快照，避免把切换过程中的空档记入历史曲线
        if (_disposed || Session.IsChanging)
        {
            return;
        }

        var snapshot = _engine.TakeSnapshot(DateTimeOffset.UtcNow);
        Overview.Apply(snapshot);
        if (IsInBackground)
        {
            _skippedSnapshot = snapshot;
        }
        else
        {
            ApplyToLists(snapshot);
        }
    }

    private void ApplyToLists(MetricsSnapshot snapshot)
    {
        _skippedSnapshot = null;
        Sidebar.UpdateBadges(snapshot);
        Processes.ApplySnapshot(snapshot.Processes);
        if (ActivityLog.IsAutoRefresh && !ActivityLog.IsContextMenuOpen && SelectedTabIndex == 1)
        {
            ActivityLog.Refresh();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _refreshTimer.Stop();
        Sidebar.TargetSelected -= OnTargetSelected;
        Session.SourceSwitched -= ClearUiCountersOnly;
        Session.PropertyChanged -= OnSessionPropertyChanged;
        Processes.FiltersChanged -= _onProcessFiltersChanged;
        Session.Dispose();
        _engine.Dispose();
    }
}
