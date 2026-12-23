using DiskWatcher.Core.Correlation;
using DiskWatcher.Core.Models;
using Xunit;

namespace DiskWatcher.Core.Tests;

public sealed class FileActivityCorrelatorTests
{
    private const ulong FileKey = 0xFFFF_1234;

    [Fact]
    public void Writes_PreferWriterThenCreatorThenReader()
    {
        var correlator = new FileActivityCorrelator();
        Assert.False(correlator.TryGetOwner(FileKey, IoOperation.Write, out _, out _));

        correlator.RecordAccess(FileKey, 300, IoOperation.Read);
        AssertOwner(correlator, IoOperation.Write, 300, FileAccessRole.Reader);

        correlator.RecordAccess(FileKey, 200, FileAccessRole.Creator);
        AssertOwner(correlator, IoOperation.Write, 200, FileAccessRole.Creator);

        correlator.RecordAccess(FileKey, 100, IoOperation.Write);
        correlator.RecordAccess(FileKey, 301, IoOperation.Read); // 杀毒软件随后扫描，不应抢走归因
        AssertOwner(correlator, IoOperation.Write, 100, FileAccessRole.Writer);
    }

    [Fact]
    public void Reads_PreferReader()
    {
        var correlator = new FileActivityCorrelator();
        correlator.RecordAccess(FileKey, 100, IoOperation.Write);
        AssertOwner(correlator, IoOperation.Read, 100, FileAccessRole.Writer);

        correlator.RecordAccess(FileKey, 300, IoOperation.Read);
        AssertOwner(correlator, IoOperation.Read, 300, FileAccessRole.Reader);
    }

    [Fact]
    public void SystemProcessAndUnknownFiles_AreIgnored()
    {
        var correlator = new FileActivityCorrelator();
        correlator.RecordAccess(FileKey, 4, IoOperation.Write);
        correlator.RecordAccess(0, 100, IoOperation.Write);

        Assert.False(correlator.TryGetOwner(FileKey, IoOperation.Write, out _, out _));
        Assert.False(correlator.TryGetOwner(0, IoOperation.Write, out _, out _));
    }

    [Fact]
    public void Forget_RemovesOwnersAndDiskNumber()
    {
        var correlator = new FileActivityCorrelator();
        correlator.RecordAccess(FileKey, 100, IoOperation.Write);
        correlator.RecordDiskNumber(FileKey, 0);
        Assert.True(correlator.TryGetDiskNumber(FileKey, out int disk));
        Assert.Equal(0, disk);

        correlator.Forget(FileKey);

        Assert.False(correlator.TryGetOwner(FileKey, IoOperation.Write, out _, out _));
        Assert.False(correlator.TryGetDiskNumber(FileKey, out disk));
        Assert.Equal(-1, disk);
    }

    private static void AssertOwner(FileActivityCorrelator correlator, IoOperation operation, int expectedPid, FileAccessRole expectedRole)
    {
        Assert.True(correlator.TryGetOwner(FileKey, operation, out int pid, out var role));
        Assert.Equal((expectedPid, expectedRole), (pid, role));
    }
}
