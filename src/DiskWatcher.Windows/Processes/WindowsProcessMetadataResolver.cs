using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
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
/// - 可执行文件的描述在后台读取，绝不让磁盘 I/O 阻塞事件消费线程；
/// - 为无效线程 ID 建立短 TTL 负缓存，避免频繁失败的 OpenThread 调用；
/// - 使用 SafeKernelHandle + ArrayPool 安全高效读取命令行（NtQueryInformationProcess = 60，无需 PROCESS_VM_READ）。
/// </summary>
public sealed class WindowsProcessMetadataResolver : IProcessMetadataResolver
{
    private const int MaxCacheEntries = 4096;
    private static readonly TimeSpan ThreadPidCacheTtl = TimeSpan.FromSeconds(2);

    /// <summary>无法打开进程查询 IsProcessCritical 时的兜底名单，同时覆盖未标记为 critical 但终止后会注销会话或黑屏的进程。</summary>
    private static readonly HashSet<string> CriticalSystemProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "System",
        "Registry",
        "MemCompression",
        "Memory Compression",
        "smss",
        "smss.exe",
        "csrss",
        "csrss.exe",
        "wininit",
        "wininit.exe",
        "services",
        "services.exe",
        "lsass",
        "lsass.exe",
        "winlogon",
        "winlogon.exe",
        "fontdrvhost",
        "fontdrvhost.exe",
        "dwm",
        "dwm.exe",
        "ntoskrnl.exe"
    };

    /// <summary>同一可执行文件的描述由所有相关进程共享，后台读取完成后自动对它们全部生效。</summary>
    private sealed class FileDescriptionSlot
    {
        private volatile string? _value;

        public string? Value
        {
            get => _value;
            set => _value = value;
        }
    }

    private sealed record BaseProcessMetadata(
        string ProcessName,
        long ProcessStartTimeTicks,
        string? ExecutablePath,
        string? CommandLine,
        FileDescriptionSlot? Description,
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
    private readonly ConcurrentDictionary<string, FileDescriptionSlot> _fileDescriptions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Channel<string> _descriptionRequests = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });

    public event Action<string, string>? FileDescriptionResolved;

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
        _ = Task.Run(LoadFileDescriptionsAsync);
    }

    public void NotifyProcessStarted(ProcessStartRecord process)
    {
        ArgumentNullException.ThrowIfNull(process);

        lock (_startRecordsLock)
        {
            _startRecords.Set(process.ProcessId, process);
        }

        // PID 被系统复用时立即清除旧元数据缓存，保证新进程拿到全新的 ProcessStartTimeTicks
        _processCache.TryRemove(process.ProcessId, out _);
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

        if (effectivePid <= 0)
        {
            return new ProcessIdentity
            {
                ProcessId = Math.Max(0, effectivePid),
                ProcessName = effectivePid == 0 ? "System Idle" : "System / 未知进程",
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

        var baseMeta = GetOrLoadBaseMetadata(effectivePid);
        var service = _serviceCatalog.ResolveService(effectivePid, threadId);

        if (service is not null)
        {
            return new ProcessIdentity
            {
                ProcessId = effectivePid,
                ProcessName = baseMeta.ProcessName,
                ProcessStartTimeTicks = baseMeta.ProcessStartTimeTicks,
                Category = ProcessCategory.WindowsService,
                ServiceName = service.ExactServiceName,
                ServiceDisplayName = service.DisplayName,
                ExecutablePath = baseMeta.ExecutablePath,
                CommandLine = baseMeta.CommandLine,
                FileDescription = baseMeta.Description?.Value,
                IsCriticalSystemProcess = baseMeta.IsCriticalSystemProcess,
                SharedHostServices = service.SharedHostServices
            };
        }

        var category = baseMeta.IsWindowsCoreProcess
            ? ProcessCategory.SystemKernel
            : ProcessCategory.Application;

        return new ProcessIdentity
        {
            ProcessId = effectivePid,
            ProcessName = baseMeta.ProcessName,
            ProcessStartTimeTicks = baseMeta.ProcessStartTimeTicks,
            Category = category,
            ExecutablePath = baseMeta.ExecutablePath,
            CommandLine = baseMeta.CommandLine,
            FileDescription = baseMeta.Description?.Value,
            IsCriticalSystemProcess = baseMeta.IsCriticalSystemProcess
        };
    }

    private BaseProcessMetadata GetOrLoadBaseMetadata(int processId)
    {
        if (_processCache.TryGetValue(processId, out var cached))
        {
            if (!string.IsNullOrEmpty(cached.ExecutablePath) ||
                Stopwatch.GetElapsedTime(cached.CachedAtTicks) < TimeSpan.FromSeconds(30))
            {
                return cached;
            }
        }

        string? exePath = null;
        string? commandLine = null;
        string? processName = null;
        long startTimeTicks = 0;
        bool isCritical = false;

        using (var handle = Kernel32Native.OpenProcess(Kernel32Native.PROCESS_QUERY_LIMITED_INFORMATION, false, processId))
        {
            if (!handle.IsInvalid)
            {
                if (Kernel32Native.GetProcessTimes(handle, out long creationFileTime, out _, out _, out _))
                {
                    startTimeTicks = creationFileTime;
                }

                exePath = QueryProcessImagePath(handle);
                commandLine = QueryProcessCommandLine(handle);
                isCritical = Kernel32Native.IsProcessCritical(handle, out bool critical) && critical;
            }
        }

        // 进程已退出或拒绝访问时，用 ETW 启动事件补齐缺失的信息
        if (startTimeTicks == 0 || exePath is null || commandLine is null)
        {
            ProcessStartRecord? record;
            lock (_startRecordsLock)
            {
                _startRecords.TryGetValue(processId, out record);
            }

            if (record is not null)
            {
                startTimeTicks = startTimeTicks != 0 ? startTimeTicks : record.StartedAtUtc.ToFileTime();
                exePath ??= record.ImagePath;
                commandLine ??= record.CommandLine;
                processName = record.ImageName;
            }
        }

        if (!string.IsNullOrWhiteSpace(exePath))
        {
            processName = Path.GetFileName(exePath);
        }

        if (string.IsNullOrWhiteSpace(processName))
        {
            try
            {
                using var proc = Process.GetProcessById(processId);
                processName = proc.ProcessName;
            }
            catch
            {
                processName = $"PID {processId}";
            }
        }

        bool isWindowsCore = CriticalSystemProcessNames.Contains(processName);

        var metadata = new BaseProcessMetadata(
            ProcessName: processName,
            ProcessStartTimeTicks: startTimeTicks,
            ExecutablePath: exePath,
            CommandLine: commandLine,
            Description: string.IsNullOrWhiteSpace(exePath) ? null : GetOrRequestFileDescription(exePath),
            IsWindowsCoreProcess: isWindowsCore,
            IsCriticalSystemProcess: isCritical || isWindowsCore,
            CachedAtTicks: Stopwatch.GetTimestamp());

        if (_processCache.Count >= MaxCacheEntries)
        {
            _processCache.Clear();
        }
        _processCache[processId] = metadata;
        return metadata;
    }

    private FileDescriptionSlot GetOrRequestFileDescription(string exePath)
    {
        if (_fileDescriptions.TryGetValue(exePath, out var slot))
        {
            return slot;
        }

        if (_fileDescriptions.Count >= MaxCacheEntries)
        {
            _fileDescriptions.Clear();
        }

        slot = _fileDescriptions.GetOrAdd(exePath, static _ => new FileDescriptionSlot());
        _descriptionRequests.Writer.TryWrite(exePath);
        return slot;
    }

    private async Task LoadFileDescriptionsAsync()
    {
        await foreach (string exePath in _descriptionRequests.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                string? description = File.Exists(exePath) ? FileVersionInfo.GetVersionInfo(exePath).FileDescription?.Trim() : null;
                if (!string.IsNullOrEmpty(description) && _fileDescriptions.TryGetValue(exePath, out var slot))
                {
                    slot.Value = description;
                    FileDescriptionResolved?.Invoke(exePath, description);
                }
            }
            catch (Exception ex)
            {
                // 单个文件无法读取（无权限、已删除等）不影响其余文件
                _diagnostics?.Log(DiagnosticSeverity.Warning, "Metadata", $"读取文件描述失败 ({exePath})：{ex.Message}");
            }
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

    private static string? QueryProcessImagePath(SafeKernelHandle processHandle)
    {
        var buffer = new char[1024];
        uint size = (uint)buffer.Length;
        return Kernel32Native.QueryFullProcessImageNameW(processHandle, 0, buffer, ref size) && size > 0
            ? new string(buffer, 0, (int)size)
            : null;
    }

    private static unsafe string? QueryProcessCommandLine(SafeKernelHandle processHandle)
    {
        int bufferSize = 2048;
        byte[] rented = ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
            fixed (byte* ptr = rented)
            {
                int status = NtdllNative.NtQueryInformationProcess(
                    processHandle,
                    NtdllNative.ProcessCommandLineInformation,
                    (IntPtr)ptr,
                    bufferSize,
                    out int requiredLength);

                if (status == 0)
                {
                    return ExtractUnicodeString((IntPtr)ptr);
                }

                if (requiredLength <= bufferSize || requiredLength > 65536)
                {
                    return null;
                }

                bufferSize = requiredLength + 64;
            }

            ArrayPool<byte>.Shared.Return(rented);
            rented = ArrayPool<byte>.Shared.Rent(bufferSize);

            fixed (byte* ptr = rented)
            {
                int status = NtdllNative.NtQueryInformationProcess(
                    processHandle,
                    NtdllNative.ProcessCommandLineInformation,
                    (IntPtr)ptr,
                    bufferSize,
                    out _);

                return status == 0 ? ExtractUnicodeString((IntPtr)ptr) : null;
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static string? ExtractUnicodeString(IntPtr buffer)
    {
        var unicode = Marshal.PtrToStructure<NtdllNative.UNICODE_STRING>(buffer);
        if (unicode.Length == 0 || unicode.Buffer == IntPtr.Zero)
        {
            return null;
        }

        return Marshal.PtrToStringUni(unicode.Buffer, unicode.Length / 2)?.Trim();
    }
}
