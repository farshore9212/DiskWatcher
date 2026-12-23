using System.Windows.Threading;
using DiskWatcher.Presentation;

namespace DiskWatcher.App.Infrastructure;

/// <summary>基于 WPF <see cref="Dispatcher"/> 的界面线程调度实现。</summary>
internal sealed class DispatcherUiScheduler(Dispatcher dispatcher) : IUiScheduler
{
    public void Post(Action action) => dispatcher.BeginInvoke(action);

    public IUiTimer CreateTimer(TimeSpan interval, Action onTick)
    {
        var timer = new DispatcherTimer(DispatcherPriority.Normal, dispatcher) { Interval = interval };
        timer.Tick += (_, _) => onTick();
        return new Timer(timer);
    }

    private sealed class Timer(DispatcherTimer timer) : IUiTimer
    {
        public void Start() => timer.Start();
        public void Stop() => timer.Stop();
    }
}
