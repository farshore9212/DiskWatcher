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
    private volatile bool _crashing;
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
            if (_crashing)
            {
                return;
            }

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

    /// <summary>
    /// 程序即将因异常终止时调用：不停止会话的话，它会在进程消失后继续占用系统资源。
    /// 出错的线程可能正持有任意锁，因此不加锁、不等待泵线程，也不释放资源，只让系统停掉会话。
    /// </summary>
    public void StopBeforeCrash()
    {
        _crashing = true;
        if (_session is { } session)
        {
            // 抢先收尾，泵线程就不会上报“监控被中断”，否则界面会自动把会话重新建起来
            session.TryBeginEnd();
            StopSessionByName();
        }
    }

    private void StopLocked()
    {
        if (_session is not { } session)
        {
            return;
        }

        if (!session.TryBeginEnd())
        {
            // 泵线程已发现会话中断并正在自行收尾；无论是否超时都先解绑当前会话引用，避免 Stop() 返回后 IsRunning 仍为 true
            DetachSession(session);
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
        bool wasCurrent = DetachSession(session);
        if (wasCurrent)
        {
            session.Stop(PumpExitTimeout);
        }
        else
        {
            // 已有新会话接管同名会话时，仅释放旧对象而不按名称 Stop，避免误杀新会话
            session.Dispose();
        }

        if (error is null)
        {
            MonitorStoppedUnexpectedly?.Invoke("监控被中断，可能是其他系统工具停掉了它的监控会话。");
        }
        else
        {
            MonitorError?.Invoke($"ETW 事件流异常中断：{error.Message}");
        }
    }

    private bool DetachSession(KernelTraceSession session)
    {
        lock (_lostEventsLock)
        {
            if (!ReferenceEquals(_session, session))
            {
                return false;
            }

            _eventsLostInEndedSessions += session.QueryEventsLost();
            _session = null;
            return true;
        }
    }

    private void CleanupStaleSession()
    {
        if (StopSessionByName())
        {
            _diagnostics?.Log(DiagnosticSeverity.Info, "ETW", $"已清理历史遗留的 ETW 会话：{SessionName}。");
        }
    }

    /// <returns>存在同名会话并已要求系统停止时为 true。</returns>
    private bool StopSessionByName()
    {
        try
        {
            using var existing = TraceEventSession.GetActiveSession(SessionName);
            existing?.Stop(noThrow: true);
            return existing is not null;
        }
        catch (Exception ex)
        {
            _diagnostics?.Log(DiagnosticSeverity.Warning, "ETW", $"按名称停止 ETW 会话失败：{ex.Message}");
            return false;
        }
    }
}
