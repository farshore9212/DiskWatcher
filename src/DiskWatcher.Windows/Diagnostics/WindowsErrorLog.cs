using System.Diagnostics;

namespace DiskWatcher.Windows.Diagnostics;

/// <summary>
/// 把程序错误写入 Windows 事件日志（“Windows 日志 → 应用程序”）。
/// 不写日志文件：本程序以管理员身份运行，往普通用户可写的目录写文件可能被利用来提权。
/// </summary>
public static class WindowsErrorLog
{
    /// <summary>
    /// 借用系统已注册的来源，与 .NET 运行时记录崩溃时用的来源和编号相同：不必为免安装的程序在注册表中登记新来源，
    /// 事件查看器也能正常显示内容。
    /// </summary>
    public const string SourceName = ".NET Runtime";
    public const int EventId = 1026;

    public static void Write(string message) =>
        EventLog.WriteEntry(SourceName, message, EventLogEntryType.Error, EventId);
}
