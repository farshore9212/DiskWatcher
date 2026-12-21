using System.Diagnostics;
using System.ServiceProcess;
using DiskWatcher.Core.Diagnostics;
using DiskWatcher.Core.Interfaces;
using DiskWatcher.Core.Models;
using DiskWatcher.Windows.Native;

namespace DiskWatcher.Windows.Actions;

/// <summary>
/// 提供打开文件所在位置（优先 SHOpenFolderAndSelectItems 避免逗号路径 Bug）、
/// 带 PID 复用防误杀校验的进程终止，以及异步 Windows 服务停启操作。
/// </summary>
public sealed class WindowsProcessActionService : IProcessActionService
{
    private static readonly TimeSpan ServiceOperationTimeout = TimeSpan.FromSeconds(15);
    private readonly IDiagnosticsSink? _diagnostics;

    public WindowsProcessActionService(IDiagnosticsSink? diagnostics = null)
    {
        _diagnostics = diagnostics;
    }

    public ActionResult OpenFileLocation(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return new ActionResult(false, "没有可用的文件路径。");
        }

        try
        {
            string fullPath = Path.GetFullPath(path.Trim());
            if (File.Exists(fullPath))
            {
                if (Shell32Native.TryOpenFolderAndSelectFile(fullPath))
                {
                    return new ActionResult(true, $"已在资源管理器中定位：{fullPath}");
                }

                // 回退到 explorer.exe
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{fullPath}\"",
                    UseShellExecute = false
                });
                return new ActionResult(true, $"已在资源管理器中定位：{fullPath}");
            }

            string? directory = Directory.Exists(fullPath) ? fullPath : Path.GetDirectoryName(fullPath);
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

            return new ActionResult(false, $"找不到文件或目录：{fullPath}");
        }
        catch (Exception ex)
        {
            _diagnostics?.Log(DiagnosticSeverity.Warning, "Actions", $"打开文件位置失败 ({path})：{ex.Message}");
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
            // 防 PID 复用误杀校验：比对当前 PID 的创建时间与进程名是否与捕获快照一致
            using (var checkHandle = Kernel32Native.OpenProcess(Kernel32Native.PROCESS_QUERY_LIMITED_INFORMATION, false, identity.ProcessId))
            {
                if (!checkHandle.IsInvalid && identity.ProcessStartTimeTicks > 0 &&
                    Kernel32Native.GetProcessTimes(checkHandle, out long liveCreationTime, out _, out _, out _))
                {
                    if (liveCreationTime != identity.ProcessStartTimeTicks)
                    {
                        const string reusedMsg = "原进程已退出且该 PID 已被新进程复用，已自动阻止误杀。";
                        _diagnostics?.Log(DiagnosticSeverity.Warning, "Actions", $"PID {identity.ProcessId} 复用校验拦截：{identity.ProcessName}。");
                        return new ActionResult(false, reusedMsg);
                    }
                }
            }

            using var proc = Process.GetProcessById(identity.ProcessId);
            string expectedBaseName = Path.GetFileNameWithoutExtension(identity.ProcessName);
            if (!string.IsNullOrWhiteSpace(expectedBaseName) &&
                !expectedBaseName.StartsWith("PID ", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(proc.ProcessName, expectedBaseName, StringComparison.OrdinalIgnoreCase))
            {
                string mismatchMsg = $"PID {identity.ProcessId} 当前对应进程为 {proc.ProcessName}（原为 {identity.ProcessName}），已阻止误杀。";
                _diagnostics?.Log(DiagnosticSeverity.Warning, "Actions", mismatchMsg);
                return new ActionResult(false, mismatchMsg);
            }

            proc.Kill(entireProcessTree: false);
            _diagnostics?.Log(DiagnosticSeverity.Info, "Actions", $"已终止进程：{identity.ProcessName} (PID {identity.ProcessId})。");
            return new ActionResult(true, $"已终止进程 {identity.ProcessName} (PID {identity.ProcessId})。");
        }
        catch (ArgumentException)
        {
            return new ActionResult(false, $"进程 PID {identity.ProcessId} 已经退出。");
        }
        catch (Exception ex)
        {
            _diagnostics?.Log(DiagnosticSeverity.Error, "Actions", $"终止进程 PID {identity.ProcessId} 失败：{ex.Message}");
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
                _diagnostics?.Log(DiagnosticSeverity.Info, "Actions", $"已停止 Windows 服务：{serviceName}。");
                return new ActionResult(true, $"已成功停止 Windows 服务：{serviceName}。");
            }
            catch (System.ServiceProcess.TimeoutException)
            {
                return new ActionResult(false, $"停止服务 {serviceName} 超时（超过 {ServiceOperationTimeout.TotalSeconds:0} 秒），服务可能仍在关闭中。");
            }
            catch (Exception ex)
            {
                _diagnostics?.Log(DiagnosticSeverity.Error, "Actions", $"停止服务 {serviceName} 失败：{ex.Message}");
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
                _diagnostics?.Log(DiagnosticSeverity.Info, "Actions", $"已重启 Windows 服务：{serviceName}。");
                return new ActionResult(true, $"已成功重启 Windows 服务：{serviceName}。");
            }
            catch (System.ServiceProcess.TimeoutException)
            {
                return new ActionResult(false, $"重启服务 {serviceName} 超时（超过 {ServiceOperationTimeout.TotalSeconds:0} 秒）。");
            }
            catch (Exception ex)
            {
                _diagnostics?.Log(DiagnosticSeverity.Error, "Actions", $"重启服务 {serviceName} 失败：{ex.Message}");
                return new ActionResult(false, $"重启服务 {serviceName} 失败：{ex.Message}");
            }
        }, cancellationToken);
    }
}
