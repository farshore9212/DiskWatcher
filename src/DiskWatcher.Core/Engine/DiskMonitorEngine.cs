using System.Diagnostics;
using DiskWatcher.Core.Aggregation;
using DiskWatcher.Core.Diagnostics;
using DiskWatcher.Core.Filtering;
using DiskWatcher.Core.Interfaces;
using DiskWatcher.Core.Models;

namespace DiskWatcher.Core.Engine;

/// <summary>
/// 纯 .NET 核心监控调度引擎（无 WPF 依赖，可全量单元测试）：
/// - 经由 <see cref="IoEventPipeline"/> 将 ETW 高频泵线程与跨进程元数据解析、聚合彻底解耦；
/// - 统一管理拓扑映射、目标切换（仅在目标语义变化时清零统计）、忽略自身 I/O、System 缓存刷写归因与异常停止通知；
/// - 每次清零都会开启新的统计代次，清零前已入队的旧事件不会混入新统计。
/// </summary>
/// <remarks>
/// 启动、停止与切换模式需要等待 ETW 会话就绪或退出，可能耗时数百毫秒至数秒；界面线程应使用对应的 Async 方法。
/// </remarks>
public sealed class DiskMonitorEngine : IDisposable
{
    private static readonly TimeSpan FailureLogInterval = TimeSpan.FromSeconds(10);

    private readonly IDiskIoMonitor _ioMonitor;
    private readonly IProcessMetadataResolver _metadataResolver;
    private readonly IoMetricsAggregator _aggregator;
    private readonly ActivityLogBuffer _logBuffer;
    private readonly IDiagnosticsSink? _diagnostics;
    private readonly TimeProvider _timeProvider;
    private readonly int _selfProcessId;

    private readonly IoEventPipeline _pipeline;

    /// <summary>串行化启动、停止与切换模式，保证任意时刻只有一个会话操作在进行。</summary>
    private readonly object _lifecycleLock = new();

    /// <summary>消费线程处理单条事件与清零统计互斥，保证清零后不会再写入旧代次的数据。</summary>
    private readonly object _processingGate = new();

    private volatile DiskExtentMatcher _matcher = new([]);
    private volatile MonitorTarget _activeTarget = MonitorTarget.All();
    private volatile bool _isPaused;
    private volatile bool _ignoreSelfIo = true;
    private volatile IoEventSource _desiredSource = IoEventSource.PhysicalDisk;
    private volatile int _generation;
    private bool _disposed;

    private long _etwLostBaseline;

    // 仅消费线程访问
    private long _failedEvents;
    private long _lastFailureLogTimestamp;

    public bool IsRunning => _ioMonitor.IsRunning && !_isPaused && _pipeline.IsConsuming;
    public IoEventSource ActiveSource => _desiredSource;
    public MonitorTarget ActiveTarget => _activeTarget;
    public ActivityLogBuffer LogBuffer => _logBuffer;
    public long QueueDroppedEvents => _pipeline.DroppedEvents;

    public bool IgnoreSelfIo
    {
        get => _ignoreSelfIo;
        set => _ignoreSelfIo = value;
    }

    public event Action<string>? MonitorError;
    public event Action<string>? MonitorStoppedUnexpectedly;

    public DiskMonitorEngine(
        IDiskIoMonitor ioMonitor,
        IProcessMetadataResolver metadataResolver,
        IoMetricsAggregator? aggregator = null,
        ActivityLogBuffer? logBuffer = null,
        IDiagnosticsSink? diagnostics = null,
        int channelCapacity = 65_536,
        int? selfProcessId = null,
        TimeProvider? timeProvider = null)
    {
        _ioMonitor = ioMonitor ?? throw new ArgumentNullException(nameof(ioMonitor));
        _metadataResolver = metadataResolver ?? throw new ArgumentNullException(nameof(metadataResolver));
        _aggregator = aggregator ?? new IoMetricsAggregator(maxHistoryPoints: 300, smoothingWindowSlots: 2);
        _logBuffer = logBuffer ?? new ActivityLogBuffer(capacity: 10_000);
        _diagnostics = diagnostics;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _selfProcessId = selfProcessId ?? Environment.ProcessId;

        _pipeline = new IoEventPipeline(channelCapacity, ProcessQueuedEvent, ReportProcessingFailure);
        _ioMonitor.IoEventReceived += OnRawIoEventReceived;
        _ioMonitor.ProcessStarted += OnProcessStarted;
        _ioMonitor.ProcessStopped += OnProcessStopped;
        _ioMonitor.ThreadStopped += OnThreadStopped;
        _ioMonitor.MonitorError += OnMonitorError;
        _ioMonitor.MonitorStoppedUnexpectedly += OnMonitorStoppedUnexpectedly;
        _metadataResolver.FileDescriptionResolved += _aggregator.ApplyFileDescription;
    }

