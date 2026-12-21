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
/// - 统一管理拓扑映射、目标切换（仅在目标语义变化时清零统计）、忽略自身 I/O、System 缓存刷写归因与异常停止通知。
/// </summary>
public sealed class DiskMonitorEngine : IDisposable
{
    private readonly IDiskIoMonitor _ioMonitor;
    private readonly IProcessMetadataResolver _metadataResolver;
    private readonly IoMetricsAggregator _aggregator;
    private readonly ActivityLogBuffer _logBuffer;
    private readonly IDiagnosticsSink? _diagnostics;
    private readonly int _selfProcessId;

    private readonly Channel<DiskIoEvent> _eventChannel;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _consumerTask;

    private volatile DiskExtentMatcher _matcher = new([]);
    private volatile MonitorTarget _activeTarget = MonitorTarget.All();
    private volatile bool _isPaused;
    private volatile bool _ignoreSelfIo = true;
    private volatile IoEventSource _desiredSource = IoEventSource.PhysicalDisk;
    private long _queueDroppedEvents;

    public bool IsRunning => _ioMonitor.IsRunning && !_isPaused;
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
        int? selfProcessId = null)
    {
        _ioMonitor = ioMonitor ?? throw new ArgumentNullException(nameof(ioMonitor));
        _metadataResolver = metadataResolver ?? throw new ArgumentNullException(nameof(metadataResolver));
        _aggregator = aggregator ?? new IoMetricsAggregator(maxHistoryPoints: 300, smoothingWindowSlots: 2);
        _logBuffer = logBuffer ?? new ActivityLogBuffer(capacity: 10_000);
        _diagnostics = diagnostics;
        _selfProcessId = selfProcessId ?? Environment.ProcessId;

        _eventChannel = Channel.CreateBounded<DiskIoEvent>(
            new BoundedChannelOptions(channelCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest
            },
            itemDropped: _ => Interlocked.Increment(ref _queueDroppedEvents));

        _ioMonitor.IoEventReceived += OnRawIoEventReceived;
        _ioMonitor.ProcessStarted += _metadataResolver.NotifyProcessStarted;
        _ioMonitor.ProcessStopped += _metadataResolver.NotifyProcessStopped;
        _ioMonitor.ThreadStopped += _metadataResolver.NotifyThreadStopped;
        _ioMonitor.MonitorError += OnMonitorError;
        _ioMonitor.MonitorStoppedUnexpectedly += OnMonitorStoppedUnexpectedly;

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

    public void SetIoSource(IoEventSource source)
    {
        if (_desiredSource == source)
        {
            return;
        }

        _desiredSource = source;
        ClearStatistics();

        if (_ioMonitor.IsRunning && !_isPaused)
        {
            _ioMonitor.Start(source);
        }

        _diagnostics?.Log(DiagnosticSeverity.Info, "Engine", $"切换 I/O 追踪模式：{source}");
    }

    public bool Start()
    {
        _isPaused = false;
        _ioMonitor.Start(_desiredSource);
        return _ioMonitor.IsRunning;
    }

    public void Stop()
    {
        _isPaused = true;
        _ioMonitor.Stop();
    }

    public void ClearStatistics()
    {
        _aggregator.Reset();
        _logBuffer.Clear();
        Interlocked.Exchange(ref _queueDroppedEvents, 0);
    }

    public void RefreshServiceCatalog()
    {
        _metadataResolver.RefreshServiceCatalog();
    }

    public MetricsSnapshot TakeSnapshot(DateTimeOffset nowUtc)
    {
        return _aggregator.TakeSnapshot(
            nowUtc,
            etwEventsLost: _ioMonitor.EventsLost,
            queueDroppedEvents: Interlocked.Read(ref _queueDroppedEvents));
    }

    /// <summary>
    /// 等待当前队列中的待处理事件消费完成（主要用于单元测试确定性断言）。
    /// </summary>
    public async Task DrainAsync(TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (_eventChannel.Reader.Count > 0 && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(5).ConfigureAwait(false);
        }
    }

    private void OnRawIoEventReceived(DiskIoEvent ioEvent)
    {
        if (_isPaused)
        {
            return;
        }

        // 热路径仅执行无锁入队，绝不阻塞 ETW 消费泵
        _eventChannel.Writer.TryWrite(ioEvent);
    }

    private async Task ConsumeLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (await _eventChannel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                while (_eventChannel.Reader.TryRead(out var ioEvent))
                {
                    if (_isPaused)
                    {
                        continue;
                    }

                    ProcessEvent(in ioEvent);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常退出
        }
        catch (Exception ex)
        {
            _diagnostics?.Log(DiagnosticSeverity.Error, "Engine", $"后台事件消费管线异常：{ex.Message}");
            MonitorError?.Invoke($"后台事件处理管线异常：{ex.Message}");
        }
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

        // 若 ETW 层携带了文件打开/创建者的 PID 线索且当前是 System (PID 4)，解析出关联写入方名称
        string? ownerHint = null;
        if (identity.ProcessId == 4 && ioEvent.HintOwnerProcessId > 4 &&
            (!_ignoreSelfIo || ioEvent.HintOwnerProcessId != _selfProcessId))
        {
            var hintIdentity = _metadataResolver.Resolve(ioEvent.HintOwnerProcessId, 0);
            ownerHint = $"{hintIdentity.DisplayName} (PID {hintIdentity.ProcessId})";
        }

        _aggregator.RecordMatchedEvent(in ioEvent, in match, identity, ownerHint);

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
            AttributedOwnerHint: ownerHint));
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
        _isPaused = true;
        _ioMonitor.IoEventReceived -= OnRawIoEventReceived;
        _ioMonitor.ProcessStarted -= _metadataResolver.NotifyProcessStarted;
        _ioMonitor.ProcessStopped -= _metadataResolver.NotifyProcessStopped;
        _ioMonitor.ThreadStopped -= _metadataResolver.NotifyThreadStopped;
        _ioMonitor.MonitorError -= OnMonitorError;
        _ioMonitor.MonitorStoppedUnexpectedly -= OnMonitorStoppedUnexpectedly;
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
