using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using DiskWatcher.Windows.Native;

namespace DiskWatcher.Windows.Processes;

public sealed record ServiceResolution(
    string? ExactServiceName,
    string? DisplayName,
    bool IsSharedHostFallback);

/// <summary>
/// 维护运行中 Windows 服务与 PID 的映射，并在遇到共享 svchost.exe 时通过读取线程 TEB.SubProcessTag
/// 与 sechost.dll!I_QueryTagInformation 精准还原到具体单个服务。
/// </summary>
public sealed class WindowsServiceCatalog
{
    public sealed record ServiceEntry(string ServiceName, string DisplayName, int ProcessId);

    private readonly object _refreshLock = new();
    private readonly TimeSpan _refreshInterval = TimeSpan.FromSeconds(5);
    private readonly ConcurrentDictionary<(int Pid, uint Tag), string> _tagCache = new();

    private Dictionary<int, ServiceEntry[]> _servicesByPid = new();
    private Dictionary<string, ServiceEntry> _servicesByName = new(StringComparer.OrdinalIgnoreCase);
    private long _lastRefreshTicks;

    public WindowsServiceCatalog()
    {
        Refresh();
    }

    public void Refresh()
    {
        lock (_refreshLock)
        {
            var (byPid, byName) = QueryRunningServices();
            _servicesByPid = byPid;
            _servicesByName = byName;
            _lastRefreshTicks = Stopwatch.GetTimestamp();
            if (_tagCache.Count > 2048)
            {
                _tagCache.Clear();
            }
        }
    }

    public ServiceResolution? ResolveService(int processId, int threadId)
    {
        if (processId <= 4)
        {
            return null;
        }

        EnsureFresh();

        var byPid = _servicesByPid;
        if (!byPid.TryGetValue(processId, out var services) || services.Length == 0)
        {
            return null;
        }

        // Windows 10/11 启用 Svchost Split 后绝大多数服务独占一个 PID，可直接 O(1) 命中
        if (services.Length == 1)
        {
            return new ServiceResolution(services[0].ServiceName, services[0].DisplayName, IsSharedHostFallback: false);
        }

        // 共享 svchost.exe：通过发起 I/O 的线程 TEB.SubProcessTag 解析具体服务名
        if (threadId > 0)
        {
            uint serviceTag = TryReadThreadServiceTag(processId, threadId);
            if (serviceTag != 0)
            {
                string? resolvedName = ResolveServiceNameFromTag(processId, serviceTag);
                if (!string.IsNullOrWhiteSpace(resolvedName))
                {
                    var byName = _servicesByName;
                    string displayName = byName.TryGetValue(resolvedName, out var entry)
                        ? entry.DisplayName
                        : resolvedName;
                    return new ServiceResolution(resolvedName, displayName, IsSharedHostFallback: false);
                }
            }
        }

        // 线程已退出或 PPL 拒绝读取内存时，安全回退为共享服务宿主摘要（不指定单个 ServiceName 以防误停其他服务）
        string summary = services.Length <= 3
            ? string.Join(", ", services.Select(s => s.ServiceName))
            : $"{string.Join(", ", services.Take(3).Select(s => s.ServiceName))} 等 {services.Length} 个服务";

        return new ServiceResolution(
            ExactServiceName: null,
            DisplayName: $"服务宿主 ({summary})",
            IsSharedHostFallback: true);
    }

    private void EnsureFresh()
    {
        long now = Stopwatch.GetTimestamp();
        if (_lastRefreshTicks != 0 && Stopwatch.GetElapsedTime(_lastRefreshTicks, now) < _refreshInterval)
        {
            return;
        }

        if (Monitor.TryEnter(_refreshLock))
        {
            try
            {
                if (_lastRefreshTicks == 0 || Stopwatch.GetElapsedTime(_lastRefreshTicks, now) >= _refreshInterval)
                {
                    var (byPid, byName) = QueryRunningServices();
                    _servicesByPid = byPid;
                    _servicesByName = byName;
                    _lastRefreshTicks = Stopwatch.GetTimestamp();
                }
            }
            finally
            {
                Monitor.Exit(_refreshLock);
            }
        }
    }

