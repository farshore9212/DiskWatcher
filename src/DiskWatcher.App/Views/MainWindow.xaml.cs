using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DiskWatcher.App.Infrastructure;
using DiskWatcher.Presentation.ViewModels;
using Microsoft.Win32;

namespace DiskWatcher.App.Views;

public partial class MainWindow : Window
{
    private const int WM_DEVICECHANGE = 0x0219;
    private const int DBT_DEVICEARRIVAL = 0x8000;
    private const int DBT_DEVICEREMOVECOMPLETE = 0x8004;

    private readonly MainViewModel _viewModel;
    private readonly DispatcherTimer _hotPlugDebounceTimer;
    private HwndSource? _hwndSource;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;

        _hotPlugDebounceTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(800)
        };
        _hotPlugDebounceTimer.Tick += async (_, _) =>
        {
            _hotPlugDebounceTimer.Stop();
            await _viewModel.RefreshDisksAsync();
        };

        viewModel.ConfirmAction = (title, message) =>
            MessageBox.Show(this, message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;

        viewModel.PickSaveCsvPath = defaultFileName =>
        {
            var dialog = new SaveFileDialog
            {
                Title = "导出 CSV 报告",
                Filter = "CSV 文件 (*.csv)|*.csv|所有文件 (*.*)|*.*",
                FileName = defaultFileName,
                DefaultExt = ".csv",
                AddExtension = true
            };
            return dialog.ShowDialog(this) == true ? dialog.FileName : null;
        };

        viewModel.ShowProcessDetails = row =>
        {
            var dlg = new ProcessDetailsDialog(row, viewModel)
            {
                Owner = this
            };
            dlg.ShowDialog();
        };

        viewModel.ShowDiagnostics = (buffer, etwLost, queueDropped) =>
        {
            var dlg = new DiagnosticsDialog(buffer, etwLost, queueDropped)
            {
                Owner = this
            };
            dlg.ShowDialog();
        };

        viewModel.CopyToClipboard = ClipboardHelper.TrySetText;

        viewModel.ApplyThemeMode = ApplyFluentThemeMode;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwndSource = PresentationSource.FromVisual(this) as HwndSource;
        _hwndSource?.AddHook(WndProc);
    }

    protected override void OnClosed(EventArgs e)
    {
        _hotPlugDebounceTimer.Stop();
        _hwndSource?.RemoveHook(WndProc);
        base.OnClosed(e);
    }

    /// <summary>
    /// 监听 Windows WM_DEVICECHANGE 消息，插拔 U 盘或移动硬盘后自动防抖刷新左侧硬盘列表。
    /// </summary>
    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_DEVICECHANGE)
        {
            int eventType = wParam.ToInt32();
            if (eventType is DBT_DEVICEARRIVAL or DBT_DEVICEREMOVECOMPLETE)
            {
                _hotPlugDebounceTimer.Stop();
                _hotPlugDebounceTimer.Start();
            }
        }

        return IntPtr.Zero;
    }

    private void ApplyFluentThemeMode(string modeKey)
    {
#pragma warning disable WPF0001
        Application.Current.ThemeMode = modeKey switch
        {
            "Light" => ThemeMode.Light,
            "Dark" => ThemeMode.Dark,
            _ => ThemeMode.System
        };
#pragma warning restore WPF0001
    }

    /// <summary>
    /// 将 DataGrid 列头排序同步给 ProcessTableViewModel，彻底避免与 1 秒刷新冲突。
    /// </summary>
    private void OnProcessesGridSorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        if (sender is not DataGrid grid)
        {
            return;
        }

        var nextDirection = e.Column.SortDirection == ListSortDirection.Descending
            ? ListSortDirection.Ascending
            : ListSortDirection.Descending;

        foreach (var col in grid.Columns)
        {
            if (!ReferenceEquals(col, e.Column))
            {
                col.SortDirection = null;
            }
        }

        e.Column.SortDirection = nextDirection;
        _viewModel.Processes.ApplyColumnSort(e.Column.SortMemberPath, nextDirection == ListSortDirection.Descending);
    }

    /// <summary>
    /// 右键点击表格未选中行时先选中该行，确保右键上下文菜单作用于光标所在行。
    /// </summary>
    private void OnDataGridPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not DataGrid grid)
        {
            return;
        }

        var dep = e.OriginalSource as DependencyObject;
        while (dep is not null && dep is not DataGridRow)
        {
            dep = VisualTreeHelper.GetParent(dep);
        }

        if (dep is DataGridRow row)
        {
            grid.SelectedItem = row.Item;
            row.Focus();
        }
    }

    private void OnLogsContextMenuOpened(object sender, RoutedEventArgs e) => _viewModel.ActivityLog.IsContextMenuOpen = true;

    private void OnLogsContextMenuClosed(object sender, RoutedEventArgs e) => _viewModel.ActivityLog.IsContextMenuOpen = false;

    private void OnProcessGridMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_viewModel.Processes.SelectedProcess is not null)
        {
            _viewModel.OpenDetailsCommand.Execute(_viewModel.Processes.SelectedProcess);
        }
    }
}
