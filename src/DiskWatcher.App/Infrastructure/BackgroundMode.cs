using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Threading;
using DiskWatcher.Core.Formatting;
using DiskWatcher.Presentation.ViewModels;

namespace DiskWatcher.App.Infrastructure;

/// <summary>窗口隐藏后继续在后台监控：在通知区域显示当前速率，并在监控中断时提醒。</summary>
internal sealed class BackgroundMode : IDisposable
{
    private readonly Window _window;
    private readonly MainViewModel _viewModel;
    private readonly TrayIcon _icon;
    private readonly ContextMenu _menu;
    private readonly DispatcherTimer _tipTimer;
    private bool _hasIntroduced;

    /// <param name="exit">用户从图标菜单中选择“退出”。</param>
    public BackgroundMode(Window window, HwndSource source, MainViewModel viewModel, Action exit)
    {
        _window = window;
        _viewModel = viewModel;
        _icon = new TrayIcon(source);
        _icon.Activated += Restore;
        _icon.MenuRequested += OpenMenu;
        _icon.RestoreFailed += Restore;
        _menu = CreateMenu(exit);
        _tipTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
        _tipTimer.Tick += (_, _) => _icon.SetTip(CreateTip());
        _viewModel.Session.PropertyChanged += OnSessionPropertyChanged;
    }

    /// <returns>系统没有通知区域时返回 false，窗口保持不变：隐藏后用户将无从找回。</returns>
    public bool TryHide()
    {
        if (!_icon.Show(CreateTip()))
        {
            return false;
        }

        _window.Hide();
        _viewModel.IsInBackground = true;
        _tipTimer.Start();
        if (!_hasIntroduced)
        {
            _hasIntroduced = true;
            _icon.Notify("DiskWatcher 仍在后台监控", "单击此图标可重新打开窗口，右键单击可退出。");
        }

        return true;
    }

    public void Restore()
    {
        if (!_viewModel.IsInBackground)
        {
            return;
        }

        _tipTimer.Stop();
        _icon.Hide();
        _viewModel.IsInBackground = false;
        _window.Show();
        _window.Activate();
    }

    public void Dispose()
    {
        _tipTimer.Stop();
        _menu.IsOpen = false;
        _icon.Activated -= Restore;
        _icon.MenuRequested -= OpenMenu;
        _icon.RestoreFailed -= Restore;
        _viewModel.Session.PropertyChanged -= OnSessionPropertyChanged;
        _viewModel.IsInBackground = false;
        _icon.Dispose();
    }

    private ContextMenu CreateMenu(Action exit)
    {
        var open = new MenuItem { Header = "打开 DiskWatcher", FontWeight = FontWeights.SemiBold };
        open.Click += (_, _) => Restore();
        var toggle = new MenuItem { Command = _viewModel.Session.ToggleCommand };
        var quit = new MenuItem { Header = "退出" };
        quit.Click += (_, _) => exit();

        var menu = new ContextMenu { Placement = PlacementMode.MousePoint, Items = { open, toggle, new Separator(), quit } };
        menu.Opened += (_, _) => toggle.Header = _viewModel.Session.IsMonitoring ? "暂停监控" : "开始监控";
        return menu;
    }

    private void OpenMenu(int screenX, int screenY)
    {
        bool nearCursor = GetCursorPos(out var cursor) &&
            Math.Abs(cursor.X - screenX) <= 16 &&
            Math.Abs(cursor.Y - screenY) <= 16;

        if (nearCursor)
        {
            _menu.Placement = PlacementMode.MousePoint;
            _menu.HorizontalOffset = 0;
            _menu.VerticalOffset = 0;
        }
        else
        {
            uint dpi = GetDpiForSystem();
            double scale = dpi > 0 ? dpi / 96.0 : 1.0;
            _menu.Placement = PlacementMode.AbsolutePoint;
            _menu.HorizontalOffset = screenX / scale;
            _menu.VerticalOffset = screenY / scale;
        }

        _menu.IsOpen = true;

        // 只有前台窗口才会在用户点击别处时收到通知；不这样做，菜单会一直停留在屏幕上
        if (PresentationSource.FromVisual(_menu) is HwndSource popup)
        {
            SetForegroundWindow(popup.Handle);
        }
    }

    private string CreateTip()
    {
        var overview = _viewModel.Overview;
        return _viewModel.Session.IsMonitoring
            ? $"DiskWatcher\n读取 {ByteRateFormatter.FormatBytesPerSec(overview.TotalReadBytesPerSec)}\n写入 {ByteRateFormatter.FormatBytesPerSec(overview.TotalWriteBytesPerSec)}"
            : $"DiskWatcher\n{_viewModel.Session.Caption}";
    }

    private void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MonitoringSessionViewModel.ErrorMessage) && _viewModel is { IsInBackground: true, Session.ErrorMessage: { } error })
        {
            _icon.Notify("监控已中断", error, isWarning: true);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT point);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();
}
