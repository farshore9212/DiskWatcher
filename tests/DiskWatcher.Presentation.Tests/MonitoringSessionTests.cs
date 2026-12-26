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

    /// <summary>走过若干秒，并等待由此触发的恢复操作结束。</summary>
    private async Task WaitSecondsAsync(int seconds)
    {
        for (int i = 0; i < seconds; i++)
        {
            _scheduler.TickAll();
            for (int wait = 0; _session.IsChanging && wait < 1000; wait++)
            {
                await Task.Delay(5);
            }

            Assert.False(_session.IsChanging);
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

        await WaitSecondsAsync(1);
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

        await WaitSecondsAsync(7);
        Assert.Null(_session.ErrorMessage);
        await WaitSecondsAsync(1);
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

        await WaitSecondsAsync(10);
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
            await WaitSecondsAsync(1);
            Assert.True(_session.IsMonitoring);
        }

        _monitor.SimulateUnexpectedStop("会话被外部中止。");
        Assert.False(_session.IsRecovering);
        Assert.Contains("没有自动恢复", _session.ErrorMessage);
        await WaitSecondsAsync(10);
        Assert.False(_session.IsMonitoring);
    }
}
