using System.Windows;
using DiskWatcher.Core.Diagnostics;

namespace DiskWatcher.App.Infrastructure;

/// <summary>界面线程以外的异常兜底：后台任务的异常默认会被悄悄丢弃，后台线程的异常会让程序直接消失。</summary>
internal static class BackgroundErrorHandler
{
    private static int _attached;
    private static int _isCrashing;

    /// <param name="releaseSystemResources">程序终止前释放系统不会自动回收的资源；在出错的线程上调用，不能等待其他线程。</param>
    public static void Attach(UnexpectedErrorLog errorLog, Action releaseSystemResources)
    {
        if (Interlocked.Exchange(ref _attached, 1) != 0)
        {
            return;
        }

        // 任务被回收时才触发，因此记录时间可能比出错时间晚；已记录并标记观察，程序照常运行
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            foreach (var exception in e.Exception.Flatten().InnerExceptions)
            {
                errorLog.Record("App", "后台任务异常", exception);
            }

            e.SetObserved();
        };

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception exception)
            {
                OnCrashing(errorLog, releaseSystemResources, exception);
            }
        };
    }

    /// <summary>
    /// 本方法返回后程序就会终止。.NET 运行时随后也会写一条事件日志，但用户可能不关提示框就结束进程，
    /// 那样它就写不成了，因此记录与清理都在弹窗之前完成。
    /// </summary>
    private static void OnCrashing(UnexpectedErrorLog errorLog, Action releaseSystemResources, Exception exception)
    {
        errorLog.Record("App", "后台线程异常，程序终止", exception);
        if (Interlocked.Exchange(ref _isCrashing, 1) != 0)
        {
            return;
        }

        try
        {
            releaseSystemResources();
        }
        catch
        {
            // 崩溃前清理失败时仍需展示错误提示，不能掩盖原始异常
        }

        MessageBox.Show(
            $"发生未预期错误，DiskWatcher 需要关闭：{exception.Message}\n\n"
                + "详细信息已写入 Windows 事件日志：打开“事件查看器”，在“Windows 日志 → 应用程序”中查找来源为 .NET Runtime 的错误。",
            "DiskWatcher 错误",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
    }
}
