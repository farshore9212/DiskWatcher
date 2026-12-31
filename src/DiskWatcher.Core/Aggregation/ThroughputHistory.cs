using DiskWatcher.Core.Charting;
using DiskWatcher.Core.Models;

namespace DiskWatcher.Core.Aggregation;

/// <summary>
/// 供曲线回看的历史：最近几分钟保留逐秒采样，更早的只保留合并后的平均值，因此长时间运行也只占用固定的内存。
/// </summary>
internal sealed class ThroughputHistory(int maxRecentPoints)
{
    private static readonly TimeSpan LivePublishInterval = TimeSpan.FromSeconds(10);

    private readonly Queue<ThroughputPoint> _recent = new(maxRecentPoints);
    private readonly HistoryTier _lastHour = CreateTier(HistoryWindow.Hour);
    private readonly HistoryTier _lastDay = CreateTier(HistoryWindow.Day);

    /// <param name="processes">按读写量从高到低排列的各程序速率。</param>
    public void Append(ThroughputPoint sample, double elapsedSeconds, IReadOnlyList<ProcessActivitySummary> processes)
    {
        _lastHour.Add(in sample, elapsedSeconds);
        _lastDay.Add(in sample, elapsedSeconds);
        foreach (var process in processes)
        {
            double bytes = process.TotalBytesPerSec * elapsedSeconds;
            if (bytes <= 0)
            {
                break;
            }

            _lastHour.AddProgram(process.Identity.DisplayName, bytes);
            _lastDay.AddProgram(process.Identity.DisplayName, bytes);
        }

        _lastHour.Complete();
        _lastDay.Complete();

        if (_recent.Count >= maxRecentPoints)
        {
            _recent.Dequeue();
        }

        bool hasTraffic = sample.TotalBytesPerSec > 0 && processes.Count > 0;
        _recent.Enqueue(sample with
        {
            TopProgram = hasTraffic ? processes[0].Identity.DisplayName : null,
            TopProgramShare = hasTraffic ? processes[0].TotalBytesPerSec / sample.TotalBytesPerSec : 0
        });
    }

    public (IReadOnlyList<ThroughputPoint> Recent, IReadOnlyList<ThroughputPoint> LastHour, IReadOnlyList<ThroughputPoint> LastDay) TakeSnapshot() =>
        (_recent.ToArray(), _lastHour.Points, _lastDay.Points);

    public void NotifyDiscontinuity()
    {
        _lastHour.SealOpenBucket();
        _lastDay.SealOpenBucket();
    }

    public void Clear()
    {
        _recent.Clear();
        _lastHour.Clear();
        _lastDay.Clear();
    }

    private static HistoryTier CreateTier(HistoryWindow window) =>
        new(window.SampleInterval, LivePublishInterval, window.Seconds / (int)window.SampleInterval.TotalSeconds);
}
