using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using DiskWatcher.Core.Diagnostics;
using DiskWatcher.Core.Formatting;
using DiskWatcher.Core.Interfaces;
using DiskWatcher.Core.Models;
using DiskWatcher.Core.Services;
using DiskWatcher.Windows.Native;
using DiskWatcher.Windows.Processes;

namespace DiskWatcher.Windows.Actions;

/// <summary>
/// 提供安全的资源管理器定位（严格限定本地盘符路径并跨进程启动 %SystemRoot%\explorer.exe，绝不在提权进程内加载第三方 Shell COM 扩展）、
/// 带 PID 复用与关键进程 fail-closed 校验的进程终止，以及异步 Windows 服务停启操作。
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
        if (!PathDisplay.IsNavigableFileSystemPath(path))
        {
            return new ActionResult(false, "没有可用的本地文件路径。");
        }

        try
        {
            string fullPath = Path.GetFullPath(path.Trim());
            if (!PathDisplay.IsNavigableFileSystemPath(fullPath))
            {
                return new ActionResult(false, "路径校验未通过，已阻止打开。");
            }

            if (File.Exists(fullPath))
            {
                return StartExplorer(selectFile: true, fullPath)
                    ? new ActionResult(true, $"已在资源管理器中定位：{fullPath}")
                    : new ActionResult(false, "无法定位系统资源管理器（%SystemRoot%\\explorer.exe）。");
            }

            string? directory = Directory.Exists(fullPath) ? fullPath : Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrWhiteSpace(directory) &&
                PathDisplay.IsNavigableFileSystemPath(directory) &&
                Directory.Exists(directory))
            {
                return StartExplorer(selectFile: false, directory)
                    ? new ActionResult(true, $"目标文件可能已删除，已打开上级目录：{directory}")
                    : new ActionResult(false, "无法定位系统资源管理器（%SystemRoot%\\explorer.exe）。");
            }

            return new ActionResult(false, $"找不到文件或目录：{fullPath}");
        }
        catch (Exception ex)
        {
            _diagnostics?.Log(DiagnosticSeverity.Warning, "Actions", $"打开文件位置失败 ({path})：{ex.Message}");
            return new ActionResult(false, $"无法打开文件夹：{ex.Message}");
        }
    }

    private static bool StartExplorer(bool selectFile, string safeFullPath)
    {
        // 严格定位 %SystemRoot%\explorer.exe，缺失时直接失败（绝不回退到相对路径 "explorer.exe"）
        string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (string.IsNullOrWhiteSpace(windowsDir))
        {
            return false;
        }

        string explorerPath = Path.Combine(windowsDir, "explorer.exe");
        if (!File.Exists(explorerPath))
        {
            return false;
        }

        // /select,"path" 与 /root,"dir" 均限定为资源管理器浏览模式，防止目录同名文件 TOCTOU 被直接执行；safeFullPath 已排除引号与控制字符
        string arguments = selectFile ? $"/select,\"{safeFullPath}\"" : $"/root,\"{safeFullPath}\"";
        Process.Start(new ProcessStartInfo
        {
            FileName = explorerPath,
            Arguments = arguments,
            UseShellExecute = false
        });
        return true;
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
            return Refuse(SharedHostMessage(identity, identity.SharedHostServices));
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

        string message = $"已终止进程 {identity.ProcessNameWithId()}。";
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

    /// <summary>界面上的身份信息可能已过期，终止前以系统当前状态为准严格 fail-closed 复核；可以终止时返回 null。</summary>
    private string? FindReasonToRefuse(SafeKernelHandle handle, ProcessIdentity identity)
    {
        if (DescribeIdentityMismatch(handle, identity, out string? liveName) is { } mismatch)
        {
            return mismatch;
        }

        if (WindowsProcessMetadataResolver.IsCriticalSystemProcessName(liveName))
        {
            return CriticalProcessMessage(identity);
        }

        if (!Kernel32Native.IsProcessCritical(handle, out bool critical))
        {
            return $"无法确认进程 {identity.DisplayNameWithId()} 是否为关键系统进程，已出于安全原因阻止终止。";
        }

        if (critical)
        {
            return CriticalProcessMessage(identity);
        }

        bool refreshed = _serviceCatalog.Refresh();
        var hostedServices = _serviceCatalog.GetHostedServices(identity.ProcessId);
        if (hostedServices.Count > 1)
        {
            return SharedHostMessage(identity, string.Join(", ", hostedServices.Select(static service => service.ServiceName)));
        }

        if (!refreshed && IsPotentialServiceHost(identity, liveName))
        {
            return $"无法刷新 Windows 服务目录以确认 {identity.DisplayNameWithId()} 是否为共享服务宿主，已出于安全原因阻止终止。";
        }

        return null;
    }

    private static bool IsPotentialServiceHost(ProcessIdentity identity, string? liveName) =>
        identity.Category == ProcessCategory.WindowsService ||
        string.Equals(liveName, "svchost.exe", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(identity.ProcessName, "svchost.exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>核对句柄指向的进程是否仍是界面上选中的那个进程（fail-closed）；一致时返回 null。</summary>
    private static string? DescribeIdentityMismatch(SafeKernelHandle handle, ProcessIdentity identity, out string? liveName)
    {
        liveName = null;

        if (!identity.HasKnownName)
        {
            return $"缺少进程 PID {identity.ProcessId} 的有效进程名称校验基准，已出于安全原因阻止终止。";
        }

        if (identity.ProcessStartTimeTicks <= 0)
        {
            return $"缺少进程 {identity.DisplayNameWithId()} 的创建时间校验基准，无法排除 PID 复用风险，已阻止终止。";
        }

        if (!Kernel32Native.GetProcessTimes(handle, out long liveCreationTime, out _, out _, out _))
        {
            return $"无法读取目标进程 {identity.DisplayNameWithId()} 的创建时间以核对身份，已阻止终止。";
        }

        if (liveCreationTime != identity.ProcessStartTimeTicks)
        {
            return $"原进程 {identity.ProcessName} 已退出且 PID {identity.ProcessId} 已被新进程复用，已自动阻止误杀。";
        }

        string? livePath = ProcessQuery.GetImagePath(handle);
        if (string.IsNullOrWhiteSpace(livePath))
        {
            return $"无法读取目标进程 PID {identity.ProcessId} 的可执行映像路径以核对身份，已阻止终止。";
        }

        liveName = Path.GetFileName(livePath);
        if (!string.Equals(
                Path.GetFileNameWithoutExtension(liveName),
                Path.GetFileNameWithoutExtension(identity.ProcessName),
                StringComparison.OrdinalIgnoreCase))
        {
            return $"PID {identity.ProcessId} 当前对应进程为 {liveName}（原为 {identity.ProcessName}），已阻止误杀。";
        }

        if (!string.IsNullOrWhiteSpace(identity.ExecutablePath) &&
            !string.Equals(livePath, identity.ExecutablePath, StringComparison.OrdinalIgnoreCase))
        {
            return $"PID {identity.ProcessId} 的可执行路径已变化，已自动阻止误杀。";
        }

        return null;
    }

    private static string CriticalProcessMessage(ProcessIdentity identity) =>
        $"已阻止终止关键系统进程 {identity.DisplayNameWithId()}，以防系统崩溃或蓝屏。";

    private static string SharedHostMessage(ProcessIdentity identity, string? services) =>
        $"已阻止终止 {identity.DisplayNameWithId()}：该进程同时承载多个 Windows 服务（{services}），终止会连带停掉它们。请改用“停止服务”。";

    private ActionResult Refuse(string message)
    {
        _diagnostics?.Log(DiagnosticSeverity.Warning, "Actions", message);
        return new ActionResult(false, message);
    }

    private ActionResult Fail(ProcessIdentity identity, int win32Error)
    {
        string message = $"终止进程 {identity.ProcessNameWithId()} 失败：{new Win32Exception(win32Error).Message}";
        _diagnostics?.Log(DiagnosticSeverity.Error, "Actions", message);
        return new ActionResult(false, message);
    }
}
