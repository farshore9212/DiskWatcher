using DiskWatcher.Core.Models;
using DiskWatcher.Core.Services;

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

    /// <summary>自监听器创建以来各会话累计丢失的 ETW 事件数，重启会话不会归零。</summary>
    long EventsLost { get; }

    event Action<DiskIoEvent>? IoEventReceived;
    event Action<ProcessStartRecord>? ProcessStarted;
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
    /// <summary>后台读取到可执行文件的描述后触发，参数依次为映像路径与文件描述。</summary>
    event Action<string, string>? FileDescriptionResolved;

    ProcessIdentity Resolve(int processId, int threadId);
    void NotifyProcessStarted(ProcessStartRecord process);
    void NotifyProcessStopped(int processId);
    void NotifyThreadStopped(int threadId);
    void RefreshServiceCatalog();

    /// <summary>监控会话从停止态重新启动时清理易失的进程/线程/PPL 负缓存，防止暂停期间 PID 复用导致旧身份残留。</summary>
    void ResetVolatileCaches() { }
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

    /// <summary>列出当前正在运行、停止或重启指定服务时会被一并停止的依赖服务。</summary>
    Task<IReadOnlyList<DependentService>> GetActiveDependentServicesAsync(string serviceName, CancellationToken cancellationToken = default);

    Task<ActionResult> StopServiceAsync(string serviceName, CancellationToken cancellationToken = default);
    Task<ActionResult> RestartServiceAsync(string serviceName, CancellationToken cancellationToken = default);
}
