using System.Windows;
using DiskWatcher.Presentation;

namespace DiskWatcher.App.Infrastructure;

/// <summary>记住并恢复窗口的位置与大小。</summary>
internal static class WindowPlacementKeeper
{
    private const double TitleBarHeight = 30;

    /// <returns>窗口尚未显示过时返回 null。</returns>
    public static WindowPlacement? Capture(Window window)
    {
        var bounds = window.RestoreBounds;
        return bounds.IsEmpty
            ? null
            : new WindowPlacement(bounds.Left, bounds.Top, bounds.Width, bounds.Height, window.WindowState == WindowState.Maximized);
    }

    /// <summary>恢复上次的窗口位置。显示器可能已拔掉或改了分辨率，标题栏必须仍落在屏幕内，否则沿用默认的居中显示。</summary>
    public static void Restore(Window window, WindowPlacement? placement)
    {
        if (placement is null)
        {
            return;
        }

        var screen = new Rect(
            SystemParameters.VirtualScreenLeft,
            SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth,
            SystemParameters.VirtualScreenHeight);
        window.Width = Math.Clamp(placement.Width, window.MinWidth, Math.Max(window.MinWidth, screen.Width));
        window.Height = Math.Clamp(placement.Height, window.MinHeight, Math.Max(window.MinHeight, screen.Height));

        var titleBar = new Rect(placement.Left + window.Width / 4, placement.Top, window.Width / 2, TitleBarHeight);
        if (screen.Contains(titleBar))
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = placement.Left;
            window.Top = placement.Top;
        }

        if (placement.IsMaximized)
        {
            window.WindowState = WindowState.Maximized;
        }
    }
}
