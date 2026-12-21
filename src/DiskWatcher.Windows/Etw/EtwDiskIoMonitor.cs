using System.Collections.Concurrent;
using DiskWatcher.Core.Diagnostics;
using DiskWatcher.Core.Interfaces;
using DiskWatcher.Core.Models;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Parsers.Kernel;
using Microsoft.Diagnostics.Tracing.Session;

namespace DiskWatcher.Windows.Etw;

/// <summary>
/// 基于 Microsoft.Diagnostics.Tracing.TraceEvent 的实时 ETW 内核磁盘/文件监控器：
/// - 使用独立会话名（EVENT_TRACE_SYSTEM_LOGGER_MODE），与系统资源监视器和平共存；
/// - 物理磁盘模式仅开启 DiskIO | DiskFileIO | Process | Thread，彻底剔除高频 FileIOInit 噪点；
/// - 记录 FileKey/FileObject 的关联进程与设备路径线索，既解决 System (PID 4) 缓存刷写归因，也弥补逻辑模式存量文件缺少盘符前缀的问题；
/// - 暴露 EventsLost 丢包指标并在会话被外部意外中断时立即通知上层。
/// </summary>
public sealed class EtwDiskIoMonitor : IDiskIoMonitor
{
    public const string SessionName = "DiskWatcher-Kernel-Session";
    private const int MaxCorrelationEntries = 32_768;

    private readonly object _lifecycleLock = new();
    private readonly IDiagnosticsSink? _diagnostics;

    private readonly ConcurrentDictionary<ulong, int> _fileKeyOwnerPid = new();
    private readonly ConcurrentDictionary<ulong, int> _fileKeyDiskNumber = new();
    private readonly ConcurrentDictionary<ulong, string> _fileObjectFullPath = new();

    private TraceEventSession? _session;
    private Thread? _processingThread;
    private volatile bool _isRunning;
    private volatile bool _stopRequested;
    private volatile IoEventSource _activeSource = IoEventSource.PhysicalDisk;

    public bool IsRunning => _isRunning;
    public IoEventSource ActiveSource => _activeSource;

    public long EventsLost
    {
        get
        {
            var session = _session;
            if (session is null || !_isRunning)
            {
                return 0;
            }

            try
            {
                return Math.Max(0, session.EventsLost);
            }
            catch
            {
                return 0;
            }
        }
    }

