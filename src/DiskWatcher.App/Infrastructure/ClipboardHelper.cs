using System.Runtime.InteropServices;
using System.Windows;

namespace DiskWatcher.App.Infrastructure;

/// <summary>
/// 剪贴板写入。剪贴板是全系统独占资源，被远程桌面、剪贴板管理器等占用时 WPF 在内部重试后仍会抛出异常。
/// </summary>
internal static class ClipboardHelper
{
    public static bool TrySetText(string text)
    {
        try
        {
            Clipboard.SetText(text);
            return true;
        }
        catch (ExternalException)
        {
            return false;
        }
    }

    public static void SetTextOrWarn(Window owner, string text)
    {
        if (!TrySetText(text))
        {
            MessageBox.Show(owner, "复制失败：剪贴板正被其他程序占用，请稍后重试。", "DiskWatcher", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
