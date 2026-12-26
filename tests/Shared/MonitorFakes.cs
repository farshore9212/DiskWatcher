using DiskWatcher.Core.Interfaces;
using DiskWatcher.Core.Models;

namespace DiskWatcher.Tests.Shared;

/// <summary>可手动触发事件的 ETW 监听器替身。</summary>
internal sealed class FakeMonitor : IDiskIoMonitor
{
    public bool IsRunning { get; private set; }
    public IoEventSource ActiveSource { get; private set; }
    public long EventsLost { get; set; }

    /// <summary>在 Start / Stop 内部同步执行，用于模拟耗时操作、启动失败或旧会话停止途中仍有事件到达。</summary>
    public Action? OnStarting { get; set; }
    public Action? OnStopping { get; set; }

    /// <summary>非 null 时启动失败，并以该内容触发 MonitorError。</summary>
    public string? StartError { get; set; }

    public event Action<DiskIoEvent>? IoEventReceived;
    public event Action<ProcessStartRecord>? ProcessStarted;
    public event Action<int>? ProcessStopped;
    public event Action<int>? ThreadStopped;
    public event Action<string>? MonitorError;
    public event Action<string>? MonitorStoppedUnexpectedly;

    public void Start(IoEventSource source = IoEventSource.PhysicalDisk)
    {
        OnStarting?.Invoke();
        if (StartError is not null)
        {
            MonitorError?.Invoke(StartError);
            return;
        }

        ActiveSource = source;
        IsRunning = true;
    }

    public void Stop()
    {
        if (IsRunning)
        {
            OnStopping?.Invoke();
        }

        IsRunning = false;
    }

    public void Dispose() => IsRunning = false;

    public void Emit(DiskIoEvent ev) => IoEventReceived?.Invoke(ev);

    public void SimulateUnexpectedStop(string reason)
    {
        IsRunning = false;
        MonitorStoppedUnexpectedly?.Invoke(reason);
    }

    public void EmitProcessStart(ProcessStartRecord process) => ProcessStarted?.Invoke(process);
    public void EmitProcessStop(int pid) => ProcessStopped?.Invoke(pid);
    public void EmitThreadStop(int tid) => ThreadStopped?.Invoke(tid);
    public void EmitError(string msg) => MonitorError?.Invoke(msg);
}

/// <summary>按 PID 生成固定身份的解析器替身，可通过 <see cref="OnResolve"/> 改写。</summary>
internal sealed class FakeResolver : IProcessMetadataResolver
{
    public Func<int, ProcessIdentity>? OnResolve { get; set; }

    public event Action<string, string>? FileDescriptionResolved;

    public ProcessIdentity Resolve(int processId, int threadId) => OnResolve?.Invoke(processId) ?? CreateIdentity(processId);

    public static ProcessIdentity CreateIdentity(int processId) => processId switch
    {
        4 => new ProcessIdentity { ProcessId = 4, ProcessName = "System", Category = ProcessCategory.SystemKernel, IsCriticalSystemProcess = true },
        _ => new ProcessIdentity { ProcessId = processId, ProcessName = $"App{processId}.exe", ProcessStartTimeTicks = processId, Category = ProcessCategory.Application }
    };

    public void RaiseFileDescription(string path, string description) => FileDescriptionResolved?.Invoke(path, description);

    public void NotifyProcessStarted(ProcessStartRecord process) { }
    public void NotifyProcessStopped(int processId) { }
    public void NotifyThreadStopped(int threadId) { }
    public void RefreshServiceCatalog() { }
}

/// <summary>由测试推进的时钟。</summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
}

internal static class SampleData
{
    /// <summary>1 号盘：D: 卷占 [0, 10M)，无盘符卷占 [10M, 20M)。</summary>
    public static DiskInfo CreateDisk() => new()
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
            },
            new VolumeInfo
            {
                DriveLetter = "",
                NtDevicePath = @"\Device\HarddiskVolume5",
                Extents = [new DiskExtent(1, 10_000_000, 10_000_000)]
            }
        ]
    };

    public static DiskIoEvent CreateEvent(
        int processId,
        IoOperation operation = IoOperation.Write,
        long bytes = 4096,
        string path = @"\Device\HarddiskVolume4\data.bin",
        long offset = 100,
        IoEventSource source = IoEventSource.PhysicalDisk,
        DateTimeOffset? timestamp = null) =>
        new(timestamp ?? DateTimeOffset.UtcNow, 1, offset, bytes, operation, source, processId, 1, path, 0.2);
}
