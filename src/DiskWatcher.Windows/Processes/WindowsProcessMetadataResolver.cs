using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using DiskWatcher.Core.Diagnostics;
using DiskWatcher.Core.Interfaces;
using DiskWatcher.Core.Models;
using DiskWatcher.Windows.Native;

namespace DiskWatcher.Windows.Processes;

/// <summary>
/// 解析应用进程、Windows 服务与系统内核进程元数据（可执行路径、命令行、进程创建时间、文件描述及安全保护标记）：
/// - 记录 GetProcessTimes 创建时间以防止 PID 复用导致的数据串行与误杀；
/// - 为无效线程 ID 建立短 TTL 负缓存，避免频繁失败的 OpenThread 调用；
/// - 使用 SafeKernelHandle + ArrayPool 安全高效读取命令行（NtQueryInformationProcess = 60，无需 PROCESS_VM_READ）。
/// </summary>
public sealed class WindowsProcessMetadataResolver : IProcessMetadataResolver
{
    private const int MaxCacheEntries = 4096;
    private static readonly TimeSpan ThreadPidCacheTtl = TimeSpan.FromSeconds(2);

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

    private sealed record BaseProcessMetadata(
        string ProcessName,
        long ProcessStartTimeTicks,
        string? ExecutablePath,
        string? CommandLine,
        string? FileDescription,
        bool IsCriticalSystemProcess,
        long CachedAtTicks);

    private readonly record struct CachedThreadPid(int Pid, long CachedAtTicks);

    private readonly WindowsServiceCatalog _serviceCatalog;
    private readonly IDiagnosticsSink? _diagnostics;
    private readonly ConcurrentDictionary<int, BaseProcessMetadata> _processCache = new();
    private readonly ConcurrentDictionary<int, string> _etwProcessNames = new();
    private readonly ConcurrentDictionary<int, CachedThreadPid> _threadPidCache = new();
    private readonly ConcurrentDictionary<string, string?> _fileDescriptionCache = new(StringComparer.OrdinalIgnoreCase);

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
    }

    public void NotifyProcessStarted(int processId, string processName)
    {
        if (processId <= 0 || string.IsNullOrWhiteSpace(processName))
        {
            return;
        }

        if (_etwProcessNames.Count >= MaxCacheEntries)
        {
            _etwProcessNames.Clear();
        }

        _etwProcessNames[processId] = processName;
        // PID 被系统复用时立即清除旧元数据缓存，保证新进程拿到全新的 ProcessStartTimeTicks
        _processCache.TryRemove(processId, out _);
    }

    public void NotifyProcessStopped(int processId)
    {
        if (_processCache.Count > MaxCacheEntries)
        {
            _processCache.Clear();
        }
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
                FileDescription = baseMeta.FileDescription,
                IsCriticalSystemProcess = baseMeta.IsCriticalSystemProcess || service.IsSharedHostFallback
            };
        }

        var category = baseMeta.IsCriticalSystemProcess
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
            FileDescription = baseMeta.FileDescription,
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
            }
        }

        if (!string.IsNullOrWhiteSpace(exePath))
        {
            processName = Path.GetFileName(exePath);
        }

        if (string.IsNullOrWhiteSpace(processName) && _etwProcessNames.TryGetValue(processId, out var etwName))
        {
            processName = etwName;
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

        string? description = !string.IsNullOrWhiteSpace(exePath)
            ? GetCachedFileDescription(exePath)
            : null;

        bool isCritical = processId <= 4 || CriticalSystemProcessNames.Contains(processName);

        var metadata = new BaseProcessMetadata(
            ProcessName: processName,
            ProcessStartTimeTicks: startTimeTicks,
            ExecutablePath: exePath,
            CommandLine: commandLine,
            FileDescription: description,
            IsCriticalSystemProcess: isCritical,
            CachedAtTicks: Stopwatch.GetTimestamp());

        if (_processCache.Count >= MaxCacheEntries)
        {
            _processCache.Clear();
        }
        _processCache[processId] = metadata;
        return metadata;
    }

    private string? GetCachedFileDescription(string exePath)
    {
        if (_fileDescriptionCache.Count >= MaxCacheEntries && !_fileDescriptionCache.ContainsKey(exePath))
        {
            _fileDescriptionCache.Clear();
        }

        return _fileDescriptionCache.GetOrAdd(exePath, static path =>
        {
            try
            {
                if (!File.Exists(path))
                {
                    return null;
                }

                var info = FileVersionInfo.GetVersionInfo(path);
                return string.IsNullOrWhiteSpace(info.FileDescription) ? null : info.FileDescription.Trim();
            }
            catch
            {
                return null;
            }
        });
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
