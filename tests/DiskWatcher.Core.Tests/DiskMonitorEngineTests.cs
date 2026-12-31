using DiskWatcher.Core.Aggregation;
using DiskWatcher.Core.Diagnostics;
using DiskWatcher.Core.Engine;
using DiskWatcher.Core.Models;
using DiskWatcher.Tests.Shared;
using Xunit;

namespace DiskWatcher.Core.Tests;

public sealed class DiskMonitorEngineTests
{
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Engine_IgnoresSelfIo_PreservesStatsOnSameTargetRefresh_AndResolvesSystemOwnerHint()
    {
        var monitor = new FakeMonitor();
        var resolver = new FakeResolver();
        var diagnostics = new DiagnosticsLogBuffer();
        var disk = SampleData.CreateDisk();

        using var engine = new DiskMonitorEngine(
            monitor,
            resolver,
            aggregator: new IoMetricsAggregator(smoothingWindowSlots: 1),
            diagnostics: diagnostics,
            selfProcessId: 9999);

        engine.UpdateTopology([disk]);
        engine.SetTarget(MonitorTarget.ForPhysicalDisk(disk));
        Assert.True(engine.Start());
        monitor.EventsLost = 3;

        var t0 = DateTimeOffset.UtcNow;

        // 自身进程事件（PID 9999）应被过滤
        monitor.Emit(new DiskIoEvent(t0, 1, 100, 65536, IoOperation.Write, IoEventSource.PhysicalDisk, 9999, 1, @"\export.csv", 0.2));

        // System (PID 4) 缓存刷写，携带 HintOwnerProcessId = 8888
        monitor.Emit(new DiskIoEvent(t0, 1, 200, 131072, IoOperation.Write, IoEventSource.PhysicalDisk, 4, 2, @"\movie.mp4", 1.1, FileKey: 42, HintOwnerProcessId: 8888, HintOwnerRole: FileAccessRole.Writer));

        Assert.True(await engine.DrainAsync(DrainTimeout));

        var snap1 = engine.TakeSnapshot(t0.AddSeconds(1));
        Assert.Single(snap1.Processes);
        Assert.Equal(4, snap1.Processes[0].Identity.ProcessId);
        Assert.Equal("App8888.exe (PID 8888)", snap1.Processes[0].PrimaryFileOwnerHint);
        Assert.Equal(3, snap1.EtwEventsLost);

        // 模拟点击“刷新磁盘”：重新设置相同的目标对象不应清零已有累计统计
        bool targetChanged = engine.SetTarget(MonitorTarget.ForPhysicalDisk(disk));
        Assert.False(targetChanged);

        var snap2 = engine.TakeSnapshot(t0.AddSeconds(2));
        Assert.Equal(131072, snap2.SessionCumulativeWriteBytes);
    }

    [Fact]
    public void Engine_ForwardsUnexpectedSessionTermination()
    {
        var monitor = new FakeMonitor();
        var resolver = new FakeResolver();
        var diagnostics = new DiagnosticsLogBuffer();
        string? observedReason = null;

        using var engine = new DiskMonitorEngine(monitor, resolver, diagnostics: diagnostics);
        engine.MonitorStoppedUnexpectedly += reason => observedReason = reason;
        engine.Start();

        monitor.SimulateUnexpectedStop("外部工具中止了会话");

        Assert.Equal("外部工具中止了会话", observedReason);
        Assert.False(engine.IsRunning);
        Assert.Contains(diagnostics.GetLatest(), d => d.Severity == DiagnosticSeverity.Warning && d.Message.Contains("外部工具中止"));
    }

    private static DiskMonitorEngine CreateStartedEngine(
        FakeMonitor monitor,
        FakeResolver? resolver = null,
        DiagnosticsLogBuffer? diagnostics = null,
        TimeProvider? timeProvider = null)
    {
        var engine = new DiskMonitorEngine(
            monitor,
            resolver ?? new FakeResolver(),
            aggregator: new IoMetricsAggregator(smoothingWindowSlots: 1),
            diagnostics: diagnostics,
            selfProcessId: 9999,
            timeProvider: timeProvider);
        engine.UpdateTopology([SampleData.CreateDisk()]);
        Assert.True(engine.Start());
        return engine;
    }

