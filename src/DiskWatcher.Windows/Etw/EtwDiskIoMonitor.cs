using DiskWatcher.Core.Diagnostics;
using DiskWatcher.Core.Interfaces;
using DiskWatcher.Core.Models;
using Microsoft.Diagnostics.Tracing.Session;

namespace DiskWatcher.Windows.Etw;

/// <summary>
/// 实时 ETW 内核磁盘 / 文件监控器，负责会话的启停、残留会话清理与丢包统计。
/// 单个会话的全部状态都封装在 <see cref="KernelTraceSession"/> 中，因此旧会话即使迟迟没有退出，也不会影响新会话。
/// </summary>
public sealed class EtwDiskIoMonitor : IDiskIoMonitor
{
    public const string SessionName = "DiskWatcher-Kernel-Session";

    /// <summary>串行化 Start / Stop；事件泵线程从不获取该锁，因此等待其退出时不会互相死锁。</summary>
    private readonly object _lifecycleLock = new();

    private static readonly TimeSpan PumpExitTimeout = TimeSpan.FromSeconds(2);

    /// <summary>保护丢包数在会话结束时的转移，使 <see cref="EventsLost"/> 单调不减。</summary>
    private readonly object _lostEventsLock = new();

    private readonly IDiagnosticsSink? _diagnostics;

    private volatile KernelTraceSession? _session;
    private volatile IoEventSource _activeSource = IoEventSource.PhysicalDisk;
    private long _eventsLostInEndedSessions;

    public bool IsRunning => _session is not null;
    public IoEventSource ActiveSource => _activeSource;

    public long EventsLost
    {
        get
        {
            lock (_lostEventsLock)
            {
                return _eventsLostInEndedSessions + (_session?.QueryEventsLost() ?? 0);
            }
        }
    }

    public event Action<DiskIoEvent>? IoEventReceived;
    public event Action<ProcessStartRecord>? ProcessStarted;
    public event Action<int>? ProcessStopped;
    public event Action<int>? ThreadStopped;
    public event Action<string>? MonitorError;
    public event Action<string>? MonitorStoppedUnexpectedly;

    public EtwDiskIoMonitor(IDiagnosticsSink? diagnostics = null)
    {
        _diagnostics = diagnostics;
    }

    public void Start(IoEventSource source = IoEventSource.PhysicalDisk)
    {
        lock (_lifecycleLock)
        {
            if (_session is not null)
            {
                if (_activeSource == source)
                {
                    return;
                }

                StopLocked();
            }

            if (TraceEventSession.IsElevated() != true)
            {
                MonitorError?.Invoke("未获取到管理员权限，无法开启 Windows 内核 ETW 磁盘追踪。请右键“以管理员身份运行” DiskWatcher。");
                return;
            }

            CleanupStaleSession();

            KernelTraceSession? session = null;
            try
            {
                session = new KernelTraceSession(SessionName, source, new KernelTraceSession.Callbacks(
                    OnIoEvent: ioEvent => IoEventReceived?.Invoke(ioEvent),
                    OnProcessStarted: process => ProcessStarted?.Invoke(process),
                    OnProcessStopped: processId => ProcessStopped?.Invoke(processId),
                    OnThreadStopped: threadId => ThreadStopped?.Invoke(threadId),
                    OnEndedUnexpectedly: OnSessionEndedUnexpectedly), _diagnostics);

                // 必须先发布再启动泵线程，否则会话立即中断时 OnSessionEndedUnexpectedly 会找不到它
                _activeSource = source;
                _session = session;
                session.StartPump();

                _diagnostics?.Log(DiagnosticSeverity.Info, "ETW", $"ETW 会话 {SessionName} 已启动（模式：{source}，缓冲 {KernelTraceSession.BufferSizeMegabytes} MB）。");
            }
            catch (Exception ex)
            {
                _session = null;
                session?.Stop(PumpExitTimeout);
                MonitorError?.Invoke(ex is UnauthorizedAccessException
                    ? "访问被拒绝：启动 ETW 内核会话需要管理员权限。"
                    : $"启动 ETW 内核磁盘监控失败：{ex.Message}");
            }
        }
    }

    public void Stop()
    {
        lock (_lifecycleLock)
        {
            StopLocked();
        }
    }

    public void Dispose() => Stop();

    private void StopLocked()
    {
        if (_session is not { } session)
        {
            return;
        }

        if (!session.TryBeginEnd())
        {
            // 泵线程已发现会话中断并正在自行收尾；必须等它完成，否则它按名称停止会话时会误停随后启动的新会话
            session.WaitForPumpExit(PumpExitTimeout);
            return;
        }

        DetachSession(session);
        if (!session.Stop(PumpExitTimeout))
        {
            _diagnostics?.Log(DiagnosticSeverity.Warning, "ETW", "旧 ETW 会话的事件线程未能及时退出，其后续事件将被忽略。");
        }
    }

    /// <summary>在泵线程上调用：先更新状态再通知上层，保证上层在回调中看到的 IsRunning 已是 false。</summary>
    private void OnSessionEndedUnexpectedly(KernelTraceSession session, Exception? error)
    {
        DetachSession(session);
        session.Stop(PumpExitTimeout);

        if (error is null)
        {
            MonitorStoppedUnexpectedly?.Invoke("ETW 内核监控会话已意外停止（可能被其他系统工具外部中止），请点击“开始监控”重新启动。");
        }
        else
        {
            MonitorError?.Invoke($"ETW 事件流异常中断：{error.Message}");
        }
    }

    private void DetachSession(KernelTraceSession session)
    {
        lock (_lostEventsLock)
        {
            _eventsLostInEndedSessions += session.QueryEventsLost();
            if (ReferenceEquals(_session, session))
            {
                _session = null;
            }
        }
    }

    private void CleanupStaleSession()
    {
        try
        {
            using var existing = TraceEventSession.GetActiveSession(SessionName);
            if (existing is not null)
            {
                existing.Stop(noThrow: true);
                _diagnostics?.Log(DiagnosticSeverity.Info, "ETW", $"已清理历史遗留的 ETW 会话：{SessionName}。");
            }
        }
        catch (Exception ex)
        {
            _diagnostics?.Log(DiagnosticSeverity.Warning, "ETW", $"检查历史遗留会话失败：{ex.Message}");
        }
    }
}
