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

        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        WriteProcessSummaries(writer, summaries);
        return writer.ToString();
    }

    public static string ExportActivityLogs(IEnumerable<ActivityLogEntry> logs)
    {
        ArgumentNullException.ThrowIfNull(logs);

        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        WriteActivityLogs(writer, logs);
        return writer.ToString();
    }

    public static Task WriteProcessSummariesToFileAsync(string filePath, IReadOnlyList<ProcessActivitySummary> summaries)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(summaries);

        // 在后台线程直接流式写入用户所选路径（绝不落盘至 %TEMP%），兼顾大列表界面流畅与提权安全
        return Task.Run(() =>
        {
            using var writer = new StreamWriter(filePath, append: false, Utf8WithBom);
            WriteProcessSummaries(writer, summaries);
            writer.Flush();
        });
    }

    public static Task WriteActivityLogsToFileAsync(string filePath, IReadOnlyList<ActivityLogEntry> logs)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(logs);

        return Task.Run(() =>
        {
            using var writer = new StreamWriter(filePath, append: false, Utf8WithBom);
            WriteActivityLogs(writer, logs);
            writer.Flush();
        });
    }

    private static void WriteProcessSummaries(TextWriter writer, IEnumerable<ProcessActivitySummary> summaries)
    {
        WriteRow(writer, "类型", "显示名称", "进程名", "PID", "服务名", "读取速率(B/s)", "写入速率(B/s)", "总速率(B/s)", "读取IOPS", "写入IOPS",
            "累计读取(B)", "累计写入(B)", "平均延迟(ms)", "主要读写文件", "关联进程线索", "可执行文件路径", "命令行", "最后活跃时间(本地)");

        foreach (var item in summaries)
        {
            var id = item.Identity;
            WriteRow(
                writer,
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
    }

    private static void WriteActivityLogs(TextWriter writer, IEnumerable<ActivityLogEntry> logs)
    {
        WriteRow(writer, "时间(本地)", "类型", "显示名称", "进程名", "PID", "服务名", "操作", "I/O来源", "字节数(B)", "耗时(ms)", "盘符/硬盘", "文件路径", "关联进程线索");

        foreach (var log in logs)
        {
            WriteRow(
                writer,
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
    }

    private static string Format(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Format(double value) => value.ToString("F2", CultureInfo.InvariantCulture);

    private static string Format(DateTimeOffset value) => value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);

    private static void WriteRow(TextWriter writer, params ReadOnlySpan<string?> fields)
    {
        for (int i = 0; i < fields.Length; i++)
        {
            if (i > 0)
            {
                writer.Write(',');
            }

            writer.Write(Escape(fields[i]));
        }

        writer.WriteLine();
    }

    private static string Escape(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        string safe = NeedsFormulaNeutralization(value) ? "'" + value : value;
        return safe.AsSpan().IndexOfAny(",\"\r\n") >= 0
            ? $"\"{safe.Replace("\"", "\"\"", StringComparison.Ordinal)}\""
            : safe;
    }

    private static bool NeedsFormulaNeutralization(string value)
    {
        char first = value[0];
        if (first is '=' or '@' or '\t' or '\r' or '\n')
        {
            return true;
        }

        ReadOnlySpan<char> trimmed = value.AsSpan().TrimStart();
        if (trimmed.IsEmpty)
        {
            return false;
        }

        char leading = trimmed[0];
        if (leading is '=' or '@')
        {
            return true;
        }

        if (leading is '+' or '-')
        {
            // 无前导空白的纯数字（如负 PID -1）不视为公式；含前导空白或 -cmd|... / +1+1 等均加前导单引号中和
            return trimmed.Length != value.Length || !(double.TryParse(
                value,
                NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture,
                out double number) && double.IsFinite(number));
        }

        return false;
    }
}