    [Fact]
    public async Task Engine_KeepsProcessingAfterASingleEventFails()
    {
        var monitor = new FakeMonitor();
        var diagnostics = new DiagnosticsLogBuffer();
        var resolver = new FakeResolver
        {
            OnResolve = pid => pid == 666 ? throw new InvalidOperationException("解析失败") : FakeResolver.CreateIdentity(pid)
        };
        using var engine = CreateStartedEngine(monitor, resolver, diagnostics);

        monitor.Emit(SampleData.CreateEvent(100));
        monitor.Emit(SampleData.CreateEvent(666));
        monitor.Emit(SampleData.CreateEvent(666));
        for (int i = 0; i < 10; i++)
        {
            monitor.Emit(SampleData.CreateEvent(100));
        }

        Assert.True(await engine.DrainAsync(DrainTimeout));
        Assert.True(engine.IsRunning);
        Assert.Equal(11, engine.TakeSnapshot(DateTimeOffset.UtcNow).TotalCapturedEvents);

        // 连续失败只记录一次，避免刷屏
        Assert.Single(diagnostics.GetLatest(), d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains("解析失败"));
    }

    [Fact]
    public async Task SetIoSource_DropsEventsOfThePreviousMode()
    {
        var monitor = new FakeMonitor();
        using var engine = CreateStartedEngine(monitor);

        void EmitOldEvents()
        {
            for (int i = 0; i < 500; i++)
            {
                monitor.Emit(SampleData.CreateEvent(100));
            }
        }

        EmitOldEvents();
        monitor.OnStopping = EmitOldEvents;
        engine.SetIoSource(IoEventSource.LogicalFile);

        Assert.True(await engine.DrainAsync(DrainTimeout));
        Assert.Equal(IoEventSource.LogicalFile, monitor.ActiveSource);
        Assert.Equal(0, engine.TakeSnapshot(DateTimeOffset.UtcNow).TotalCapturedEvents);
        Assert.Empty(engine.LogBuffer.QueryLatest());

        monitor.Emit(SampleData.CreateEvent(100, source: IoEventSource.LogicalFile));
        Assert.True(await engine.DrainAsync(DrainTimeout));
        Assert.Equal(1, engine.TakeSnapshot(DateTimeOffset.UtcNow).TotalCapturedEvents);
    }

    [Fact]
    public void ClearStatistics_ResetsEtwLostCounter()
    {
        var monitor = new FakeMonitor();
        using var engine = CreateStartedEngine(monitor);

        monitor.EventsLost = 1234;
        Assert.Equal(1234, engine.TakeSnapshot(DateTimeOffset.UtcNow).EtwEventsLost);

        engine.ClearStatistics();
        Assert.Equal(0, engine.TakeSnapshot(DateTimeOffset.UtcNow).EtwEventsLost);

        monitor.EventsLost = 1240;
        Assert.Equal(6, engine.TakeSnapshot(DateTimeOffset.UtcNow).EtwEventsLost);
    }

    [Fact]
    public async Task ResumingAfterPause_DoesNotDiluteRatesWithPausedTime()
    {
        var clock = new ManualTimeProvider();
        var monitor = new FakeMonitor();
        using var engine = CreateStartedEngine(monitor, timeProvider: clock);

        // 暂停前必须已有快照，否则没有“上一次快照时间”，测不出暂停时长被计入分母的问题
        clock.Advance(TimeSpan.FromSeconds(1));
        engine.TakeSnapshot(clock.GetUtcNow());

        engine.Stop();
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.True(engine.Start());

        monitor.Emit(SampleData.CreateEvent(100, bytes: 100_000_000));
        Assert.True(await engine.DrainAsync(DrainTimeout));
        clock.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(100_000_000, engine.TakeSnapshot(clock.GetUtcNow()).TotalWriteBytesPerSec, tolerance: 1);
    }

    [Fact]
    public async Task DrainAsync_WaitsForEventsStillBeingProcessed()
    {
        var monitor = new FakeMonitor();
        using var release = new ManualResetEventSlim();
        var resolver = new FakeResolver
        {
            OnResolve = pid =>
            {
                release.Wait();
                return FakeResolver.CreateIdentity(pid);
            }
        };
        using var engine = CreateStartedEngine(monitor, resolver);

        monitor.Emit(SampleData.CreateEvent(100));
        Assert.False(await engine.DrainAsync(TimeSpan.FromMilliseconds(100)));

        release.Set();
        Assert.True(await engine.DrainAsync(DrainTimeout));
        Assert.Equal(1, engine.TakeSnapshot(DateTimeOffset.UtcNow).TotalCapturedEvents);
    }

