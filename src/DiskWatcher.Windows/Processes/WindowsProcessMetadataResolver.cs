using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using DiskWatcher.Core.Collections;
using DiskWatcher.Core.Diagnostics;
using DiskWatcher.Core.Interfaces;
using DiskWatcher.Core.Models;
using DiskWatcher.Windows.Native;

namespace DiskWatcher.Windows.Processes;

/// <summary>
/// 解析应用进程、Windows 服务与系统内核进程元数据（可执行路径、命令行、进程创建时间、文件描述及安全保护标记）：
/// - 记录 GetProcessTimes 创建时间以防止 PID 复用导致的数据串行与误杀；
/// - 短命进程在解析前就已退出时，用 ETW 进程启动事件携带的信息还原其身份；
/// - 为无效线程 ID 建立短 TTL 负缓存，避免频繁失败的 OpenThread 调用。
/// </summary>
public sealed class WindowsProcessMetadataResolver : IProcessMetadataResolver, IDisposable
{
    private const int MaxCacheEntries = 4096;
    private static readonly TimeSpan ThreadPidCacheTtl = TimeSpan.FromSeconds(2);

    /// <summary>没能取得路径的进程多半是刚启动或暂时拒绝访问，隔一段时间再查一次。</summary>
    private static readonly TimeSpan IncompleteMetadataTtl = TimeSpan.FromSeconds(30);

