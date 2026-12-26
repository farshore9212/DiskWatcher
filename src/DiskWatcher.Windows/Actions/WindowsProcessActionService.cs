using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using DiskWatcher.Core.Diagnostics;
using DiskWatcher.Core.Interfaces;
using DiskWatcher.Core.Models;
using DiskWatcher.Core.Services;
using DiskWatcher.Windows.Native;
using DiskWatcher.Windows.Processes;

namespace DiskWatcher.Windows.Actions;

/// <summary>
/// 提供打开文件所在位置（优先 SHOpenFolderAndSelectItems 避免逗号路径 Bug）、
/// 带 PID 复用防误杀校验的进程终止，以及异步 Windows 服务停启操作。
/// </summary>
public sealed class WindowsProcessActionService : IProcessActionService
{
    private const int ErrorInvalidParameter = 87; // OpenProcess 对不存在的 PID 返回该错误码
    private static readonly TimeSpan ServiceOperationTimeout = TimeSpan.FromSeconds(15);
    private readonly WindowsServiceCatalog _serviceCatalog;
    private readonly ServiceDependencyCoordinator _services;
    private readonly IDiagnosticsSink? _diagnostics;

    public WindowsProcessActionService(WindowsServiceCatalog serviceCatalog, IDiagnosticsSink? diagnostics = null)
    {
        ArgumentNullException.ThrowIfNull(serviceCatalog);
        _serviceCatalog = serviceCatalog;
        _services = new ServiceDependencyCoordinator(new WindowsServiceControlClient(ServiceOperationTimeout));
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

    /// <remarks>
    /// 校验与终止使用同一个进程句柄：句柄存续期间 PID 不会被复用，因此通过校验的进程就是最终被终止的进程。
    /// </remarks>
    public ActionResult TerminateProcess(ProcessIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);

        if (identity.ProcessId == Environment.ProcessId)
        {
            return new ActionResult(false, "不能终止 DiskWatcher 自身进程。");
        }

        if (identity.IsSharedServiceHost)
        {
            return Refuse(SharedHostMessage(identity.DisplayName, identity.ProcessId, identity.SharedHostServices));
        }

        if (!identity.CanBeTerminated)
        {
            return Refuse(CriticalProcessMessage(identity));
        }

        using var handle = Kernel32Native.OpenProcess(
            Kernel32Native.PROCESS_TERMINATE | Kernel32Native.PROCESS_QUERY_LIMITED_INFORMATION,
            false,
            identity.ProcessId);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            return error == ErrorInvalidParameter
                ? new ActionResult(false, $"进程 PID {identity.ProcessId} 已经退出。")
                : Fail(identity, error);
        }

        if (FindReasonToRefuse(handle, identity) is { } reason)
        {
            return Refuse(reason);
        }

        if (!Kernel32Native.TerminateProcess(handle, uExitCode: 1))
        {
            return Fail(identity, Marshal.GetLastWin32Error());
        }