    [Fact]
    public void MonitorErrors_AreLoggedExactlyOnce()
    {
        var monitor = new FakeMonitor();
        var diagnostics = new DiagnosticsLogBuffer();
        using var engine = CreateStartedEngine(monitor, diagnostics: diagnostics);

        monitor.EmitError("会话创建失败");

        Assert.Single(diagnostics.GetLatest(), d => d.Message == "会话创建失败");
    }

    [Fact]
    public async Task FileDescriptionLoadedLater_IsAppliedToExistingRows()
    {
        var monitor = new FakeMonitor();
        var resolver = new FakeResolver
        {
            OnResolve = pid => FakeResolver.CreateIdentity(pid) with { ExecutablePath = @"C:\Apps\Tool.exe" }
        };
        using var engine = CreateStartedEngine(monitor, resolver);

        monitor.Emit(SampleData.CreateEvent(100));
        Assert.True(await engine.DrainAsync(DrainTimeout));
        resolver.RaiseFileDescription(@"c:\apps\tool.exe", "示例工具");

        Assert.Equal("示例工具", Assert.Single(engine.TakeSnapshot(DateTimeOffset.UtcNow).Processes).Identity.FileDescription);
    }

    [Fact]
    public async Task ProcessLifecycleNotifications_ExecuteInFifoOrderAfterPriorIoEvents()
    {
        var monitor = new FakeMonitor();
        using var gate = new ManualResetEventSlim();
        var sequence = new List<string>();
        var resolver = new OrderingResolver(gate, sequence);

        using var engine = new DiskMonitorEngine(
            monitor,
            resolver,
            aggregator: new IoMetricsAggregator(smoothingWindowSlots: 1),
            selfProcessId: 9999);
        engine.UpdateTopology([SampleData.CreateDisk()]);
        Assert.True(engine.Start());

        monitor.Emit(SampleData.CreateEvent(100));
        monitor.EmitProcessStop(100);
        monitor.EmitProcessStart(new ProcessStartRecord(100, 1, "reused.exe", null, null, DateTimeOffset.UtcNow));
        monitor.Emit(SampleData.CreateEvent(100));

        gate.Set();
        Assert.True(await engine.DrainAsync(DrainTimeout));

        Assert.Equal(["resolve:100", "stop:100", "start:100", "resolve:100"], sequence);
    }

    [Fact]
    public async Task Engine_IgnoresSelfIo_EvenWhenRawEventHadNegativePidResolvedViaThread()
    {
        var monitor = new FakeMonitor();
        var resolver = new FakeResolver { OnResolve = _ => FakeResolver.CreateIdentity(9999) };
        using var engine = CreateStartedEngine(monitor, resolver);

        monitor.Emit(SampleData.CreateEvent(processId: -1));
        Assert.True(await engine.DrainAsync(DrainTimeout));

        Assert.Empty(engine.TakeSnapshot(DateTimeOffset.UtcNow).Processes);
    }

    private sealed class OrderingResolver(ManualResetEventSlim gate, List<string> sequence) : DiskWatcher.Core.Interfaces.IProcessMetadataResolver
    {
        public event Action<string, string>? FileDescriptionResolved
        {
            add { }
            remove { }
        }

        public ProcessIdentity Resolve(int processId, int threadId)
        {
            gate.Wait();
            lock (sequence)
            {
                sequence.Add($"resolve:{processId}");
            }

            return FakeResolver.CreateIdentity(processId);
        }

        public void NotifyProcessStarted(ProcessStartRecord process)
        {
            lock (sequence)
            {
                sequence.Add($"start:{process.ProcessId}");
            }
        }

        public void NotifyProcessStopped(int processId)
        {
            lock (sequence)
            {
                sequence.Add($"stop:{processId}");
            }
        }

        public void NotifyThreadStopped(int threadId) { }
        public void RefreshServiceCatalog() { }
    }
}
