using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace DiskWatcher.App.Infrastructure;

/// <summary>通知区域图标。WPF 没有提供，为此引入整个 WinForms 又会明显增大体积，因此直接调用系统接口。</summary>
internal sealed class TrayIcon : IDisposable
{
    private const uint IconId = 1;
    private const int CallbackMessage = 0x8001; // WM_APP + 1
    private const int WM_CONTEXTMENU = 0x007B;
    private const int NIN_SELECT = 0x0400;
    private const int NIN_KEYSELECT = 0x0401;
    private const uint NIM_ADD = 0;
    private const uint NIM_MODIFY = 1;
    private const uint NIM_DELETE = 2;
    private const uint NIM_SETVERSION = 4;
    private const uint NIF_MESSAGE = 0x01;
    private const uint NIF_ICON = 0x02;
    private const uint NIF_TIP = 0x04;
    private const uint NIF_INFO = 0x10;
    private const uint NIF_SHOWTIP = 0x80;
    private const uint NIIF_INFO = 0x01;
    private const uint NIIF_WARNING = 0x02;
    private const uint NOTIFYICON_VERSION_4 = 4;
    private const uint MSGFLT_ALLOW = 1;

    /// <summary>资源管理器重启后会广播此消息，原有图标已全部丢失，需要重新添加。</summary>
    private static readonly uint TaskbarCreatedMessage = RegisterWindowMessage("TaskbarCreated");

    private readonly HwndSource _source;
    private IntPtr _icon;
    private string _tip = string.Empty;
    private bool _isVisible;

    /// <summary>单击图标，或用键盘选中后按 Enter / 空格。</summary>
    public event Action? Activated;

    /// <summary>右键单击图标，或按键盘上的菜单键；参数为系统提供的屏幕物理像素锚点。</summary>
    public event Action<int, int>? MenuRequested;

    /// <summary>资源管理器重启后未能重新添加托盘图标，调用方应恢复主窗口以免用户失去入口。</summary>
    public event Action? RestoreFailed;

    public TrayIcon(HwndSource source)
    {
        _source = source;
        _source.AddHook(WndProc);
        if (Environment.ProcessPath is { } path && ExtractIconEx(path, 0, IntPtr.Zero, out _icon, 1) == 0)
        {
            _icon = IntPtr.Zero;
        }

        // 本程序以管理员身份运行，系统默认会拦截来自普通权限的资源管理器的广播
        if (TaskbarCreatedMessage != 0)
        {
            ChangeWindowMessageFilterEx(source.Handle, TaskbarCreatedMessage, MSGFLT_ALLOW, IntPtr.Zero);
        }
    }

    /// <returns>没有任务栏（例如资源管理器未运行）时返回 false，此时不应隐藏窗口。</returns>
    public bool Show(string tip)
    {
        _tip = tip;
        var data = CreateData(NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP);
        _isVisible = Shell_NotifyIcon(NIM_ADD, ref data) || Shell_NotifyIcon(NIM_MODIFY, ref data);
        if (_isVisible)
        {
            data.uVersion = NOTIFYICON_VERSION_4;
            Shell_NotifyIcon(NIM_SETVERSION, ref data);
        }

        return _isVisible;
    }

    public void SetTip(string tip)
    {
        if (_isVisible && tip != _tip)
        {
            _tip = tip;
            var data = CreateData(NIF_TIP | NIF_SHOWTIP);
            Shell_NotifyIcon(NIM_MODIFY, ref data);
        }
    }

    public void Notify(string title, string message, bool isWarning = false)
    {
        if (!_isVisible)
        {
            return;
        }

        var data = CreateData(NIF_INFO);
        data.szInfoTitle = Truncate(title, 63);
        data.szInfo = Truncate(message, 255);
        data.dwInfoFlags = isWarning ? NIIF_WARNING : NIIF_INFO;
        Shell_NotifyIcon(NIM_MODIFY, ref data);
    }

    public void Hide()
    {
        if (_isVisible)
        {
            _isVisible = false;
            var data = CreateData(0);
            Shell_NotifyIcon(NIM_DELETE, ref data);
        }
    }

    public void Dispose()
    {
        Hide();
        _source.RemoveHook(WndProc);
        IntPtr icon = Interlocked.Exchange(ref _icon, IntPtr.Zero);
        if (icon != IntPtr.Zero)
        {
            DestroyIcon(icon);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == CallbackMessage)
        {
            handled = true;
            switch ((int)(lParam.ToInt64() & 0xFFFF))
            {
                case NIN_SELECT or NIN_KEYSELECT:
                    Activated?.Invoke();
                    break;
                case WM_CONTEXTMENU:
                    long coords = wParam.ToInt64();
                    int x = unchecked((short)(coords & 0xFFFF));
                    int y = unchecked((short)((coords >> 16) & 0xFFFF));
                    MenuRequested?.Invoke(x, y);
                    break;
            }
        }
        else if (TaskbarCreatedMessage != 0 && (uint)msg == TaskbarCreatedMessage && _isVisible)
        {
            if (!Show(_tip))
            {
                RestoreFailed?.Invoke();
            }
        }

        return IntPtr.Zero;
    }

    private NOTIFYICONDATA CreateData(uint flags) => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd = _source.Handle,
        uID = IconId,
        uFlags = flags,
        uCallbackMessage = CallbackMessage,
        hIcon = _icon,
        szTip = Truncate(_tip, 127),
        szInfo = string.Empty,
        szInfoTitle = string.Empty
    };

    private static string Truncate(string text, int maxLength) => text.Length <= maxLength ? text : string.Concat(text.AsSpan(0, maxLength - 1), "…");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIcon(uint message, ref NOTIFYICONDATA data);

    [DllImport("shell32.dll", EntryPoint = "ExtractIconExW", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(string file, int index, IntPtr largeIcons, out IntPtr smallIcon, uint count);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr icon);

    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string message);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeWindowMessageFilterEx(IntPtr window, uint message, uint action, IntPtr filterStatus);
}
