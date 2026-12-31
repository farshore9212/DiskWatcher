using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskWatcher.Core.Diagnostics;
using DiskWatcher.Core.Engine;
using DiskWatcher.Core.Models;

namespace DiskWatcher.Presentation.ViewModels;

/// <summary>
/// 监控会话的启动、暂停、切换模式与中断后的自动恢复。会话操作可能耗时数秒，一律在后台线程执行。
/// </summary>
public sealed partial class MonitoringSessionViewModel : ObservableObject, IDisposable
{
    private readonly DiskMonitorEngine _engine;
    private readonly IDiagnosticsSink _diagnostics;
    private readonly IUiScheduler _uiScheduler;
    private readonly Action<Notification> _notify;
    private readonly SessionRecovery _recovery;

    /// <summary>自动恢复期间最近一次失败的原因；全部尝试失败后才展示，避免横幅反复闪现。</summary>
    private string? _pendingFailure;
    private volatile bool _disposed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Caption))]
    private bool _isMonitoring;

    /// <summary>正在后台启动、停止监控或切换模式；期间禁用相关操作，避免重复触发。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChange))]
    [NotifyPropertyChangedFor(nameof(Caption))]
    [NotifyCanExecuteChangedFor(nameof(ToggleCommand))]
    private bool _isChanging;

    /// <summary>监控被外部中断，正在自动恢复。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Caption))]
    private bool _isRecovering;

    /// <summary>会话变更期间显示的进度文字，例如“正在启动监控...”。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Caption))]
    private string _progress = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Caption))]
    private IoEventSource _source = IoEventSource.PhysicalDisk;

    /// <summary>需要用户处理的持续性问题。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Caption))]
    private string? _errorMessage;

    /// <summary>切换监控模式后触发：两种模式的数据不可比较，旧统计已清零。</summary>
    public event Action? SourceSwitched;

    public bool CanChange => !IsChanging;

    /// <summary>标题下方的会话状态说明。</summary>
    public string Caption => this switch
    {
        { IsRecovering: true } => "监控被中断，正在自动恢复…",
        { IsChanging: true } => Progress,
        { IsMonitoring: true, Source: IoEventSource.LogicalFile } => "正在监控程序发起的读写，包括由内存缓存完成的部分",
        { IsMonitoring: true } => "正在监控真正到达硬盘的读写",
        { ErrorMessage: not null } => "监控未运行",
        _ => "监控已暂停"
    };

    public MonitoringSessionViewModel(DiskMonitorEngine engine, IDiagnosticsSink diagnostics, IUiScheduler uiScheduler, TimeProvider timeProvider, Action<Notification> notify)
    {
        _engine = engine;
        _diagnostics = diagnostics;
        _uiScheduler = uiScheduler;
        _notify = notify;
        _recovery = new SessionRecovery(uiScheduler, timeProvider, TryRecoverAsync, OnRecoveryAbandoned);
        _engine.MonitorError += OnStartFailed;
        _engine.MonitorStoppedUnexpectedly += OnInterrupted;
    }

    [RelayCommand(CanExecute = nameof(CanChange))]
    private Task ToggleAsync() => IsMonitoring ? StopAsync() : StartAsync();

    public Task StartAsync()
    {
        if (_disposed)
        {
            return Task.CompletedTask;
        }

        EndRecovery();
        return ChangeAsync("正在启动监控...", async () =>
        {
            ErrorMessage = null;
            await _engine.StartAsync();
        });
    }

    private Task StopAsync() => _disposed
        ? Task.CompletedTask
        : ChangeAsync("正在暂停监控...", () => _engine.StopAsync());

    partial void OnSourceChanged(IoEventSource value)
    {
        if (!_disposed)
        {
            _ = SwitchSourceAsync(value);
        }
    }

    private Task SwitchSourceAsync(IoEventSource source) => ChangeAsync("正在切换监控模式...", async () =>
    {
        await _engine.SetIoSourceAsync(source);
        if (!_disposed)
        {
            SourceSwitched?.Invoke();
        }
    });

    /// <summary>执行一次会话变更：会话操作在后台线程运行，结束后按引擎的实际状态同步界面。</summary>
    private async Task ChangeAsync(string progress, Func<Task> change)
    {
        if (_disposed || IsChanging)
        {
            return;
        }

        Progress = progress;
        IsChanging = true;
        bool succeeded = false;
        try
        {
            await change();
            succeeded = true;
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                _diagnostics.Log(DiagnosticSeverity.Error, "Engine", $"变更监控会话失败：{ex}");
                ReportFailure($"变更监控会话失败：{ex.Message}");
            }
        }
        finally
        {
            if (!_disposed)
            {
                IsChanging = false;
                IsMonitoring = _engine.IsRunning;
            }
        }

        // 会话变更期间用户又选了另一种模式：补做一次切换，保证界面与引擎一致
        if (!_disposed && succeeded && Source != _engine.ActiveSource)
        {
            await SwitchSourceAsync(Source);
        }
    }

    /// <summary>启动失败。引擎在后台线程上通知。</summary>
    private void OnStartFailed(string reason)
    {
        if (_disposed)
        {
            return;
        }

        _uiScheduler.Post(() =>
        {
            if (_disposed)
            {
                return;
            }

            ReportFailure(reason);
            IsMonitoring = _engine.IsRunning;
        });
    }

    /// <summary>会话在运行中被外部停止。引擎在后台线程上通知。</summary>
    private void OnInterrupted(string reason)
    {
        if (_disposed)
        {
            return;
        }

        _uiScheduler.Post(() =>
        {
            if (_disposed)
            {
                return;
            }

            IsMonitoring = _engine.IsRunning;
            if (IsMonitoring)
            {
                return;
            }

            _pendingFailure = reason;
            IsRecovering = _recovery.TryBegin();
            if (!IsRecovering)
            {
                ErrorMessage = "监控在短时间内多次被其他程序停止，已不再自动恢复。请先关闭正在使用磁盘监控会话的其他工具。";
            }
        });
    }

    private async Task<bool> TryRecoverAsync()
    {
        if (_disposed)
        {
            return false;
        }

        await ChangeAsync("正在恢复监控...", () => _engine.StartAsync());
        if (_disposed || !IsMonitoring)
        {
            return false;
        }

        EndRecovery();
        _notify(new Notification("监控曾被其他程序中断，已自动恢复", NotificationKind.Info));
        return true;
    }

    private void OnRecoveryAbandoned()
    {
        if (_disposed)
        {
            return;
        }

        ErrorMessage = _pendingFailure;
        EndRecovery();
    }

    private void EndRecovery()
    {
        _recovery.Cancel();
        _pendingFailure = null;
        IsRecovering = false;
    }

    private void ReportFailure(string message)
    {
        if (IsRecovering)
        {
            _pendingFailure = message;
        }
        else
        {
            ErrorMessage = message;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _recovery.Cancel();
        _engine.MonitorError -= OnStartFailed;
        _engine.MonitorStoppedUnexpectedly -= OnInterrupted;
    }
}
