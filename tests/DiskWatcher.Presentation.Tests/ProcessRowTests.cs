using DiskWatcher.Core.Models;
using DiskWatcher.Presentation.ViewModels;
using Xunit;

namespace DiskWatcher.Presentation.Tests;

public sealed class ProcessRowTests
{
    private static readonly ProcessIdentity App = new()
    {
        ProcessId = 100,
        ProcessName = "app.exe",
        ProcessStartTimeTicks = 1,
        Category = ProcessCategory.Application
    };

    private static ProcessActivitySummary Summarize(ProcessIdentity identity, params string[] files) => new()
    {
        Key = identity.Key,
        Identity = identity,
        ReadBytesPerSec = 10,
        WriteBytesPerSec = 20,
        CumulativeReadBytes = 100,
        CumulativeWriteBytes = 200,
        PrimaryFilePath = files.FirstOrDefault() ?? string.Empty,
        ActiveFiles = files.Select((path, i) => new FileActivityEntry(path, i, i, 1, 1, DateTimeOffset.UnixEpoch)).ToArray()
    };

    [Fact]
    public void LateIdentityDetails_RefreshEverythingDerivedFromThem()
    {
        var row = new ProcessRowViewModel(Summarize(App));
        Assert.False(row.HasExecutablePath);
        Assert.Empty(row.HostSubtitle);

        var changed = new HashSet<string?>();
        row.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        row.Apply(Summarize(App with { ExecutablePath = @"C:\app.exe", CommandLine = "app.exe -x", FileDescription = "示例程序" }));

        Assert.Equal("示例程序", row.HostSubtitle);
        Assert.Equal("app.exe -x", row.CommandLine);
        Assert.True(row.HasExecutablePath);
        Assert.Superset(
            new HashSet<string?> { nameof(row.HasExecutablePath), nameof(row.HostSubtitle), nameof(row.ExecutablePath), nameof(row.CommandLine) },
            changed);
    }

    [Fact]
    public void UnknownProcessName_IsNotReplacedByAnotherProcessId()
    {
        Assert.Equal("app.exe", new ProcessRowViewModel(Summarize(App)).ProcessNameLabel);
        Assert.Equal("名称未知", new ProcessRowViewModel(Summarize(App with { ProcessName = "PID 100" })).ProcessNameLabel);
    }

    [Fact]
    public void UnchangedValues_RaiseNoNotifications()
    {
        var summary = Summarize(App, @"C:\a.txt");
        var row = new ProcessRowViewModel(summary);
        int notifications = 0;
        row.PropertyChanged += (_, _) => notifications++;

        row.Apply(summary with { Identity = App with { } });

        Assert.Equal(0, notifications); // 每秒刷新上百行，没有变化的行不应触发界面更新
    }

    [Fact]
    public void ServiceRows_DescribeTheirHost()
    {
        var service = App with { ProcessName = "svchost.exe", Category = ProcessCategory.WindowsService, ServiceName = "wuauserv", ServiceDisplayName = "Windows Update" };
        var dedicated = new ProcessRowViewModel(Summarize(service));
        Assert.Equal("svchost.exe", dedicated.HostSubtitle);
        Assert.Equal("Windows Update (wuauserv)", dedicated.DisplayName);
        Assert.Equal("服务", dedicated.CategoryLabel);
        Assert.True(dedicated.CanControlService);
        Assert.True(dedicated.CanTerminateProcess);

        var shared = new ProcessRowViewModel(Summarize(service with { SharedHostServices = "BFE, mpssvc" }));
        Assert.Equal("svchost.exe（多服务共享）", shared.HostSubtitle);
        Assert.False(shared.CanTerminateProcess);
    }

    [Fact]
    public void SystemRow_ShowsWhoTheWritesProbablyBelongTo()
    {
        var system = new ProcessIdentity { ProcessId = 4, ProcessName = "System", Category = ProcessCategory.SystemKernel, FileDescription = "内核" };
        var row = new ProcessRowViewModel(Summarize(system));
        Assert.Equal("内核", row.HostSubtitle);

        row.Apply(Summarize(system) with { PrimaryFileOwnerHint = "写入方：app.exe" });
        Assert.Equal("关联：写入方：app.exe", row.HostSubtitle);
        Assert.False(row.CanTerminateProcess);
    }

    [Theory]
    [InlineData(@"C:\data.bin", true)]
    [InlineData("<原始扇区 / 文件系统元数据>", false)]
    [InlineData(@"\Device\HarddiskVolume3\data.bin", false)]
    [InlineData(@"\??\C:\data.bin", false)]
    [InlineData(@"\\?\Volume{11111111-2222-3333-4444-555555555555}\data.bin", false)]
    [InlineData("", false)]
    public void OnlyRealPaths_CanBeOpened(string path, bool expected) =>
        Assert.Equal(expected, new ProcessRowViewModel(Summarize(App) with { PrimaryFilePath = path }).HasPrimaryFilePath);

    [Fact]
    public void ApplyIdleTick_ZerosInstantRatesWhileKeepingTotals()
    {
        var row = new ProcessRowViewModel(Summarize(App) with { ReadBytesPerSec = 500, WriteBytesPerSec = 800, ReadIops = 4, WriteIops = 6 });

        row.ApplyIdleTick();

        Assert.Equal(0, row.ReadBytesPerSec);
        Assert.Equal(0, row.WriteBytesPerSec);
        Assert.Equal(0, row.TotalBytesPerSec);
        Assert.Equal(0, row.TotalIops);
        Assert.False(row.IsActiveInCurrentWindow);
        Assert.Equal(100, row.CumulativeReadBytes);
        Assert.Equal(200, row.CumulativeWriteBytes);
    }

    [Fact]
    public void FileRows_AreReusedWhileTheFileIsStillActive()
    {
        var row = new ProcessRowViewModel(Summarize(App, "a", "b", "c"));
        row.SyncActiveFilesInPlace();
        var original = row.ActiveFiles.ToDictionary(file => file.FilePath);

        row.Apply(Summarize(App, "d", "c", "a"));
        row.SyncActiveFilesInPlace();

        Assert.Equal(["d", "c", "a"], row.ActiveFiles.Select(file => file.FilePath));
        Assert.Same(original["c"], row.ActiveFiles[1]);
        Assert.Same(original["a"], row.ActiveFiles[2]);
        Assert.Equal(2, row.ActiveFiles[2].ReadBytes); // 数值已更新

        // “b”已离开列表，再次出现时视为新的一行
        row.Apply(Summarize(App, "b"));
        row.SyncActiveFilesInPlace();
        Assert.NotSame(original["b"], Assert.Single(row.ActiveFiles));
    }
}
