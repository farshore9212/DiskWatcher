using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DiskWatcher.App.Infrastructure;
using DiskWatcher.Presentation;
using DiskWatcher.Presentation.ViewModels;
using Microsoft.Win32;

namespace DiskWatcher.App.Views;

public sealed partial class MainWindow : Window, IDisposable
{
    private const int WM_DEVICECHANGE = 0x0219;
    private const long DBT_DEVICEARRIVAL = 0x8000;
    private const long DBT_DEVICEREMOVECOMPLETE = 0x8004;
    private const int SwRestore = 9;
    private const double DetailMinHeight = 104;

    private readonly MainViewModel _viewModel;
    private readonly DispatcherTimer _hotPlugDebounceTimer;
    private readonly DispatcherTimer _pointerIdleTimer;
    private readonly Dictionary<string, bool> _columnChoices;
    private readonly GridKeyboardFocus _processesFocus;

    // 与列表按比例分配高度，窗口缩小时两者一起收缩，不会有一方被裁掉
    private GridLength _detailHeight = new(1.25, GridUnitType.Star);
    private HwndSource? _hwndSource;
    private BackgroundMode? _background;
    private bool _maximizeOnSourceInitialized;
    private bool _isExiting;
    private bool _isClosed;
    private bool _deferDetailPanelOpen;
    private bool _detailPanelPendingOpen;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        ThemePalette.Track(this);
        _viewModel = viewModel;
        DataContext = viewModel;

        _hotPlugDebounceTimer = CreateTimer(TimeSpan.FromMilliseconds(800), () => _ = _viewModel.RefreshDisksAsync());
        _pointerIdleTimer = CreateTimer(TimeSpan.FromSeconds(2.5), () => _viewModel.Processes.IsOrderHeld = false);

        viewModel.Actions.ConfirmAction = request => ConfirmDialog.Ask(this, request);
        viewModel.PickSaveCsvPath = PickSaveCsvPath;
        viewModel.Actions.ShowProcessDetails = row =>
        {
            viewModel.Processes.NotifyDetailsOpened(row);
            try
            {
                new ProcessDetailsDialog(row, viewModel.Actions) { Owner = this }.ShowDialog();
            }
            finally
            {
                viewModel.Processes.NotifyDetailsClosed(row);
            }
        };
        viewModel.ShowDiagnostics = (buffer, getDropCounters) =>
            new DiagnosticsDialog(buffer, getDropCounters) { Owner = this }.ShowDialog();
        viewModel.ShowAbout = () => new AboutDialog { Owner = this }.ShowDialog();
        viewModel.Actions.CopyToClipboard = ClipboardHelper.TrySetText;
        viewModel.ApplyTheme = ThemePalette.Apply;

        var preferences = PreferencesStore.Load();
        viewModel.ApplyPreferences(preferences);
        _maximizeOnSourceInitialized = WindowPlacementKeeper.Restore(this, preferences.Window);
        _columnChoices = preferences.Columns?.ToDictionary() ?? [];
        _ = new ColumnChooser(ProcessesGrid, _columnChoices);
        _ = new ColumnChooser(LogsGrid, _columnChoices);
        _processesFocus = new GridKeyboardFocus(ProcessesGrid);
        _ = new GridKeyboardFocus(FilesGrid);
        _ = new GridKeyboardFocus(LogsGrid);

        if (MoreButton.ContextMenu is { } moreMenu)
        {
            moreMenu.Closed += OnMoreMenuClosed;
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

        if (_maximizeOnSourceInitialized)
        {
            _maximizeOnSourceInitialized = false;
            WindowState = WindowState.Maximized;
        }
    }

    /// <summary>把窗口带到前台，无论它此刻是最小化还是隐藏在后台。</summary>
    public void BringToFront()
    {
        if (_isClosed)
        {
            return;
        }

        _background?.Restore();
        if (WindowState == WindowState.Minimized)
        {
            // 用 Win32 SW_RESTORE 还原最小化窗口，保留最小化前如果是最大化时的状态
            IntPtr handle = new WindowInteropHelper(this).Handle;
            if (handle != IntPtr.Zero)
            {
                ShowWindow(handle, SwRestore);
            }
            else
            {
                WindowState = WindowState.Normal;
            }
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
        _isClosed = true;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.Processes.PropertyChanged -= OnProcessesPropertyChanged;
        if (MoreButton.ContextMenu is { } moreMenu)
        {
            moreMenu.Closed -= OnMoreMenuClosed;
        }

        _hotPlugDebounceTimer.Stop();
        _pointerIdleTimer.Stop();
        _hwndSource?.RemoveHook(WndProc);
        Dispose();
        base.OnClosed(e);
    }

    public void Dispose() => Interlocked.Exchange(ref _background, null)?.Dispose();

    /// <summary>
    /// 监听 Windows WM_DEVICECHANGE 消息，插拔 U 盘或移动硬盘后自动防抖刷新左侧硬盘列表。
    /// </summary>
    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_DEVICECHANGE && wParam.ToInt64() is DBT_DEVICEARRIVAL or DBT_DEVICEREMOVECOMPLETE)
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

        // 列头排序等控件上的 Enter/Delete 以及带修饰键的组合不得误触发行操作
        bool isRowAction = Keyboard.Modifiers == ModifierKeys.None &&
            (e.OriginalSource as DependencyObject).FindAncestor<DataGridRow>() is not null;

