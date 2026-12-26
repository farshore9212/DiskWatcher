namespace DiskWatcher.Core.Charting;

/// <summary>曲线可回看的时间范围，以及该范围内相邻采样的间隔。</summary>
public sealed record HistoryWindow(int Seconds, TimeSpan SampleInterval, string Label)
{
    public static HistoryWindow Minute { get; } = new(60, TimeSpan.FromSeconds(1), "1 分钟");
    public static HistoryWindow FiveMinutes { get; } = new(300, TimeSpan.FromSeconds(1), "5 分钟");
    public static HistoryWindow Hour { get; } = new(3600, TimeSpan.FromSeconds(10), "1 小时");
    public static HistoryWindow Day { get; } = new(86400, TimeSpan.FromMinutes(4), "24 小时");

    public static IReadOnlyList<HistoryWindow> All { get; } = [Minute, FiveMinutes, Hour, Day];

    /// <summary>相邻采样间隔超过该值即视为断档（监控曾暂停或界面停顿）。</summary>
    public TimeSpan MaxContinuousGap => SampleInterval < TimeSpan.FromSeconds(10) ? TimeSpan.FromSeconds(3) : SampleInterval * 2.5;

    /// <summary>不认识的时长（例如来自其他版本的偏好）按最短的范围处理。</summary>
    public static HistoryWindow FromSeconds(int seconds) => All.FirstOrDefault(window => window.Seconds == seconds) ?? Minute;
}
