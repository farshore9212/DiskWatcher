using DiskWatcher.Core.Interfaces;

namespace DiskWatcher.Core.Services;

/// <summary>会随目标服务一并停止的依赖服务。</summary>
public sealed record DependentService(string ServiceName, string DisplayName);

/// <summary>
/// 单个 Windows 服务的基本控制原语。停止 / 启动均应等待到位，失败或超时时抛出异常。
/// </summary>
public interface IServiceControlClient
{
    bool IsStopped(string serviceName);
    bool CanStop(string serviceName);
    string GetDisplayName(string serviceName);

    /// <summary>列出依赖指定服务的其它服务（不要求递归展开）。</summary>
    IReadOnlyList<string> GetDependentServices(string serviceName);

    /// <summary>只停止该服务本身，不处理依赖它的服务。</summary>
    void Stop(string serviceName);

    void Start(string serviceName);
}

/// <summary>
/// 按依赖顺序停止与重启 Windows 服务：
/// 停止时先停依赖方；重启后按相反顺序恢复原本在运行的依赖方；中途失败时尽力恢复已停止的服务，并如实报告结果。
/// </summary>
public sealed class ServiceDependencyCoordinator
{
    private readonly IServiceControlClient _client;

    public ServiceDependencyCoordinator(IServiceControlClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        _client = client;
    }

    /// <summary>返回正在运行的依赖服务，顺序即安全的停止顺序（最外层依赖方在前）。</summary>
    public IReadOnlyList<DependentService> GetActiveDependents(string serviceName)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { serviceName };
        var stopOrder = new List<DependentService>();
        Visit(serviceName, visited, stopOrder);
        return stopOrder;
    }

    public ActionResult Stop(string serviceName)
    {
        if (_client.IsStopped(serviceName))
        {
            return new ActionResult(true, $"服务 {serviceName} 已处于停止状态。");
        }

        if (!_client.CanStop(serviceName))
        {
            return new ActionResult(false, $"系统拒绝停止受保护服务 {serviceName}（CanStop = false）。");
        }

        var stopped = new List<string>();
        if (TryStopAll(serviceName, stopped) is { } failure)
        {
            return failure;
        }

        return new ActionResult(true, stopped.Count == 0
            ? $"已成功停止 Windows 服务：{serviceName}。"
            : $"已成功停止 Windows 服务：{serviceName}，并一并停止依赖它的服务：{string.Join("、", stopped)}。");
    }

    public ActionResult Restart(string serviceName)
    {
        var stopped = new List<string>();
        if (!_client.IsStopped(serviceName))
        {
            if (!_client.CanStop(serviceName))
            {
                return new ActionResult(false, $"服务 {serviceName} 不允许停止，无法重启。");
            }

            if (TryStopAll(serviceName, stopped) is { } failure)
            {
                return failure;
            }
        }

        try
        {
            _client.Start(serviceName);
        }
        catch (Exception ex)
        {
            string pending = stopped.Count == 0
                ? string.Empty
                : $"依赖它的服务仍处于停止状态，请手动启动：{string.Join("、", stopped)}。";
            return new ActionResult(false, $"服务 {serviceName} 已停止，但重新启动失败：{ex.Message}。{pending}");
        }

        var notRestored = StartInReverse(stopped);
        if (notRestored.Count > 0)
        {
            return new ActionResult(false, $"已重启服务 {serviceName}，但以下依赖服务未能恢复，请手动启动：{string.Join("、", notRestored)}。");
        }

        return new ActionResult(true, stopped.Count == 0
            ? $"已成功重启 Windows 服务：{serviceName}。"
            : $"已成功重启 Windows 服务：{serviceName}，并恢复依赖它的服务：{string.Join("、", stopped)}。");
    }

    /// <summary>依次停止依赖方与目标服务；停止前先预检所有依赖服务均可停止，失败时恢复已停止的服务并返回失败结果，成功时返回 null。</summary>
    private ActionResult? TryStopAll(string serviceName, List<string> stoppedDependents)
    {
        var dependents = GetActiveDependents(serviceName);
        foreach (var dependent in dependents)
        {
            if (!_client.CanStop(dependent.ServiceName))
            {
                return new ActionResult(false, $"无法停止服务 {serviceName}：依赖它的受保护服务 {dependent.ServiceName} 不允许停止（CanStop = false）。");
            }
        }

        string current = serviceName;
        try
        {
            foreach (var dependent in dependents)
            {
                current = dependent.ServiceName;
                _client.Stop(current);
                stoppedDependents.Add(current);
            }

            current = serviceName;
            _client.Stop(serviceName);
            return null;
        }
        catch (Exception ex)
        {
            string subject = string.Equals(current, serviceName, StringComparison.OrdinalIgnoreCase)
                ? $"停止服务 {serviceName} 失败"
                : $"停止服务 {serviceName} 失败：依赖它的服务 {current} 无法停止";
            var notRestored = StartInReverse(stoppedDependents);
            string restore = notRestored.Count > 0
                ? $"以下服务未能恢复，请手动启动：{string.Join("、", notRestored)}。"
                : stoppedDependents.Count > 0 ? "已恢复先前停止的依赖服务。" : string.Empty;
            return new ActionResult(false, $"{subject}（{ex.Message}）。{restore}");
        }
    }

    private List<string> StartInReverse(List<string> services)
    {
        var failed = new List<string>();
        for (int i = services.Count - 1; i >= 0; i--)
        {
            try
            {
                // 启动某个服务时 SCM 可能已自动拉起它所依赖的服务
                if (_client.IsStopped(services[i]))
                {
                    _client.Start(services[i]);
                }
            }
            catch (Exception)
            {
                failed.Add(services[i]);
            }
        }

        return failed;
    }

    private void Visit(string serviceName, HashSet<string> visited, List<DependentService> stopOrder)
    {
        foreach (string dependent in _client.GetDependentServices(serviceName))
        {
            if (!visited.Add(dependent))
            {
                continue;
            }

            // 后序遍历：先处理更外层的依赖方，保证任何服务都在它的依赖方之后停止
            Visit(dependent, visited, stopOrder);
            if (!_client.IsStopped(dependent))
            {
                stopOrder.Add(new DependentService(dependent, _client.GetDisplayName(dependent)));
            }
        }
    }
}
