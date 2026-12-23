using System.ServiceProcess;
using DiskWatcher.Core.Services;

namespace DiskWatcher.Windows.Actions;

/// <summary>
/// 基于 <see cref="ServiceController"/> 的单服务控制实现。
/// 停止时显式关闭 .NET 默认的“连带停止依赖服务”，由 <see cref="ServiceDependencyCoordinator"/> 统一编排并负责恢复。
/// </summary>
internal sealed class WindowsServiceControlClient(TimeSpan operationTimeout) : IServiceControlClient
{
    public bool IsStopped(string serviceName)
    {
        using var controller = new ServiceController(serviceName);
        return controller.Status == ServiceControllerStatus.Stopped;
    }

    public bool CanStop(string serviceName)
    {
        using var controller = new ServiceController(serviceName);
        return controller.CanStop || controller.Status == ServiceControllerStatus.StopPending;
    }

    public string GetDisplayName(string serviceName)
    {
        using var controller = new ServiceController(serviceName);
        return controller.DisplayName;
    }

    public IReadOnlyList<string> GetDependentServices(string serviceName)
    {
        using var controller = new ServiceController(serviceName);
        var dependents = controller.DependentServices;
        try
        {
            return dependents.Select(d => d.ServiceName).ToArray();
        }
        finally
        {
            foreach (var dependent in dependents)
            {
                dependent.Dispose();
            }
        }
    }

    public void Stop(string serviceName)
    {
        using var controller = new ServiceController(serviceName);
        if (controller.Status == ServiceControllerStatus.Stopped)
        {
            return;
        }

        if (controller.Status != ServiceControllerStatus.StopPending)
        {
            controller.Stop(stopDependentServices: false);
        }

        WaitFor(controller, ServiceControllerStatus.Stopped, "停止");
    }

    public void Start(string serviceName)
    {
        using var controller = new ServiceController(serviceName);
        if (controller.Status == ServiceControllerStatus.Running)
        {
            return;
        }

        if (controller.Status != ServiceControllerStatus.StartPending)
        {
            controller.Start();
        }

        WaitFor(controller, ServiceControllerStatus.Running, "启动");
    }

    private void WaitFor(ServiceController controller, ServiceControllerStatus status, string action)
    {
        try
        {
            controller.WaitForStatus(status, operationTimeout);
        }
        catch (System.ServiceProcess.TimeoutException)
        {
            throw new InvalidOperationException($"等待服务{action}超过 {operationTimeout.TotalSeconds:0} 秒");
        }
    }
}
