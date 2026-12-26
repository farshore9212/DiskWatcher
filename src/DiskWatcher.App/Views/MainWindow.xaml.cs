using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using DiskWatcher.App.Infrastructure;
using DiskWatcher.Presentation;
using DiskWatcher.Presentation.ViewModels;
using Microsoft.Win32;

namespace DiskWatcher.App.Views;

public sealed partial class MainWindow : Window, IDisposable
{
    private const int WM_DEVICECHANGE = 0x0219;
    private const int DBT_DEVICEARRIVAL = 0x8000;
    private const int DBT_DEVICEREMOVECOMPLETE = 0x8004;
    private const double DetailMinHeight = 104;

    private readonly MainViewModel _viewModel;
    private readonly DispatcherTimer _hotPlugDebounceTimer;
    private readonly DispatcherTimer _pointerIdleTimer;
    private readonly Dictionary<string, bool> _columnChoices;

    // 与列表按比例分配高度，窗口缩小时两者一起收缩，不会有一方被裁掉
    private GridLength _detailHeight = new(1.25, GridUnitType.Star);
    private HwndSource? _hwndSource;
    private BackgroundMode? _background;
    private bool _isExiting;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        ThemePalette.Track(this);
        _viewModel = viewModel;
        DataContext = viewModel;

        _hotPlugDebounceTimer = CreateTimer(TimeSpan.FromMilliseconds(800), async () => await _viewModel.RefreshDisksAsync());
        _pointerIdleTimer = CreateTimer(TimeSpan.FromSeconds(2.5), () => _viewModel.Processes.IsOrderHeld = false);

        viewModel.Actions.ConfirmAction = request => ConfirmDialog.Ask(this, request);
        viewModel.PickSaveCsvPath = PickSaveCsvPath;
        viewModel.Actions.ShowProcessDetails = row => new ProcessDetailsDialog(row, viewModel.Actions) { Owner = this }.ShowDialog();
        viewModel.ShowDiagnostics = (buffer, etwLost, queueDropped) =>
            new DiagnosticsDialog(buffer, etwLost, queueDropped) { Owner = this }.ShowDialog();
        viewModel.ShowAbout = () => new AboutDialog { Owner = this }.ShowDialog();
        viewModel.Actions.CopyToClipboard = ClipboardHelper.TrySetText;
        viewModel.ApplyTheme = ThemePalette.Apply;