    public void UpdateTopology(IReadOnlyList<DiskInfo> disks)
    {
        ArgumentNullException.ThrowIfNull(disks);
        _matcher = new DiskExtentMatcher(disks);
        int physicalCount = disks.Count(static d => !d.IsVirtualGroup);
        _diagnostics?.Log(DiagnosticSeverity.Info, "Engine", $"已更新磁盘拓扑映射：{physicalCount} 块物理硬盘。");
    }

    /// <summary>
    /// 切换监控目标；仅当新目标在语义上不同于原目标时才重置统计数据，避免刷新磁盘时误清统计。
    /// </summary>
    public bool SetTarget(MonitorTarget target, bool forceReset = false)
    {
        ArgumentNullException.ThrowIfNull(target);

        bool changed = !_activeTarget.IsSameTargetAs(target);
        _activeTarget = target;

        if (changed || forceReset)
        {
            ClearStatistics();
            _diagnostics?.Log(DiagnosticSeverity.Info, "Engine", $"切换监控目标：{target.DisplayName}");
        }

        return changed;
    }

    /// <summary>切换 I/O 追踪模式。先停止旧会话再清零并启动新会话，保证两种模式的数据不会混在一起。</summary>
    public void SetIoSource(IoEventSource source)
    {
        lock (_lifecycleLock)
        {
            if (_disposed || _desiredSource == source)
            {
                return;
            }

            bool restart = _ioMonitor.IsRunning && !_isPaused;
            if (restart)
            {
                _ioMonitor.Stop();
            }

            _desiredSource = source;
            ClearStatistics();

            if (restart)
            {
                _ioMonitor.Start(source);
                _aggregator.BeginMeasurement(_timeProvider.GetUtcNow());
            }

            _diagnostics?.Log(DiagnosticSeverity.Info, "Engine", $"切换 I/O 追踪模式：{source}");
        }
    }

