using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using DiskWatcher.Core.Diagnostics;
using DiskWatcher.Windows.Native;

namespace DiskWatcher.Windows.Processes;

/// <param name="ExactServiceName">发起 I/O 的具体服务名；无法确定是同宿主中的哪个服务时为 null。</param>
/// <param name="SharedHostServices">宿主进程同时承载多个服务时，以逗号分隔的全部服务名；独占进程时为 null。</param>
public sealed record ServiceResolution(
    string? ExactServiceName,
    string? DisplayName,
    string? SharedHostServices);

/// <summary>
/// 维护运行中 Windows 服务与 PID 的映射，并在遇到共享 svchost.exe 时通过线程 TEB.SubProcessTag + I_QueryTagInformation 精准还原具体服务：
/// - SCM 刷新完全异步后台化，绝不阻塞事件处理线程；
/// - 正确处理 EnumServicesStatusExW 的 ERROR_MORE_DATA 多轮拉取；
/// - 对共享 svchost 线程引入 1 秒短 TTL 缓存（线程退出时即时清理），避免高 IOPS 下重复跨进程内存读取。
/// </summary>
public sealed class WindowsServiceCatalog
{
    public sealed record ServiceEntry(string ServiceName, string DisplayName, int ProcessId);

    /// <summary>
    /// 某个进程承载的服务。独占进程时 <see cref="Default"/> 就是该服务本身；
    /// 共享宿主时则是宿主摘要，用于线程已退出或 PPL 拒绝读取内存的情况（不指定单个服务名，以防误停其他服务）。
    /// </summary>
    private sealed class ServiceHost
    {
        public ServiceEntry[] Services { get; }
        public string? SharedNames { get; }
        public ServiceResolution Default { get; }

        public ServiceHost(ServiceEntry[] services)
        {
            Services = services;
            if (services.Length == 1)
            {
                Default = new ServiceResolution(services[0].ServiceName, services[0].DisplayName, SharedHostServices: null);
                return;
            }

            string[] names = services.Select(s => s.ServiceName).Order(StringComparer.OrdinalIgnoreCase).ToArray();
            SharedNames = string.Join(", ", names);
            string summary = names.Length <= 3
                ? SharedNames
                : $"{string.Join(", ", names.Take(3))} 等 {names.Length} 个服务";
            Default = new ServiceResolution(ExactServiceName: null, $"服务宿主 ({summary})", SharedNames);
        }
    }

    private readonly record struct CachedThreadService(ServiceResolution? Resolution, long CachedAtTicks);

    private static readonly TimeSpan ScmRefreshInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ThreadTagCacheTtl = TimeSpan.FromSeconds(1);

    private readonly object _refreshLock = new();
    private readonly IDiagnosticsSink? _diagnostics;
    private readonly ConcurrentDictionary<(int Pid, uint Tag), string> _tagNameCache = new();
    private readonly ConcurrentDictionary<int, CachedThreadService> _threadResolutionCache = new();

    private volatile Dictionary<int, ServiceHost> _hostsByPid = new();
    private volatile Dictionary<string, ServiceEntry> _servicesByName = new(StringComparer.OrdinalIgnoreCase);
    private long _lastRefreshTicks;
    private int _backgroundRefreshInFlight;

    public WindowsServiceCatalog(IDiagnosticsSink? diagnostics = null)
    {
        _diagnostics = diagnostics;
        Refresh();
    }

    public void Refresh()
    {
        lock (_refreshLock)
        {
            var (byPid, byName) = QueryRunningServices();
            _hostsByPid = byPid;
            _servicesByName = byName;
            Interlocked.Exchange(ref _lastRefreshTicks, Stopwatch.GetTimestamp());

            if (_tagNameCache.Count > 2048)
            {
                _tagNameCache.Clear();
            }

            if (_threadResolutionCache.Count > 4096)
            {
                _threadResolutionCache.Clear();
            }
        }
    }

    public void NotifyThreadStopped(int threadId)
    {
        if (threadId > 0)
        {
            _threadResolutionCache.TryRemove(threadId, out _);
        }
    }

    /// <summary>返回最近一次刷新时指定进程承载的全部运行中服务。</summary>
    public IReadOnlyList<ServiceEntry> GetHostedServices(int processId) =>
        _hostsByPid.TryGetValue(processId, out var host) ? host.Services : [];

    public ServiceResolution? ResolveService(int processId, int threadId)
    {
        if (processId <= 4)
        {
            return null;
        }

        TriggerBackgroundRefreshIfStale();

        if (!_hostsByPid.TryGetValue(processId, out var host))
        {
            return null;
        }

        // Windows 10/11 启用 Svchost Split 后绝大多数服务独占一个 PID，可直接 O(1) 命中
        if (host.SharedNames is null)
        {
            return host.Default;
        }

        // 共享 svchost.exe：先查 1 秒短 TTL 线程服务标签缓存，避免每秒数千次跨进程 ReadProcessMemory
        if (threadId > 0)
        {
            long nowTicks = Stopwatch.GetTimestamp();
            if (_threadResolutionCache.TryGetValue(threadId, out var cached) &&
                Stopwatch.GetElapsedTime(cached.CachedAtTicks, nowTicks) < ThreadTagCacheTtl)
            {
                if (cached.Resolution is not null)
                {
                    return cached.Resolution;
                }
            }
            else
            {
                ServiceResolution? resolved = ResolveSharedHostThread(processId, threadId, host.SharedNames);
                if (_threadResolutionCache.Count >= 4096)
                {
                    _threadResolutionCache.Clear();
                }
                _threadResolutionCache[threadId] = new CachedThreadService(resolved, nowTicks);

                if (resolved is not null)
                {
                    return resolved;
                }
            }
        }

        return host.Default;
    }

