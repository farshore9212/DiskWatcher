using DiskWatcher.Core.Aggregation;
using DiskWatcher.Core.Models;
using Xunit;

namespace DiskWatcher.Core.Tests;

public sealed class ActivityLogBufferTests
{
    [Fact]
    public void Add_EvictsOldestWhenCapacityExceeded_AndReturnsNewestFirst()
    {
        var buffer = new ActivityLogBuffer(capacity: 3);
        var baseTime = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);

        for (int i = 1; i <= 5; i++)
        {
            buffer.Add(new ActivityLogEntry(
                baseTime.AddSeconds(i),
                ProcessCategory.Application,
                $"App{i}.exe",
                $"App{i}.exe",
                1000 + i,
                null,
                i % 2 == 0 ? IoOperation.Write : IoOperation.Read,
                IoEventSource.PhysicalDisk,
                i * 1024,
                0.5,
                "D:",
                $@"D:\file{i}.dat"));
        }

        Assert.Equal(3, buffer.Count);

        var latest = buffer.QueryLatest(maxCount: 10);
        Assert.Equal(3, latest.Count);
        Assert.Equal("App5.exe", latest[0].DisplayName);
        Assert.Equal("App4.exe", latest[1].DisplayName);
        Assert.Equal("App3.exe", latest[2].DisplayName);

        var chrono = buffer.GetAllChronological();
        Assert.Equal("App3.exe", chrono[0].DisplayName);
        Assert.Equal("App5.exe", chrono[2].DisplayName);
    }

    [Fact]
    public void QueryLatest_AppliesCategoryOperationAndSearchFilters()
    {
        var buffer = new ActivityLogBuffer(capacity: 20);
        var now = DateTimeOffset.UtcNow;

        buffer.Add(new ActivityLogEntry(now, ProcessCategory.WindowsService, "Windows Search (WSearch)", "SearchIndexer.exe", 900, "WSearch", IoOperation.Read, IoEventSource.PhysicalDisk, 4096, 0.2, "D:", @"D:\Docs\notes.md"));
        buffer.Add(new ActivityLogEntry(now.AddMilliseconds(10), ProcessCategory.Application, "chrome.exe", "chrome.exe", 2000, null, IoOperation.Write, IoEventSource.LogicalFile, 8192, 0.4, "D:", @"D:\Downloads\video.mp4"));
        buffer.Add(new ActivityLogEntry(now.AddMilliseconds(20), ProcessCategory.WindowsService, "Windows Update (wuauserv)", "svchost.exe", 1200, "wuauserv", IoOperation.Write, IoEventSource.PhysicalDisk, 65536, 1.1, "D:", @"D:\Updates\kb.msu"));

        var serviceWrites = buffer.QueryLatest(
            searchText: "wuauserv",
            categoryFilter: ProcessCategory.WindowsService,
            operationFilter: IoOperation.Write);

        Assert.Single(serviceWrites);
        Assert.Equal("wuauserv", serviceWrites[0].ServiceName);
    }
}
