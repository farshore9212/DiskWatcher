using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using DiskWatcher.Core.Interfaces;
using DiskWatcher.Core.Models;
using DiskWatcher.Windows.Native;

namespace DiskWatcher.Windows.Processes;

/// <summary>
/// 解析应用进程、Windows 服务与系统内核进程元数据（可执行路径、命令行、文件描述及安全保护标记）。
/// 使用 NtQueryInformationProcess(ProcessCommandLineInformation = 60) 读取命令行，无需 PROCESS_VM_READ。
/// </summary>
public sealed class WindowsProcessMetadataResolver : IProcessMetadataResolver
{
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
        string? ExecutablePath,
        string? CommandLine,
        string? FileDescription,
        bool IsCriticalSystemProcess,
        long CachedAtTicks);

    private readonly WindowsServiceCatalog _serviceCatalog;
    private readonly ConcurrentDictionary<int, BaseProcessMetadata> _processCache = new();
    private readonly ConcurrentDictionary<int, string> _etwProcessNames = new();
    private readonly ConcurrentDictionary<string, string?> _fileDescriptionCache = new(StringComparer.OrdinalIgnoreCase);

    public WindowsProcessMetadataResolver(WindowsServiceCatalog? serviceCatalog = null)
    {
        Advapi32Native.TryEnableDebugPrivilege();
        _serviceCatalog = serviceCatalog ?? new WindowsServiceCatalog();
    }

    public void NotifyProcessStarted(int processId, string processName)
    {
        if (processId <= 0 || string.IsNullOrWhiteSpace(processName))
        {
            return;
        }

        _etwProcessNames[processId] = processName;
        // 若 PID 被系统复用，清除旧缓存
        _processCache.TryRemove(processId, out _);
    }

    public void NotifyProcessStopped(int processId)
    {
        // 不立即删除元数据，保留给已完成但仍在缓冲队列里的 ETW 事件使用；下次 PID 复用时自然覆盖
        if (_processCache.Count > 4096)
        {
            _processCache.Clear();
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
            effectivePid = TryGetProcessIdFromThread(threadId);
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
            // 如果上次未获取到路径，30 秒后允许重试一次
            if (!string.IsNullOrEmpty(cached.ExecutablePath) ||
                Stopwatch.GetElapsedTime(cached.CachedAtTicks) < TimeSpan.FromSeconds(30))
            {
                return cached;
            }
        }

        string? exePath = null;
        string? commandLine = null;
        string? processName = null;

        IntPtr handle = Kernel32Native.OpenProcess(Kernel32Native.PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
        if (handle != IntPtr.Zero)
        {
            try
            {
                exePath = QueryProcessImagePath(handle);
                commandLine = QueryProcessCommandLine(handle);
            }
            finally
            {
                Kernel32Native.CloseHandle(handle);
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
            ExecutablePath: exePath,
            CommandLine: commandLine,
            FileDescription: description,
            IsCriticalSystemProcess: isCritical,
            CachedAtTicks: Stopwatch.GetTimestamp());

        _processCache[processId] = metadata;
        return metadata;
    }

    private string? GetCachedFileDescription(string exePath)
    {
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

    private static int TryGetProcessIdFromThread(int threadId)
    {
        IntPtr threadHandle = Kernel32Native.OpenThread(Kernel32Native.THREAD_QUERY_LIMITED_INFORMATION, false, threadId);
        if (threadHandle == IntPtr.Zero)
        {
            return -1;
        }

        try
        {
            int pid = Kernel32Native.GetProcessIdOfThread(threadHandle);
            return pid > 0 ? pid : -1;
        }
        finally
        {
            Kernel32Native.CloseHandle(threadHandle);
        }
    }

    private static string? QueryProcessImagePath(IntPtr processHandle)
    {
        var buffer = new char[1024];
        uint size = (uint)buffer.Length;
        return Kernel32Native.QueryFullProcessImageNameW(processHandle, 0, buffer, ref size) && size > 0
            ? new string(buffer, 0, (int)size)
            : null;
    }

    private static string? QueryProcessCommandLine(IntPtr processHandle)
    {
        int bufferSize = 2048;
        IntPtr buffer = Marshal.AllocHGlobal(bufferSize);
        try
        {
            int status = NtdllNative.NtQueryInformationProcess(
                processHandle,
                NtdllNative.ProcessCommandLineInformation,
                buffer,
                bufferSize,
                out int requiredLength);

            // STATUS_INFO_LENGTH_MISMATCH (0xC0000004) 或 STATUS_BUFFER_TOO_SMALL (0xC0000023)
            if (status != 0 && requiredLength > bufferSize && requiredLength <= 65536)
            {
                Marshal.FreeHGlobal(buffer);
                bufferSize = requiredLength + 64;
                buffer = Marshal.AllocHGlobal(bufferSize);
                status = NtdllNative.NtQueryInformationProcess(
                    processHandle,
                    NtdllNative.ProcessCommandLineInformation,
                    buffer,
                    bufferSize,
                    out _);
            }

            if (status != 0)
            {
                return null;
            }

            var unicode = Marshal.PtrToStructure<NtdllNative.UNICODE_STRING>(buffer);
            if (unicode.Length == 0 || unicode.Buffer == IntPtr.Zero)
            {
                return null;
            }

            return Marshal.PtrToStringUni(unicode.Buffer, unicode.Length / 2)?.Trim();
        }
        catch
        {
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}
