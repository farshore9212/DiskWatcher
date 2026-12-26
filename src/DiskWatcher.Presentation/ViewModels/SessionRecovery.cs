namespace DiskWatcher.Presentation.ViewModels;

/// <summary>
/// 监控被外部中断后的自动恢复节奏：1、3、8 秒后各尝试一次。
/// 短时间内反复中断说明有其他程序在争用同一个会话，此时不再恢复，以免双方不停地互相停掉对方。
/// </summary>
internal sealed class SessionRecovery
{
    private const int MaxInterruptions = 3;
    private static readonly TimeSpan InterruptionPeriod = TimeSpan.FromMinutes(5);
    private static readonly int[] AttemptSeconds = [1, 3, 8];

    private readonly TimeProvider _timeProvider;
    private readonly Func<Task<bool>> _tryRecover;
    private readonly Action _onAbandoned;
    private readonly IUiTimer _timer;
    private readonly Queue<DateTimeOffset> _interruptions = new();
    private int _elapsedSeconds;
    private bool _isActive;
    private bool _isAttempting;

    /// <param name="tryRecover">尝试一次恢复；成功时返回 true。</param>
    /// <param name="onAbandoned">全部尝试均失败后调用。</param>
    public SessionRecovery(IUiScheduler uiScheduler, TimeProvider timeProvider, Func<Task<bool>> tryRecover, Action onAbandoned)
    {
        _timeProvider = timeProvider;
        _tryRecover = tryRecover;
        _onAbandoned = onAbandoned;
        _timer = uiScheduler.CreateTimer(TimeSpan.FromSeconds(1), () => _ = OnTickAsync());
    }

    /// <summary>登记一次中断并开始恢复；近期中断过于频繁时返回 false。</summary>
    public bool TryBegin()
    {
        var now = _timeProvider.GetUtcNow();
        while (_interruptions.TryPeek(out var oldest) && now - oldest > InterruptionPeriod)
        {
            _interruptions.Dequeue();
        }

        _interruptions.Enqueue(now);
        if (_interruptions.Count > MaxInterruptions)
        {
            Cancel();
            return false;
        }

        _elapsedSeconds = 0;
        _isActive = true;
        _timer.Start();
        return true;
    }

    public void Cancel()
    {
        _isActive = false;
        _timer.Stop();
    }

    private async Task OnTickAsync()
    {
        _elapsedSeconds++;
        if (_isAttempting || !AttemptSeconds.Contains(_elapsedSeconds))
        {
            return;
        }

        _isAttempting = true;
        bool recovered;
        try
        {
            recovered = await _tryRecover();
        }
        finally
        {
            _isAttempting = false;
        }

        if (!recovered && _isActive && _elapsedSeconds >= AttemptSeconds[^1])
        {
            Cancel();
            _onAbandoned();
        }
    }
}