    /// <summary>无法打开进程查询 IsProcessCritical 时的兜底名单，同时覆盖未标记为 critical 但终止后会注销会话或黑屏的进程。</summary>
    private static readonly HashSet<string> CriticalSystemProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "System",
        "Registry",
        "MemCompression",
        "Memory Compression",
        "smss",
        "csrss",
        "wininit",
        "services",
        "lsass",
        "winlogon",
        "fontdrvhost",
        "dwm",
        "ntoskrnl"
    };

    private sealed record BaseProcessMetadata(
        string ProcessName,
        long ProcessStartTimeTicks,
        string? ExecutablePath,
        string? CommandLine,
        FileDescriptionCache.Slot? Description,
        bool IsWindowsCoreProcess,
        bool IsCriticalSystemProcess,
        long CachedAtTicks);

    private readonly record struct CachedThreadPid(int Pid, long CachedAtTicks);

    private readonly WindowsServiceCatalog _serviceCatalog;
    private readonly IDiagnosticsSink? _diagnostics;
    private readonly ConcurrentDictionary<int, BaseProcessMetadata> _processCache = new();
    private readonly object _startRecordsLock = new();
    private readonly GenerationalCache<int, ProcessStartRecord> _startRecords = new(MaxCacheEntries);
    private readonly ConcurrentDictionary<int, CachedThreadPid> _threadPidCache = new();
    private readonly FileDescriptionCache _fileDescriptions;

    public event Action<string, string>? FileDescriptionResolved
    {
        add => _fileDescriptions.Resolved += value;
        remove => _fileDescriptions.Resolved -= value;
    }

    public WindowsProcessMetadataResolver(
        WindowsServiceCatalog? serviceCatalog = null,
        IDiagnosticsSink? diagnostics = null)
    {
        _diagnostics = diagnostics;
        if (Advapi32Native.TryEnableDebugPrivilege(out int privErr))
        {
            _diagnostics?.Log(DiagnosticSeverity.Info, "Security", "已启用 SeDebugPrivilege，支持读取高权限服务进程信息。");
        }
        else
        {
            _diagnostics?.Log(DiagnosticSeverity.Warning, "Security", $"未能启用 SeDebugPrivilege (Win32={privErr})，部分受保护进程命令行或服务标签可能不可见。");
        }

        _serviceCatalog = serviceCatalog ?? new WindowsServiceCatalog(diagnostics);
        _fileDescriptions = new FileDescriptionCache(diagnostics);
    }

    internal static bool IsCriticalSystemProcessName(string? processName) =>
        !string.IsNullOrWhiteSpace(processName) &&
        CriticalSystemProcessNames.Contains(Path.GetFileNameWithoutExtension(processName));

    public void Dispose() => _fileDescriptions.Dispose();

    public void ResetVolatileCaches()
    {
        _processCache.Clear();
        _threadPidCache.Clear();
        _serviceCatalog.ResetVolatileCaches();
    }

    public void NotifyProcessStarted(ProcessStartRecord process)
    {
        ArgumentNullException.ThrowIfNull(process);

        lock (_startRecordsLock)
        {
            _startRecords.Set(process.ProcessId, process);
        }

        // PID 被系统复用时立即清除旧元数据缓存、服务标签与 PPL 负缓存，保证新进程拿到全新身份
        _processCache.TryRemove(process.ProcessId, out _);
        _serviceCatalog.NotifyProcessStarted(process.ProcessId);
    }

    public void NotifyProcessStopped(int processId)
    {
        // 队列中可能还有该进程的 I/O 事件尚未处理，因此保留其元数据；PID 被复用或缓存写满时才会移除
    }

    public void NotifyThreadStopped(int threadId)
    {
        if (threadId > 0)
        {
            _threadPidCache.TryRemove(threadId, out _);
            _serviceCatalog.NotifyThreadStopped(threadId);
        }
    }

    public void RefreshServiceCatalog()
    {
        _serviceCatalog.Refresh();
    }

    public ProcessIdentity Resolve(int processId, int threadId)
    {
        int effectivePid = processId;
        if (effectivePid < 0 && threadId > 0)
        {
            effectivePid = TryGetProcessIdFromThreadCached(threadId);
        }

        if (effectivePid == 0)
        {
            return new ProcessIdentity
            {
                ProcessId = 0,
                ProcessName = "System Idle",
                Category = ProcessCategory.SystemKernel,
                IsCriticalSystemProcess = true
            };
        }

        if (effectivePid < 0)
        {
            return new ProcessIdentity
            {
                ProcessId = -1,
                ProcessName = "System / 未知进程",
                Category = ProcessCategory.SystemKernel,
                IsCriticalSystemProcess = true
            };
        }

        if (effectivePid == 4)
        {
            return new ProcessIdentity
            {
                ProcessId = 4,
                ProcessName = "System",
                Category = ProcessCategory.SystemKernel,
                FileDescription = "Windows NT 内核与系统缓存管理器",
                IsCriticalSystemProcess = true
            };
        }

        var metadata = GetOrLoadBaseMetadata(effectivePid);
        var service = _serviceCatalog.ResolveService(effectivePid, threadId);
        return new ProcessIdentity
        {
            ProcessId = effectivePid,
            ProcessName = metadata.ProcessName,
            ProcessStartTimeTicks = metadata.ProcessStartTimeTicks,
            Category = service is not null ? ProcessCategory.WindowsService
                : metadata.IsWindowsCoreProcess ? ProcessCategory.SystemKernel
                : ProcessCategory.Application,
            ServiceName = service?.ExactServiceName,
            ServiceDisplayName = service?.DisplayName,
            ExecutablePath = metadata.ExecutablePath,
            CommandLine = metadata.CommandLine,
            FileDescription = metadata.Description?.Value,
            IsCriticalSystemProcess = metadata.IsCriticalSystemProcess,
            SharedHostServices = service?.SharedHostServices
        };
    }

    private BaseProcessMetadata GetOrLoadBaseMetadata(int processId)
    {
        if (_processCache.TryGetValue(processId, out var cached) &&
            (!string.IsNullOrEmpty(cached.ExecutablePath) || Stopwatch.GetElapsedTime(cached.CachedAtTicks) < IncompleteMetadataTtl))
        {
            return cached;
        }

        if (_processCache.Count >= MaxCacheEntries)
        {
            _processCache.Clear();
        }

        return _processCache[processId] = LoadBaseMetadata(processId);
    }

    private BaseProcessMetadata LoadBaseMetadata(int processId)
    {
        var process = LiveProcess.Query(processId);
        string? recordedName = null;
        if (!process.IsComplete && FindStartRecord(processId) is { } record)
        {
            process = process.FillMissing(record);
            recordedName = record.ImageName;
        }

        string? path = process.ExecutablePath;
        string name = string.IsNullOrWhiteSpace(path) ? recordedName ?? QueryProcessName(processId) : Path.GetFileName(path);
        bool isWindowsCore = CriticalSystemProcessNames.Contains(Path.GetFileNameWithoutExtension(name));

        return new BaseProcessMetadata(
            ProcessName: name,
            ProcessStartTimeTicks: process.StartTimeTicks,
            ExecutablePath: path,
            CommandLine: process.CommandLine,
            Description: string.IsNullOrWhiteSpace(path) ? null : _fileDescriptions.GetOrRequest(path),
            IsWindowsCoreProcess: isWindowsCore,
            IsCriticalSystemProcess: process.IsCritical || isWindowsCore,
            CachedAtTicks: Stopwatch.GetTimestamp());
    }

    /// <summary>进程已退出或拒绝访问时，ETW 启动事件是得知其身份的唯一途径。</summary>
    private ProcessStartRecord? FindStartRecord(int processId)
    {
        lock (_startRecordsLock)
        {
            return _startRecords.TryGetValue(processId, out var record) ? record : null;
        }
    }

    private static string QueryProcessName(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            // 进程已经退出，或不允许查询
            return ProcessIdentity.PlaceholderName(processId);
        }
    }

    private int TryGetProcessIdFromThreadCached(int threadId)
    {
        long now = Stopwatch.GetTimestamp();
        if (_threadPidCache.TryGetValue(threadId, out var cached) &&
            Stopwatch.GetElapsedTime(cached.CachedAtTicks, now) < ThreadPidCacheTtl)
        {
            return cached.Pid;
        }

        int pid = -1;
        using (var threadHandle = Kernel32Native.OpenThread(Kernel32Native.THREAD_QUERY_LIMITED_INFORMATION, false, threadId))
        {
            if (!threadHandle.IsInvalid)
            {
                int resolved = Kernel32Native.GetProcessIdOfThread(threadHandle);
                if (resolved > 0)
                {
                    pid = resolved;
                }
            }
        }

        if (_threadPidCache.Count >= MaxCacheEntries)
        {
            _threadPidCache.Clear();
        }
        _threadPidCache[threadId] = new CachedThreadPid(pid, now);
        return pid;
    }
}
