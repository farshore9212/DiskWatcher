using System.Collections.Specialized;
using DiskWatcher.Core.Aggregation;
using DiskWatcher.Core.Models;
using DiskWatcher.Presentation.ViewModels;
using Xunit;

namespace DiskWatcher.Presentation.Tests;

public sealed class ActivityLogViewModelTests
{
    private readonly ActivityLogBuffer _buffer = new(capacity: 2_000);
    private readonly ActivityLogViewModel _viewModel;

    public ActivityLogViewModelTests() =>
        _viewModel = new ActivityLogViewModel(_buffer, () => CategoryFilterOption.All, () => string.Empty, _ => { }, _ => null);

    private void AddEntries(int count, IoOperation operation = IoOperation.Write)
    {
        for (int i = 0; i < count; i++)
        {
            // 内容刻意完全相同：列表必须靠序号而不是内容区分条目
            _buffer.Add(new ActivityLogEntry(
                DateTimeOffset.UnixEpoch, ProcessCategory.Application, "App.exe", "App.exe", 100, null,
                operation, IoEventSource.PhysicalDisk, 4096, 0.1, "D:", @"D:\same.bin"));
        }
    }

    [Fact]
    public void Refresh_KeepsExistingRowsUntouched()
    {
        AddEntries(10);
        _viewModel.Refresh();
        var selected = _viewModel.VisibleLogs[3];

        var actions = new List<NotifyCollectionChangedAction>();
        _viewModel.VisibleLogs.CollectionChanged += (_, e) => actions.Add(e.Action);
        AddEntries(2);
        _viewModel.Refresh();

        // 只插入 2 条新日志，其余行保持原样，DataGrid 的选中项因此不会丢失
        Assert.Equal([NotifyCollectionChangedAction.Add, NotifyCollectionChangedAction.Add], actions);
        Assert.Same(selected, _viewModel.VisibleLogs[5]);
        Assert.Equal(12, _viewModel.VisibleLogs.Distinct().Count());
    }

    [Fact]
    public void Refresh_AlwaysMatchesTheBuffer()
    {
        var random = new Random(20261223);
        for (int round = 0; round < 300; round++)
        {
            AddEntries(random.Next(0, random.Next(2) == 0 ? 20 : 900), random.Next(2) == 0 ? IoOperation.Read : IoOperation.Write);
            _viewModel.OperationFilter = (LogOperationFilterOption)random.Next(3);
            if (random.Next(40) == 0)
            {
                _buffer.Clear();
            }

            _viewModel.Refresh();

            IoOperation? operation = _viewModel.OperationFilter switch
            {
                LogOperationFilterOption.ReadOnly => IoOperation.Read,
                LogOperationFilterOption.WriteOnly => IoOperation.Write,
                _ => null
            };
            Assert.Equal(_buffer.QueryLatest(500, operationFilter: operation), _viewModel.VisibleLogs);
        }
    }
}
