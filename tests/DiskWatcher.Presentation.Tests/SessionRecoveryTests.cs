using DiskWatcher.Presentation.ViewModels;
using DiskWatcher.Tests.Shared;
using Xunit;

namespace DiskWatcher.Presentation.Tests;

public sealed class SessionRecoveryTests
{
    private readonly ManualScheduler _scheduler = new();
    private readonly ManualTimeProvider _clock = new();
    private readonly SessionRecovery _recovery;
    private int _attempts;
    private int _abandoned;
    private Func<Task<bool>> _tryRecover = () => Task.FromResult(false);

    public SessionRecoveryTests()
    {
        _recovery = new SessionRecovery(_scheduler, _clock, () =>
        {
            _attempts++;
            return _tryRecover();
        }, () => _abandoned++);
    }

    private void Wait(int seconds)
    {
        for (int i = 0; i < seconds; i++)
        {
            _scheduler.TickAll();
        }
    }

    [Fact]
    public void Attempts_AreSpreadOut_AndEventuallyGivenUp()
    {
        Assert.True(_recovery.TryBegin());
        Assert.Equal(0, _attempts);
        Wait(1);
        Assert.Equal(1, _attempts);
        Wait(2);
        Assert.Equal(2, _attempts);
        Wait(4);
        Assert.Equal((2, 0), (_attempts, _abandoned));
        Wait(1);
        Assert.Equal((3, 1), (_attempts, _abandoned));

        Wait(20);
        Assert.Equal((3, 1), (_attempts, _abandoned));
    }

    [Fact]
    public void Cancelling_StopsFurtherAttempts()
    {
        _recovery.TryBegin();
        Wait(1);
        _recovery.Cancel();
        Wait(20);
        Assert.Equal((1, 0), (_attempts, _abandoned));
    }

    [Fact]
    public void SlowAttempt_IsNotStartedTwice()
    {
        var pending = new TaskCompletionSource<bool>();
        _tryRecover = () => pending.Task;
        _recovery.TryBegin();
        Wait(5);
        Assert.Equal(1, _attempts);
    }

    [Fact]
    public void RepeatedInterruptions_AreLeftAlone_UntilThingsCalmDown()
    {
        for (int i = 0; i < 3; i++)
        {
            Assert.True(_recovery.TryBegin());
            _clock.Advance(TimeSpan.FromSeconds(20));
        }

        // 5 分钟内第 4 次中断：有其他程序在争用会话，继续恢复只会互相停掉对方
        Assert.False(_recovery.TryBegin());
        Wait(20);
        Assert.Equal(0, _attempts);

        _clock.Advance(TimeSpan.FromMinutes(6));
        Assert.True(_recovery.TryBegin());
    }
}
