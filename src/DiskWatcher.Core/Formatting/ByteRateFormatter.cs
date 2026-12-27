using System.Globalization;

namespace DiskWatcher.Core.Formatting;

/// <summary>
/// 人类可读的字节速率、存储容量与延迟格式化工具。
/// </summary>
public static class ByteRateFormatter
{
    private static readonly string[] SizeUnits = ["B", "KB", "MB", "GB", "TB", "PB"];

    public static string FormatBytesPerSec(double bytesPerSec)
    {
        if (double.IsNaN(bytesPerSec) || double.IsInfinity(bytesPerSec) || bytesPerSec <= 0)
        {
            return "0 B/s";
        }

        return $"{FormatBytesCore(bytesPerSec)}/s";
    }

    /// <summary>坐标轴刻度用的简短写法，省去无意义的小数，例如 "25 MB/s"、"2.5 MB/s"。</summary>
    public static string FormatAxisRate(double bytesPerSec)
    {
        double value = Math.Max(0, bytesPerSec);
        int unitIndex = 0;
        while (value >= 1024.0 && unitIndex < SizeUnits.Length - 1)
        {
            value /= 1024.0;
            unitIndex++;
        }

        return $"{value:0.#} {SizeUnits[unitIndex]}/s";
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0)
        {
            return "0 B";
        }

        return FormatBytesCore(bytes);
    }

    public static string FormatIops(double iops)
    {
        if (double.IsNaN(iops) || double.IsInfinity(iops) || iops <= 0)
        {
            return "0";
        }

        // 与“累计”次数一样带千位分隔
        return iops >= 100 ? iops.ToString("N0", CultureInfo.InvariantCulture) : $"{iops:0.0}";
    }

    public static string FormatLatency(double latencyMs)
    {
        if (double.IsNaN(latencyMs) || double.IsInfinity(latencyMs) || latencyMs <= 0)
        {
            return "-";
        }

        return latencyMs >= 100 ? $"{latencyMs:0} ms" : $"{latencyMs:0.00} ms";
    }

    private static string FormatBytesCore(double value)
    {
        int unitIndex = 0;
        while (value >= 1024.0 && unitIndex < SizeUnits.Length - 1)
        {
            value /= 1024.0;
            unitIndex++;
        }

        return unitIndex == 0
            ? $"{value:0} {SizeUnits[unitIndex]}"
            : value >= 100
                ? $"{value:0.0} {SizeUnits[unitIndex]}"
                : $"{value:0.00} {SizeUnits[unitIndex]}";
    }
}
