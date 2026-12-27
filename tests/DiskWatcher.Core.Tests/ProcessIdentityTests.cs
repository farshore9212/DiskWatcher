using DiskWatcher.Core.Models;
using Xunit;

namespace DiskWatcher.Core.Tests;

public sealed class ProcessIdentityTests
{
    private static ProcessIdentity Identity(string name) => new()
    {
        ProcessId = 123,
        ProcessName = name,
        Category = ProcessCategory.Application
    };

    [Fact]
    public void KnownName_IsFollowedByProcessId()
    {
        var identity = Identity("app.exe");

        Assert.True(identity.HasKnownName);
        Assert.Equal("app.exe (PID 123)", identity.DisplayNameWithId());
        Assert.Equal("app.exe (PID 123，仅见读取)", identity.DisplayNameWithId("仅见读取"));
    }

    [Theory]
    [InlineData("PID 123")]
    [InlineData("")]
    public void UnknownName_ShowsProcessIdOnlyOnce(string name)
    {
        var identity = Identity(name);

        Assert.False(identity.HasKnownName);
        Assert.Equal("PID 123", identity.DisplayNameWithId());
        Assert.Equal("PID 123", identity.ProcessNameWithId());
        Assert.Equal("PID 123 (仅见读取)", new FileOwnerHint(identity, FileAccessRole.Reader).Format(IoOperation.Write));
    }

    [Fact]
    public void ServiceWithUnknownHost_StillShowsProcessId()
    {
        var identity = Identity("PID 123") with { Category = ProcessCategory.WindowsService, ServiceName = "Spooler" };

        Assert.Equal("Spooler (PID 123)", identity.DisplayNameWithId());
        Assert.Equal("PID 123", identity.ProcessNameWithId());
    }
}
