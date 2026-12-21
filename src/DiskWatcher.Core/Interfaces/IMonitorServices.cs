using DiskWatcher.Core.Models;

namespace DiskWatcher.Core.Interfaces;

/// <summary>
/// 枚举本机物理硬盘与逻辑卷拓扑。
/// </summary>
public interface IDiskTopologyProvider
{
    IReadOnlyList<DiskInfo> GetDisks();
}

/// <summary>
/// 实时内核磁盘/文件 I/O 事件监听器。
/// </summary>
public interface IDiskIoMonitor : IDisposable
{
    bool IsRunning { get; }
    IoEventSource ActiveSource { get; }
    long EventsLost { get; }

    event Action<DiskIoEvent>? IoEventReceived;
    event Action<int, string>? ProcessStarted;
    event Action<int>? ProcessStopped;
    event Action<int>? ThreadStopped;
    event Action<string>? MonitorError;
    event Action<string>? MonitorStoppedUnexpectedly;

    void Start(IoEventSource source = IoEventSource.PhysicalDisk);
    void Stop();
}

/// <summary>
/// 根据 PID 与发起 I/O 的线程 ID 解析进程与 Windows 服务元数据。
/// </summary>
public interface IProcessMetadataResolver
{
    ProcessIdentity Resolve(int processId, int threadId);
    void NotifyProcessStarted(int processId, string processName);
    void NotifyProcessStopped(int processId);
    void NotifyThreadStopped(int threadId);
    void RefreshServiceCatalog();
}

/// <summary>
/// 操作执行结果。
/// </summary>
public readonly record struct ActionResult(bool Success, string Message);

/// <summary>
/// 对进程与 Windows 服务执行快捷管理操作。
/// </summary>
public interface IProcessActionService
{
    ActionResult OpenFileLocation(string path);
    ActionResult TerminateProcess(ProcessIdentity identity);
    Task<ActionResult> StopServiceAsync(string serviceName, CancellationToken cancellationToken = default);
    Task<ActionResult> RestartServiceAsync(string serviceName, CancellationToken cancellationToken = default);
}