        string message = $"已终止进程 {identity.ProcessName} (PID {identity.ProcessId})。";
        _diagnostics?.Log(DiagnosticSeverity.Info, "Actions", message);
        return new ActionResult(true, message);
    }

    public Task<IReadOnlyList<DependentService>> GetActiveDependentServicesAsync(string serviceName, CancellationToken cancellationToken = default) =>
        Task.Run(() => _services.GetActiveDependents(serviceName), cancellationToken);

    public Task<ActionResult> StopServiceAsync(string serviceName, CancellationToken cancellationToken = default) =>
        RunServiceOperationAsync("停止", serviceName, _services.Stop, cancellationToken);

    public Task<ActionResult> RestartServiceAsync(string serviceName, CancellationToken cancellationToken = default) =>
        RunServiceOperationAsync("重启", serviceName, _services.Restart, cancellationToken);

    private Task<ActionResult> RunServiceOperationAsync(
        string action,
        string serviceName,
        Func<string, ActionResult> operation,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(serviceName))
        {
            return Task.FromResult(new ActionResult(false, $"未识别到可{action}的服务名称。"));
        }

        return Task.Run(() =>
        {
            ActionResult result;
            try
            {
                result = operation(serviceName);
            }
            catch (Exception ex)
            {
                // ServiceController 的外层异常只说明“无法打开 / 无法停止”，真正原因在内层 Win32 异常中
                result = new ActionResult(false, $"{action}服务 {serviceName} 失败：{ex.InnerException?.Message ?? ex.Message}");
            }

            _diagnostics?.Log(result.Success ? DiagnosticSeverity.Info : DiagnosticSeverity.Error, "Actions", result.Message);
            return result;
        }, cancellationToken);
    }

    /// <summary>界面上的身份信息可能已过期，终止前以系统当前状态为准重新确认；可以终止时返回 null。</summary>
    private string? FindReasonToRefuse(SafeKernelHandle handle, ProcessIdentity identity)
    {
        if (DescribeIdentityMismatch(handle, identity) is { } mismatch)
        {
            return mismatch;
        }

        if (Kernel32Native.IsProcessCritical(handle, out bool critical) && critical)
        {
            return CriticalProcessMessage(identity);
        }

        _serviceCatalog.Refresh();
        var hostedServices = _serviceCatalog.GetHostedServices(identity.ProcessId);
        return hostedServices.Count > 1
            ? SharedHostMessage(identity.DisplayName, identity.ProcessId, string.Join(", ", hostedServices.Select(static service => service.ServiceName)))
            : null;
    }

    /// <summary>核对句柄指向的进程是否仍是界面上选中的那个进程；一致时返回 null。</summary>
    private static string? DescribeIdentityMismatch(SafeKernelHandle handle, ProcessIdentity identity)
    {
        if (identity.ProcessStartTimeTicks > 0 &&
            Kernel32Native.GetProcessTimes(handle, out long liveCreationTime, out _, out _, out _) &&
            liveCreationTime != identity.ProcessStartTimeTicks)
        {
            return $"原进程 {identity.ProcessName} 已退出且 PID {identity.ProcessId} 已被新进程复用，已自动阻止误杀。";
        }

        if (ProcessQuery.GetImagePath(handle) is { } livePath)
        {
            string liveName = Path.GetFileName(livePath);
            bool nameKnown = !identity.ProcessName.StartsWith("PID ", StringComparison.OrdinalIgnoreCase);
            if (nameKnown && !string.Equals(
                    Path.GetFileNameWithoutExtension(liveName),
                    Path.GetFileNameWithoutExtension(identity.ProcessName),
                    StringComparison.OrdinalIgnoreCase))
            {
                return $"PID {identity.ProcessId} 当前对应进程为 {liveName}（原为 {identity.ProcessName}），已阻止误杀。";
            }
        }

        return null;
    }

    private static string CriticalProcessMessage(ProcessIdentity identity) =>
        $"已阻止终止关键系统进程 {identity.DisplayName} (PID {identity.ProcessId})，以防系统崩溃或蓝屏。";

    private static string SharedHostMessage(string displayName, int processId, string? services) =>
        $"已阻止终止 {displayName} (PID {processId})：该进程同时承载多个 Windows 服务（{services}），终止会连带停掉它们。请改用“停止服务”。";

    private ActionResult Refuse(string message)
    {
        _diagnostics?.Log(DiagnosticSeverity.Warning, "Actions", message);
        return new ActionResult(false, message);
    }

    private ActionResult Fail(ProcessIdentity identity, int win32Error)
    {
        string message = $"终止进程 {identity.ProcessName} (PID {identity.ProcessId}) 失败：{new Win32Exception(win32Error).Message}";
        _diagnostics?.Log(DiagnosticSeverity.Error, "Actions", message);
        return new ActionResult(false, message);
    }
}
