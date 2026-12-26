using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskWatcher.Core.Aggregation;
using DiskWatcher.Core.Models;

namespace DiskWatcher.Presentation.ViewModels;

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
    [NotifyPropertyChangedFor(nameof(HasActiveFilter))]
    private CategoryFilterOption _categoryFilter = CategoryFilterOption.All;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveFilter))]
    private string _searchText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveFilter))]
    private bool _showOnlyActiveInWindow;

    [ObservableProperty]
    private bool _isEmpty = true;

    public bool HasActiveFilter => CurrentFilter.IsActive;

    private ProcessFilter CurrentFilter => new(CategoryFilter.ToCategory(), ShowOnlyActiveInWindow, SearchText.Trim());

    /// <summary>
    /// 用户正在用鼠标瞄准列表时由视图置为 true：数值照常刷新，但行的先后次序保持不动，
    /// 避免目标行在点击前的一瞬间被挤走而误点到别的进程。用户主动排序或筛选时仍立即生效。
    /// </summary>
    public bool IsOrderHeld { get; set; }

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

    [RelayCommand]
    private void ClearFilters()
    {
        CategoryFilter = CategoryFilterOption.All;
        ShowOnlyActiveInWindow = false;
        SearchText = string.Empty;
    }

    [RelayCommand]
    private void ClearSelection() => SelectedProcess = null;

    public void ApplyColumnSort(string? sortMemberPath, bool descending)
    {
        SortColumn = ProcessSummarySorter.ParseColumnName(sortMemberPath);
        SortDescending = descending;
        RebuildVisible();
    }

    public void ApplySnapshot(IReadOnlyList<ProcessActivitySummary> summaries)
    {
        _lastAllSummaries = summaries;

        PruneStaleRows();
        RebuildVisible(keepOrder: IsOrderHeld);
    }

    public IReadOnlyList<ProcessActivitySummary> GetVisibleSummaries() =>
        VisibleProcesses.Select(r => r.LastSummary).ToArray();

    public void Clear()
    {
        _rowLookup.Clear();
        _lastAllSummaries = [];
        VisibleProcesses.Clear();
        IsEmpty = true;
        SelectedProcess = null;
    }

    /// <summary>移除已被底层聚合器淘汰的进程，防止长时间运行内存增长。留有余量，避免每秒都重建一遍集合。</summary>
    private void PruneStaleRows()
    {
        const int slack = 64;
        if (_rowLookup.Count <= _lastAllSummaries.Count + slack)
        {
            return;
        }

        var alive = _lastAllSummaries.Select(static summary => summary.Key).ToHashSet();
        foreach (var stale in _rowLookup.Keys.Where(key => !alive.Contains(key)).ToArray())
        {
            _rowLookup.Remove(stale);
        }
    }

    private void RebuildVisible(bool keepOrder = false)
    {
        var filter = CurrentFilter;
        var summaries = new List<ProcessActivitySummary>(_lastAllSummaries.Count);
        foreach (var summary in _lastAllSummaries)
        {
            if (filter.Matches(summary))
            {
                summaries.Add(summary);
            }
        }

        ProcessSummarySorter.Sort(summaries, SortColumn, SortDescending);
        if (keepOrder)
        {
            summaries = KeepVisibleOrder(summaries);
        }

        var rows = new ProcessRowViewModel[summaries.Count];
        for (int i = 0; i < rows.Length; i++)
        {
            rows[i] = GetUpdatedRow(summaries[i]);
        }

        VisibleProcesses.SyncTo(rows);
        IsEmpty = VisibleProcesses.Count == 0;
    }

    private ProcessRowViewModel GetUpdatedRow(ProcessActivitySummary summary)
    {
        if (_rowLookup.TryGetValue(summary.Key, out var row))
        {
            row.Apply(summary);
        }
        else
        {
            _rowLookup[summary.Key] = row = new ProcessRowViewModel(summary);
        }

        if (SelectedProcess?.Key == summary.Key)
        {
            row.SyncActiveFilesInPlace();
        }

        return row;
    }

    /// <summary>已显示的行保持现有次序，新出现的行按排序结果追加在末尾（OrderBy 是稳定排序）。</summary>
    private List<ProcessActivitySummary> KeepVisibleOrder(List<ProcessActivitySummary> sorted)
    {
        var positions = new Dictionary<ProcessKey, int>(VisibleProcesses.Count);
        for (int i = 0; i < VisibleProcesses.Count; i++)
        {
            positions[VisibleProcesses[i].Key] = i;
        }

        return sorted.OrderBy(s => positions.GetValueOrDefault(s.Key, int.MaxValue)).ToList();
    }
}