        if (isRowAction && e.Key == Key.Enter)
        {
            _viewModel.Actions.OpenDetailsCommand.Execute(row);
            e.Handled = true;
        }
        else if (isRowAction && e.Key == Key.Delete)
        {
            _viewModel.Actions.TerminateProcessCommand.Execute(row);
            e.Handled = true;
        }
        else
        {
            CopyOnCtrlC(e, row.PrimaryFilePath);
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
            _detailPanelPendingOpen = false;
            if (wasOpen)
            {
                _detailHeight = DetailRow.Height;
                _processesFocus.Release();
                if (ProcessesGrid.Items.Count > 0)
                {
                    ProcessesGrid.ScrollIntoView(ProcessesGrid.Items[0]);
                }
            }

            DetailRow.MinHeight = 0;
            DetailRow.Height = new GridLength(0);
            DetailPanel.Visibility = DetailSplitter.Visibility = Visibility.Collapsed;
            return;
        }

        // 只有系统进程或未知 PID 代为写盘时才需要推测真正的来源
        FileOwnerColumn.Visibility = row.ProcessId is 4 or < 0 ? Visibility.Visible : Visibility.Collapsed;
        if (wasOpen)
        {
            return;
        }

        if (_deferDetailPanelOpen)
        {
            _detailPanelPendingOpen = true;
            return;
        }

        DetailRow.MinHeight = DetailMinHeight;
        DetailRow.Height = _detailHeight;
        DetailPanel.Visibility = DetailSplitter.Visibility = Visibility.Visible;
        Motion.SlideIn(DetailPanel, offsetY: 16);

        // 列表变矮后，刚选中的行可能被挤出可视区
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (!_isClosed && _viewModel.Processes.SelectedProcess is { } selected)
            {
                ProcessesGrid.ScrollIntoView(selected);
            }
        });
    }

    private void FlushPendingDetailPanel()
    {
        if (!_detailPanelPendingOpen || _isClosed)
        {
            return;
        }

        _detailPanelPendingOpen = false;
        UpdateDetailPanel(_viewModel.Processes.SelectedProcess);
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
        _viewModel.Processes.IsContextMenuOpen = true;
        _viewModel.Processes.IsOrderHeld = true;
        if (_detailPanelPendingOpen)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, FlushPendingDetailPanel);
        }
    }

    private void OnProcessesMenuClosed(object sender, RoutedEventArgs e)
    {
        _viewModel.Processes.IsContextMenuOpen = false;
        _pointerIdleTimer.Start();
    }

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
    /// 首次右键点击 ProcessesGrid 且明细面板收起时，暂缓展开明细面板直至菜单打开或右键松开，
    /// 避免表格瞬间变矮把鼠标下方的目标行挤走而导致右键菜单无法弹出。
    /// </summary>
    private void OnGridPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is DataGrid grid && (e.OriginalSource as DependencyObject).FindAncestor<DataGridRow>() is { } row)
        {
            bool deferDetail = ReferenceEquals(grid, ProcessesGrid) && !DetailPanel.IsVisible;
            if (deferDetail)
            {
                _deferDetailPanelOpen = true;
            }

            try
            {
                grid.SelectedItem = row.Item;
                row.Focus();
            }
            finally
            {
                _deferDetailPanelOpen = false;
            }
        }
    }

    private void OnProcessesGridPreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_detailPanelPendingOpen)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, FlushPendingDetailPanel);
        }
    }

    private void OnFilesGridContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if ((e.OriginalSource as DependencyObject).FindAncestor<DataGridRow>() is not null)
        {
            return;
        }

        e.Handled = e.CursorLeft >= 0 || FilesGrid.SelectedItem is null;
    }

    // ---------------------------------------------------------------- 其他

    private void OnLogsMenuOpened(object sender, RoutedEventArgs e) => _viewModel.ActivityLog.IsContextMenuOpen = true;

    private void OnLogsMenuClosed(object sender, RoutedEventArgs e) => _viewModel.ActivityLog.IsContextMenuOpen = false;

    private void OnToggleChartClick(object sender, RoutedEventArgs e) => _viewModel.Overview.IsChartExpanded = !_viewModel.Overview.IsChartExpanded;

    private void OnMoreClick(object sender, RoutedEventArgs e)
    {
        // 按钮贴着窗口右缘，菜单与它右对齐才不会伸出窗口之外；CustomPopupPlacementCallback 使用物理像素，需乘以当前 DPI 缩放
        var menu = MoreButton.ContextMenu!;
        double shadowOffsetPx = 12 * VisualTreeHelper.GetDpi(MoreButton).DpiScaleX;
        menu.PlacementTarget = MoreButton;
        menu.Placement = PlacementMode.Custom;
        menu.CustomPopupPlacementCallback = (popup, target, _) =>
            [new CustomPopupPlacement(new Point(target.Width - popup.Width + shadowOffsetPx, target.Height), PopupPrimaryAxis.Horizontal)];
        menu.IsOpen = true;
    }

    private void OnMoreMenuClosed(object sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu menu)
        {
            menu.Placement = PlacementMode.MousePoint;
            menu.CustomPopupPlacementCallback = null;
        }
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
}
