using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace DiskWatcher.App.Infrastructure;

/// <summary>
/// 剪贴板写入。剪贴板是全系统独占资源，被远程桌面、剪贴板管理器等占用时 WPF 在内部重试后仍会抛出异常。
/// </summary>
internal static class ClipboardHelper
{
    private const string SuccessGlyph = "\uE73E";
    private const string FailureGlyph = "\uE783";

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

    /// <summary>复制，并让图标按钮短暂变为对勾（或警示符号）作为反馈；对话框内没有浮层提示可用。</summary>
    public static void CopyWithFeedback(Button button, string? text)
    {
        // 反馈期间再次单击时，按钮上显示的已不是原图标
        if (string.IsNullOrWhiteSpace(text) || button.Tag is not null)
        {
            return;
        }

        bool succeeded = TrySetText(text);
        object original = button.Content;
        object? originalToolTip = button.ToolTip;
        button.Tag = original;
        button.Content = succeeded ? SuccessGlyph : FailureGlyph;
        button.ToolTip = succeeded ? "已复制" : "复制失败：剪贴板正被其他程序占用，请稍后重试";

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.6) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            button.Content = original;
            button.ToolTip = originalToolTip;
            button.Tag = null;
        };
        timer.Start();
    }
}
