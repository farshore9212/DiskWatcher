using DiskWatcher.Core.Interfaces;

namespace DiskWatcher.Presentation;

public enum NotificationKind
{
    Info = 0,
    Success = 1,
    Error = 2
}

/// <summary>
/// 一次操作的反馈，由视图以短暂浮现的提示展示。特意使用 class：内容相同的两次操作也应各提示一次。
/// </summary>
public sealed class Notification(string message, NotificationKind kind)
{
    public string Message { get; } = message;
    public NotificationKind Kind { get; } = kind;

    public static Notification FromResult(ActionResult result) =>
        new(result.Message, result.Success ? NotificationKind.Success : NotificationKind.Error);
}

/// <summary>危险操作执行前的确认请求。</summary>
/// <param name="ConfirmLabel">确认按钮的文字，应直接说明将发生什么（例如“终止进程”），而不是笼统的“确定”。</param>
public sealed record ConfirmationRequest(string Title, string Message, string ConfirmLabel);
