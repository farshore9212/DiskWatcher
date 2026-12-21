using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskWatcher.Core.Aggregation;
using DiskWatcher.Core.Export;
using DiskWatcher.Core.Filtering;
using DiskWatcher.Core.Formatting;
using DiskWatcher.Core.Interfaces;
using DiskWatcher.Core.Models;

namespace DiskWatcher.App.ViewModels;

public enum CategoryFilterOption
{
    All = 0,
    Application = 1,
    WindowsService = 2,
    SystemKernel = 3
}

public enum LogOperationFilterOption
{
    All = 0,
    ReadOnly = 1,
    WriteOnly = 2
}

/// <summary>
/// 主界面核心 ViewModel：协调磁盘拓扑、ETW 实时监听、目标匹配、指标聚合、历史日志、CSV 导出及进程/服务运维操作。
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly IDiskTopologyProvider _topologyProvider;
    private readonly IDiskIoMonitor _ioMonitor;
    private readonly IProcessMetadataResolver _metadataResolver;
    private readonly IProcessActionService _actionService;
    private readonly IoMetricsAggregator _aggregator = new(maxHistoryPoints: 300);
    private readonly ActivityLogBuffer _logBuffer = new(capacity: 10_000);
    private readonly DispatcherTimer _refreshTimer;
    private readonly Dictionary<ProcessKey, ProcessRowViewModel> _rowLookup = new();

    private volatile DiskExtentMatcher _matcher = new([]);
    private volatile MonitorTarget _activeTarget = MonitorTarget.All();
    private volatile bool _isPaused;
    private IReadOnlyList<ProcessActivitySummary> _lastAllSummaries = [];

    // 视图层注入的 UI 交互回调（解耦对话框/剪贴板）
    public Func<string, string, bool>? ConfirmAction { get; set; }
    public Func<string, string?>? PickSaveCsvPath { get; set; }
    public Action<ProcessRowViewModel>? ShowProcessDetails { get; set; }
    public Action<string>? CopyToClipboard { get; set; }
    public Action<string>? ApplyThemeMode { get; set; }

    public ObservableCollection<TargetNavItemViewModel> NavigationTargets { get; } = [];
    public ObservableCollection<ProcessRowViewModel> VisibleProcesses { get; } = [];
    public ObservableCollection<ActivityLogEntry> VisibleLogs { get; } = [];

    [ObservableProperty]
    private TargetNavItemViewModel? _selectedNavItem;

    [ObservableProperty]
    private ProcessRowViewModel? _selectedProcess;

    [ObservableProperty]
    private ActivityLogEntry? _selectedLogEntry;

    [ObservableProperty]
    private string _currentTargetTitle = "全部硬盘";

    [ObservableProperty]
    private bool _isMonitoring;

    [ObservableProperty]
    private bool _isLogicalFileMode;

    [ObservableProperty]
    private CategoryFilterOption _categoryFilter = CategoryFilterOption.All;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private bool _showOnlyActiveInWindow;

    [ObservableProperty]
    private int _chartWindowSeconds = 60;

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
    private string _logSearchText = string.Empty;

    [ObservableProperty]
    private LogOperationFilterOption _logOperationFilter = LogOperationFilterOption.All;

    [ObservableProperty]
    private bool _isLogAutoRefresh = true;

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
        IDiskIoMonitor ioMonitor,
        IProcessMetadataResolver metadataResolver,
        IProcessActionService actionService)
    {
        _topologyProvider = topologyProvider;
        _ioMonitor = ioMonitor;
        _metadataResolver = metadataResolver;
        _actionService = actionService;

        _ioMonitor.IoEventReceived += OnIoEventReceived;
        _ioMonitor.ProcessStarted += _metadataResolver.NotifyProcessStarted;
        _ioMonitor.ProcessStopped += _metadataResolver.NotifyProcessStopped;
        _ioMonitor.MonitorError += OnMonitorError;

        _refreshTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _refreshTimer.Tick += (_, _) => RefreshUiSnapshot();
    }

    public void Initialize()
    {
        RefreshDisks();
        StartMonitoring();
    }

    [RelayCommand]
    public void RefreshDisks()
    {
        var previousTarget = SelectedNavItem?.Target;
        var disks = _topologyProvider.GetDisks();
        _matcher = new DiskExtentMatcher(disks);

        NavigationTargets.Clear();

        var allItem = new TargetNavItemViewModel
        {
            Target = MonitorTarget.All(),
            Title = "全部硬盘",
            Subtitle = $"共 {disks.Count} 块物理硬盘",
            BusBadge = "ALL",
            IsVolumeChild = false
        };
        NavigationTargets.Add(allItem);

        foreach (var disk in disks)
        {
            var diskTarget = MonitorTarget.ForPhysicalDisk(disk);
            string diskSubtitle = $"{ByteRateFormatter.FormatBytes(disk.SizeBytes)} · {disk.DriveSummary}";
            NavigationTargets.Add(new TargetNavItemViewModel
            {
                Target = diskTarget,
                Title = disk.DisplayTitle,
                Subtitle = diskSubtitle,
                BusBadge = disk.BusType,
                IsVolumeChild = false
            });

            foreach (var vol in disk.Volumes)
            {
                var volTarget = MonitorTarget.ForVolume(vol);
                string fs = string.IsNullOrWhiteSpace(vol.FileSystem) ? "未知文件系统" : vol.FileSystem;
                string volSub = vol.TotalSizeBytes > 0
                    ? $"{fs} · 可用 {ByteRateFormatter.FormatBytes(vol.FreeSpaceBytes)} / {ByteRateFormatter.FormatBytes(vol.TotalSizeBytes)}"
                    : fs;

                NavigationTargets.Add(new TargetNavItemViewModel
                {
                    Target = volTarget,
                    Title = vol.DisplayTitle,
                    Subtitle = volSub,
                    BusBadge = string.IsNullOrWhiteSpace(vol.DriveLetter) ? "VOL" : vol.DriveLetter,
                    IsVolumeChild = true
                });
            }
        }

        // 尽量保留先前选中的硬盘/盘符；若为首次启动，默认选中第一块物理硬盘或“全部硬盘”
        TargetNavItemViewModel? restore = null;
        if (previousTarget is not null)
        {
            restore = NavigationTargets.FirstOrDefault(n =>
                n.Target.Kind == previousTarget.Kind &&
                n.Target.DiskNumber == previousTarget.DiskNumber &&
                string.Equals(n.Target.DriveLetter, previousTarget.DriveLetter, StringComparison.OrdinalIgnoreCase));
        }

        SelectedNavItem = restore ?? NavigationTargets.FirstOrDefault();
        StatusMessage = $"已发现 {disks.Count} 块物理硬盘（点击左侧任意物理盘或盘符即可单独监控）";
    }

    partial void OnSelectedNavItemChanged(TargetNavItemViewModel? value)
    {
        if (value is null)
        {
            return;
        }

        _activeTarget = value.Target;
        CurrentTargetTitle = value.Target.DisplayName;
        ClearStatistics();
        StatusMessage = $"已切换监控目标：{value.Target.DisplayName}";
    }

    partial void OnIsLogicalFileModeChanged(bool value)
    {
        var desiredSource = value ? IoEventSource.LogicalFile : IoEventSource.PhysicalDisk;
        ClearStatistics();
        if (IsMonitoring)
        {
            _ioMonitor.Start(desiredSource);
            IsMonitoring = _ioMonitor.IsRunning;
        }

        StatusMessage = value
            ? "已切换为：逻辑文件 I/O 模式（包含命中 Windows 文件缓存的读写）"
            : "已切换为：物理磁盘 I/O 模式（真实硬件读写，匹配资源监视器）";
    }

    partial void OnCategoryFilterChanged(CategoryFilterOption value) => RebuildVisibleProcesses();
    partial void OnSearchTextChanged(string value) => RebuildVisibleProcesses();
    partial void OnShowOnlyActiveInWindowChanged(bool value) => RebuildVisibleProcesses();
    partial void OnLogSearchTextChanged(string value) => RefreshVisibleLogs();
    partial void OnLogOperationFilterChanged(LogOperationFilterOption value) => RefreshVisibleLogs();

    [RelayCommand]
    private void ToggleMonitoring()
    {
        if (IsMonitoring && !_isPaused)
        {
            _isPaused = true;
            _refreshTimer.Stop();
            _ioMonitor.Stop();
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
        _isPaused = false;
        var source = IsLogicalFileMode ? IoEventSource.LogicalFile : IoEventSource.PhysicalDisk;
        _ioMonitor.Start(source);
        IsMonitoring = _ioMonitor.IsRunning;

        if (IsMonitoring)
        {
            _refreshTimer.Start();
            StatusMessage = $"正在实时监控：{_activeTarget.DisplayName}";
        }
    }

    [RelayCommand]
    private void ClearStatistics()
    {
        _aggregator.Reset();
        _logBuffer.Clear();
        _rowLookup.Clear();
        _lastAllSummaries = [];
        VisibleProcesses.Clear();
        VisibleLogs.Clear();
        SelectedProcess = null;
        ChartPoints = [];
        TotalReadBytesPerSec = 0;
        TotalWriteBytesPerSec = 0;
        TotalIops = 0;
        SessionCumulativeReadBytes = 0;
        SessionCumulativeWriteBytes = 0;
        ActiveProcessCount = 0;
        TotalObservedProcessCount = 0;
        TotalCapturedEvents = 0;
    }

    [RelayCommand]
    private void SetCategoryFilter(string option)
    {
        if (Enum.TryParse<CategoryFilterOption>(option, ignoreCase: true, out var parsed))
        {
            CategoryFilter = parsed;
        }
    }

    [RelayCommand]
    private void SetChartWindow(string secondsText)
    {
        if (int.TryParse(secondsText, out int seconds) && seconds > 0)
        {
            ChartWindowSeconds = seconds;
        }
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
    private void ExportProcessCsv()
    {
        string defaultName = $"DiskWatcher_Processes_{DateTime.Now:yyyyMMdd_HHmmss}.csv";
        string? filePath = PickSaveCsvPath?.Invoke(defaultName);
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        try
        {
            var data = VisibleProcesses.Select(r => r.LastSummary).ToArray();
            CsvExporter.WriteProcessSummariesToFile(filePath, data);
            StatusMessage = $"已导出 {data.Length} 条进程/服务统计到：{filePath}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"导出 CSV 失败：{ex.Message}";
        }
    }

    [RelayCommand]
    private void ExportActivityLogCsv()
    {
        string defaultName = $"DiskWatcher_ActivityLog_{DateTime.Now:yyyyMMdd_HHmmss}.csv";
        string? filePath = PickSaveCsvPath?.Invoke(defaultName);
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        try
        {
            var logs = _logBuffer.GetAllChronological();
            CsvExporter.WriteActivityLogsToFile(filePath, logs);
            StatusMessage = $"已导出 {logs.Count} 条历史活动日志到：{filePath}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"导出日志 CSV 失败：{ex.Message}";
        }
    }

    [RelayCommand]
    private void OpenDetails(ProcessRowViewModel? row)
    {
        var target = row ?? SelectedProcess;
        if (target is not null)
        {
            ShowProcessDetails?.Invoke(target);
        }
    }

    [RelayCommand]
    private void OpenExecutableFolder(ProcessRowViewModel? row)
    {
        var target = row ?? SelectedProcess;
        if (target is null || string.IsNullOrWhiteSpace(target.ExecutablePath))
        {
            StatusMessage = "该条目没有可定位的程序路径。";
            return;
        }

        var result = _actionService.OpenFileLocation(target.ExecutablePath);
        StatusMessage = result.Message;
    }

    [RelayCommand]
    private void OpenActiveFileFolder(string? filePath)
    {
        string? path = !string.IsNullOrWhiteSpace(filePath)
            ? filePath
            : SelectedProcess?.PrimaryFilePath;

        if (string.IsNullOrWhiteSpace(path) || path.Contains('<'))
        {
            StatusMessage = "当前条目暂无具体的文件路径可打开。";
            return;
        }

        var result = _actionService.OpenFileLocation(path);
        StatusMessage = result.Message;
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
        var target = entry ?? SelectedLogEntry;
        if (target is null)
        {
            return;
        }

        SearchText = target.ServiceName ?? target.ProcessName;
        SelectedTabIndex = 0;
    }

    [RelayCommand]
    private void TerminateProcess(ProcessRowViewModel? row)
    {
        var target = row ?? SelectedProcess;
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

        var result = _actionService.TerminateProcess(target.Identity);
        StatusMessage = result.Message;
    }

    [RelayCommand]
    private async Task StopServiceAsync(ProcessRowViewModel? row)
    {
        var target = row ?? SelectedProcess;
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
        _metadataResolver.RefreshServiceCatalog();
        StatusMessage = result.Message;
    }

    [RelayCommand]
    private async Task RestartServiceAsync(ProcessRowViewModel? row)
    {
        var target = row ?? SelectedProcess;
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
        _metadataResolver.RefreshServiceCatalog();
        StatusMessage = result.Message;
    }

    private void OnIoEventReceived(DiskIoEvent ioEvent)
    {
        if (_isPaused)
        {
            return;
        }

        var match = _matcher.Match(in ioEvent, _activeTarget);

        // 先为左侧全盘导航栏更新轻量实时吞吐徽章（不触发跨进程查询，几乎零开销）
        _aggregator.RecordSidebarTraffic(in match, ioEvent.Operation, ioEvent.TransferSizeBytes);

        if (!match.IsTargetMatch)
        {
            return;
        }

        var identity = _metadataResolver.Resolve(ioEvent.ProcessId, ioEvent.ThreadId);
        _aggregator.RecordMatchedEvent(in ioEvent, in match, identity);

        _logBuffer.Add(new ActivityLogEntry(
            TimestampUtc: ioEvent.TimestampUtc,
            Category: identity.Category,
            DisplayName: identity.DisplayName,
            ProcessName: identity.ProcessName,
            ProcessId: identity.ProcessId,
            ServiceName: identity.ServiceName,
            Operation: ioEvent.Operation,
            Bytes: ioEvent.TransferSizeBytes,
            ElapsedTimeMs: ioEvent.ElapsedTimeMs,
            DriveOrDisk: match.DriveOrDiskLabel,
            FilePath: match.DisplayPath));
    }

    private void OnMonitorError(string message)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            ErrorBannerMessage = message;
            IsMonitoring = _ioMonitor.IsRunning;
            StatusMessage = message;
        });
    }

    private void RefreshUiSnapshot()
    {
        var snapshot = _aggregator.TakeSnapshot(DateTimeOffset.UtcNow);
        _lastAllSummaries = snapshot.Processes;

        TotalReadBytesPerSec = snapshot.TotalReadBytesPerSec;
        TotalWriteBytesPerSec = snapshot.TotalWriteBytesPerSec;
        TotalIops = snapshot.TotalReadIops + snapshot.TotalWriteIops;
        SessionCumulativeReadBytes = snapshot.SessionCumulativeReadBytes;
        SessionCumulativeWriteBytes = snapshot.SessionCumulativeWriteBytes;
        ActiveProcessCount = snapshot.ActiveProcessCount;
        TotalObservedProcessCount = snapshot.TotalObservedProcessCount;
        TotalCapturedEvents = snapshot.TotalCapturedEvents;
        ChartPoints = snapshot.History;

        UpdateSidebarBadges(snapshot);
        RebuildVisibleProcesses();

        if (IsLogAutoRefresh && SelectedTabIndex == 1)
        {
            RefreshVisibleLogs();
        }
    }

    private void UpdateSidebarBadges(MetricsSnapshot snapshot)
    {
        double allRead = 0;
        double allWrite = 0;
        foreach (var badge in snapshot.DiskBadges.Values)
        {
            allRead += badge.ReadBytesPerSec;
            allWrite += badge.WriteBytesPerSec;
        }

        foreach (var nav in NavigationTargets)
        {
            switch (nav.Target.Kind)
            {
                case MonitorTargetKind.AllDisks:
                    nav.UpdateTraffic(allRead, allWrite);
                    break;
                case MonitorTargetKind.PhysicalDisk when nav.Target.DiskNumber.HasValue:
                    if (snapshot.DiskBadges.TryGetValue(nav.Target.DiskNumber.Value, out var dBadge))
                        nav.UpdateTraffic(dBadge.ReadBytesPerSec, dBadge.WriteBytesPerSec);
                    else
                        nav.UpdateTraffic(0, 0);
                    break;
                case MonitorTargetKind.Volume when !string.IsNullOrWhiteSpace(nav.Target.DriveLetter):
                    if (snapshot.VolumeBadges.TryGetValue(nav.Target.DriveLetter, out var vBadge))
                        nav.UpdateTraffic(vBadge.ReadBytesPerSec, vBadge.WriteBytesPerSec);
                    else
                        nav.UpdateTraffic(0, 0);
                    break;
                default:
                    nav.UpdateTraffic(0, 0);
                    break;
            }
        }
    }

    private void RebuildVisibleProcesses()
    {
        string search = SearchText.Trim();
        var filtered = new List<ProcessActivitySummary>(_lastAllSummaries.Count);

        foreach (var summary in _lastAllSummaries)
        {
            if (ShowOnlyActiveInWindow && !summary.IsActiveInCurrentWindow)
            {
                continue;
            }

            if (CategoryFilter != CategoryFilterOption.All)
            {
                var expected = CategoryFilter switch
                {
                    CategoryFilterOption.Application => ProcessCategory.Application,
                    CategoryFilterOption.WindowsService => ProcessCategory.WindowsService,
                    CategoryFilterOption.SystemKernel => ProcessCategory.SystemKernel,
                    _ => ProcessCategory.Application
                };

                if (summary.Identity.Category != expected)
                {
                    continue;
                }
            }

            if (search.Length > 0 && !MatchesProcessSearch(summary, search))
            {
                continue;
            }

            filtered.Add(summary);
        }

        // 原地增量同步 ObservableCollection，保证选中项与滚动条不跳动
        var desiredKeys = new HashSet<ProcessKey>(filtered.Count);
        foreach (var s in filtered)
        {
            desiredKeys.Add(s.Key);
        }

        for (int i = VisibleProcesses.Count - 1; i >= 0; i--)
        {
            if (!desiredKeys.Contains(VisibleProcesses[i].Key))
            {
                VisibleProcesses.RemoveAt(i);
            }
        }

        for (int targetIndex = 0; targetIndex < filtered.Count; targetIndex++)
        {
            var summary = filtered[targetIndex];
            if (!_rowLookup.TryGetValue(summary.Key, out var rowVm))
            {
                rowVm = new ProcessRowViewModel(summary);
                _rowLookup[summary.Key] = rowVm;
            }
            else
            {
                rowVm.Apply(summary);
            }

            int currentIndex = VisibleProcesses.IndexOf(rowVm);
            if (currentIndex < 0)
            {
                VisibleProcesses.Insert(targetIndex, rowVm);
            }
            else if (currentIndex != targetIndex)
            {
                VisibleProcesses.Move(currentIndex, targetIndex);
            }
        }
    }

    partial void OnSelectedTabIndexChanged(int value)
    {
        if (value == 1)
        {
            RefreshVisibleLogs();
        }
    }

    [RelayCommand]
    private void RefreshVisibleLogs()
    {
        ProcessCategory? catFilter = CategoryFilter switch
        {
            CategoryFilterOption.Application => ProcessCategory.Application,
            CategoryFilterOption.WindowsService => ProcessCategory.WindowsService,
            CategoryFilterOption.SystemKernel => ProcessCategory.SystemKernel,
            _ => null
        };

        IoOperation? opFilter = LogOperationFilter switch
        {
            LogOperationFilterOption.ReadOnly => IoOperation.Read,
            LogOperationFilterOption.WriteOnly => IoOperation.Write,
            _ => null
        };

        var latest = _logBuffer.QueryLatest(
            maxCount: 500,
            searchText: string.IsNullOrWhiteSpace(LogSearchText) ? SearchText : LogSearchText,
            categoryFilter: catFilter,
            operationFilter: opFilter);

        VisibleLogs.Clear();
        for (int i = 0; i < latest.Count; i++)
        {
            VisibleLogs.Add(latest[i]);
        }
    }

    private static bool MatchesProcessSearch(ProcessActivitySummary summary, string search)
    {
        var id = summary.Identity;
        if (id.DisplayName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
            id.ProcessName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
            id.ProcessId.ToString().Contains(search, StringComparison.Ordinal) ||
            (id.ServiceName?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false) ||
            (id.ServiceDisplayName?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false) ||
            (id.ExecutablePath?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false) ||
            (id.CommandLine?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false) ||
            summary.PrimaryFilePath.Contains(search, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        for (int i = 0; i < summary.ActiveFiles.Count; i++)
        {
            if (summary.ActiveFiles[i].FilePath.Contains(search, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public void Dispose()
    {
        _refreshTimer.Stop();
        _ioMonitor.IoEventReceived -= OnIoEventReceived;
        _ioMonitor.ProcessStarted -= _metadataResolver.NotifyProcessStarted;
        _ioMonitor.ProcessStopped -= _metadataResolver.NotifyProcessStopped;
        _ioMonitor.MonitorError -= OnMonitorError;
        _ioMonitor.Dispose();
    }
}