        var preferences = PreferencesStore.Load();
        viewModel.ApplyPreferences(preferences);
        WindowPlacementKeeper.Restore(this, preferences.Window);
        _columnChoices = preferences.Columns?.ToDictionary() ?? [];
        _ = new ColumnChooser(ProcessesGrid, _columnChoices);
        _ = new ColumnChooser(LogsGrid, _columnChoices);
        foreach (var grid in new[] { ProcessesGrid, FilesGrid, LogsGrid })
        {
            _ = new GridKeyboardFocus(grid);
        }

        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        viewModel.Processes.PropertyChanged += OnProcessesPropertyChanged;
    }

    private static DispatcherTimer CreateTimer(TimeSpan interval, Action onElapsed)
    {
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = interval };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            onElapsed();
        };
        return timer;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwndSource = PresentationSource.FromVisual(this) as HwndSource;
        if (_hwndSource is not null)
        {
            _hwndSource.AddHook(WndProc);
            _background = new BackgroundMode(this, _hwndSource, _viewModel, Exit);
        }
    }

    /// <summary>把窗口带到前台，无论它此刻是最小化还是隐藏在后台。</summary>
    public void BringToFront()
    {
        _background?.Restore();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
    }

    /// <summary>真正退出，不受“关闭窗口后继续在后台监控”影响。注销或关机时也应调用，否则会拖住系统。</summary>
    public void Exit()
    {
        _isExiting = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        SavePreferences();
        e.Cancel = !_isExiting && _viewModel.KeepRunningInBackground && _background?.TryHide() == true;
    }

    private void SavePreferences() => PreferencesStore.Save(_viewModel.CapturePreferences() with
    {
        Columns = _columnChoices.Count > 0 ? _columnChoices : null,
        Window = WindowPlacementKeeper.Capture(this)
    });

    protected override void OnClosed(EventArgs e)
    {
        _hotPlugDebounceTimer.Stop();
        _pointerIdleTimer.Stop();
        _hwndSource?.RemoveHook(WndProc);
        Dispose();
        base.OnClosed(e);
    }

    public void Dispose() => _background?.Dispose();

    /// <summary>
    /// 监听 Windows WM_DEVICECHANGE 消息，插拔 U 盘或移动硬盘后自动防抖刷新左侧硬盘列表。
    /// </summary>
    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_DEVICECHANGE && wParam.ToInt32() is DBT_DEVICEARRIVAL or DBT_DEVICEREMOVECOMPLETE)
        {
            _hotPlugDebounceTimer.Stop();
            _hotPlugDebounceTimer.Start();
        }

        return IntPtr.Zero;
    }

    private string? PickSaveCsvPath(string defaultFileName)
    {
        var dialog = new SaveFileDialog
        {
            Title = "导出 CSV",
            Filter = "CSV 文件 (*.csv)|*.csv|所有文件 (*.*)|*.*",
            FileName = defaultFileName,
            DefaultExt = ".csv",
            AddExtension = true
        };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.Notification) && _viewModel.Notification is { } notification)
        {
            Toast.Show(notification);
        }
        else if (e.PropertyName == nameof(MainViewModel.SelectedTabIndex) && IsLoaded)
        {
            // 新标签页的内容在下一次布局后才就位
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => Motion.SlideIn(_viewModel.SelectedTabIndex == 0 ? ProcessesGrid : LogsGrid, offsetY: 6));
        }
        else if (IsLoaded && e.PropertyName is (nameof(MainViewModel.Theme) or nameof(MainViewModel.IgnoreSelfIo) or nameof(MainViewModel.KeepRunningInBackground)))
        {
            SavePreferences(); // 不等到关闭窗口：程序可能在后台驻留很久，期间被强行结束也不应丢掉刚改的设置
        }
    }

    // ---------------------------------------------------------------- 键盘

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled)
        {
            return;
        }

        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            Search.Focus();
            Search.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.F1)
        {
            _viewModel.OpenAboutCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.F5)
        {
            bool isFrozenLog = _viewModel.SelectedTabIndex == 1 && !_viewModel.ActivityLog.IsAutoRefresh;
            (isFrozenLog ? (ICommand)_viewModel.ActivityLog.RefreshCommand : _viewModel.RefreshDisksCommand).Execute(null);
            e.Handled = true;
        }
    }

    /// <summary>Esc 收起文件明细。放在冒泡阶段，搜索框清空文字等更具体的处理优先。</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!e.Handled && e.Key == Key.Escape && _viewModel.Processes.SelectedProcess is not null)
        {
            _viewModel.Processes.ClearSelectionCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnSearchSubmitted(object sender, RoutedEventArgs e) =>
        GridKeyboardFocus.Enter(_viewModel.SelectedTabIndex == 0 ? ProcessesGrid : LogsGrid);

    private void OnProcessesGridPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End)
        {
            HoldOrder();
        }

        if (_viewModel.Processes.SelectedProcess is not { } row)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Enter:
                _viewModel.Actions.OpenDetailsCommand.Execute(row);
                e.Handled = true;
                break;
            case Key.Delete:
                _viewModel.Actions.TerminateProcessCommand.Execute(row);
                e.Handled = true;
                break;
            default:
                CopyOnCtrlC(e, row.PrimaryFilePath);
                break;
        }
    }

    private void OnFilesGridPreviewKeyDown(object sender, KeyEventArgs e) =>
        CopyOnCtrlC(e, (FilesGrid.SelectedItem as FileActivityRowViewModel)?.FilePath);

    private void OnLogsGridPreviewKeyDown(object sender, KeyEventArgs e) =>
        CopyOnCtrlC(e, _viewModel.ActivityLog.SelectedEntry?.FilePath);

    private void CopyOnCtrlC(KeyEventArgs e, string? text)
    {
        if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control)
        {
            _viewModel.Actions.CopyTextCommand.Execute(text);
            e.Handled = true;
        }
    }

    // ---------------------------------------------------------------- 应用与服务列表

    private void OnProcessesPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ProcessTableViewModel.SelectedProcess))
        {
            UpdateDetailPanel(_viewModel.Processes.SelectedProcess);
        }
    }

    private void UpdateDetailPanel(ProcessRowViewModel? row)
    {
        bool wasOpen = DetailPanel.IsVisible;
        if (row is null)
        {
            if (wasOpen)
            {
                _detailHeight = DetailRow.Height;
            }

            DetailRow.MinHeight = 0;
            DetailRow.Height = new GridLength(0);
            DetailPanel.Visibility = DetailSplitter.Visibility = Visibility.Collapsed;
            return;
        }

        // 只有系统进程代为写盘时才需要推测真正的来源
        FileOwnerColumn.Visibility = row.ProcessId == 4 ? Visibility.Visible : Visibility.Collapsed;
        if (wasOpen)
        {
            return;
        }

        DetailRow.MinHeight = DetailMinHeight;
        DetailRow.Height = _detailHeight;
        DetailPanel.Visibility = DetailSplitter.Visibility = Visibility.Visible;
        Motion.SlideIn(DetailPanel, offsetY: 16);

        // 列表变矮后，刚选中的行可能被挤出可视区
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (_viewModel.Processes.SelectedProcess is { } selected)
            {
                ProcessesGrid.ScrollIntoView(selected);
            }
        });
    }

    /// <summary>
    /// 将 DataGrid 列头排序同步给 ProcessTableViewModel，彻底避免与 1 秒刷新冲突。
    /// </summary>
    private void OnProcessesGridSorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        var nextDirection = e.Column.SortDirection == ListSortDirection.Descending
            ? ListSortDirection.Ascending
            : ListSortDirection.Descending;

        foreach (var column in ProcessesGrid.Columns)
        {
            column.SortDirection = ReferenceEquals(column, e.Column) ? nextDirection : null;
        }

        _viewModel.Processes.ApplyColumnSort(e.Column.SortMemberPath, nextDirection == ListSortDirection.Descending);
    }

    /// <summary>鼠标正在列表上移动时冻结行序，停下片刻或离开后恢复，避免目标行在点击前被挤走。</summary>
    private void OnProcessesGridMouseMove(object sender, MouseEventArgs e) => HoldOrder();

    /// <summary>用方向键逐行移动时同样需要行序保持不动，否则下一行可能不是刚才看到的那一行。</summary>
    private void HoldOrder()
    {
        _viewModel.Processes.IsOrderHeld = true;
        _pointerIdleTimer.Stop();
        _pointerIdleTimer.Start();
    }

    private void OnProcessesGridMouseLeave(object sender, MouseEventArgs e)
    {
        if (ProcessesGrid.ContextMenu is { IsOpen: true })
        {
            return;
        }

        _pointerIdleTimer.Stop();
        _viewModel.Processes.IsOrderHeld = false;
    }

    private void OnProcessesMenuOpened(object sender, RoutedEventArgs e)
    {
        _pointerIdleTimer.Stop();
        _viewModel.Processes.IsOrderHeld = true;
    }

    private void OnProcessesMenuClosed(object sender, RoutedEventArgs e) => _pointerIdleTimer.Start();

    private void OnProcessesGridMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // 双击列头或空白处不应打开详情
        if (e.ChangedButton == MouseButton.Left &&
            (e.OriginalSource as DependencyObject).FindAncestor<DataGridRow>()?.Item is ProcessRowViewModel row)
        {
            _viewModel.Actions.OpenDetailsCommand.Execute(row);
        }
    }

    /// <summary>
    /// 右键点击表格未选中行时先选中该行，确保右键上下文菜单作用于光标所在行。
    /// </summary>
    private void OnGridPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is DataGrid grid && (e.OriginalSource as DependencyObject).FindAncestor<DataGridRow>() is { } row)
        {
            grid.SelectedItem = row.Item;
            row.Focus();
        }
    }

    // ---------------------------------------------------------------- 其他

    private void OnLogsMenuOpened(object sender, RoutedEventArgs e) => _viewModel.ActivityLog.IsContextMenuOpen = true;

    private void OnLogsMenuClosed(object sender, RoutedEventArgs e) => _viewModel.ActivityLog.IsContextMenuOpen = false;

    private void OnToggleChartClick(object sender, RoutedEventArgs e) => _viewModel.Overview.IsChartExpanded = !_viewModel.Overview.IsChartExpanded;

    private void OnMoreClick(object sender, RoutedEventArgs e)
    {
        // 按钮贴着窗口右缘，菜单与它右对齐才不会伸出窗口之外
        var menu = MoreButton.ContextMenu!;
        menu.PlacementTarget = MoreButton;
        menu.Placement = PlacementMode.Custom;
        menu.CustomPopupPlacementCallback = static (popup, target, _) =>
            [new CustomPopupPlacement(new Point(target.Width - popup.Width + 12, target.Height), PopupPrimaryAxis.Horizontal)];
        menu.IsOpen = true;
    }
}
