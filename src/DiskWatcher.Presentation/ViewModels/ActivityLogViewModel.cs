using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskWatcher.Core.Aggregation;
using DiskWatcher.Core.Export;
using DiskWatcher.Core.Models;

namespace DiskWatcher.Presentation.ViewModels;

/// <summary>
/// 历史活动日志 Tab 子 ViewModel：负责日志过滤、按需刷新与异步 CSV 导出。
/// </summary>
public sealed partial class ActivityLogViewModel : ObservableObject
{
    private readonly ActivityLogBuffer _logBuffer;
    private readonly Func<CategoryFilterOption> _categoryFilterProvider;
    private readonly Func<string> _searchProvider;
    private readonly Action<Notification> _notify;
    private readonly Func<string, string?> _pickSaveCsvPath;

    public ObservableCollection<ActivityLogEntry> VisibleLogs { get; } = [];

    [ObservableProperty]
    private ActivityLogEntry? _selectedEntry;

    [ObservableProperty]
    private bool _isEmpty = true;

    [ObservableProperty]
    private bool _hasActiveFilter;

    [ObservableProperty]
    private LogOperationFilterOption _operationFilter = LogOperationFilterOption.All;

    [ObservableProperty]
    private bool _isAutoRefresh = true;

    /// <summary>右键菜单打开期间由视图置为 true，此时暂停自动刷新，保证菜单命令始终作用于用户点中的那一条。</summary>
    public bool IsContextMenuOpen { get; set; }

    public ActivityLogViewModel(
        ActivityLogBuffer logBuffer,
        Func<CategoryFilterOption> categoryFilterProvider,
        Func<string> searchProvider,
        Action<Notification> notify,
        Func<string, string?> pickSaveCsvPath)
    {
        _logBuffer = logBuffer;
        _categoryFilterProvider = categoryFilterProvider;
        _searchProvider = searchProvider;
        _notify = notify;
        _pickSaveCsvPath = pickSaveCsvPath;
    }

    partial void OnOperationFilterChanged(LogOperationFilterOption value) => Refresh();

    [RelayCommand]
    public void Refresh()
    {
        ProcessCategory? catFilter = _categoryFilterProvider() switch
        {
            CategoryFilterOption.Application => ProcessCategory.Application,
            CategoryFilterOption.WindowsService => ProcessCategory.WindowsService,
            CategoryFilterOption.SystemKernel => ProcessCategory.SystemKernel,
            _ => null
        };

        IoOperation? opFilter = OperationFilter switch
        {
            LogOperationFilterOption.ReadOnly => IoOperation.Read,
            LogOperationFilterOption.WriteOnly => IoOperation.Write,
            _ => null
        };

        string search = _searchProvider();
        HasActiveFilter = catFilter is not null || opFilter is not null || !string.IsNullOrWhiteSpace(search);
        var latest = _logBuffer.QueryLatest(
            maxCount: 500,
            searchText: search,
            categoryFilter: catFilter,
            operationFilter: opFilter);

        SyncVisibleLogs(latest);
        IsEmpty = VisibleLogs.Count == 0;
    }

    /// <summary>
    /// 原地差分更新列表，仍在结果中的条目保持不动，从而保留选中项与滚动位置。两个列表都按序号严格倒序，因此一趟归并即可完成。
    /// </summary>
    private void SyncVisibleLogs(IReadOnlyList<ActivityLogEntry> latest)
    {
        // 筛选条件变化或高 IOPS 下两批日志可能毫无交集，此时整体重建比逐条增删更快
        if (VisibleLogs.Count == 0 || latest.Count == 0 || latest[^1].Sequence > VisibleLogs[0].Sequence)
        {
            VisibleLogs.Clear();
            for (int i = 0; i < latest.Count; i++)
            {
                VisibleLogs.Add(latest[i]);
            }
            return;
        }

        int position = 0;
        for (int i = 0; i < latest.Count; i++)
        {
            var entry = latest[i];
            while (position < VisibleLogs.Count && VisibleLogs[position].Sequence > entry.Sequence)
            {
                VisibleLogs.RemoveAt(position);
            }

            if (position >= VisibleLogs.Count || VisibleLogs[position].Sequence != entry.Sequence)
            {
                VisibleLogs.Insert(position, entry);
            }

            position++;
        }

        while (VisibleLogs.Count > position)
        {
            VisibleLogs.RemoveAt(VisibleLogs.Count - 1);
        }
    }

    [RelayCommand]
    private async Task ExportCsvAsync()
    {
        string defaultName = $"DiskWatcher_ActivityLog_{DateTime.Now:yyyyMMdd_HHmmss}.csv";
        string? filePath = _pickSaveCsvPath(defaultName);
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        try
        {
            var logs = _logBuffer.GetAllChronological();
            await CsvExporter.WriteActivityLogsToFileAsync(filePath, logs);
            _notify(new Notification($"已导出 {logs.Count} 条活动日志：{filePath}", NotificationKind.Success));
        }
        catch (Exception ex)
        {
            _notify(new Notification($"导出失败：{ex.Message}", NotificationKind.Error));
        }
    }

    public void Clear()
    {
        VisibleLogs.Clear();
        IsEmpty = true;
        SelectedEntry = null;
    }
}
