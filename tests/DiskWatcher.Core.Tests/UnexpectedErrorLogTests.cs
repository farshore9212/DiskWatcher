using DiskWatcher.Core.Diagnostics;
using Xunit;

namespace DiskWatcher.Core.Tests;

public sealed class UnexpectedErrorLogTests
{
    private readonly DiagnosticsLogBuffer _diagnostics = new();
    private readonly List<string> _persisted = [];

    private UnexpectedErrorLog CreateLog() => new(_diagnostics, "1.2.3", _persisted.Add);

    [Fact]
    public void Record_KeepsVersionSummaryAndExceptionDetails()
    {
        CreateLog().Record("App", "后台任务异常", new InvalidOperationException("出错了", new IOException("内层原因")));

        string message = Assert.Single(_persisted);
        Assert.StartsWith("DiskWatcher 1.2.3 后台任务异常：", message, StringComparison.Ordinal);
        Assert.Contains("出错了", message);
        Assert.Contains("内层原因", message);
        Assert.Equal(DiagnosticSeverity.Error, Assert.Single(_diagnostics.GetLatest()).Severity);
    }

    [Fact]
    public void RepeatedError_IsPersistedOnce_ButAlwaysLogged()
    {
        var log = CreateLog();
        for (int i = 0; i < 3; i++)
        {
            log.Record("UI", "界面异常", new InvalidOperationException("相同"));
        }

        log.Record("UI", "界面异常", new InvalidOperationException("不同"));

        Assert.Equal(2, _persisted.Count);
        Assert.Equal(4, _diagnostics.Count);
    }

    [Fact]
    public void OversizedMessage_IsTruncated()
    {
        CreateLog().Record("App", "后台任务异常", new InvalidOperationException(new string('x', 50_000)));

        Assert.Equal(UnexpectedErrorLog.MaxPersistedLength, Assert.Single(_persisted).Length);
    }

    [Fact]
    public void FailureToPersist_IsLoggedInsteadOfThrown()
    {
        var log = new UnexpectedErrorLog(_diagnostics, "1.2.3", static _ => throw new IOException("日志已满"));

        log.Record("App", "后台任务异常", new InvalidOperationException("出错了"));

        Assert.Contains(_diagnostics.GetLatest(), static entry => entry.Message.Contains("日志已满", StringComparison.Ordinal));
    }
}
