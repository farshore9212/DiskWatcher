using Xunit;

namespace DiskWatcher.Presentation.Tests;

/// <summary>立即执行投递的操作；定时器只在测试要求时触发。</summary>
internal sealed class ManualScheduler : IUiScheduler
{
    private readonly List<ManualTimer> _timers = [];

    /// <summary>每秒刷新界面的定时器，由 MainViewModel 最先创建。</summary>
    public bool IsTimerRunning => _timers[0].IsRunning;

    public void Post(Action action) => action();

    public IUiTimer CreateTimer(TimeSpan interval, Action onTick)
    {
        var timer = new ManualTimer(onTick);
        _timers.Add(timer);
        return timer;
    }

    public void Tick()
    {
        Assert.True(IsTimerRunning);
        _timers[0].OnTick();
    }

    /// <summary>让所有正在运行的定时器走过一秒。</summary>
    public void TickAll()
    {
        foreach (var timer in _timers.Where(static timer => timer.IsRunning).ToArray())
        {
            timer.OnTick();
        }
    }

    private sealed class ManualTimer(Action onTick) : IUiTimer
    {
        public bool IsRunning { get; private set; }
        public Action OnTick { get; } = onTick;
        public void Start() => IsRunning = true;
        public void Stop() => IsRunning = false;
    }
}
