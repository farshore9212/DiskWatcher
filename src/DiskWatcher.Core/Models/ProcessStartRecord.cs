namespace DiskWatcher.Core.Models;

/// <summary>
/// ETW 进程启动事件携带的信息。短命进程往往在消费线程解析前就已退出，此时只能依靠这份记录还原其身份。
/// </summary>
/// <param name="ImageName">映像文件名，例如 "git.exe"。</param>
/// <param name="ImagePath">映像完整路径；ETW 未提供且无法从命令行可靠推断时为 null。</param>
public sealed record ProcessStartRecord(
    int ProcessId,
    int ParentProcessId,
    string ImageName,
    string? ImagePath,
    string? CommandLine,
    DateTimeOffset StartedAtUtc);
