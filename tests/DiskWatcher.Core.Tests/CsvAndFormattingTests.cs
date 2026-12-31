using System.Globalization;
using DiskWatcher.Core.Export;
using DiskWatcher.Core.Formatting;
using DiskWatcher.Core.Models;
using Xunit;

namespace DiskWatcher.Core.Tests;

public sealed class CsvAndFormattingTests
{
    [Fact]
    public async Task CsvExporter_EscapesCommasQuotesAndNewlines_AndWritesUtf8Bom()
    {
        var summary = new ProcessActivitySummary
        {
            Key = new ProcessKey(400, "MySvc"),
            Identity = new ProcessIdentity
            {
                ProcessId = 400,
                ProcessName = "svchost.exe",
                Category = ProcessCategory.WindowsService,
                ServiceName = "MySvc",
                ServiceDisplayName = "测试服务, \"高负载\"",
                ExecutablePath = @"C:\Windows\System32\svchost.exe",
                CommandLine = "svchost.exe -k \"netsvcs\""
            },
            ReadBytesPerSec = 1024.5,
            WriteBytesPerSec = 2048.25,
            ReadIops = 4,
            WriteIops = 8,
            CumulativeReadBytes = 10_000,
            CumulativeWriteBytes = 20_000,
            AverageLatencyMs = 1.25,
            PrimaryFilePath = @"D:\Data\report,2026.csv",
            LastActiveUtc = new DateTimeOffset(2026, 12, 21, 8, 30, 0, TimeSpan.Zero)
        };

        string csv = CsvExporter.ExportProcessSummaries([summary]);
        Assert.Contains("\"测试服务, \"\"高负载\"\" (MySvc)\"", csv);
        Assert.Contains("\"D:\\Data\\report,2026.csv\"", csv);

        string tempFile = Path.Combine(Path.GetTempPath(), $"diskwatcher_test_{Guid.NewGuid():N}.csv");
        try
        {
            await CsvExporter.WriteProcessSummariesToFileAsync(tempFile, [summary]);
            byte[] raw = await File.ReadAllBytesAsync(tempFile);
            Assert.True(raw.Length >= 3);
            Assert.Equal(0xEF, raw[0]);
            Assert.Equal(0xBB, raw[1]);
            Assert.Equal(0xBF, raw[2]);
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }

    [Theory]
    [InlineData(0, "0 B/s")]
    [InlineData(512, "512 B/s")]
    [InlineData(1024, "1.00 KB/s")]
    [InlineData(1536, "1.50 KB/s")]
    [InlineData(1048576, "1.00 MB/s")]
    [InlineData(1610612736, "1.50 GB/s")]
    public void ByteRateFormatter_FormatsSpeedUnitsAccurately(double bps, string expected)
    {
        Assert.Equal(expected, ByteRateFormatter.FormatBytesPerSec(bps));
    }

    [Theory]
    [InlineData(0, "0")]
    [InlineData(2.5, "2.5")]
    [InlineData(480.4, "480")]
    [InlineData(2979, "2,979")]
    [InlineData(1234567.8, "1,234,568")]
    public void ByteRateFormatter_SeparatesThousandsInIops(double iops, string expected)
    {
        Assert.Equal(expected, ByteRateFormatter.FormatIops(iops));
    }

    [Theory]
    [InlineData(0, "-")]
    [InlineData(0.456, "0.46 ms")]
    [InlineData(125.4, "125 ms")]
    public void ByteRateFormatter_FormatsLatency(double ms, string expected)
    {
        Assert.Equal(expected, ByteRateFormatter.FormatLatency(ms));
    }

    [Fact]
    public async Task ActivityLogs_AreExportedOneRowPerEntry()
    {
        var timestamp = new DateTimeOffset(2026, 1, 2, 3, 4, 5, 678, TimeSpan.Zero);
        ActivityLogEntry[] logs =
        [
            new(timestamp, ProcessCategory.WindowsService, "更新服务 (wuauserv)", "svchost.exe", 900, "wuauserv", IoOperation.Read,
                IoEventSource.PhysicalDisk, 4096, 1.234, "C:", @"C:\a,b.txt", null),
            new(timestamp, ProcessCategory.SystemKernel, "System", "System", 4, null, IoOperation.Write,
                IoEventSource.LogicalFile, 8192, 0, "D:", "D:\\换行\n.txt", "写入方：app.exe")
        ];

        string path = Path.Combine(Path.GetTempPath(), $"diskwatcher_test_{Guid.NewGuid():N}.csv");
        try
        {
            await CsvExporter.WriteActivityLogsToFileAsync(path, logs);
            string csv = await File.ReadAllTextAsync(path);
            string local = timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);

            Assert.StartsWith("时间(本地),类型,显示名称", csv, StringComparison.Ordinal);
            Assert.Contains($"{local},服务,更新服务 (wuauserv),svchost.exe,900,wuauserv,读取,物理磁盘,4096,1.23,C:,\"C:\\a,b.txt\",", csv);
            Assert.Contains($"{local},系统,System,System,4,,写入,逻辑文件/缓存,8192,0.00,D:,\"D:\\换行\n.txt\",写入方：app.exe", csv);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ExportFileName_SortsChronologically() =>
        Assert.Equal("DiskWatcher_Processes_20260131_093005.csv", CsvExporter.CreateFileName("Processes", new DateTime(2026, 1, 31, 9, 30, 5)));

    [Fact]
    public void CsvExporter_NeutralizesExcelFormulaInjection_WhileKeepingPlainNumbers()
    {
        var summary = new ProcessActivitySummary
        {
            Key = new ProcessKey(-1, null),
            Identity = new ProcessIdentity
            {
                ProcessId = -1,
                ProcessName = "=cmd|' /C calc'!A0",
                Category = ProcessCategory.Application,
                ExecutablePath = "  =SUM(1+1)",
                CommandLine = "+1+1"
            },
            PrimaryFilePath = "\n=HYPERLINK(\"http://evil\")",
            PrimaryFileOwnerHint = "\t=HYPERLINK(\"http://example\")",
            LastActiveUtc = new DateTimeOffset(2026, 12, 21, 8, 30, 0, TimeSpan.Zero)
        };

        string csv = CsvExporter.ExportProcessSummaries([summary]);
        Assert.Contains("'=cmd|' /C calc'!A0", csv);
        Assert.Contains("'  =SUM(1+1)", csv);
        Assert.Contains("'+1+1", csv);
        Assert.Contains("\"'\n=HYPERLINK(\"\"http://evil\"\")\"", csv);
        Assert.Contains("\"'\t=HYPERLINK(\"\"http://example\"\")\"", csv);
        // 负 PID -1 是合法数字，不应被加单引号破坏
        Assert.Contains(",-1,", csv);
    }
}
