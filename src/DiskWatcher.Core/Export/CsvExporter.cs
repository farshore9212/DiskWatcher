using System.Globalization;
using System.Text;
using DiskWatcher.Core.Models;

namespace DiskWatcher.Core.Export;

/// <summary>
/// RFC 4180 标准 CSV 导出器（默认写入 UTF-8 BOM，确保中文在 Windows Excel 中直接打开不乱码）。
/// </summary>
public static class CsvExporter
{
    public static readonly Encoding Utf8WithBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);

    public static string ExportProcessSummaries(IEnumerable<ProcessActivitySummary> summaries)
    {
        ArgumentNullException.ThrowIfNull(summaries);

        var sb = new StringBuilder();
        sb.AppendLine("类型,显示名称,进程名,PID,服务名,读取速率(B/s),写入速率(B/s),总速率(B/s),读取IOPS,写入IOPS,累计读取(B),累计写入(B),平均延迟(ms),主要读写文件,关联进程线索,可执行文件路径,命令行,最后活跃时间(本地)");

        foreach (var item in summaries)
        {
            var id = item.Identity;
            sb.Append(Escape(id.CategoryLabel)).Append(',');
            sb.Append(Escape(id.DisplayName)).Append(',');
            sb.Append(Escape(id.ProcessName)).Append(',');
            sb.Append(id.ProcessId.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(Escape(id.ServiceName ?? string.Empty)).Append(',');
            sb.Append(item.ReadBytesPerSec.ToString("F2", CultureInfo.InvariantCulture)).Append(',');
            sb.Append(item.WriteBytesPerSec.ToString("F2", CultureInfo.InvariantCulture)).Append(',');
            sb.Append(item.TotalBytesPerSec.ToString("F2", CultureInfo.InvariantCulture)).Append(',');
            sb.Append(item.ReadIops.ToString("F2", CultureInfo.InvariantCulture)).Append(',');
            sb.Append(item.WriteIops.ToString("F2", CultureInfo.InvariantCulture)).Append(',');
            sb.Append(item.CumulativeReadBytes.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(item.CumulativeWriteBytes.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(item.AverageLatencyMs.ToString("F2", CultureInfo.InvariantCulture)).Append(',');
            sb.Append(Escape(item.PrimaryFilePath)).Append(',');
            sb.Append(Escape(item.PrimaryFileOwnerHint ?? string.Empty)).Append(',');
            sb.Append(Escape(id.ExecutablePath ?? string.Empty)).Append(',');
            sb.Append(Escape(id.CommandLine ?? string.Empty)).Append(',');
            sb.AppendLine(Escape(item.LastActiveUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)));
        }

        return sb.ToString();
    }

    public static string ExportActivityLogs(IEnumerable<ActivityLogEntry> logs)
    {
        ArgumentNullException.ThrowIfNull(logs);

        var sb = new StringBuilder();
        sb.AppendLine("时间(本地),类型,显示名称,进程名,PID,服务名,操作,I/O来源,字节数(B),耗时(ms),盘符/硬盘,文件路径,关联进程线索");

        foreach (var log in logs)
        {
            string categoryLabel = log.Category switch
            {
                ProcessCategory.WindowsService => "服务",
                ProcessCategory.SystemKernel => "系统",
                _ => "应用"
            };

            string opLabel = log.Operation == IoOperation.Read ? "读取" : "写入";
            string sourceLabel = log.Source == IoEventSource.LogicalFile ? "逻辑文件/缓存" : "物理磁盘";

            sb.Append(Escape(log.TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture))).Append(',');
            sb.Append(Escape(categoryLabel)).Append(',');
            sb.Append(Escape(log.DisplayName)).Append(',');
            sb.Append(Escape(log.ProcessName)).Append(',');
            sb.Append(log.ProcessId.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(Escape(log.ServiceName ?? string.Empty)).Append(',');
            sb.Append(Escape(opLabel)).Append(',');
            sb.Append(Escape(sourceLabel)).Append(',');
            sb.Append(log.Bytes.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(log.ElapsedTimeMs.ToString("F2", CultureInfo.InvariantCulture)).Append(',');
            sb.Append(Escape(log.DriveOrDisk)).Append(',');
            sb.Append(Escape(log.FilePath)).Append(',');
            sb.AppendLine(Escape(log.AttributedOwnerHint ?? string.Empty));
        }

        return sb.ToString();
    }

    public static void WriteProcessSummariesToFile(string filePath, IEnumerable<ProcessActivitySummary> summaries)
    {
        File.WriteAllText(filePath, ExportProcessSummaries(summaries), Utf8WithBom);
    }

    public static Task WriteProcessSummariesToFileAsync(
        string filePath,
        IReadOnlyList<ProcessActivitySummary> summaries,
        CancellationToken cancellationToken = default)
    {
        string content = ExportProcessSummaries(summaries);
        return File.WriteAllTextAsync(filePath, content, Utf8WithBom, cancellationToken);
    }

    public static void WriteActivityLogsToFile(string filePath, IEnumerable<ActivityLogEntry> logs)
    {
        File.WriteAllText(filePath, ExportActivityLogs(logs), Utf8WithBom);
    }

    public static Task WriteActivityLogsToFileAsync(
        string filePath,
        IReadOnlyList<ActivityLogEntry> logs,
        CancellationToken cancellationToken = default)
    {
        string content = ExportActivityLogs(logs);
        return File.WriteAllTextAsync(filePath, content, Utf8WithBom, cancellationToken);
    }

    internal static string Escape(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        bool needsQuotes = value.IndexOfAny([',', '"', '\r', '\n']) >= 0;
        if (!needsQuotes)
        {
            return value;
        }

        return $"\"{value.Replace("\"", "\"\"")}\"";
    }
}
