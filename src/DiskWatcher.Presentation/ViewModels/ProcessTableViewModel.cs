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
    private readonly HashSet<ProcessRowViewModel> _openDetailsRows = [];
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

    private bool _isContextMenuOpen;

    /// <summary>右键菜单打开期间为 true：钉住当前选中行，避免开启“仅活跃”筛选时菜单下方的目标行突然消失。</summary>
    public bool IsContextMenuOpen
    {
        get => _isContextMenuOpen;
        set
        {
            if (_isContextMenuOpen == value)
            {
                return;
            }

            _isContextMenuOpen = value;
            if (!value)
            {
                RebuildVisible(keepOrder: IsOrderHeld);
            }
        }
    }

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

    public void NotifyDetailsOpened(ProcessRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        row.OpenDetailsCount++;
        _openDetailsRows.Add(row);
    }

    public void NotifyDetailsClosed(ProcessRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (row.OpenDetailsCount > 0)
        {
            row.OpenDetailsCount--;
        }

        if (row.OpenDetailsCount == 0)
        {
            _openDetailsRows.Remove(row);
        }
    }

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
        var updatedVisibleKeys = RebuildVisible(keepOrder: IsOrderHeld);
        SyncOpenDetailsRows(summaries, updatedVisibleKeys);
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

        // 重置打开中的详情弹窗累计数据并回填 _rowLookup，保证该进程再次出现时复用同一实例而不分裂
        foreach (var row in _openDetailsRows)
        {
            row.ResetForClear();
            _rowLookup[row.Key] = row;
        }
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
        foreach (var stale in _rowLookup.Where(pair => !alive.Contains(pair.Key) && !pair.Value.IsDetailsOpen).Select(static pair => pair.Key).ToArray())
        {
            _rowLookup.Remove(stale);
        }
    }

    private HashSet<ProcessKey>? RebuildVisible(bool keepOrder = false)
    {
        var pinnedKey = IsContextMenuOpen ? SelectedProcess?.Key : null;
        var summaries = CollectMatchingSummaries(CurrentFilter, pinnedKey, out bool pinnedIncluded);

        ProcessSummarySorter.Sort(summaries, SortColumn, SortDescending);
        if (keepOrder)
        {
            summaries = KeepVisibleOrder(summaries);
        }

        bool appendEvictedPinned = pinnedKey.HasValue && !pinnedIncluded && SelectedProcess is not null;
        HashSet<ProcessKey>? updatedKeys = _openDetailsRows.Count > 0 ? new HashSet<ProcessKey>(summaries.Count) : null;
        var rows = new List<ProcessRowViewModel>(summaries.Count + (appendEvictedPinned ? 1 : 0));
        for (int i = 0; i < summaries.Count; i++)
        {
            var row = GetUpdatedRow(summaries[i]);
            rows.Add(row);
            updatedKeys?.Add(row.Key);
        }

        // 若右键菜单打开期间选中行恰好被底层淘汰，仍暂时钉在可见列表中直至菜单关闭
        if (appendEvictedPinned && SelectedProcess is { } pinnedRow)
        {
            pinnedRow.ApplyIdleTick();
            rows.Add(pinnedRow);
        }

        VisibleProcesses.SyncTo(rows);
        IsEmpty = VisibleProcesses.Count == 0;
        return updatedKeys;
    }

    private List<ProcessActivitySummary> CollectMatchingSummaries(ProcessFilter filter, ProcessKey? pinnedKey, out bool pinnedIncluded)
    {
        var summaries = new List<ProcessActivitySummary>(_lastAllSummaries.Count);
        pinnedIncluded = false;
        foreach (var summary in _lastAllSummaries)
        {
            bool isPinned = pinnedKey.HasValue && summary.Key == pinnedKey.Value;
            if (filter.Matches(summary) || isPinned)
            {
                summaries.Add(summary);
                pinnedIncluded |= isPinned;
            }
        }

        return summaries;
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

    /// <summary>持续刷新因筛选隐藏或已离开列表的详情弹窗行，跳过本轮主表已更新过的行避免重复通知。</summary>
    private void SyncOpenDetailsRows(IReadOnlyList<ProcessActivitySummary> allSummaries, HashSet<ProcessKey>? updatedVisibleKeys)
    {
        if (_openDetailsRows.Count == 0)
        {
            return;
        }

        foreach (var row in _openDetailsRows)
        {
            if (updatedVisibleKeys is not null && updatedVisibleKeys.Contains(row.Key))
            {
                continue;
            }

            ProcessActivitySummary? matched = null;
            for (int i = 0; i < allSummaries.Count; i++)
            {
                if (allSummaries[i].Key == row.Key)
                {
                    matched = allSummaries[i];
                    break;
                }
            }

            if (matched is not null)
            {
                row.Apply(matched);
            }
            else
            {
                row.ApplyIdleTick();
            }
        }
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
