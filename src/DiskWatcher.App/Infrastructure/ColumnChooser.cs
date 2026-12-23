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

    private readonly DataGrid _grid;
    private readonly IDictionary<string, bool> _choices;

    public static string? GetKey(DataGridColumn column) => (string?)column.GetValue(KeyProperty);

    public static void SetKey(DataGridColumn column, string? value) => column.SetValue(KeyProperty, value);

    /// <param name="choices">已保存的选择；用户后续的改动会直接写回这个字典。</param>
    public ColumnChooser(DataGrid grid, IDictionary<string, bool> choices)
    {
        _grid = grid;
        _choices = choices;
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

        // 行菜单只对行有意义；在列头上改为弹出列选择，在空白处什么都不弹
        e.Handled = e.CursorLeft >= 0;
        if (source.FindAncestor<DataGridColumnHeader>() is not null)
        {
            OpenMenu();
        }
    }

    private void OpenMenu()
    {
        var menu = new ContextMenu { PlacementTarget = _grid, Placement = PlacementMode.MousePoint };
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
