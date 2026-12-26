using DiskWatcher.Core.Collections;
using DiskWatcher.Core.Correlation;
using DiskWatcher.Core.Diagnostics;
using DiskWatcher.Core.Models;
using DiskWatcher.Core.Processes;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Parsers.Kernel;
using Microsoft.Diagnostics.Tracing.Session;

namespace DiskWatcher.Windows.Etw;

/// <summary>
/// 一次 ETW 内核会话及其事件泵线程（只使用一次，不可重启）：
/// - 使用独立会话名（EVENT_TRACE_SYSTEM_LOGGER_MODE），与系统资源监视器和平共存；
/// - 物理磁盘模式仅开启 DiskIO | DiskFileIO | Process | Thread，彻底剔除高频 FileIOInit 噪点；
/// - 文件路径由 TraceEvent 按 FileKey / FileObject 还原，本类只额外维护关联进程与物理盘号线索。
/// </summary>
internal sealed class KernelTraceSession : IDisposable
{
    public const int BufferSizeMegabytes = 64;

    /// <summary>wdm.h 中的 IRP_PAGING_IO：由缓存 / 内存管理器发起，而非程序直接调用读写接口。</summary>
    private const int IrpPagingIo = 0x2;

    /// <summary>ntstatus.h 中的 STATUS_FLT_DISALLOW_FAST_IO：fast I/O 被拒绝，系统会立即改用 IRP 重新执行同一次读写。</summary>
    private const int StatusFastIoDisallowed = unchecked((int)0xC01C0004);

    /// <param name="OnEndedUnexpectedly">会话并非由我方停止时在泵线程上回调；第二个参数为导致中断的异常，外部正常停止时为 null。</param>
    public sealed record Callbacks(
        Action<DiskIoEvent> OnIoEvent,
        Action<ProcessStartRecord> OnProcessStarted,
        Action<int> OnProcessStopped,
        Action<int> OnThreadStopped,
        Action<KernelTraceSession, Exception?> OnEndedUnexpectedly);

    private readonly Callbacks _callbacks;
    private readonly IDiagnosticsSink? _diagnostics;
    private readonly TraceEventSession _session;
    private readonly Thread _pumpThread;

    // 以下关联数据只在泵线程上访问
    private readonly FileActivityCorrelator _correlator = new();
    private readonly GenerationalCache<ulong, DiskIoEvent> _pendingFastIo = new(capacity: 4096);

    private int _endState;
    private volatile bool _ended;
    private long _lastKnownEventsLost;

