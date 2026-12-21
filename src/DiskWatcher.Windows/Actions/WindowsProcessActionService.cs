using System.Diagnostics;
using System.ServiceProcess;
using DiskWatcher.Core.Interfaces;
using DiskWatcher.Core.Models;

namespace DiskWatcher.Windows.Actions;

/// <summary>
/// 提供打开文件所在位置、终止非关键进程以及停止/重启 Windows 服务的快捷操作。
/// </summary>
public sealed class WindowsProcessActionService : IProcessActionService
{
    private static readonly TimeSpan ServiceOperationTimeout = TimeSpan.FromSeconds(15);

    public ActionResult OpenFileLocation(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return new ActionResult(false, "没有可用的文件路径。");
        }

        try
        {
            string trimmed = path.Trim();
            if (File.Exists(trimmed))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{trimmed}\"",
                    UseShellExecute = false
                });
                return new ActionResult(true, $"已在资源管理器中定位：{trimmed}");
            }

            string? directory = Directory.Exists(trimmed) ? trimmed : Path.GetDirectoryName(trimmed);
            if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{directory}\"",
                    UseShellExecute = false
                });
                return new ActionResult(true, $"目标文件可能已删除，已打开上级目录：{directory}");
            }

            return new ActionResult(false, $"找不到文件或目录：{trimmed}");
        }
        catch (Exception ex)
        {
            return new ActionResult(false, $"无法打开文件夹：{ex.Message}");
        }
    }

    public ActionResult TerminateProcess(ProcessIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);

        if (identity.ProcessId <= 4 || identity.IsCriticalSystemProcess)
        {
            return new ActionResult(false, $"已阻止终止关键系统进程 {identity.DisplayName} (PID {identity.ProcessId})，以防系统崩溃或蓝屏。");
        }

        if (identity.ProcessId == Environment.ProcessId)
        {
            return new ActionResult(false, "不能终止 DiskWatcher 自身进程。");
        }

        try
        {
            using var proc = Process.GetProcessById(identity.ProcessId);
            proc.Kill(entireProcessTree: false);
            return new ActionResult(true, $"已终止进程 {identity.ProcessName} (PID {identity.ProcessId})。");
        }
        catch (ArgumentException)
        {
            return new ActionResult(false, $"进程 PID {identity.ProcessId} 已经退出。");
        }
        catch (Exception ex)
        {
            return new ActionResult(false, $"终止进程失败：{ex.Message}");
        }
    }

    public Task<ActionResult> StopServiceAsync(string serviceName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(serviceName))
        {
            return Task.FromResult(new ActionResult(false, "未识别到可独立停止的服务名称。"));
        }

        return Task.Run(() =>
        {
            try
            {
                using var controller = new ServiceController(serviceName);
                controller.Refresh();

                if (controller.Status is ServiceControllerStatus.Stopped or ServiceControllerStatus.StopPending)
                {
                    return new ActionResult(true, $"服务 {serviceName} 已处于停止状态。");
                }

                if (!controller.CanStop)
                {
                    return new ActionResult(false, $"系统拒绝停止受保护服务 {serviceName}（CanStop = false）。");
                }

                controller.Stop();
                controller.WaitForStatus(ServiceControllerStatus.Stopped, ServiceOperationTimeout);
                return new ActionResult(true, $"已成功停止 Windows 服务：{serviceName}。");
            }
            catch (System.ServiceProcess.TimeoutException)
            {
                return new ActionResult(false, $"停止服务 {serviceName} 超时（超过 {ServiceOperationTimeout.TotalSeconds:0} 秒），服务可能仍在关闭中。");
            }
            catch (Exception ex)
            {
                return new ActionResult(false, $"停止服务 {serviceName} 失败：{ex.Message}");
            }
        }, cancellationToken);
    }

    public Task<ActionResult> RestartServiceAsync(string serviceName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(serviceName))
        {
            return Task.FromResult(new ActionResult(false, "未识别到可重启的服务名称。"));
        }

        return Task.Run(() =>
        {
            try
            {
                using var controller = new ServiceController(serviceName);
                controller.Refresh();

                if (controller.Status != ServiceControllerStatus.Stopped)
                {
                    if (!controller.CanStop)
                    {
                        return new ActionResult(false, $"服务 {serviceName} 不允许停止，无法重启。");
                    }

                    controller.Stop();
                    controller.WaitForStatus(ServiceControllerStatus.Stopped, ServiceOperationTimeout);
                }

                controller.Start();
                controller.WaitForStatus(ServiceControllerStatus.Running, ServiceOperationTimeout);
                return new ActionResult(true, $"已成功重启 Windows 服务：{serviceName}。");
            }
            catch (System.ServiceProcess.TimeoutException)
            {
                return new ActionResult(false, $"重启服务 {serviceName} 超时（超过 {ServiceOperationTimeout.TotalSeconds:0} 秒）。");
            }
            catch (Exception ex)
            {
                return new ActionResult(false, $"重启服务 {serviceName} 失败：{ex.Message}");
            }
        }, cancellationToken);
    }
}
