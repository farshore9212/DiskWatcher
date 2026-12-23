using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using DiskWatcher.Core.Aggregation;
using DiskWatcher.Core.Models;

namespace DiskWatcher.Presentation.ViewModels;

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
/// 主进程/服务列表子 ViewModel：
/// - 支持与 DataGrid 列头完全同步的用户自定义排序（不再与 1 秒刷新冲突）；
/// - 定期清理已被聚合器淘汰的旧行缓存，防止长时间运行内存增长；
/// - 仅对当前选中的进程执行 ActiveFiles 原地差分同步，消除未选中行的冗余 UI 通知。
/// </summary>
public sealed partial class ProcessTableViewModel : ObservableObject
{
    private readonly Dictionary<ProcessKey, ProcessRowViewModel> _rowLookup = new();
    private IReadOnlyList<ProcessActivitySummary> _lastAllSummaries = [];

    public ObservableCollection<ProcessRowViewModel> VisibleProcesses { get; } = [];

    [ObservableProperty]
    private ProcessRowViewModel? _selectedProcess;

    [ObservableProperty]
    private CategoryFilterOption _categoryFilter = CategoryFilterOption.All;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private bool _showOnlyActiveInWindow;

    [ObservableProperty]
    private ProcessSortColumn _sortColumn = ProcessSortColumn.TotalBytesPerSec;

    [ObservableProperty]
    private bool _sortDescending = true;

    public event Action? FiltersChanged;

    partial void OnSelectedProcessChanged(ProcessRowViewModel? value)
    {
        value?.SyncActiveFilesInPlace();
    }

    partial void OnCategoryFilterChanged(CategoryFilterOption value)
    {
        RebuildVisible();
        FiltersChanged?.Invoke();
    }

    partial void OnSearchTextChanged(string value)
    {
        RebuildVisible();
        FiltersChanged?.Invoke();
    }

    partial void OnShowOnlyActiveInWindowChanged(bool value) => RebuildVisible();

    public void ApplyColumnSort(string? sortMemberPath, bool descending)
    {
        SortColumn = ProcessSummarySorter.ParseColumnName(sortMemberPath);
        SortDescending = descending;
        RebuildVisible();
    }

    public void ApplySnapshot(IReadOnlyList<ProcessActivitySummary> summaries)
    {
        _lastAllSummaries = summaries;

        // 同步裁剪已被底层聚合器淘汰的旧进程，防止 _rowLookup 长时运行泄漏
        if (_rowLookup.Count > summaries.Count + 64)
        {
            var aliveKeys = new HashSet<ProcessKey>(summaries.Count);
            for (int i = 0; i < summaries.Count; i++)
            {
                aliveKeys.Add(summaries[i].Key);
            }

            var staleKeys = _rowLookup.Keys.Where(k => !aliveKeys.Contains(k)).ToArray();
            foreach (var stale in staleKeys)
            {
                _rowLookup.Remove(stale);
            }
        }

        RebuildVisible();
    }

    public IReadOnlyList<ProcessActivitySummary> GetVisibleSummaries() =>
        VisibleProcesses.Select(r => r.LastSummary).ToArray();

    public void Clear()
    {
        _rowLookup.Clear();
        _lastAllSummaries = [];
        VisibleProcesses.Clear();
        SelectedProcess = null;
    }

    private void RebuildVisible()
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

            if (search.Length > 0 && !MatchesSearch(summary, search))
            {
                continue;
            }

            filtered.Add(summary);
        }

        ProcessSummarySorter.Sort(filtered, SortColumn, SortDescending);

        var desiredKeys = new HashSet<ProcessKey>(filtered.Count);
        for (int i = 0; i < filtered.Count; i++)
        {
            desiredKeys.Add(filtered[i].Key);
        }

        for (int i = VisibleProcesses.Count - 1; i >= 0; i--)
        {
            if (!desiredKeys.Contains(VisibleProcesses[i].Key))
            {
                VisibleProcesses.RemoveAt(i);
            }
        }

        var currentSelectedKey = SelectedProcess?.Key;
        for (int targetIndex = 0; targetIndex < filtered.Count; targetIndex++)
        {
            var summary = filtered[targetIndex];
            bool shouldSyncFiles = currentSelectedKey.HasValue && currentSelectedKey.Value == summary.Key;

            if (!_rowLookup.TryGetValue(summary.Key, out var rowVm))
            {
                rowVm = new ProcessRowViewModel(summary);
                if (shouldSyncFiles) rowVm.SyncActiveFilesInPlace();
                _rowLookup[summary.Key] = rowVm;
            }
            else
            {
                rowVm.Apply(summary, syncFiles: shouldSyncFiles);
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

    private static bool MatchesSearch(ProcessActivitySummary summary, string search)
    {
        var id = summary.Identity;
        if (id.DisplayName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
            id.ProcessName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
            id.ProcessId.ToString().Contains(search, StringComparison.Ordinal) ||
            (id.ServiceName?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false) ||
            (id.ServiceDisplayName?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false) ||
            (id.ExecutablePath?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false) ||
            (id.CommandLine?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false) ||
            summary.PrimaryFilePath.Contains(search, StringComparison.OrdinalIgnoreCase) ||
            (summary.PrimaryFileOwnerHint?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false))
        {
            return true;
        }

        for (int i = 0; i < summary.ActiveFiles.Count; i++)
        {
            var f = summary.ActiveFiles[i];
            if (f.FilePath.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                (f.AttributedOwnerHint?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false))
            {
                return true;
            }
        }

        return false;
    }
}