    private ServiceResolution? ResolveSharedHostThread(int processId, int threadId, string sharedNames)
    {
        uint serviceTag = TryReadThreadServiceTag(processId, threadId);
        if (serviceTag == 0)
        {
            return null;
        }

        string? resolvedName = ResolveServiceNameFromTag(processId, serviceTag);
        if (string.IsNullOrWhiteSpace(resolvedName))
        {
            return null;
        }

        var byName = _servicesByName;
        string displayName = byName.TryGetValue(resolvedName, out var entry)
            ? entry.DisplayName
            : resolvedName;
        return new ServiceResolution(resolvedName, displayName, sharedNames);
    }

    private void TriggerBackgroundRefreshIfStale()
    {
        long last = Interlocked.Read(ref _lastRefreshTicks);
        if (last != 0 && Stopwatch.GetElapsedTime(last) < ScmRefreshInterval)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _backgroundRefreshInFlight, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                Refresh();
            }
            catch (Exception ex)
            {
                _diagnostics?.Log(DiagnosticSeverity.Warning, "ServiceCatalog", $"后台刷新 Windows 服务列表失败：{ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _backgroundRefreshInFlight, 0);
            }
        });
    }

    private string? ResolveServiceNameFromTag(int processId, uint serviceTag)
    {
        var cacheKey = (processId, serviceTag);
        if (_tagNameCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        string? serviceName = Advapi32Native.TryQueryServiceNameFromTag(processId, serviceTag);
        if (!string.IsNullOrWhiteSpace(serviceName))
        {
            _tagNameCache[cacheKey] = serviceName;
        }

        return serviceName;
    }

    private static uint TryReadThreadServiceTag(int processId, int threadId)
    {
        using var threadHandle = Kernel32Native.OpenThread(Kernel32Native.THREAD_QUERY_LIMITED_INFORMATION, false, threadId);
        if (threadHandle.IsInvalid)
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

            using var processHandle = Kernel32Native.OpenProcess(
                Kernel32Native.PROCESS_VM_READ | Kernel32Native.PROCESS_QUERY_LIMITED_INFORMATION,
                false,
                processId);
            if (processHandle.IsInvalid)
            {
                return 0;
            }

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
        catch
        {
            // 受保护进程或已退出线程安全忽略
        }

        return 0;
    }

    private (Dictionary<int, ServiceHost> ByPid, Dictionary<string, ServiceEntry> ByName) QueryRunningServices()
    {
        var byPidBuilder = new Dictionary<int, List<ServiceEntry>>();
        var byName = new Dictionary<string, ServiceEntry>(StringComparer.OrdinalIgnoreCase);

        using var scm = Advapi32Native.OpenSCManagerW(null, null, Advapi32Native.SC_MANAGER_ENUMERATE_SERVICE);
        if (scm.IsInvalid)
        {
            _diagnostics?.Log(DiagnosticSeverity.Warning, "ServiceCatalog", $"OpenSCManagerW 失败 (Win32={Marshal.GetLastWin32Error()})。");
            return (new Dictionary<int, ServiceHost>(), byName);
        }

        uint resumeHandle = 0;
        uint bufferSize = 64 * 1024;
        IntPtr buffer = Marshal.AllocHGlobal((int)bufferSize);

        try
        {
            int structSize = Marshal.SizeOf<Advapi32Native.ENUM_SERVICE_STATUS_PROCESS>();

            // 循环处理 ERROR_MORE_DATA，确保在安装数百个服务的主机上完整枚举
            while (true)
            {
                bool ok = Advapi32Native.EnumServicesStatusExW(
                    scm,
                    Advapi32Native.SC_ENUM_PROCESS_INFO,
                    Advapi32Native.SERVICE_WIN32,
                    Advapi32Native.SERVICE_ACTIVE,
                    buffer,
                    bufferSize,
                    out uint bytesNeeded,
                    out uint returnedCount,
                    ref resumeHandle,
                    null);

                int err = ok ? 0 : Marshal.GetLastWin32Error();
                if (!ok && err != Advapi32Native.ERROR_MORE_DATA)
                {
                    _diagnostics?.Log(DiagnosticSeverity.Warning, "ServiceCatalog", $"EnumServicesStatusExW 失败 (Win32={err})。");
                    break;
                }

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

                    if (!list.Any(e => string.Equals(e.ServiceName, serviceName, StringComparison.OrdinalIgnoreCase)))
                    {
                        list.Add(entry);
                    }
                }

                if (ok)
                {
                    break;
                }

                // 若当前缓冲区连 1 条都放不下，则按 bytesNeeded 扩容后继续
                if (returnedCount == 0 && bytesNeeded > bufferSize && bytesNeeded <= 4 * 1024 * 1024)
                {
                    Marshal.FreeHGlobal(buffer);
                    bufferSize = bytesNeeded + 4096;
                    buffer = Marshal.AllocHGlobal((int)bufferSize);
                }
                else if (returnedCount == 0)
                {
                    break;
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        var byPid = new Dictionary<int, ServiceHost>(byPidBuilder.Count);
        foreach (var (pid, list) in byPidBuilder)
        {
            byPid[pid] = new ServiceHost(list.ToArray());
        }

        return (byPid, byName);
    }
}
