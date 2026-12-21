using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskWatcher.Core.Aggregation;
using DiskWatcher.Core.Export;
using DiskWatcher.Core.Models;

namespace DiskWatcher.App.ViewModels;

/// <summary>
/// 历史活动日志 Tab 子 ViewModel：负责日志过滤、按需刷新与异步 CSV 导出。
/// </summary>
public sealed partial class ActivityLogViewModel : ObservableObject
{
    private readonly ActivityLogBuffer _logBuffer;
    private readonly Func<CategoryFilterOption> _categoryFilterProvider;
    private readonly Func<string> _globalSearchProvider;
    private readonly Action<string> _reportStatus;
    private readonly Func<string, string?> _pickSaveCsvPath;

    public ObservableCollection<ActivityLogEntry> VisibleLogs { get; } = [];

    [ObservableProperty]
    private ActivityLogEntry? _selectedEntry;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private LogOperationFilterOption _operationFilter = LogOperationFilterOption.All;

    [ObservableProperty]
    private bool _isAutoRefresh = true;

    public ActivityLogViewModel(
        ActivityLogBuffer logBuffer,
        Func<CategoryFilterOption> categoryFilterProvider,
        Func<string> globalSearchProvider,
        Action<string> reportStatus,
        Func<string, string?> pickSaveCsvPath)
    {
        _logBuffer = logBuffer;
        _categoryFilterProvider = categoryFilterProvider;
        _globalSearchProvider = globalSearchProvider;
        _reportStatus = reportStatus;
        _pickSaveCsvPath = pickSaveCsvPath;
    }

    partial void OnSearchTextChanged(string value) => Refresh();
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

        string effectiveSearch = string.IsNullOrWhiteSpace(SearchText) ? _globalSearchProvider() : SearchText;
        var latest = _logBuffer.QueryLatest(
            maxCount: 500,
            searchText: effectiveSearch,
            categoryFilter: catFilter,
            operationFilter: opFilter);

        VisibleLogs.Clear();
        for (int i = 0; i < latest.Count; i++)
        {
            VisibleLogs.Add(latest[i]);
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
            _reportStatus($"已导出 {logs.Count} 条历史活动日志到：{filePath}");
        }
        catch (Exception ex)
        {
            _reportStatus($"导出日志 CSV 失败：{ex.Message}");
        }
    }

    public void Clear()
    {
        VisibleLogs.Clear();
        SelectedEntry = null;
    }
}
