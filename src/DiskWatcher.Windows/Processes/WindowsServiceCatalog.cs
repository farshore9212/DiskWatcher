using System.Collections.Concurrent;
using System.Diagnostics;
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

    private sealed record CatalogSnapshot(
        Dictionary<int, ServiceHost> HostsByPid,
        Dictionary<string, string> DisplayNames);

    private readonly record struct CachedThreadService(int ProcessId, ServiceResolution? Resolution, long CachedAtTicks);

    private const int MaxCachedThreads = 4096;
    private const int MaxCachedTags = 2048;
    private static readonly TimeSpan ScmRefreshInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ThreadTagCacheTtl = TimeSpan.FromSeconds(1);

    private readonly object _refreshLock = new();
    private readonly IDiagnosticsSink? _diagnostics;
    private readonly ConcurrentDictionary<(int Pid, uint Tag), string> _tagNameCache = new();
    private readonly ConcurrentDictionary<int, CachedThreadService> _threadResolutionCache = new();
    private readonly ConcurrentDictionary<int, byte> _inaccessibleHosts = new();

    private volatile CatalogSnapshot _snapshot = new(new Dictionary<int, ServiceHost>(), new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
    private long _lastRefreshTicks;
    private int _backgroundRefreshInFlight;

    public WindowsServiceCatalog(IDiagnosticsSink? diagnostics = null)
    {
        _diagnostics = diagnostics;
        Refresh();
    }

    /// <summary>同步刷新运行中的 Windows 服务目录；若 SCM 查询失败则保留既有快照并返回 false。</summary>
    public bool Refresh()
    {
        lock (_refreshLock)
        {
            bool ok = RunningServiceEnumerator.TryEnumerate(_diagnostics, out var services);
            Interlocked.Exchange(ref _lastRefreshTicks, Stopwatch.GetTimestamp());
            if (!ok)
            {
                return false;
            }

            var hostsByPid = GroupByProcess(services);
            var displayNames = services
                .DistinctBy(static service => service.ServiceName, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(static service => service.ServiceName, static service => service.DisplayName, StringComparer.OrdinalIgnoreCase);

            _snapshot = new CatalogSnapshot(hostsByPid, displayNames);
            PruneExitedHosts(hostsByPid);
            return true;
        }
    }

    /// <summary>监控重启时清理易失的线程与 PPL 负缓存，防止暂停期间 PID 复用导致宿主永久跳过标签解析。</summary>
    public void ResetVolatileCaches()
    {
        _inaccessibleHosts.Clear();
        _threadResolutionCache.Clear();
    }

    /// <summary>PID 被系统复用时清理该 PID 遗留的服务标签与受保护进程负缓存。</summary>
    public void NotifyProcessStarted(int processId)
    {
        if (processId <= 0)
        {
            return;
        }

        _inaccessibleHosts.TryRemove(processId, out _);
        foreach (var entry in _tagNameCache)
        {
            if (entry.Key.Pid == processId)
            {
                _tagNameCache.TryRemove(entry.Key, out _);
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
        _snapshot.HostsByPid.TryGetValue(processId, out var host) ? host.Services : [];

    public ServiceResolution? ResolveService(int processId, int threadId)
    {
        if (processId <= 4)
        {
            return null;
        }

        TriggerBackgroundRefreshIfStale();

        var snapshot = _snapshot;
        if (!snapshot.HostsByPid.TryGetValue(processId, out var host))
        {
            return null;
        }

        // Windows 10/11 启用 Svchost Split 后绝大多数服务独占一个 PID，可直接 O(1) 命中
        if (host.SharedNames is null)
        {
            return host.Default;
        }

        return (threadId > 0 ? ResolveSharedHostThreadCached(processId, threadId, host.SharedNames, snapshot.DisplayNames) : null) ?? host.Default;
    }

    /// <summary>1 秒内重复查询同一进程的同一线程直接用缓存，避免高 IOPS 下每秒数千次跨进程 ReadProcessMemory；查不到的结果同样缓存。</summary>
    private ServiceResolution? ResolveSharedHostThreadCached(
        int processId,
        int threadId,
        string sharedNames,
        Dictionary<string, string> displayNames)
    {
        if (_inaccessibleHosts.ContainsKey(processId))
        {
            return null;
        }

        long now = Stopwatch.GetTimestamp();
        if (_threadResolutionCache.TryGetValue(threadId, out var cached) &&
            cached.ProcessId == processId &&
            Stopwatch.GetElapsedTime(cached.CachedAtTicks, now) < ThreadTagCacheTtl)
        {
            return cached.Resolution;
        }

        if (_threadResolutionCache.Count >= MaxCachedThreads)
        {
            _threadResolutionCache.Clear();
        }

        var resolved = ResolveSharedHostThread(processId, threadId, sharedNames, displayNames);
        _threadResolutionCache[threadId] = new CachedThreadService(processId, resolved, now);
        return resolved;
    }

    private ServiceResolution? ResolveSharedHostThread(
        int processId,
        int threadId,
        string sharedNames,
        Dictionary<string, string> displayNames)
    {
        uint serviceTag = ThreadServiceTag.TryRead(processId, threadId, out bool processAccessDenied);
        if (processAccessDenied)
        {
            _inaccessibleHosts.TryAdd(processId, 0);
            return null;
        }

        if (serviceTag == 0)
        {
            return null;
        }

        string? resolvedName = ResolveServiceNameFromTag(processId, serviceTag);
        if (string.IsNullOrWhiteSpace(resolvedName))
        {
            return null;
        }

        return new ServiceResolution(resolvedName, displayNames.GetValueOrDefault(resolvedName, resolvedName), sharedNames);
    }

    private void PruneExitedHosts(Dictionary<int, ServiceHost> activeHosts)
    {
        foreach (var entry in _inaccessibleHosts)
        {
            if (!activeHosts.ContainsKey(entry.Key))
            {
                _inaccessibleHosts.TryRemove(entry.Key, out _);
            }
        }

        if (_tagNameCache.Count > MaxCachedTags)
        {
            _tagNameCache.Clear();
            return;
        }

        foreach (var entry in _tagNameCache)
        {
            if (!activeHosts.ContainsKey(entry.Key.Pid))
            {
                _tagNameCache.TryRemove(entry.Key, out _);
            }
        }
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

    private static Dictionary<int, ServiceHost> GroupByProcess(List<ServiceEntry> services) => services
        .GroupBy(static service => service.ProcessId)
        .ToDictionary(
            static host => host.Key,
            static host => new ServiceHost(host.DistinctBy(static service => service.ServiceName, StringComparer.OrdinalIgnoreCase).ToArray()));
}
