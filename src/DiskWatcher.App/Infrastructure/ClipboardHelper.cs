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
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        bool succeeded = TrySetText(text);
        if (button.Tag is FeedbackState active)
        {
            active.Timer.Stop();
            ApplyFeedback(button, succeeded);
            active.Timer.Start();
            return;
        }

        object original = button.Content;
        object? originalToolTip = button.ToolTip;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.6) };
        var state = new FeedbackState(original, originalToolTip, timer);
        button.Tag = state;
        ApplyFeedback(button, succeeded);

        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (ReferenceEquals(button.Tag, state))
            {
                button.Content = state.OriginalContent;
                button.ToolTip = state.OriginalToolTip;
                button.Tag = null;
            }
        };
        timer.Start();
    }

    private static void ApplyFeedback(Button button, bool succeeded)
    {
        button.Content = succeeded ? SuccessGlyph : FailureGlyph;
        button.ToolTip = succeeded ? "已复制" : "复制失败：剪贴板正被其他程序占用，请稍后重试";
    }

    private sealed class FeedbackState(object originalContent, object? originalToolTip, DispatcherTimer timer)
    {
        public object OriginalContent { get; } = originalContent;
        public object? OriginalToolTip { get; } = originalToolTip;
        public DispatcherTimer Timer { get; } = timer;
    }
}
