using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskWatcher.Core.Diagnostics;
using DiskWatcher.Core.Formatting;
using DiskWatcher.Core.Interfaces;
using DiskWatcher.Core.Models;

namespace DiskWatcher.Presentation.ViewModels;

/// <summary>
/// 针对选中条目的操作：查看详情、定位文件、复制、终止进程、停止或重启服务。
/// 终止与停启服务都先说明后果并征得用户确认。
/// </summary>
/// <param name="getSelectedRow">命令未指明条目时（例如键盘触发）取当前选中行。</param>
/// <param name="refreshServiceCatalog">服务停启后重新读取服务与进程的对应关系；会访问系统服务管理器，在后台线程调用。</param>
public sealed partial class ProcessActionsViewModel(
    IProcessActionService actionService,
    IDiagnosticsSink diagnostics,
    Func<ProcessRowViewModel?> getSelectedRow,
    Action refreshServiceCatalog,
    Action<Notification> notify) : ObservableObject
{
    // 视图层注入的 UI 交互回调
    public Func<ConfirmationRequest, bool>? ConfirmAction { get; set; }
    public Action<ProcessRowViewModel>? ShowProcessDetails { get; set; }

    /// <summary>写入剪贴板；剪贴板被其他程序占用等原因导致失败时返回 false。</summary>
    public Func<string, bool>? CopyToClipboard { get; set; }

    [RelayCommand]
    private void OpenDetails(ProcessRowViewModel? row)
    {
        if ((row ?? getSelectedRow()) is { } target)
        {
            ShowProcessDetails?.Invoke(target);
        }
    }

    [RelayCommand]
    private void OpenExecutableFolder(ProcessRowViewModel? row)
    {
        string? path = (row ?? getSelectedRow())?.ExecutablePath;
        if (!PathDisplay.IsNavigableFileSystemPath(path))
        {
            Notify("该条目没有可定位的程序路径");
            return;
        }

        OpenLocation(path!);
    }

    /// <summary>
    /// 打开指定文件所在文件夹。路径为空说明原条目已从列表中移除，此时绝不能改用其他条目的路径，否则会打开错误的文件夹。
    /// </summary>
    [RelayCommand]
    private void OpenActiveFileFolder(string? filePath)
    {
        if (!PathDisplay.IsNavigableFileSystemPath(filePath))
        {
            Notify("该条目暂无可定位的文件路径");
            return;
        }

        OpenLocation(filePath!);
    }

    [RelayCommand]
    private void CopyText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        if (CopyToClipboard?.Invoke(text) == true)
        {
            Notify("已复制到剪贴板", NotificationKind.Success);
        }
        else
        {
            Notify("复制失败：剪贴板正被其他程序占用，请稍后重试", NotificationKind.Error);
        }
    }

    [RelayCommand]
    private void TerminateProcess(ProcessRowViewModel? row)
    {
        var target = row ?? getSelectedRow();
        if (target is null)
        {
            return;
        }

        if (!target.CanTerminateProcess)
        {
            string refusal = target switch
            {
                _ when target.ProcessId == Environment.ProcessId => "不能终止 DiskWatcher 自身进程",
                { ProcessId: < 0 } => $"无法终止 {target.DisplayName}：未识别到有效进程 ID",
                _ when target.Identity.IsSharedServiceHost => $"无法终止 {target.DisplayName}：该进程同时承载多个 Windows 服务（{target.SharedHostServices}），请改用“停止服务”",
                _ => $"无法终止受保护的系统关键进程：{target.DisplayName}"
            };
            Notify(refusal, NotificationKind.Error);
            return;
        }

        string prompt = target.Category == ProcessCategory.WindowsService
            ? $"将强行终止 {target.Identity.ProcessNameWithId()}，它承载着服务“{target.DisplayName}”。\n建议优先使用“停止服务”。"
            : $"将终止 {target.Identity.DisplayNameWithId()}，其中未保存的数据可能会丢失。";

        // 确认框打开期间该行仍会刷新，必须终止用户确认时看到的那个进程
        var identity = target.Identity;
        if (Confirm("终止这个进程？", prompt, "终止进程"))
        {
            Notify(actionService.TerminateProcess(identity));
        }
    }

    [RelayCommand]
    private Task StopServiceAsync(ProcessRowViewModel? row) => ControlServiceAsync(
        row,
        "停止",
        dependents => $"以下正在运行的服务依赖它，将一并停止：\n{dependents}",
        serviceName => actionService.StopServiceAsync(serviceName));

    [RelayCommand]
    private Task RestartServiceAsync(ProcessRowViewModel? row) => ControlServiceAsync(
        row,
        "重启",
        dependents => $"以下正在运行的服务依赖它，将先停止、重启完成后再自动恢复：\n{dependents}",
        serviceName => actionService.RestartServiceAsync(serviceName));

    private async Task ControlServiceAsync(
        ProcessRowViewModel? row,
        string action,
        Func<string, string> describeDependents,
        Func<string, Task<ActionResult>> operation)
    {
        var target = row ?? getSelectedRow();
        if (target is not { CanControlService: true, ServiceName: { } serviceName })
        {
            Notify("选中的条目不是可独立控制的 Windows 服务");
            return;
        }

        string prompt = $"将{action}“{target.DisplayName}”。";
        try
        {
            var dependents = await actionService.GetActiveDependentServicesAsync(serviceName);
            if (dependents.Count > 0)
            {
                string list = string.Join('\n', dependents.Select(d => $"  • {d.DisplayName} ({d.ServiceName})"));
                prompt += $"\n\n{describeDependents(list)}";
            }
        }
        catch (Exception ex)
        {
            diagnostics.Log(DiagnosticSeverity.Error, "Actions", $"查询服务 {serviceName} 的依赖关系失败：{ex.Message}");
            Notify($"无法确认哪些服务依赖 {serviceName}，已取消{action}：{ex.Message}", NotificationKind.Error);
            return;
        }

        if (!Confirm($"{action}这个服务？", prompt, $"{action}服务"))
        {
            return;
        }

        Notify($"正在{action}服务 {serviceName}...");
        var result = await operation(serviceName);
        await Task.Run(refreshServiceCatalog);
        Notify(result);
    }

    private bool Confirm(string title, string message, string confirmText) =>
        ConfirmAction is not null && ConfirmAction(new ConfirmationRequest(title, message, confirmText));

    /// <summary>资源管理器窗口弹出本身就是反馈，只有失败时才需要提示。</summary>
    private void OpenLocation(string path)
    {
        var result = actionService.OpenFileLocation(path);
        if (!result.Success)
        {
            Notify(result);
        }
    }

    private void Notify(string message, NotificationKind kind = NotificationKind.Info) => notify(new Notification(message, kind));

    private void Notify(ActionResult result) => notify(Notification.FromResult(result));
}
