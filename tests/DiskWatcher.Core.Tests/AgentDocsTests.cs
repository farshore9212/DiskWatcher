using Xunit;

namespace DiskWatcher.Core.Tests;

public sealed class AgentDocsTests
{
    private const int MaxBytes = 12_000;

    /// <summary>
    /// AGENTS.md 在每次会话开始时整份载入各个 Agent 的上下文：越长越浪费，过长还会被截断（Antigravity 只读前 24,000 字节）。
    /// 只有一类任务用到的内容请移到 docs/。
    /// </summary>
    [Fact]
    public void AgentsFile_StaysWithinItsSizeLimit()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "DiskWatcher.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        long bytes = new FileInfo(Path.Combine(directory.FullName, "AGENTS.md")).Length;
        Assert.True(bytes <= MaxBytes, $"AGENTS.md 有 {bytes} 字节，超过上限 {MaxBytes} 字节。");
    }
}
