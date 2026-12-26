using System.Globalization;
using System.Text;
using DiskWatcher.Core.Models;

namespace DiskWatcher.Core.Export;

/// <summary>
/// RFC 4180 标准 CSV 导出器（写入 UTF-8 BOM，确保中文在 Windows Excel 中直接打开不乱码）。
/// </summary>
public static class CsvExporter
{
    private static readonly Encoding Utf8WithBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);

    /// <summary>默认文件名，例如 DiskWatcher_Processes_20260131_093000.csv。</summary>
    public static string CreateFileName(string content, DateTime localTime) =>
        string.Create(CultureInfo.InvariantCulture, $"DiskWatcher_{content}_{localTime:yyyyMMdd_HHmmss}.csv");

    public static string ExportProcessSummaries(IEnumerable<ProcessActivitySummary> summaries)
    {
        ArgumentNullException.ThrowIfNull(summaries);

        var csv = new StringBuilder();
        AppendRow(csv, "类型", "显示名称", "进程名", "PID", "服务名", "读取速率(B/s)", "写入速率(B/s)", "总速率(B/s)", "读取IOPS", "写入IOPS",
            "累计读取(B)", "累计写入(B)", "平均延迟(ms)", "主要读写文件", "关联进程线索", "可执行文件路径", "命令行", "最后活跃时间(本地)");

        foreach (var item in summaries)
        {
            var id = item.Identity;
            AppendRow(
                csv,
                id.CategoryLabel,
                id.DisplayName,
                id.ProcessName,
                Format(id.ProcessId),
                id.ServiceName,
                Format(item.ReadBytesPerSec),
                Format(item.WriteBytesPerSec),
                Format(item.TotalBytesPerSec),
                Format(item.ReadIops),
                Format(item.WriteIops),
                Format(item.CumulativeReadBytes),
                Format(item.CumulativeWriteBytes),
                Format(item.AverageLatencyMs),
                item.PrimaryFilePath,
                item.PrimaryFileOwnerHint,
                id.ExecutablePath,
                id.CommandLine,
                Format(item.LastActiveUtc));
        }

        return csv.ToString();
    }

    public static string ExportActivityLogs(IEnumerable<ActivityLogEntry> logs)
    {
        ArgumentNullException.ThrowIfNull(logs);

        var csv = new StringBuilder();
        AppendRow(csv, "时间(本地)", "类型", "显示名称", "进程名", "PID", "服务名", "操作", "I/O来源", "字节数(B)", "耗时(ms)", "盘符/硬盘", "文件路径", "关联进程线索");

        foreach (var log in logs)
        {
            AppendRow(
                csv,
                Format(log.TimestampUtc),
                log.Category.ToLabel(),
                log.DisplayName,
                log.ProcessName,
                Format(log.ProcessId),
                log.ServiceName,
                log.Operation == IoOperation.Read ? "读取" : "写入",
                log.Source == IoEventSource.LogicalFile ? "逻辑文件/缓存" : "物理磁盘",
                Format(log.Bytes),
                Format(log.ElapsedTimeMs),
                log.DriveOrDisk,
                log.FilePath,
                log.AttributedOwnerHint);
        }

        return csv.ToString();
    }

    public static Task WriteProcessSummariesToFileAsync(string filePath, IReadOnlyList<ProcessActivitySummary> summaries) =>
        File.WriteAllTextAsync(filePath, ExportProcessSummaries(summaries), Utf8WithBom);

    public static Task WriteActivityLogsToFileAsync(string filePath, IReadOnlyList<ActivityLogEntry> logs) =>
        File.WriteAllTextAsync(filePath, ExportActivityLogs(logs), Utf8WithBom);

    private static string Format(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Format(double value) => value.ToString("F2", CultureInfo.InvariantCulture);

    private static string Format(DateTimeOffset value) => value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);

    private static void AppendRow(StringBuilder csv, params ReadOnlySpan<string?> fields)
    {
        for (int i = 0; i < fields.Length; i++)
        {
            if (i > 0)
            {
                csv.Append(',');
            }

            csv.Append(Escape(fields[i]));
        }

        csv.AppendLine();
    }

    private static string Escape(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value.AsSpan().IndexOfAny(",\"\r\n") >= 0
            ? $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\""
            : value;
    }
}
