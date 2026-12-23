using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using DiskWatcher.Core.Models;
using DiskWatcher.Windows.Etw;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;
using Xunit;
using Xunit.Abstractions;

namespace DiskWatcher.Windows.Tests;

public sealed class EtwDiskIoMonitorTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    private readonly ITestOutputHelper _output;
    private readonly EtwDiskIoMonitor _monitor = new();
    private readonly ConcurrentQueue<DiskIoEvent> _events = new();
    private readonly ConcurrentQueue<string> _errors = new();
    private readonly string _filePath = Path.Combine(Path.GetTempPath(), $"diskwatcher-test-{Guid.NewGuid():N}.bin");

    public EtwDiskIoMonitorTests(ITestOutputHelper output)
    {
        _output = output;
        _monitor.IoEventReceived += _events.Enqueue;
        _monitor.MonitorError += _errors.Enqueue;
    }

    public void Dispose()
    {
        _monitor.Dispose();
        File.Delete(_filePath);
    }

    private void Start(IoEventSource source)
    {
        _monitor.Start(source);
        Assert.Empty(_errors);
        Assert.True(_monitor.IsRunning);
    }

    private void WriteFile(int megabytes, FileOptions options = FileOptions.None)
    {
        var block = new byte[1024 * 1024];
        Random.Shared.NextBytes(block);
        using var stream = new FileStream(_filePath, FileMode.Create, FileAccess.Write, FileShare.Read, bufferSize: 0, options);
        for (int i = 0; i < megabytes; i++)
        {
            stream.Write(block);
        }

        stream.Flush(flushToDisk: true);
    }

    private DiskIoEvent[] EventsForTestFile() =>
        _events.Where(e => e.RawFilePath.EndsWith(Path.GetFileName(_filePath), StringComparison.OrdinalIgnoreCase)).ToArray();

    private static void WaitUntil(Func<bool> condition, string expectation)
    {
        long started = Stopwatch.GetTimestamp();
        while (!condition())
        {
            Assert.True(Stopwatch.GetElapsedTime(started) < Timeout, $"等待超时：{expectation}");
            Thread.Sleep(50);
        }
    }

    [ElevatedFact]
    public void PhysicalMode_CapturesDiskWritesWithFilePath()
    {
        Start(IoEventSource.PhysicalDisk);
        WriteFile(megabytes: 8, FileOptions.WriteThrough);

        WaitUntil(() => EventsForTestFile().Sum(e => e.TransferSizeBytes) >= 8 * 1024 * 1024, "收到测试文件的全部物理写入");
        Assert.All(EventsForTestFile(), e =>
        {
            Assert.Equal(IoOperation.Write, e.Operation);
            Assert.Equal(IoEventSource.PhysicalDisk, e.Source);
            Assert.True(e.DiskNumber >= 0);
        });
        Assert.Equal(0, _monitor.EventsLost);
    }

    [ElevatedFact]
    public void SwitchingMode_ReplacesTheSession()
    {
        Start(IoEventSource.PhysicalDisk);
        Start(IoEventSource.LogicalFile);
        Assert.Equal(IoEventSource.LogicalFile, _monitor.ActiveSource);

        _events.Clear();
        WriteFile(megabytes: 4);
        WaitUntil(() => EventsForTestFile().Length > 0, "收到测试文件的逻辑写入");

        Assert.All(_events, e => Assert.Equal(IoEventSource.LogicalFile, e.Source));
        Assert.Contains(EventsForTestFile(), e => e.ProcessId == Environment.ProcessId);
    }

    [ElevatedFact]
    public void LogicalMode_CountsCachedWritesOnce()
    {
        const int megabytes = 32;
        using var raw = new TraceEventSession("DiskWatcher-Test-Raw") { StopOnDispose = true };
        raw.EnableKernelProvider(KernelTraceEventParser.Keywords.DiskFileIO | KernelTraceEventParser.Keywords.FileIO | KernelTraceEventParser.Keywords.FileIOInit | KernelTraceEventParser.Keywords.Process | KernelTraceEventParser.Keywords.Thread);
        var dump = new ConcurrentQueue<string>();
        var pending = new HashSet<ulong>();
        string name = Path.GetFileName(_filePath);
        void Log(string kind, Microsoft.Diagnostics.Tracing.Parsers.Kernel.FileIOReadWriteTraceData d)
        {
            if (!d.FileName.EndsWith(name, StringComparison.OrdinalIgnoreCase)) return;
            pending.Add(d.IrpPtr);
            dump.Enqueue($"{d.TimeStampRelativeMSec:0.0000} {kind} pid={d.ProcessID} tid={d.ThreadID} off={d.Offset} size={d.IoSize} flags=0x{(int)d.IoFlags:X} irp={d.IrpPtr:X}");
        }
        raw.Source.Kernel.FileIORead += d => Log("R", d);
        raw.Source.Kernel.FileIOWrite += d => Log("W", d);
        raw.Source.Kernel.FileIOOperationEnd += d => { if (pending.Remove(d.IrpPtr)) dump.Enqueue($"{d.TimeStampRelativeMSec:0.0000}   END irp={d.IrpPtr:X} status=0x{d.NtStatus:X} extra={d.ExtraInfo}"); };
        var pump = new Thread(() => raw.Source.Process()) { IsBackground = true };
        pump.Start();

        Start(IoEventSource.LogicalFile);
        WriteFile(megabytes);

        // 等待系统把缓存刷到磁盘所产生的后续事件也全部到达
        WaitUntil(() => EventsForTestFile().Sum(e => e.TransferSizeBytes) >= megabytes * 1024L * 1024, "收到测试文件的全部逻辑写入");
        Thread.Sleep(3000);

        foreach (var group in EventsForTestFile().GroupBy(e => (e.ProcessId, e.Operation)))
        {
            _output.WriteLine($"PID {group.Key.ProcessId} {group.Key.Operation}: {group.Count()} 次, {group.Sum(e => e.TransferSizeBytes) / 1048576.0:0.0} MB");
        }

        foreach (string line in dump) _output.WriteLine(line);

        long written = EventsForTestFile().Where(e => e.Operation == IoOperation.Write).Sum(e => e.TransferSizeBytes);
        Assert.Equal(megabytes, written / 1048576.0, tolerance: 500);
    }

    [ElevatedFact]
    public void LogicalMode_StillCountsMemoryMappedWrites()
    {
        const int megabytes = 8;
        Start(IoEventSource.LogicalFile);

        var data = new byte[megabytes * 1024 * 1024];
        Random.Shared.NextBytes(data);
        using (var mapped = MemoryMappedFile.CreateFromFile(_filePath, FileMode.CreateNew, mapName: null, data.Length))
        using (var view = mapped.CreateViewAccessor())
        {
            view.WriteArray(0, data, 0, data.Length);
            view.Flush();
        }

        WaitUntil(
            () => EventsForTestFile().Where(e => e.Operation == IoOperation.Write).Sum(e => e.TransferSizeBytes) >= data.Length,
            "收到内存映射文件的写入");
    }

    [ElevatedFact]
    public void SessionStoppedByAnotherTool_IsReportedAfterStateIsUpdated_AndCanRestart()
    {
        bool? runningInCallback = null;
        _monitor.MonitorStoppedUnexpectedly += _ => runningInCallback = _monitor.IsRunning;
        Start(IoEventSource.PhysicalDisk);

        using (var external = TraceEventSession.GetActiveSession(EtwDiskIoMonitor.SessionName))
        {
            Assert.NotNull(external);
            external.Stop();
        }

        WaitUntil(() => runningInCallback is not null, "收到会话意外停止通知");
        Assert.False(runningInCallback);
        Assert.False(_monitor.IsRunning);

        Start(IoEventSource.PhysicalDisk);
        WriteFile(megabytes: 2, FileOptions.WriteThrough);
        WaitUntil(() => EventsForTestFile().Length > 0, "重启后继续收到事件");
    }

    [ElevatedFact]
    public void DeliberateStop_IsNotReportedAsUnexpected()
    {
        bool reported = false;
        _monitor.MonitorStoppedUnexpectedly += _ => reported = true;

        for (int i = 0; i < 5; i++)
        {
            Start(i % 2 == 0 ? IoEventSource.PhysicalDisk : IoEventSource.LogicalFile);
            _monitor.Stop();
            Assert.False(_monitor.IsRunning);
        }

        Assert.False(reported);
        Assert.Empty(_errors);
        Assert.DoesNotContain(EtwDiskIoMonitor.SessionName, TraceEventSession.GetActiveSessionNames());
    }

    [ElevatedFact]
    public void ProcessStart_CarriesPathAndCommandLine()
    {
        var started = new ConcurrentQueue<ProcessStartRecord>();
        _monitor.ProcessStarted += started.Enqueue;
        Start(IoEventSource.PhysicalDisk);

        string cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        using var process = Process.Start(new ProcessStartInfo(cmd, "/c exit 0") { UseShellExecute = false, CreateNoWindow = true })!;
        int processId = process.Id;
        long creationTime = process.StartTime.ToFileTimeUtc();
        process.WaitForExit();

        WaitUntil(() => started.Any(p => p.ProcessId == processId), "收到子进程启动事件");
        var record = started.First(p => p.ProcessId == processId);
        _output.WriteLine($"{record}; 与内核创建时间相差 {(record.StartedAtUtc.ToFileTime() - creationTime) / 10_000.0:0.000} ms");

        Assert.Equal("cmd.exe", record.ImageName, ignoreCase: true);
        Assert.Equal(cmd, record.ImagePath, ignoreCase: true);
        Assert.Contains("/c exit 0", record.CommandLine);
        Assert.Equal(Environment.ProcessId, record.ParentProcessId);
    }
}
