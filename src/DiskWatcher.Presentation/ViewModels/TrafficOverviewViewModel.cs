using CommunityToolkit.Mvvm.ComponentModel;
using DiskWatcher.Core.Models;

namespace DiskWatcher.Presentation.ViewModels;

/// <summary>总览卡片：当前监控目标的实时速率、累计值，以及速率曲线和它的显示选项。</summary>
public sealed partial class TrafficOverviewViewModel : ObservableObject
{
    [ObservableProperty]
    private double _totalReadBytesPerSec;

    [ObservableProperty]
    private double _totalWriteBytesPerSec;

    [ObservableProperty]
    private double _totalIops;

    [ObservableProperty]
    private long _sessionCumulativeReadBytes;

    [ObservableProperty]
    private long _sessionCumulativeWriteBytes;

    [ObservableProperty]
    private int _activeProcessCount;

    [ObservableProperty]
    private int _totalObservedProcessCount;

    [ObservableProperty]
    private long _totalCapturedEvents;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDroppedEvents))]
    private long _etwEventsLost;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDroppedEvents))]
    private long _queueDroppedEvents;

    [ObservableProperty]
    private IReadOnlyList<ThroughputPoint> _chartPoints = [];

    [ObservableProperty]
    private int _chartWindowSeconds = 60;

    [ObservableProperty]
    private bool _useLogScale;

    [ObservableProperty]
    private bool _isChartExpanded = true;

    private MetricsSnapshot? _latest;

    /// <summary>有读写未能计入统计，实际值会高于显示的数值。</summary>
    public bool HasDroppedEvents => EtwEventsLost > 0 || QueueDroppedEvents > 0;

    public void Apply(MetricsSnapshot snapshot)
    {
        TotalReadBytesPerSec = snapshot.TotalReadBytesPerSec;
        TotalWriteBytesPerSec = snapshot.TotalWriteBytesPerSec;
        TotalIops = snapshot.TotalReadIops + snapshot.TotalWriteIops;
        SessionCumulativeReadBytes = snapshot.SessionCumulativeReadBytes;
        SessionCumulativeWriteBytes = snapshot.SessionCumulativeWriteBytes;
        ActiveProcessCount = snapshot.ActiveProcessCount;
        TotalObservedProcessCount = snapshot.TotalObservedProcessCount;
        TotalCapturedEvents = snapshot.TotalCapturedEvents;
        EtwEventsLost = snapshot.EtwEventsLost;
        QueueDroppedEvents = snapshot.QueueDroppedEvents;

        _latest = snapshot;
        if (IsChartExpanded)
        {
            UpdateChartPoints();
        }
    }

    partial void OnChartWindowSecondsChanged(int value) => UpdateChartPoints();

    partial void OnIsChartExpandedChanged(bool value) => UpdateChartPoints();

    private void UpdateChartPoints() => ChartPoints = (ChartWindowSeconds switch
    {
        <= 300 => _latest?.History,
        <= 3600 => _latest?.LastHour,
        _ => _latest?.LastDay
    }) ?? [];

    /// <summary>数值归零并清空曲线；曲线的显示选项保持不变。</summary>
    public void Clear()
    {
        TotalReadBytesPerSec = 0;
        TotalWriteBytesPerSec = 0;
        TotalIops = 0;
        SessionCumulativeReadBytes = 0;
        SessionCumulativeWriteBytes = 0;
        ActiveProcessCount = 0;
        TotalObservedProcessCount = 0;
        TotalCapturedEvents = 0;
        EtwEventsLost = 0;
        QueueDroppedEvents = 0;
        _latest = null;
        ChartPoints = [];
    }
}
