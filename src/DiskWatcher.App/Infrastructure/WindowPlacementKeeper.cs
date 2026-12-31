using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using DiskWatcher.Presentation;

namespace DiskWatcher.App.Infrastructure;

/// <summary>记住并恢复窗口的位置与大小。</summary>
internal static class WindowPlacementKeeper
{
    private const double TitleBarHeight = 30;
    private const uint SwShowMinimized = 2;
    private const uint SwShowMaximized = 3;
    private const uint WpfRestoreToMaximized = 0x0002;

    /// <returns>窗口尚未显示过时返回 null。</returns>
    public static WindowPlacement? Capture(Window window)
    {
        var bounds = window.RestoreBounds;
        return bounds.IsEmpty
            ? null
            : new WindowPlacement(bounds.Left, bounds.Top, bounds.Width, bounds.Height, IsRestoredToMaximized(window));
    }

    /// <summary>
    /// 恢复上次的窗口位置。显示器可能已拔掉、改了分辨率或呈 L 形排列，
    /// 标题栏必须落在某个真实显示器的工作区内，否则沿用默认的居中显示。
    /// 返回是否应在 <see cref="Window.OnSourceInitialized"/> 末尾最大化。
    /// </summary>
    public static bool Restore(Window window, WindowPlacement? placement)
    {
        if (placement is null || !IsValidPlacement(placement))
        {
            return false;
        }

        var workAreas = GetMonitorWorkAreas();
        var titleBar = new Rect(placement.Left + placement.Width / 4, placement.Top, placement.Width / 2, TitleBarHeight);
        if (FindMatchingWorkArea(titleBar, workAreas) is { } matched)
        {
            window.Width = Math.Clamp(placement.Width, window.MinWidth, Math.Max(window.MinWidth, matched.Width));
            window.Height = Math.Clamp(placement.Height, window.MinHeight, Math.Max(window.MinHeight, matched.Height));
            window.WindowStartupLocation = WindowStartupLocation.Manual;

            double maxLeft = matched.Right - 100;
            double minLeft = Math.Min(maxLeft, matched.Left - window.Width + 100);
            window.Left = Math.Clamp(placement.Left, minLeft, maxLeft);
            window.Top = Math.Clamp(placement.Top, matched.Top, Math.Max(matched.Top, matched.Bottom - TitleBarHeight));
        }
        else
        {
            var primary = SystemParameters.WorkArea;
            window.Width = Math.Clamp(placement.Width, window.MinWidth, Math.Max(window.MinWidth, primary.Width));
            window.Height = Math.Clamp(placement.Height, window.MinHeight, Math.Max(window.MinHeight, primary.Height));
        }

        return placement.IsMaximized;
    }

    private static bool IsValidPlacement(WindowPlacement placement) =>
        double.IsFinite(placement.Left) &&
        double.IsFinite(placement.Top) &&
        double.IsFinite(placement.Width) &&
        double.IsFinite(placement.Height) &&
        placement.Width > 0 &&
        placement.Height > 0;

    private static bool IsRestoredToMaximized(Window window)
    {
        if (window.WindowState == WindowState.Maximized)
        {
            return true;
        }

        IntPtr handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
        {
            return false;
        }

        var placement = new WINDOWPLACEMENT { Length = (uint)Marshal.SizeOf<WINDOWPLACEMENT>() };
        if (!GetWindowPlacement(handle, ref placement))
        {
            return false;
        }

        return placement.ShowCmd == SwShowMaximized ||
               (placement.ShowCmd == SwShowMinimized && (placement.Flags & WpfRestoreToMaximized) != 0);
    }

    private static Rect? FindMatchingWorkArea(Rect titleBar, IReadOnlyList<Rect> workAreas)
    {
        double minVisibleWidth = Math.Min(100, titleBar.Width);
        foreach (var workArea in workAreas)
        {
            var visible = Rect.Intersect(workArea, titleBar);
            if (!visible.IsEmpty &&
                visible.Width >= minVisibleWidth &&
                visible.Height >= TitleBarHeight / 2 &&
                titleBar.Top >= workArea.Top - 8)
            {
                return workArea;
            }
        }

        return null;
    }

    private static List<Rect> GetMonitorWorkAreas()
    {
        var areas = new List<Rect>();
        uint dpi = GetDpiForSystem();
        double scale = dpi > 0 ? dpi / 96.0 : 1.0;

        bool Callback(IntPtr monitor, IntPtr hdc, IntPtr rectPtr, IntPtr data)
        {
            var info = new MONITORINFO { Size = (uint)Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                var work = info.Work;
                double width = (work.Right - work.Left) / scale;
                double height = (work.Bottom - work.Top) / scale;
                if (width > 0 && height > 0)
                {
                    areas.Add(new Rect(work.Left / scale, work.Top / scale, width, height));
                }
            }

            return true;
        }

        _ = EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, Callback, IntPtr.Zero);
        if (areas.Count == 0)
        {
            areas.Add(SystemParameters.WorkArea);
        }

        return areas;
    }

    private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr hdc, IntPtr rectPtr, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPLACEMENT
    {
        public uint Length;
        public uint Flags;
        public uint ShowCmd;
        public POINT MinPosition;
        public POINT MaxPosition;
        public RECT NormalPosition;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public uint Size;
        public RECT Monitor;
        public RECT Work;
        public uint Flags;
    }

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowPlacement(IntPtr hWnd, ref WINDOWPLACEMENT lpwndpl);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetDpiForSystem();
}
