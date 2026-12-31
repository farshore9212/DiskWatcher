using DiskWatcher.Core.Collections;
using DiskWatcher.Core.Models;

namespace DiskWatcher.Core.Aggregation;

/// <summary>
/// 某一种时间粒度的历史曲线：把逐秒采样按固定时长合并为平均速率，并记下该时段内读写最多的程序。
/// </summary>
/// <param name="bucket">每个采样点覆盖的时长。</param>
/// <param name="publishInterval">尚未满一个时长的最新数据多久更新一次；不短于 <paramref name="bucket"/> 时只输出完整的采样点。</param>
internal sealed class HistoryTier(TimeSpan bucket, TimeSpan publishInterval, int capacity)
{
    private readonly RingBuffer<ThroughputPoint> _completed = new(capacity);
    private readonly Dictionary<string, double> _bytesByProgram = [];
    private DateTimeOffset _bucketStartUtc;
    private DateTimeOffset _publishedUtc;
    private double _measuredSeconds;
    private ThroughputPoint _sum;

    /// <summary>按时间从旧到新排列。内容没有变化时始终是同一个实例，界面可据此跳过重绘。</summary>
    public IReadOnlyList<ThroughputPoint> Points { get; private set; } = [];

    /// <summary>开始累加一个新的采样；随后应对每个活跃程序调用 <see cref="AddProgram"/>，最后调用 <see cref="Complete"/>。</summary>
    public void Add(in ThroughputPoint sample, double elapsedSeconds)
    {
        if (_measuredSeconds == 0)
        {
            _bucketStartUtc = sample.TimestampUtc - TimeSpan.FromSeconds(elapsedSeconds);
        }

        _measuredSeconds += elapsedSeconds;
        _sum = new ThroughputPoint(
            sample.TimestampUtc,
            _sum.ReadBytesPerSec + sample.ReadBytesPerSec * elapsedSeconds,
            _sum.WriteBytesPerSec + sample.WriteBytesPerSec * elapsedSeconds,
            _sum.ReadIops + sample.ReadIops * elapsedSeconds,
            _sum.WriteIops + sample.WriteIops * elapsedSeconds);
    }

    public void AddProgram(string name, double bytes) =>
        _bytesByProgram[name] = _bytesByProgram.GetValueOrDefault(name) + bytes;

    public void Complete()
    {
        var now = _sum.TimestampUtc;
        bool isFull = now - _bucketStartUtc >= bucket;
        if (isFull)
        {
            _completed.Add(CreatePoint());
            _bytesByProgram.Clear();
            _measuredSeconds = 0;
            _sum = default;
        }
        else if (now - _publishedUtc < publishInterval || publishInterval >= bucket)
        {
            return;
        }

        _publishedUtc = now;
        PublishPoints(includeCurrentBucket: !isFull);
    }

    /// <summary>遇到休眠唤醒或时钟回跳断档时封存当前未满槽位，避免跨断档合并统计或让后续采样因时间倒流而冻结发布。</summary>
    public void SealOpenBucket()
    {
        if (_measuredSeconds > 0)
        {
            _completed.Add(CreatePoint());
            _bytesByProgram.Clear();
            _measuredSeconds = 0;
            _sum = default;
            PublishPoints(includeCurrentBucket: false);
        }

        _bucketStartUtc = default;
        _publishedUtc = default;
    }

    public void Clear()
    {
        _completed.Clear();
        _bytesByProgram.Clear();
        _measuredSeconds = 0;
        _sum = default;
        _bucketStartUtc = default;
        _publishedUtc = default;
        Points = [];
    }

    private void PublishPoints(bool includeCurrentBucket)
    {
        var points = new ThroughputPoint[_completed.Count + (includeCurrentBucket ? 1 : 0)];
        for (int i = 0; i < _completed.Count; i++)
        {
            points[i] = _completed[i];
        }

        if (includeCurrentBucket)
        {
            points[^1] = CreatePoint();
        }

        Points = points;
    }

    private ThroughputPoint CreatePoint()
    {
        double totalBytes = _sum.TotalBytesPerSec;
        var top = _bytesByProgram.Count > 0 ? _bytesByProgram.MaxBy(static program => program.Value) : default;
        return new ThroughputPoint(
            _sum.TimestampUtc,
            _sum.ReadBytesPerSec / _measuredSeconds,
            _sum.WriteBytesPerSec / _measuredSeconds,
            _sum.ReadIops / _measuredSeconds,
            _sum.WriteIops / _measuredSeconds)
        {
            TopProgram = top.Key,
            TopProgramShare = totalBytes > 0 ? Math.Min(1, top.Value / totalBytes) : 0
        };
    }
}
