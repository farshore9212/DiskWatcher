namespace DiskWatcher.Presentation;

/// <summary>
/// 界面线程调度抽象，使 ViewModel 不依赖具体 UI 框架。
/// </summary>
public interface IUiScheduler
{
    /// <summary>将操作排入界面线程，不等待其完成。可从任意线程调用。</summary>
    void Post(Action action);

    /// <summary>创建在界面线程上周期触发的定时器，初始为停止状态。</summary>
    IUiTimer CreateTimer(TimeSpan interval, Action onTick);
}

public interface IUiTimer
{
    void Start();
    void Stop();
}
