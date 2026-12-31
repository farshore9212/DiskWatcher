using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace DiskWatcher.App.Infrastructure;

/// <summary>
/// 让键盘用户能稳定地停留在每秒都在刷新、重排的表格里：焦点所在的行换了位置，焦点跟着它走。
/// WPF 默认会随旧的行容器一起丢掉焦点，下一次按键就会跳回窗口开头。
/// </summary>
internal sealed class GridKeyboardFocus
{
    private readonly DataGrid _grid;
    private object? _item;
    private DataGridColumn? _column;
    private bool _isRestoring;

    public GridKeyboardFocus(DataGrid grid)
    {
        _grid = grid;
        grid.GotKeyboardFocus += OnGotKeyboardFocus;
        grid.LostKeyboardFocus += OnLostKeyboardFocus;
        ((INotifyCollectionChanged)grid.Items).CollectionChanged += OnItemsChanged;
    }

    /// <summary>把焦点放到选中行；没有选中行时放到第一行。</summary>
    public static void Enter(DataGrid grid)
    {
        if ((grid.SelectedItem ?? (grid.Items.Count > 0 ? grid.Items[0] : null)) is { } item &&
            FirstVisibleColumn(grid) is { } column)
        {
            grid.SelectedItem = item;
            FocusCell(grid, item, column);
        }
    }

    /// <summary>主动释放行焦点追踪（如按 Esc 取消选中收起明细时），避免后续刷新继续把视口滚回未选中的旧行。</summary>
    public void Release()
    {
        _item = null;
        _column = null;
        if (_grid.IsKeyboardFocusWithin)
        {
            Window.GetWindow(_grid)?.Focus();
        }
    }

    private static DataGridColumn? FirstVisibleColumn(DataGrid grid) =>
        grid.Columns
            .Where(static c => c.Visibility == Visibility.Visible)
            .OrderBy(static c => c.DisplayIndex)
            .FirstOrDefault();

    private static void FocusCell(DataGrid grid, object item, DataGridColumn column)
    {
        grid.ScrollIntoView(item);
        grid.UpdateLayout();
        grid.CurrentCell = new DataGridCellInfo(item, column);
        column.GetCellContent(item).FindAncestor<DataGridCell>()?.Focus();
    }

    private void OnGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_isRestoring || (e.NewFocus as DependencyObject).FindAncestor<DataGridCell>() is not { } cell)
        {
            return;
        }

        _item = cell.DataContext;
        _column = cell.Column;

        // Tab 进入表格时只有焦点、没有选中项，回车、复制等按键将无从生效
        if (Keyboard.IsKeyDown(Key.Tab) && _grid.SelectedItem is null)
        {
            _grid.SelectedItem = _item;
        }
    }

    private void OnLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        // 行容器被移出界面时也会失去焦点，只有主动移到别处才算离开
        bool wasRemoved = e.OldFocus is not UIElement old || !old.IsVisible || PresentationSource.FromVisual(old) is null;
        if (!_isRestoring && !wasRemoved && !_grid.IsKeyboardFocusWithin)
        {
            _item = null;
        }
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset && _grid.Items.Count == 0)
        {
            _item = null;
            return;
        }

        if (_item is not null && !_isRestoring)
        {
            _isRestoring = true;
            _grid.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, Restore);
        }
    }

    private void Restore()
    {
        try
        {
            if (_item is null || !_grid.IsVisible || Window.GetWindow(_grid) is not { IsActive: true })
            {
                return;
            }

            // 行容器被移除后，焦点会落空、落到窗口或表格本身；落在其他控件上说明用户已经离开，不能抢回来
            if (Keyboard.FocusedElement is not (null or Window) && !_grid.IsKeyboardFocusWithin)
            {
                _item = null;
                return;
            }

            object? target = _grid.Items.Contains(_item) ? _item : _grid.SelectedItem ?? (_grid.Items.Count > 0 ? _grid.Items[0] : null);
            if (target is null)
            {
                _item = null;
                return;
            }

            if ((Keyboard.FocusedElement as FrameworkElement)?.DataContext == target)
            {
                return;
            }

            var column = _column is { Visibility: Visibility.Visible } ? _column : FirstVisibleColumn(_grid);
            if (column is null)
            {
                return;
            }

            FocusCell(_grid, target, column);
            _item = target;
            _column = column;
        }
        finally
        {
            _isRestoring = false;
        }
    }
}