    public event Action<DiskIoEvent>? IoEventReceived;
    public event Action<int, string>? ProcessStarted;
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
                const string msg = "未获取到管理员权限，无法开启 Windows 内核 ETW 磁盘追踪。请右键“以管理员身份运行” DiskWatcher。";
                _diagnostics?.Log(DiagnosticSeverity.Error, "ETW", msg);
                MonitorError?.Invoke(msg);
                return;
            }

            CleanupStaleSession();
            ClearCorrelationMaps();

            try
            {
                var session = new TraceEventSession(SessionName)
                {
                    StopOnDispose = true,
                    BufferSizeMB = 64
                };

                // 物理磁盘模式仅开启 DiskIO + DiskFileIO + Process + Thread，避免 FileIOInit 产生每秒数万次无关系统调用噪点
                var keywords =
                    KernelTraceEventParser.Keywords.DiskIO |
                    KernelTraceEventParser.Keywords.DiskFileIO |
                    KernelTraceEventParser.Keywords.Process |
                    KernelTraceEventParser.Keywords.Thread;

                if (source == IoEventSource.LogicalFile)
                {
                    keywords |= KernelTraceEventParser.Keywords.FileIO | KernelTraceEventParser.Keywords.FileIOInit;
                }

                session.EnableKernelProvider(keywords);

                var kernel = session.Source.Kernel;
                kernel.ProcessStart += OnProcessStart;
                kernel.ProcessStop += OnProcessStop;
                kernel.ThreadStop += OnThreadStop;
                kernel.FileIOFileCreate += OnFileIoFileCreate;
                kernel.FileIOFileDelete += OnFileIoFileDelete;

                if (source == IoEventSource.PhysicalDisk)
                {
                    kernel.DiskIORead += OnDiskIoRead;
                    kernel.DiskIOWrite += OnDiskIoWrite;
                }
                else
                {
                    // 逻辑模式下同时轻量监听 DiskIO 与 FileIOCreate 以补全存量打开文件的 DiskNumber 与完整设备路径
                    kernel.DiskIORead += OnDiskIoCorrelationOnly;
                    kernel.DiskIOWrite += OnDiskIoCorrelationOnly;
                    kernel.FileIOCreate += OnFileIoCreate;
                    kernel.FileIOCleanup += OnFileIoCleanup;
                    kernel.FileIORead += OnFileIoRead;
                    kernel.FileIOWrite += OnFileIoWrite;
                }

                _session = session;
                _activeSource = source;
                _stopRequested = false;
                _isRunning = true;

                _processingThread = new Thread(() => RunEventLoop(session))
                {
                    Name = "DiskWatcher-ETW-Pump",
                    IsBackground = true,
                    Priority = ThreadPriority.AboveNormal
                };
                _processingThread.Start();

                _diagnostics?.Log(DiagnosticSeverity.Info, "ETW", $"ETW 会话 {SessionName} 已启动（模式：{source}，缓冲 64 MB）。");
            }
            catch (UnauthorizedAccessException)
            {
                const string msg = "访问被拒绝：启动 ETW 内核会话需要管理员权限。";
                _diagnostics?.Log(DiagnosticSeverity.Error, "ETW", msg);
                MonitorError?.Invoke(msg);
                StopLocked();
            }
            catch (Exception ex)
            {
                string msg = $"启动 ETW 内核磁盘监控失败：{ex.Message}";
                _diagnostics?.Log(DiagnosticSeverity.Error, "ETW", msg);
                MonitorError?.Invoke(msg);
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
        bool faulted = false;
        try
        {
            session.Source.Process();
        }
        catch (Exception ex)
        {
            faulted = true;
            if (!_stopRequested)
            {
                string msg = $"ETW 事件流异常中断：{ex.Message}";
                _diagnostics?.Log(DiagnosticSeverity.Error, "ETW", msg);
                MonitorError?.Invoke(msg);
            }
        }
        finally
        {
            bool wasUnexpected = !_stopRequested && !faulted;
            _isRunning = false;

            if (wasUnexpected)
            {
                const string reason = "ETW 内核监控会话已意外停止（可能被其他系统工具外部中止），请点击“开始监控”重新启动。";
                _diagnostics?.Log(DiagnosticSeverity.Warning, "ETW", reason);
                MonitorStoppedUnexpectedly?.Invoke(reason);
            }
        }
    }

    private void StopLocked()
    {
        _stopRequested = true;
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
            catch (Exception ex)
            {
                _diagnostics?.Log(DiagnosticSeverity.Warning, "ETW", $"停止 ETW 会话时出现非致命异常：{ex.Message}");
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
                // 忽略重复释放异常
            }
        }

        ClearCorrelationMaps();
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

    private void ClearCorrelationMaps()
    {
        _fileKeyOwnerPid.Clear();
        _fileKeyDiskNumber.Clear();
        _fileObjectFullPath.Clear();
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

    private void OnThreadStop(ThreadTraceData data)
    {
        if (data.ThreadID > 0)
        {
            ThreadStopped?.Invoke(data.ThreadID);
        }
    }

    private void OnFileIoFileCreate(FileIONameTraceData data)
    {
        if (data.FileKey != 0 && data.ProcessID > 4)
        {
            RecordBounded(_fileKeyOwnerPid, data.FileKey, data.ProcessID);
        }
    }

    private void OnFileIoFileDelete(FileIONameTraceData data)
    {
        if (data.FileKey != 0)
        {
            _fileKeyOwnerPid.TryRemove(data.FileKey, out _);
            _fileKeyDiskNumber.TryRemove(data.FileKey, out _);
        }
    }

    private void OnFileIoCreate(FileIOCreateTraceData data)
    {
        if (data.FileObject != 0 && !string.IsNullOrEmpty(data.FileName))
        {
            RecordBounded(_fileObjectFullPath, data.FileObject, data.FileName);
        }
    }

    private void OnFileIoCleanup(FileIOSimpleOpTraceData data)
    {
        if (data.FileObject != 0)
        {
            _fileObjectFullPath.TryRemove(data.FileObject, out _);
        }
    }

    private void OnDiskIoCorrelationOnly(DiskIOTraceData data)
    {
        if (data.FileKey != 0 && data.DiskNumber >= 0)
        {
            RecordBounded(_fileKeyDiskNumber, data.FileKey, data.DiskNumber);
        }

        if (data.FileKey != 0 && data.ProcessID > 4)
        {
            RecordBounded(_fileKeyOwnerPid, data.FileKey, data.ProcessID);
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

        ulong fileKey = data.FileKey;
        int pid = data.ProcessID;
        int hintOwnerPid = -1;

        if (fileKey != 0)
        {
            if (pid > 4)
            {
                RecordBounded(_fileKeyOwnerPid, fileKey, pid);
            }
            else if (pid == 4 && _fileKeyOwnerPid.TryGetValue(fileKey, out int trackedPid))
            {
                hintOwnerPid = trackedPid;
            }
        }

        // 遵循 TraceEvent 生命周期规范：在回调内立即拷贝所有原始字段，不保留 TraceEvent 实例引用
        var ioEvent = new DiskIoEvent(
            TimestampUtc: ToUtcOffset(data.TimeStamp),
            DiskNumber: data.DiskNumber,
            ByteOffset: data.ByteOffset,
            TransferSizeBytes: Math.Max(0, data.TransferSize),
            Operation: operation,
            Source: IoEventSource.PhysicalDisk,
            ProcessId: pid,
            ThreadId: data.ThreadID,
            RawFilePath: data.FileName ?? string.Empty,
            ElapsedTimeMs: data.ElapsedTimeMSec,
            FileKey: fileKey,
            HintOwnerProcessId: hintOwnerPid);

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
        if (string.IsNullOrEmpty(fileName) && data.FileObject != 0)
        {
            _fileObjectFullPath.TryGetValue(data.FileObject, out fileName!);
        }

        // 若 FileName 为卷相对路径（如 \Users\foo.db），尝试从 FileIOCreate 缓存补全完整 \Device\HarddiskVolumeX\ 路径
        if (!string.IsNullOrEmpty(fileName) &&
            fileName.StartsWith('\\') &&
            !fileName.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase) &&
            data.FileObject != 0 &&
            _fileObjectFullPath.TryGetValue(data.FileObject, out var fullFromCreate) &&
            fullFromCreate.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase))
        {
            fileName = fullFromCreate;
        }

        int correlatedDisk = -1;
        if (data.FileKey != 0 && _fileKeyDiskNumber.TryGetValue(data.FileKey, out int knownDisk))
        {
            correlatedDisk = knownDisk;
        }

        if (string.IsNullOrEmpty(fileName) && correlatedDisk < 0)
        {
            return;
        }

        int pid = data.ProcessID;
        int hintOwnerPid = -1;
        if (data.FileKey != 0)
        {
            if (pid > 4)
            {
                RecordBounded(_fileKeyOwnerPid, data.FileKey, pid);
            }
            else if (pid == 4 && _fileKeyOwnerPid.TryGetValue(data.FileKey, out int trackedPid))
            {
                hintOwnerPid = trackedPid;
            }
        }

        var ioEvent = new DiskIoEvent(
            TimestampUtc: ToUtcOffset(data.TimeStamp),
            DiskNumber: correlatedDisk,
            ByteOffset: -1,
            TransferSizeBytes: Math.Max(0, data.IoSize),
            Operation: operation,
            Source: IoEventSource.LogicalFile,
            ProcessId: pid,
            ThreadId: data.ThreadID,
            RawFilePath: fileName ?? string.Empty,
            ElapsedTimeMs: 0,
            FileKey: data.FileKey,
            HintOwnerProcessId: hintOwnerPid);

        handler(ioEvent);
    }

    private static void RecordBounded<TKey, TValue>(ConcurrentDictionary<TKey, TValue> dict, TKey key, TValue value)
        where TKey : notnull
    {
        if (dict.Count >= MaxCorrelationEntries && !dict.ContainsKey(key))
        {
            dict.Clear();
        }

        dict[key] = value;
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