    public bool Start()
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return false;
            }

            bool wasRunning = IsRunning;
            if (!wasRunning)
            {
                // 暂停期间系统可能复用 PID/TID，重启会话前清理易失缓存，避免返回陈旧的进程或 PPL 负缓存
                _metadataResolver.ResetVolatileCaches();
            }

            _isPaused = false;
            _ioMonitor.Start(_desiredSource);

            // 会话就绪后才开始计时，创建会话的耗时同样不应计入速率分母
            if (!wasRunning)
            {
                _aggregator.BeginMeasurement(_timeProvider.GetUtcNow());
            }

            return IsRunning;
        }
    }

    public void Stop()
    {
        lock (_lifecycleLock)
        {
            _isPaused = true;
            _ioMonitor.Stop();
        }
    }

    public Task<bool> StartAsync() => Task.Run(Start);

    public Task StopAsync() => Task.Run(Stop);

    public Task SetIoSourceAsync(IoEventSource source) => Task.Run(() => SetIoSource(source));

    public void ClearStatistics()
    {
        long lostSoFar = _ioMonitor.EventsLost;
        lock (_processingGate)
        {
            _generation++;
            _aggregator.Reset();
            _aggregator.BeginMeasurement(_timeProvider.GetUtcNow());
            _logBuffer.Clear();
            _pipeline.ResetDroppedEvents();
            Interlocked.Exchange(ref _etwLostBaseline, lostSoFar);
        }
    }

    public void RefreshServiceCatalog()
    {
        _metadataResolver.RefreshServiceCatalog();
    }

    public MetricsSnapshot TakeSnapshot(DateTimeOffset nowUtc)
    {
        return _aggregator.TakeSnapshot(
            nowUtc,
            etwEventsLost: Math.Max(0, _ioMonitor.EventsLost - Interlocked.Read(ref _etwLostBaseline)),
            queueDroppedEvents: _pipeline.DroppedEvents);
    }

    /// <summary>
    /// 等待调用前已入队的事件全部处理完成（包含正在处理的那一条），主要用于单元测试的确定性断言。
    /// </summary>
    /// <returns>超时前全部处理完成则为 true。</returns>
    public Task<bool> DrainAsync(TimeSpan timeout) => _pipeline.DrainAsync(timeout);

    /// <summary>在 ETW 泵线程上调用，只负责入队。</summary>
    private void OnRawIoEventReceived(DiskIoEvent ioEvent)
    {
        if (!_isPaused)
        {
            _pipeline.Enqueue(ioEvent, _generation);
        }
    }

    private void OnProcessStarted(ProcessStartRecord process) =>
        _pipeline.EnqueueControl(() => _metadataResolver.NotifyProcessStarted(process));

    private void OnProcessStopped(int processId) =>
        _pipeline.EnqueueControl(() => _metadataResolver.NotifyProcessStopped(processId));

    private void OnThreadStopped(int threadId) =>
        _pipeline.EnqueueControl(() => _metadataResolver.NotifyThreadStopped(threadId));

    private void ProcessQueuedEvent(in DiskIoEvent ioEvent, int generation)
    {
        lock (_processingGate)
        {
            if (!_isPaused && generation == _generation)
            {
                ProcessEvent(in ioEvent);
            }
        }
    }

    private void ReportProcessingFailure(Exception ex)
    {
        _failedEvents++;
        if (_failedEvents > 1 && Stopwatch.GetElapsedTime(_lastFailureLogTimestamp) < FailureLogInterval)
        {
            return;
        }

        _lastFailureLogTimestamp = Stopwatch.GetTimestamp();
        _diagnostics?.Log(
            DiagnosticSeverity.Error,
            "Engine",
            $"处理 I/O 事件时发生异常，已跳过该事件（累计 {_failedEvents} 条）：{ex.GetType().Name}: {ex.Message}");
    }

    private void ProcessEvent(in DiskIoEvent ioEvent)
    {
        if (_ignoreSelfIo && ioEvent.ProcessId == _selfProcessId)
        {
            return;
        }

        var match = _matcher.Match(in ioEvent, _activeTarget);

        // 先为左侧全盘导航栏更新轻量吞吐徽章（不触发跨进程元数据解析）
        _aggregator.RecordSidebarTraffic(in match, ioEvent.Operation, ioEvent.TransferSizeBytes);

        if (!match.IsTargetMatch)
        {
            return;
        }

        var identity = _metadataResolver.Resolve(ioEvent.ProcessId, ioEvent.ThreadId);
        if (_ignoreSelfIo && identity.ProcessId == _selfProcessId)
        {
            return;
        }

        // 若 ETW 层携带了访问过该文件的 PID 线索且当前是 System (PID 4) 或未知 PID，解析出关联进程
        FileOwnerHint? ownerHint = null;
        if (identity.ProcessId is 4 or < 0 && ioEvent.HintOwnerProcessId > 4 &&
            (!_ignoreSelfIo || ioEvent.HintOwnerProcessId != _selfProcessId))
        {
            ownerHint = new FileOwnerHint(
                _metadataResolver.Resolve(ioEvent.HintOwnerProcessId, 0),
                ioEvent.HintOwnerRole);
        }

        string? resolvedOwnerHint = _aggregator.RecordMatchedEvent(in ioEvent, in match, identity, ownerHint);

        _logBuffer.Add(new ActivityLogEntry(
            TimestampUtc: ioEvent.TimestampUtc,
            Category: identity.Category,
            DisplayName: identity.DisplayName,
            ProcessName: identity.ProcessName,
            ProcessId: identity.ProcessId,
            ServiceName: identity.ServiceName,
            Operation: ioEvent.Operation,
            Source: ioEvent.Source,
            Bytes: ioEvent.TransferSizeBytes,
            ElapsedTimeMs: ioEvent.ElapsedTimeMs,
            DriveOrDisk: match.DriveOrDiskLabel,
            FilePath: match.DisplayPath,
            AttributedOwnerHint: resolvedOwnerHint));
    }

    private void OnMonitorError(string message)
    {
        _diagnostics?.Log(DiagnosticSeverity.Error, "ETW", message);
        MonitorError?.Invoke(message);
    }

    private void OnMonitorStoppedUnexpectedly(string reason)
    {
        _diagnostics?.Log(DiagnosticSeverity.Warning, "ETW", reason);
        MonitorStoppedUnexpectedly?.Invoke(reason);
    }

    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _isPaused = true;
            _ioMonitor.IoEventReceived -= OnRawIoEventReceived;
            _ioMonitor.ProcessStarted -= OnProcessStarted;
            _ioMonitor.ProcessStopped -= OnProcessStopped;
            _ioMonitor.ThreadStopped -= OnThreadStopped;
            _ioMonitor.MonitorError -= OnMonitorError;
            _ioMonitor.MonitorStoppedUnexpectedly -= OnMonitorStoppedUnexpectedly;
            _metadataResolver.FileDescriptionResolved -= _aggregator.ApplyFileDescription;
            _ioMonitor.Dispose();
            _pipeline.Dispose();
        }
    }
}
