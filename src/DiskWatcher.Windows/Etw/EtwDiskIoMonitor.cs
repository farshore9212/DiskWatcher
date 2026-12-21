using DiskWatcher.Core.Interfaces;
using DiskWatcher.Core.Models;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Parsers.Kernel;
using Microsoft.Diagnostics.Tracing.Session;

namespace DiskWatcher.Windows.Etw;

/// <summary>
/// 基于 Microsoft.Diagnostics.Tracing.TraceEvent 的实时 ETW 内核磁盘/文件监控器。
/// 使用独立会话名（EVENT_TRACE_SYSTEM_LOGGER_MODE），避免与系统资源监视器抢占单一的 NT Kernel Logger。
/// </summary>
public sealed class EtwDiskIoMonitor : IDiskIoMonitor
{
    public const string SessionName = "DiskWatcher-Kernel-Session";

    private readonly object _lifecycleLock = new();
    private TraceEventSession? _session;
    private Thread? _processingThread;
    private volatile bool _isRunning;
    private volatile IoEventSource _activeSource = IoEventSource.PhysicalDisk;

    public bool IsRunning => _isRunning;
    public IoEventSource ActiveSource => _activeSource;

    public event Action<DiskIoEvent>? IoEventReceived;
    public event Action<int, string>? ProcessStarted;
    public event Action<int>? ProcessStopped;
    public event Action<string>? MonitorError;

    public void Start(IoEventSource source = IoEventSource.PhysicalDisk)
    {
        lock (_lifecycleLock)
        {
            if (_isRunning)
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

            try
            {
                var session = new TraceEventSession(SessionName)
                {
                    StopOnDispose = true,
                    BufferSizeMB = 64
                };

                var keywords =
                    KernelTraceEventParser.Keywords.DiskIO |
                    KernelTraceEventParser.Keywords.DiskFileIO |
                    KernelTraceEventParser.Keywords.FileIOInit |
                    KernelTraceEventParser.Keywords.Process |
                    KernelTraceEventParser.Keywords.Thread;

                if (source == IoEventSource.LogicalFile)
                {
                    keywords |= KernelTraceEventParser.Keywords.FileIO;
                }

                session.EnableKernelProvider(keywords);

                var kernel = session.Source.Kernel;
                kernel.ProcessStart += OnProcessStart;
                kernel.ProcessStop += OnProcessStop;

                if (source == IoEventSource.PhysicalDisk)
                {
                    kernel.DiskIORead += OnDiskIoRead;
                    kernel.DiskIOWrite += OnDiskIoWrite;
                }
                else
                {
                    kernel.FileIORead += OnFileIoRead;
                    kernel.FileIOWrite += OnFileIoWrite;
                }

                _session = session;
                _activeSource = source;
                _isRunning = true;

                _processingThread = new Thread(() => RunEventLoop(session))
                {
                    Name = "DiskWatcher-ETW-Pump",
                    IsBackground = true,
                    Priority = ThreadPriority.AboveNormal
                };
                _processingThread.Start();
            }
            catch (UnauthorizedAccessException)
            {
                MonitorError?.Invoke("访问被拒绝：启动 ETW 内核会话需要管理员权限。");
                StopLocked();
            }
            catch (Exception ex)
            {
                MonitorError?.Invoke($"启动 ETW 内核磁盘监控失败：{ex.Message}");
                StopLocked();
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

    public void Dispose()
    {
        Stop();
    }

    private void RunEventLoop(TraceEventSession session)
    {
        try
        {
            session.Source.Process();
        }
        catch (Exception ex)
        {
            if (_isRunning)
            {
                MonitorError?.Invoke($"ETW 事件流异常中断：{ex.Message}");
            }
        }
        finally
        {
            _isRunning = false;
        }
    }

    private void StopLocked()
    {
        _isRunning = false;
        var session = _session;
        var thread = _processingThread;
        _session = null;
        _processingThread = null;

        if (session is not null)
        {
            try
            {
                session.Stop(noThrow: true);
            }
            catch
            {
                // 停止过程中忽略已关闭句柄异常
            }
        }

        if (thread is not null && thread.IsAlive && thread != Thread.CurrentThread)
        {
            thread.Join(TimeSpan.FromSeconds(2));
        }

        if (session is not null)
        {
            try
            {
                session.Dispose();
            }
            catch
            {
                // 忽略释放异常
            }
        }
    }

    private static void CleanupStaleSession()
    {
        try
        {
            using var existing = TraceEventSession.GetActiveSession(SessionName);
            existing?.Stop(noThrow: true);
        }
        catch
        {
            // 忽略残留会话清理错误
        }
    }

    private void OnProcessStart(ProcessTraceData data)
    {
        if (data.ProcessID > 0 && !string.IsNullOrWhiteSpace(data.ProcessName))
        {
            ProcessStarted?.Invoke(data.ProcessID, data.ProcessName);
        }
    }

    private void OnProcessStop(ProcessTraceData data)
    {
        if (data.ProcessID > 0)
        {
            ProcessStopped?.Invoke(data.ProcessID);
        }
    }

    private void OnDiskIoRead(DiskIOTraceData data) => EmitDiskIo(data, IoOperation.Read);
    private void OnDiskIoWrite(DiskIOTraceData data) => EmitDiskIo(data, IoOperation.Write);

    private void EmitDiskIo(DiskIOTraceData data, IoOperation operation)
    {
        var handler = IoEventReceived;
        if (handler is null)
        {
            return;
        }

        // 遵循 TraceEvent 生命周期规范：在回调内立即拷贝所有原始字段，不保留 TraceEvent 实例引用
        var ioEvent = new DiskIoEvent(
            TimestampUtc: ToUtcOffset(data.TimeStamp),
            DiskNumber: data.DiskNumber,
            ByteOffset: data.ByteOffset,
            TransferSizeBytes: Math.Max(0, data.TransferSize),
            Operation: operation,
            Source: IoEventSource.PhysicalDisk,
            ProcessId: data.ProcessID,
            ThreadId: data.ThreadID,
            RawFilePath: data.FileName ?? string.Empty,
            ElapsedTimeMs: data.ElapsedTimeMSec);

        handler(ioEvent);
    }

    private void OnFileIoRead(FileIOReadWriteTraceData data) => EmitFileIo(data, IoOperation.Read);
    private void OnFileIoWrite(FileIOReadWriteTraceData data) => EmitFileIo(data, IoOperation.Write);

    private void EmitFileIo(FileIOReadWriteTraceData data, IoOperation operation)
    {
        var handler = IoEventReceived;
        if (handler is null)
        {
            return;
        }

        string fileName = data.FileName ?? string.Empty;
        if (string.IsNullOrEmpty(fileName))
        {
            return;
        }

        var ioEvent = new DiskIoEvent(
            TimestampUtc: ToUtcOffset(data.TimeStamp),
            DiskNumber: -1,
            ByteOffset: data.Offset,
            TransferSizeBytes: Math.Max(0, data.IoSize),
            Operation: operation,
            Source: IoEventSource.LogicalFile,
            ProcessId: data.ProcessID,
            ThreadId: data.ThreadID,
            RawFilePath: fileName,
            ElapsedTimeMs: 0);

        handler(ioEvent);
    }

    private static DateTimeOffset ToUtcOffset(DateTime timestamp)
    {
        if (timestamp == default)
        {
            return DateTimeOffset.UtcNow;
        }

        return timestamp.Kind == DateTimeKind.Utc
            ? new DateTimeOffset(timestamp, TimeSpan.Zero)
            : new DateTimeOffset(timestamp).ToUniversalTime();
    }
}
