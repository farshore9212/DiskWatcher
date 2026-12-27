namespace DiskWatcher.Core.Diagnostics;

/// <summary>
/// 记录程序自身未预料到的异常。每次都写入诊断日志；同一错误只持久保存一次，
/// 否则每秒触发的定时器若持续报错，会把系统的事件日志刷满。
/// </summary>
/// <param name="appVersion">写进持久记录，便于对照是哪个版本出的错。</param>
/// <param name="persist">把一条记录保存到程序退出后仍能查看的地方；允许失败。</param>
public sealed class UnexpectedErrorLog(IDiagnosticsSink diagnostics, string appVersion, Action<string> persist)
{
    /// <summary>Windows 事件日志单条消息上限为 31839 个字符，超出时整条都写不进去。</summary>
    public const int MaxPersistedLength = 30_000;

    private readonly HashSet<string> _persisted = [];

    /// <param name="component">诊断日志中的组件名。</param>
    /// <param name="summary">发生了什么，例如“后台任务异常”。</param>
    public void Record(string component, string summary, Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        diagnostics.Log(DiagnosticSeverity.Error, component, $"{summary}：{exception}");

        lock (_persisted)
        {
            if (!_persisted.Add(SignatureOf(exception)))
            {
                return;
            }
        }

        string message = $"DiskWatcher {appVersion} {summary}：{exception}";
        try
        {
            persist(message.Length > MaxPersistedLength ? message[..MaxPersistedLength] : message);
        }
        catch (Exception ex)
        {
            // 记录错误的过程不能再引发新的崩溃
            diagnostics.Log(DiagnosticSeverity.Warning, component, $"写入 Windows 事件日志失败：{ex.Message}");
        }
    }

    /// <summary>用于判断两次异常是否为同一个错误。</summary>
    public static string SignatureOf(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return $"{exception.GetType().FullName}|{exception.TargetSite}|{exception.Message}";
    }
}
