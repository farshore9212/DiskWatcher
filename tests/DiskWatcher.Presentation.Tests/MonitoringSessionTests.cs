using System.Collections.Concurrent;
using DiskWatcher.Core.Aggregation;
using DiskWatcher.Core.Diagnostics;
using DiskWatcher.Core.Engine;
using DiskWatcher.Core.Models;
using DiskWatcher.Presentation.ViewModels;
using DiskWatcher.Tests.Shared;
using Xunit;

namespace DiskWatcher.Presentation.Tests;

public sealed class MonitoringSessionTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly FakeMonitor _monitor = new();
    private readonly ManualScheduler _scheduler = new();
    private readonly List<Notification> _notifications = [];
    private readonly DiskMonitorEngine _engine;
    private readonly MonitoringSessionViewModel _session;

    public MonitoringSessionTests()
    {
        _engine = new DiskMonitorEngine(_monitor, new FakeResolver(), new IoMetricsAggregator(), selfProcessId: 9999);
        _session = new MonitoringSessionViewModel(_engine, new DiagnosticsLogBuffer(), _scheduler, new ManualTimeProvider(), _notifications.Add);
    }

    public void Dispose()
    {
        _session.Dispose();
        _engine.Dispose();
    }

    /// <summary>走过若干秒，并执行完由此触发的恢复操作。</summary>
    private void WaitSeconds(int seconds)
    {
        var uiThread = new UiThread();
        for (int i = 0; i < seconds; i++)
        {
            uiThread.Run(_scheduler.TickAll, until: () => !_session.IsChanging);
        }
    }

    /// <summary>
    /// 与真实的界面线程一样，让异步操作的后续步骤排队依次执行。
    /// 否则它们会在线程池中继续，测试可能在 IsChanging 复位之后、恢复流程走完之前就开始断言。
    /// </summary>
    private sealed class UiThread : SynchronizationContext
    {
        private readonly BlockingCollection<Action> _queue = [];

        public override void Post(SendOrPostCallback d, object? state) => _queue.Add(() => d(state));

        public void Run(Action action, Func<bool> until)
        {
            var previous = Current;
            SetSynchronizationContext(this);
            try
            {
                action();
                while (!until())
                {
                    Assert.True(_queue.TryTake(out var next, Timeout), "等待异步操作超时");
                    next();
                }
            }
            finally
            {
                SetSynchronizationContext(previous);
            }
        }
    }

    [Fact]
    public async Task Toggling_RunsInBackground_AndBlocksRepeatedClicks()
    {
        using var release = new ManualResetEventSlim();
        _monitor.OnStarting = release.Wait;

        var toggling = _session.ToggleCommand.ExecuteAsync(null);

        Assert.False(toggling.IsCompleted);
        Assert.True(_session.IsChanging);
        Assert.Equal("正在启动监控...", _session.Caption);
        Assert.False(_session.ToggleCommand.CanExecute(null));

        release.Set();
        await toggling.WaitAsync(Timeout);

        Assert.True(_session.IsMonitoring);
        Assert.True(_session.ToggleCommand.CanExecute(null));

        await _session.ToggleCommand.ExecuteAsync(null);
        Assert.False(_session.IsMonitoring);
        Assert.Equal("监控已暂停", _session.Caption);
    }

    [Fact]
    public async Task StartFailure_ShowsTheReason()
    {
        _monitor.StartError = "未获取到管理员权限";
        await _session.StartAsync();

        Assert.False(_session.IsMonitoring);
        Assert.Equal("未获取到管理员权限", _session.ErrorMessage);
        Assert.Equal("监控未运行", _session.Caption);

        _monitor.StartError = null;
        _monitor.OnStarting = () => throw new InvalidOperationException("驱动异常");
        await _session.StartAsync();
        Assert.Contains("驱动异常", _session.ErrorMessage);
        Assert.False(_session.IsChanging);
    }

    [Fact]
    public async Task ModeSelectedWhileSessionIsChanging_IsAppliedAfterwards()
    {
        using var release = new ManualResetEventSlim();
        _monitor.OnStarting = release.Wait;
        int switches = 0;
        _session.SourceSwitched += () => switches++;
        var starting = _session.StartAsync();

        _session.Source = IoEventSource.LogicalFile;
        release.Set();
        await starting.WaitAsync(Timeout);

        Assert.Equal(IoEventSource.LogicalFile, _monitor.ActiveSource);
        Assert.True(_session.IsMonitoring);
        Assert.Equal(1, switches);
        Assert.Contains("内存缓存", _session.Caption);
    }

    [Fact]
    public async Task Interruption_IsRecoveredAutomatically()
    {
        await _session.StartAsync();
        _monitor.SimulateUnexpectedStop("会话被外部中止");

        Assert.False(_session.IsMonitoring);
        Assert.True(_session.IsRecovering);
        Assert.Contains("自动恢复", _session.Caption);
        Assert.Null(_session.ErrorMessage);

        WaitSeconds(1);
        Assert.True(_session.IsMonitoring);
        Assert.False(_session.IsRecovering);
        Assert.Contains("已自动恢复", Assert.Single(_notifications).Message);
        Assert.Contains("真正到达硬盘", _session.Caption);
    }

    [Fact]
    public async Task FailedRecovery_ShowsTheLatestReason_OnlyAfterTheLastAttempt()
    {
        await _session.StartAsync();
        _monitor.StartError = "会话数量已达上限";
        _monitor.SimulateUnexpectedStop("会话被外部中止");

        WaitSeconds(7);
        Assert.Null(_session.ErrorMessage);
        WaitSeconds(1);
        Assert.Equal("会话数量已达上限", _session.ErrorMessage);
        Assert.False(_session.IsRecovering);

        _monitor.StartError = null;
        await _session.ToggleCommand.ExecuteAsync(null);
        Assert.True(_session.IsMonitoring);
        Assert.Null(_session.ErrorMessage);
        Assert.Empty(_notifications);
    }

    [Fact]
    public async Task StartingByHand_ReplacesTheAutomaticRecovery()
    {
        await _session.StartAsync();
        _monitor.SimulateUnexpectedStop("会话被外部中止");
        await _session.ToggleCommand.ExecuteAsync(null);
        await _session.ToggleCommand.ExecuteAsync(null);

        WaitSeconds(10);
        Assert.False(_session.IsMonitoring); // 用户已主动暂停，不应再被自动启动
        Assert.Empty(_notifications);
    }

    [Fact]
    public async Task RepeatedInterruptions_AskTheUserInstead()
    {
        await _session.StartAsync();
        for (int i = 0; i < 3; i++)
        {
            _monitor.SimulateUnexpectedStop("会话被外部中止。");
            WaitSeconds(1);
            Assert.True(_session.IsMonitoring);
        }

        _monitor.SimulateUnexpectedStop("会话被外部中止。");
        Assert.False(_session.IsRecovering);
        Assert.Contains("不再自动恢复", _session.ErrorMessage);
        WaitSeconds(10);
        Assert.False(_session.IsMonitoring);
    }
}