    private string? ResolveServiceNameFromTag(int processId, uint serviceTag)
    {
        var cacheKey = (processId, serviceTag);
        if (_tagCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        string? serviceName = Advapi32Native.TryQueryServiceNameFromTag(processId, serviceTag);
        if (!string.IsNullOrWhiteSpace(serviceName))
        {
            _tagCache[cacheKey] = serviceName;
        }

        return serviceName;
    }

    private static uint TryReadThreadServiceTag(int processId, int threadId)
    {
        IntPtr threadHandle = Kernel32Native.OpenThread(Kernel32Native.THREAD_QUERY_LIMITED_INFORMATION, false, threadId);
        if (threadHandle == IntPtr.Zero)
        {
            return 0;
        }

        try
        {
            var tbi = new NtdllNative.THREAD_BASIC_INFORMATION();
            int status = NtdllNative.NtQueryInformationThread(
                threadHandle,
                NtdllNative.ThreadBasicInformation,
                ref tbi,
                Marshal.SizeOf<NtdllNative.THREAD_BASIC_INFORMATION>(),
                out _);

            if (status != 0 || tbi.TebBaseAddress == IntPtr.Zero)
            {
                return 0;
            }

            IntPtr processHandle = Kernel32Native.OpenProcess(
                Kernel32Native.PROCESS_VM_READ | Kernel32Native.PROCESS_QUERY_LIMITED_INFORMATION,
                false,
                processId);
            if (processHandle == IntPtr.Zero)
            {
                return 0;
            }

            try
            {
                IntPtr tagAddress = IntPtr.Add(tbi.TebBaseAddress, NtdllNative.TebSubProcessTagOffset);
                if (Kernel32Native.ReadProcessMemory(
                        processHandle,
                        tagAddress,
                        out IntPtr rawTag,
                        (nuint)IntPtr.Size,
                        out nuint bytesRead) &&
                    bytesRead == (nuint)IntPtr.Size)
                {
                    return unchecked((uint)rawTag.ToInt64());
                }
            }
            finally
            {
                Kernel32Native.CloseHandle(processHandle);
            }
        }
        catch
        {
            // 受保护进程或已退出线程安全忽略
        }
        finally
        {
            Kernel32Native.CloseHandle(threadHandle);
        }

        return 0;
    }

    private static (Dictionary<int, ServiceEntry[]> ByPid, Dictionary<string, ServiceEntry> ByName) QueryRunningServices()
    {
        var byPidBuilder = new Dictionary<int, List<ServiceEntry>>();
        var byName = new Dictionary<string, ServiceEntry>(StringComparer.OrdinalIgnoreCase);

        IntPtr scm = Advapi32Native.OpenSCManagerW(null, null, Advapi32Native.SC_MANAGER_ENUMERATE_SERVICE);
        if (scm == IntPtr.Zero)
        {
            return (new Dictionary<int, ServiceEntry[]>(), byName);
        }

        try
        {
            uint resumeHandle = 0;
            Advapi32Native.EnumServicesStatusExW(
                scm,
                Advapi32Native.SC_ENUM_PROCESS_INFO,
                Advapi32Native.SERVICE_WIN32,
                Advapi32Native.SERVICE_ACTIVE,
                IntPtr.Zero,
                0,
                out uint bytesNeeded,
                out _,
                ref resumeHandle,
                null);

            if (bytesNeeded == 0)
            {
                return (new Dictionary<int, ServiceEntry[]>(), byName);
            }

            // 预留额外空间以防服务数量在两次调用之间变化
            uint bufferSize = bytesNeeded + 4096;
            IntPtr buffer = Marshal.AllocHGlobal((int)bufferSize);
            try
            {
                resumeHandle = 0;
                bool ok = Advapi32Native.EnumServicesStatusExW(
                    scm,
                    Advapi32Native.SC_ENUM_PROCESS_INFO,
                    Advapi32Native.SERVICE_WIN32,
                    Advapi32Native.SERVICE_ACTIVE,
                    buffer,
                    bufferSize,
                    out _,
                    out uint returnedCount,
                    ref resumeHandle,
                    null);

                if (!ok && Marshal.GetLastWin32Error() != Advapi32Native.ERROR_MORE_DATA)
                {
                    return (new Dictionary<int, ServiceEntry[]>(), byName);
                }

                int structSize = Marshal.SizeOf<Advapi32Native.ENUM_SERVICE_STATUS_PROCESS>();
                for (int i = 0; i < returnedCount; i++)
                {
                    var item = Marshal.PtrToStructure<Advapi32Native.ENUM_SERVICE_STATUS_PROCESS>(
                        IntPtr.Add(buffer, i * structSize));

                    int pid = unchecked((int)item.ServiceStatusProcess.dwProcessId);
                    if (pid <= 0)
                    {
                        continue;
                    }

                    string serviceName = Marshal.PtrToStringUni(item.lpServiceName) ?? string.Empty;
                    string displayName = Marshal.PtrToStringUni(item.lpDisplayName) ?? serviceName;
                    if (string.IsNullOrWhiteSpace(serviceName))
                    {
                        continue;
                    }

                    var entry = new ServiceEntry(serviceName, displayName, pid);
                    byName[serviceName] = entry;

                    if (!byPidBuilder.TryGetValue(pid, out var list))
                    {
                        list = [];
                        byPidBuilder[pid] = list;
                    }
                    list.Add(entry);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            Advapi32Native.CloseServiceHandle(scm);
        }

        var byPid = new Dictionary<int, ServiceEntry[]>(byPidBuilder.Count);
        foreach (var (pid, list) in byPidBuilder)
        {
            byPid[pid] = list.ToArray();
        }

        return (byPid, byName);
    }
}