    public KernelTraceSession(string sessionName, IoEventSource source, Callbacks callbacks, IDiagnosticsSink? diagnostics)
    {
        _callbacks = callbacks;
        _diagnostics = diagnostics;
        _session = new TraceEventSession(sessionName)
        {
            StopOnDispose = true,
            BufferSizeMB = BufferSizeMegabytes
        };

        try
        {
            EnableProviders(source);
        }
        catch
        {
            _session.Dispose();
            throw;
        }

        _pumpThread = new Thread(PumpEvents)
        {
            Name = "DiskWatcher-ETW-Pump",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
    }

    public void StartPump() => _pumpThread.Start();

    /// <summary>
    /// 争夺会话的收尾权：主动停止与意外中断可能同时发生，只有首个调用者得到 true。之后到达的事件一律丢弃。
    /// </summary>
    public bool TryBeginEnd()
    {
        _ended = true;
        return Interlocked.Exchange(ref _endState, 1) == 0;
    }

    /// <summary>停止底层会话，等待泵线程退出后再释放资源。</summary>
    /// <returns>泵线程在超时前退出则为 true。</returns>
    public bool Stop(TimeSpan pumpExitTimeout)
    {
        _ended = true;
        IgnoreFailure("停止", () => _session.Stop(noThrow: true));
        bool exited = WaitForPumpExit(pumpExitTimeout);
        Dispose();
        return exited;
    }

    public void Dispose() => IgnoreFailure("释放", _session.Dispose);

    /// <summary>会话可能已被系统或其他工具停止。收尾失败不影响后续启动，记录下来即可。</summary>
    private void IgnoreFailure(string action, Action operation)
    {
        try
        {
            operation();
        }
        catch (Exception ex)
        {
            _diagnostics?.Log(DiagnosticSeverity.Warning, "ETW", $"{action} ETW 会话时出错：{ex.Message}");
        }
    }

    public bool WaitForPumpExit(TimeSpan timeout) =>
        !_pumpThread.IsAlive || _pumpThread == Thread.CurrentThread || _pumpThread.Join(timeout);

    /// <summary>查询本会话丢失的事件数；会话已不存在时返回最后一次成功查询的结果。</summary>
    public long QueryEventsLost()
    {
        try
        {
            _lastKnownEventsLost = Math.Max(_lastKnownEventsLost, _session.EventsLost);
        }
        catch (Exception)
        {
            // 会话已停止时无法再查询，沿用上一次的结果。每秒都会查询，因此不写日志
        }

        return _lastKnownEventsLost;
    }

    private void EnableProviders(IoEventSource source)
    {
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

        _session.EnableKernelProvider(keywords);

        var kernel = _session.Source.Kernel;
        kernel.ProcessStart += OnProcessStart;
        kernel.ProcessStop += OnProcessStop;
        kernel.ThreadStop += OnThreadStop;
        kernel.FileIOFileCreate += OnFileCreate;
        kernel.FileIOFileDelete += OnFileDelete;

        if (source == IoEventSource.PhysicalDisk)
        {
            kernel.DiskIORead += data => EmitDiskIo(data, IoOperation.Read);
            kernel.DiskIOWrite += data => EmitDiskIo(data, IoOperation.Write);
        }
        else
        {
            // 逻辑模式下同时监听 DiskIO，用于补全存量打开文件所在的物理盘号
            kernel.DiskIORead += data => CorrelateDiskIo(data, IoOperation.Read);
            kernel.DiskIOWrite += data => CorrelateDiskIo(data, IoOperation.Write);
            kernel.FileIORead += data => EmitFileIo(data, IoOperation.Read);
            kernel.FileIOWrite += data => EmitFileIo(data, IoOperation.Write);
            kernel.FileIOOperationEnd += OnFileIoEnd;
        }
    }

    private void PumpEvents()
    {
        Exception? error = null;
        try
        {
            _session.Source.Process();
        }
        catch (Exception ex)
        {
            error = ex;
        }

        if (TryBeginEnd())
        {
            _callbacks.OnEndedUnexpectedly(this, error);
        }
    }

    private void OnProcessStart(ProcessTraceData data)
    {
        // 使用带扩展名的映像文件名，与 QueryFullProcessImageName 得到的进程名保持一致
        string imageName = ProcessImagePath.FileNameOf(data.ImageFileName ?? string.Empty);
        if (_ended || data.ProcessID <= 0 || string.IsNullOrWhiteSpace(imageName))
        {
            return;
        }

        string? commandLine = string.IsNullOrWhiteSpace(data.CommandLine) ? null : data.CommandLine.Trim();
        _callbacks.OnProcessStarted(new ProcessStartRecord(
            ProcessId: data.ProcessID,
            ParentProcessId: data.ParentID,
            ImageName: imageName,
            ImagePath: ProcessImagePath.Infer(data.ImageFileName, commandLine),
            CommandLine: commandLine,
            StartedAtUtc: ToUtcOffset(data.TimeStamp)));
    }

    private void OnProcessStop(ProcessTraceData data)
    {
        if (!_ended && data.ProcessID > 0)
        {
            _callbacks.OnProcessStopped(data.ProcessID);
        }
    }

    private void OnThreadStop(ThreadTraceData data)
    {
        if (!_ended && data.ThreadID > 0)
        {
            _callbacks.OnThreadStopped(data.ThreadID);
        }
    }

    private void OnFileCreate(FileIONameTraceData data) =>
        _correlator.RecordAccess(data.FileKey, data.ProcessID, FileAccessRole.Creator);

    private void OnFileDelete(FileIONameTraceData data) => _correlator.Forget(data.FileKey);

    private void CorrelateDiskIo(DiskIOTraceData data, IoOperation operation)
    {
        ulong fileKey = data.FileKey;
        _correlator.RecordDiskNumber(fileKey, data.DiskNumber);
        _correlator.RecordAccess(fileKey, data.ProcessID, operation);
    }

    private void EmitDiskIo(DiskIOTraceData data, IoOperation operation)
    {
        if (_ended)
        {
            return;
        }

        ulong fileKey = data.FileKey;
        int processId = data.ProcessID;
        var (hintProcessId, hintRole) = CorrelateOwner(fileKey, processId, operation);

        // 遵循 TraceEvent 生命周期规范：在回调内立即拷贝所有原始字段，不保留 TraceEvent 实例引用
        _callbacks.OnIoEvent(new DiskIoEvent(
            TimestampUtc: ToUtcOffset(data.TimeStamp),
            DiskNumber: data.DiskNumber,
            ByteOffset: data.ByteOffset,
            TransferSizeBytes: Math.Max(0, data.TransferSize),
            Operation: operation,
            Source: IoEventSource.PhysicalDisk,
            ProcessId: processId,
            ThreadId: data.ThreadID,
            RawFilePath: data.FileName ?? string.Empty,
            ElapsedTimeMs: data.ElapsedTimeMSec,
            FileKey: fileKey,
            HintOwnerProcessId: hintProcessId,
            HintOwnerRole: hintRole));
    }

    private void EmitFileIo(FileIOReadWriteTraceData data, IoOperation operation)
    {
        if (_ended)
        {
            return;
        }

        ulong fileKey = data.FileKey;
        int ioFlags = (int)data.IoFlags;
        if (_correlator.IsDuplicateFileIo(fileKey, operation, isPagingIo: (ioFlags & IrpPagingIo) != 0))
        {
            return;
        }

        string fileName = data.FileName ?? string.Empty;
        _correlator.TryGetDiskNumber(fileKey, out int diskNumber);

        if (fileName.Length == 0 && diskNumber < 0)
        {
            // 既不知道文件也不知道所在硬盘，无法归入任何监控目标
            return;
        }

        int processId = data.ProcessID;
        var (hintProcessId, hintRole) = CorrelateOwner(fileKey, processId, operation);

        var ioEvent = new DiskIoEvent(
            TimestampUtc: ToUtcOffset(data.TimeStamp),
            DiskNumber: diskNumber,
            ByteOffset: -1,
            TransferSizeBytes: Math.Max(0, data.IoSize),
            Operation: operation,
            Source: IoEventSource.LogicalFile,
            ProcessId: processId,
            ThreadId: data.ThreadID,
            RawFilePath: fileName,
            ElapsedTimeMs: 0,
            FileKey: fileKey,
            HintOwnerProcessId: hintProcessId,
            HintOwnerRole: hintRole);

        if (ioFlags == 0)
        {
            // 没有 IRP 标志说明是 fast I/O：它可能被拒绝并以 IRP 重试，需等结束事件确认后再上报，否则同一次读写会计两次
            _pendingFastIo.Set(data.IrpPtr, ioEvent);
        }
        else
        {
            _callbacks.OnIoEvent(ioEvent);
        }
    }

    private void OnFileIoEnd(FileIOOpEndTraceData data)
    {
        ulong irp = data.IrpPtr;
        if (_pendingFastIo.TryGetValue(irp, out var ioEvent))
        {
            _pendingFastIo.Remove(irp);
            if (!_ended && data.NtStatus != StatusFastIoDisallowed)
            {
                _callbacks.OnIoEvent(ioEvent);
            }
        }
    }

    /// <summary>普通进程的 I/O 记入文件关联表；System (PID 4) 的 I/O 则反查此前访问过该文件的进程。</summary>
    private (int ProcessId, FileAccessRole Role) CorrelateOwner(ulong fileKey, int processId, IoOperation operation)
    {
        if (processId == 4)
        {
            return _correlator.TryGetOwner(fileKey, operation, out int ownerId, out var role)
                ? (ownerId, role)
                : (-1, FileAccessRole.Unknown);
        }

        _correlator.RecordAccess(fileKey, processId, operation);
        return (-1, FileAccessRole.Unknown);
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
