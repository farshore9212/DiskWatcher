using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace DiskWatcher.App.Infrastructure;

/// <summary>
/// 让用户通过右键单击列头选择要显示的列。设置了 <c>ColumnChooser.Key</c> 的列才可以隐藏；
/// XAML 中的 Visibility 即默认状态，只有用户改动过的列才会被记住。
/// </summary>
internal sealed class ColumnChooser
{
    public static readonly DependencyProperty KeyProperty = DependencyProperty.RegisterAttached(
        "Key", typeof(string), typeof(ColumnChooser));

    /// <summary>标记附加了列选择器的表格（可继承到列头），让不可排序的列头也能接收键盘焦点并按菜单键呼出列选择。</summary>
    public static readonly DependencyProperty IsAttachedProperty = DependencyProperty.RegisterAttached(
        "IsAttached",
        typeof(bool),
        typeof(ColumnChooser),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));

    private readonly DataGrid _grid;
    private readonly IDictionary<string, bool> _choices;

    public static string? GetKey(DataGridColumn column) => (string?)column.GetValue(KeyProperty);

    public static void SetKey(DataGridColumn column, string? value) => column.SetValue(KeyProperty, value);

    public static bool GetIsAttached(DependencyObject element) => (bool)element.GetValue(IsAttachedProperty);

    public static void SetIsAttached(DependencyObject element, bool value) => element.SetValue(IsAttachedProperty, value);

    /// <param name="choices">已保存的选择；用户后续的改动会直接写回这个字典。</param>
    public ColumnChooser(DataGrid grid, IDictionary<string, bool> choices)
    {
        _grid = grid;
        _choices = choices;
        SetIsAttached(grid, true);
        foreach (var column in grid.Columns)
        {
            if (GetKey(column) is { } key && choices.TryGetValue(key, out bool isShown))
            {
                column.Visibility = isShown ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        grid.ContextMenuOpening += OnContextMenuOpening;
    }

    private void OnContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var source = e.OriginalSource as DependencyObject;
        if (source.FindAncestor<DataGridRow>() is not null)
        {
            return;
        }

        if (source.FindAncestor<DataGridColumnHeader>() is { } header)
        {
            // 列头上无论鼠标还是 Shift+F10/菜单键，都只弹列选择菜单，禁止继续触发行右键菜单
            e.Handled = true;
            OpenMenu(header, fromKeyboard: e.CursorLeft < 0);
            return;
        }

        // 行菜单只对行有意义；在空白处或无选中行时什么都不弹
        e.Handled = e.CursorLeft >= 0 || _grid.SelectedItem is null;
    }

    private void OpenMenu(DataGridColumnHeader header, bool fromKeyboard)
    {
        var menu = fromKeyboard
            ? new ContextMenu { PlacementTarget = header, Placement = PlacementMode.Bottom }
            : new ContextMenu { PlacementTarget = _grid, Placement = PlacementMode.MousePoint };
        foreach (var column in _grid.Columns)
        {
            if (GetKey(column) is not { } key)
            {
                continue;
            }

            var item = new MenuItem
            {
                Header = column.Header,
                IsCheckable = true,
                IsChecked = column.Visibility == Visibility.Visible,
                StaysOpenOnClick = true
            };
            item.Click += (_, _) =>
            {
                column.Visibility = item.IsChecked ? Visibility.Visible : Visibility.Collapsed;
                _choices[key] = item.IsChecked;
            };
            menu.Items.Add(item);
        }

        menu.IsOpen = menu.Items.Count > 0;
    }
}

internal static class VisualTreeExtensions
{
    public static T? FindAncestor<T>(this DependencyObject? element) where T : DependencyObject
    {
        while (element is not null and not T)
        {
            // Run 等文本元素不在可视树中，需沿逻辑树向上
            element = element is Visual ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);
        }

        return element as T;
    }
}
