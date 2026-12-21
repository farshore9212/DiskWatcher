using DiskWatcher.Core.Aggregation;
using DiskWatcher.Core.Diagnostics;
using DiskWatcher.Core.Engine;
using DiskWatcher.Core.Interfaces;
using DiskWatcher.Core.Models;
using Xunit;

namespace DiskWatcher.Core.Tests;

public sealed class DiskMonitorEngineTests
{
    private sealed class FakeMonitor : IDiskIoMonitor
    {
        public bool IsRunning { get; private set; }
        public IoEventSource ActiveSource { get; private set; }
        public long EventsLost { get; set; }

        public event Action<DiskIoEvent>? IoEventReceived;
        public event Action<int, string>? ProcessStarted;
        public event Action<int>? ProcessStopped;
        public event Action<int>? ThreadStopped;
        public event Action<string>? MonitorError;
        public event Action<string>? MonitorStoppedUnexpectedly;

        public void Start(IoEventSource source = IoEventSource.PhysicalDisk)
        {
            ActiveSource = source;
            IsRunning = true;
        }

        public void Stop() => IsRunning = false;
        public void Dispose() => IsRunning = false;

        public void Emit(DiskIoEvent ev) => IoEventReceived?.Invoke(ev);
        public void SimulateUnexpectedStop(string reason)
        {
            IsRunning = false;
            MonitorStoppedUnexpectedly?.Invoke(reason);
        }

        public void EmitProcessStart(int pid, string name) => ProcessStarted?.Invoke(pid, name);
        public void EmitProcessStop(int pid) => ProcessStopped?.Invoke(pid);
        public void EmitThreadStop(int tid) => ThreadStopped?.Invoke(tid);
        public void EmitError(string msg) => MonitorError?.Invoke(msg);
    }

    private sealed class FakeResolver : IProcessMetadataResolver
    {
        public ProcessIdentity Resolve(int processId, int threadId) => processId switch
        {
            4 => new ProcessIdentity { ProcessId = 4, ProcessName = "System", Category = ProcessCategory.SystemKernel, IsCriticalSystemProcess = true },
            8888 => new ProcessIdentity { ProcessId = 8888, ProcessName = "Downloader.exe", ProcessStartTimeTicks = 88, Category = ProcessCategory.Application },
            _ => new ProcessIdentity { ProcessId = processId, ProcessName = $"App{processId}.exe", ProcessStartTimeTicks = processId, Category = ProcessCategory.Application }
        };

        public void NotifyProcessStarted(int processId, string processName) { }
        public void NotifyProcessStopped(int processId) { }
        public void NotifyThreadStopped(int threadId) { }
        public void RefreshServiceCatalog() { }
    }

    private static DiskInfo CreateSampleDisk() => new()
    {
        DiskNumber = 1,
        Model = "NVMe Data",
        BusType = "NVMe",
        Volumes =
        [
            new VolumeInfo
            {
                DriveLetter = "D:",
                MountPaths = [@"D:\"],
                NtDevicePath = @"\Device\HarddiskVolume4",
                Extents = [new DiskExtent(1, 0, 10_000_000)]
            }
        ]
    };

    [Fact]
    public async Task Engine_IgnoresSelfIo_PreservesStatsOnSameTargetRefresh_AndResolvesSystemOwnerHint()
    {
        var monitor = new FakeMonitor { EventsLost = 3 };
        var resolver = new FakeResolver();
        var diagnostics = new DiagnosticsLogBuffer();
        var disk = CreateSampleDisk();

        using var engine = new DiskMonitorEngine(
            monitor,
            resolver,
            aggregator: new IoMetricsAggregator(smoothingWindowSlots: 1),
            diagnostics: diagnostics,
            selfProcessId: 9999);

        engine.UpdateTopology([disk]);
        engine.SetTarget(MonitorTarget.ForPhysicalDisk(disk));
        Assert.True(engine.Start());

        var t0 = DateTimeOffset.UtcNow;

        // 自身进程事件（PID 9999）应被过滤
        monitor.Emit(new DiskIoEvent(t0, 1, 100, 65536, IoOperation.Write, IoEventSource.PhysicalDisk, 9999, 1, @"\export.csv", 0.2));

        // System (PID 4) 缓存刷写，携带 HintOwnerProcessId = 8888
        monitor.Emit(new DiskIoEvent(t0, 1, 200, 131072, IoOperation.Write, IoEventSource.PhysicalDisk, 4, 2, @"\movie.mp4", 1.1, FileKey: 42, HintOwnerProcessId: 8888));

        await engine.DrainAsync(TimeSpan.FromSeconds(2));

        var snap1 = engine.TakeSnapshot(t0.AddSeconds(1));
        Assert.Single(snap1.Processes);
        Assert.Equal(4, snap1.Processes[0].Identity.ProcessId);
        Assert.Equal("Downloader.exe (PID 8888)", snap1.Processes[0].PrimaryFileOwnerHint);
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
}
