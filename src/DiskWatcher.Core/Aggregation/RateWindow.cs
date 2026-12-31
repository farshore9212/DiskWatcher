using DiskWatcher.Core.Models;

namespace DiskWatcher.Core.Aggregation;

/// <summary>一段时间内累加的读写量。</summary>
internal struct IoTally
{
    public long ReadBytes;
    public long WriteBytes;
    public long ReadOps;
    public long WriteOps;
    public double LatencySumMs;
    public long LatencySamples;

    public readonly bool HasTraffic => ReadBytes > 0 || WriteBytes > 0;

    public void AddTransfer(IoOperation operation, long bytes)
    {
        if (operation == IoOperation.Read)
        {
            ReadBytes += bytes;
            ReadOps++;
        }
        else
        {
            WriteBytes += bytes;
            WriteOps++;
        }
    }

    public void AddLatency(double milliseconds)
    {
        if (milliseconds > 0 && double.IsFinite(milliseconds))
        {
            LatencySumMs += milliseconds;
            LatencySamples++;
        }
    }

    public void Add(in IoTally other)
    {
        ReadBytes += other.ReadBytes;
        WriteBytes += other.WriteBytes;
        ReadOps += other.ReadOps;
        WriteOps += other.WriteOps;
        LatencySumMs += other.LatencySumMs;
        LatencySamples += other.LatencySamples;
    }
}

/// <summary>滑动窗口内的平均速率。</summary>
internal readonly record struct IoRates(
    double ReadBytesPerSec,
    double WriteBytesPerSec,
    double ReadIops,
    double WriteIops,
    double AverageLatencyMs)
{
    public bool IsActive => ReadBytesPerSec > 0 || WriteBytesPerSec > 0 || ReadIops > 0 || WriteIops > 0;
}

/// <summary>
/// 按最近若干个统计周期计算平均速率，平滑 ETW 成批送达事件造成的锯齿。
/// </summary>
internal sealed class RateWindow(int slots)
{
    private const double MinDurationSeconds = 0.1;

    private readonly Queue<(double DurationSeconds, IoTally Tally)> _completed = new(slots);

    /// <summary>当前尚未结算的周期。</summary>
    public IoTally Pending;

    public bool HasTraffic => Pending.HasTraffic || _completed.Any(static slot => slot.Tally.HasTraffic);

    /// <summary>结算当前周期，返回窗口内的平均速率。</summary>
    public IoRates Advance(double elapsedSeconds)
    {
        if (_completed.Count >= slots)
        {
            _completed.Dequeue();
        }

        _completed.Enqueue((elapsedSeconds, Pending));
        Pending = default;

        double duration = 0;
        var total = default(IoTally);
        foreach (var (slotSeconds, tally) in _completed)
        {
            duration += slotSeconds;
            total.Add(in tally);
        }

        duration = Math.Max(MinDurationSeconds, duration);
        return new IoRates(
            total.ReadBytes / duration,
            total.WriteBytes / duration,
            total.ReadOps / duration,
            total.WriteOps / duration,
            total.LatencySamples > 0 ? total.LatencySumMs / total.LatencySamples : 0);
    }

    /// <summary>清空已完成的历史槽位，保留尚未结算的 <see cref="Pending"/> 流量（用于休眠唤醒后避免被睡眠时长稀释）。</summary>
    public void ClearCompleted() => _completed.Clear();

    public void Clear()
    {
        Pending = default;
        _completed.Clear();
    }
}
