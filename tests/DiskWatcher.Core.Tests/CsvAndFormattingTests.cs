using DiskWatcher.Core.Export;
using DiskWatcher.Core.Formatting;
using DiskWatcher.Core.Models;
using Xunit;

namespace DiskWatcher.Core.Tests;

public sealed class CsvAndFormattingTests
{
    [Fact]
    public void CsvExporter_EscapesCommasQuotesAndNewlines_AndWritesUtf8Bom()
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
            CsvExporter.WriteProcessSummariesToFile(tempFile, [summary]);
            byte[] raw = File.ReadAllBytes(tempFile);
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
    [InlineData(0, "-")]
    [InlineData(0.456, "0.46 ms")]
    [InlineData(125.4, "125 ms")]
    public void ByteRateFormatter_FormatsLatency(double ms, string expected)
    {
        Assert.Equal(expected, ByteRateFormatter.FormatLatency(ms));
    }
}
