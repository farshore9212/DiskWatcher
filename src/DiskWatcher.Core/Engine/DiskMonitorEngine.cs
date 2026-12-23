using System.Diagnostics;
using System.Threading.Channels;
using DiskWatcher.Core.Aggregation;
using DiskWatcher.Core.Diagnostics;
using DiskWatcher.Core.Filtering;
using DiskWatcher.Core.Interfaces;
using DiskWatcher.Core.Models;

namespace DiskWatcher.Core.Engine;

/// <summary>
/// 纯 .NET 核心监控调度引擎（无 WPF 依赖，可全量单元测试）：
/// - 使用有界 Channel 将 ETW 高频泵线程与跨进程元数据解析、聚合彻底解耦；
/// - 统一管理拓扑映射、目标切换（仅在目标语义变化时清零统计）、忽略自身 I/O、System 缓存刷写归因与异常停止通知；
/// - 每次清零都会开启新的统计代次，清零前已入队的旧事件不会混入新统计。
/// </summary>
/// <remarks>
/// 启动、停止与切换模式需要等待 ETW 会话就绪或退出，可能耗时数百毫秒至数秒；界面线程应使用对应的 Async 方法。
/// </remarks>
public sealed class DiskMonitorEngine : IDisposable
{
    private static readonly TimeSpan FailureLogInterval = TimeSpan.FromSeconds(10);

    private readonly record struct QueuedEvent(int Generation, DiskIoEvent Event);

    private readonly IDiskIoMonitor _ioMonitor;
    private readonly IProcessMetadataResolver _metadataResolver;
    private readonly IoMetricsAggregator _aggregator;
    private readonly ActivityLogBuffer _logBuffer;
    private readonly IDiagnosticsSink? _diagnostics;
    private readonly TimeProvider _timeProvider;
    private readonly int _selfProcessId;

    private readonly Channel<QueuedEvent> _eventChannel;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _consumerTask;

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

    private long _queueDroppedEvents;
    private long _etwLostBaseline;
    private long _enqueuedEvents;
    private long _completedEvents;

    // 仅消费线程访问
    private long _failedEvents;
    private long _lastFailureLogTimestamp;

    public bool IsRunning => _ioMonitor.IsRunning && !_isPaused && !_consumerTask.IsCompleted;
    public IoEventSource ActiveSource => _desiredSource;
    public MonitorTarget ActiveTarget => _activeTarget;
    public ActivityLogBuffer LogBuffer => _logBuffer;
    public long QueueDroppedEvents => Interlocked.Read(ref _queueDroppedEvents);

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

        _eventChannel = Channel.CreateBounded<QueuedEvent>(
            new BoundedChannelOptions(channelCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest
            },
            itemDropped: _ =>
            {
                Interlocked.Increment(ref _queueDroppedEvents);
                Interlocked.Increment(ref _completedEvents);
            });

        _ioMonitor.IoEventReceived += OnRawIoEventReceived;
        _ioMonitor.ProcessStarted += _metadataResolver.NotifyProcessStarted;
        _ioMonitor.ProcessStopped += _metadataResolver.NotifyProcessStopped;
        _ioMonitor.ThreadStopped += _metadataResolver.NotifyThreadStopped;
        _ioMonitor.MonitorError += OnMonitorError;
        _ioMonitor.MonitorStoppedUnexpectedly += OnMonitorStoppedUnexpectedly;
        _metadataResolver.FileDescriptionResolved += _aggregator.ApplyFileDescription;

        _consumerTask = Task.Run(() => ConsumeLoopAsync(_cts.Token));
    }

    public void UpdateTopology(IReadOnlyList<DiskInfo> disks)
    {
        ArgumentNullException.ThrowIfNull(disks);
        _matcher = new DiskExtentMatcher(disks);
        _diagnostics?.Log(DiagnosticSeverity.Info, "Engine", $"已更新磁盘拓扑映射：{disks.Count} 块物理硬盘。");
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
            Interlocked.Exchange(ref _queueDroppedEvents, 0);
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
            queueDroppedEvents: Interlocked.Read(ref _queueDroppedEvents));
    }

    /// <summary>
    /// 等待调用前已入队的事件全部处理完成（包含正在处理的那一条），主要用于单元测试的确定性断言。
    /// </summary>
    /// <returns>超时前全部处理完成则为 true。</returns>
    public async Task<bool> DrainAsync(TimeSpan timeout)
    {
        long target = Interlocked.Read(ref _enqueuedEvents);
        long startedAt = Stopwatch.GetTimestamp();
        while (Interlocked.Read(ref _completedEvents) < target)
        {
            if (Stopwatch.GetElapsedTime(startedAt) >= timeout)
            {
                return false;
            }

            await Task.Delay(5).ConfigureAwait(false);
        }

        return true;
    }

    private void OnRawIoEventReceived(DiskIoEvent ioEvent)
    {
        if (_isPaused)
        {
            return;
        }

        // 热路径仅执行入队，绝不阻塞 ETW 消费泵；队列满时丢弃最旧事件，因此写入只会在引擎释放后失败
        Interlocked.Increment(ref _enqueuedEvents);
        if (!_eventChannel.Writer.TryWrite(new QueuedEvent(_generation, ioEvent)))
        {
            Interlocked.Increment(ref _completedEvents);
        }
    }

    private async Task ConsumeLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (await _eventChannel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                while (_eventChannel.Reader.TryRead(out var queued))
                {
                    try
                    {
                        lock (_processingGate)
                        {
                            if (!_isPaused && queued.Generation == _generation)
                            {
                                var ioEvent = queued.Event;
                                ProcessEvent(in ioEvent);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        // 单条事件失败只跳过该事件，绝不能让整条管线停摆
                        ReportProcessingFailure(ex);
                    }
                    finally
                    {
                        Interlocked.Increment(ref _completedEvents);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常退出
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

        // 若 ETW 层携带了访问过该文件的 PID 线索且当前是 System (PID 4)，解析出关联进程
        FileOwnerHint? ownerHint = null;
        if (identity.ProcessId == 4 && ioEvent.HintOwnerProcessId > 4 &&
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
            _ioMonitor.ProcessStarted -= _metadataResolver.NotifyProcessStarted;
            _ioMonitor.ProcessStopped -= _metadataResolver.NotifyProcessStopped;
            _ioMonitor.ThreadStopped -= _metadataResolver.NotifyThreadStopped;
            _ioMonitor.MonitorError -= OnMonitorError;
            _ioMonitor.MonitorStoppedUnexpectedly -= OnMonitorStoppedUnexpectedly;
            _metadataResolver.FileDescriptionResolved -= _aggregator.ApplyFileDescription;
            _ioMonitor.Dispose();

            _eventChannel.Writer.TryComplete();
            _cts.Cancel();
            try
            {
                _consumerTask.Wait(TimeSpan.FromSeconds(1));
            }
            catch
            {
                // 忽略取消等待异常
            }
            _cts.Dispose();
        }
    }
}
