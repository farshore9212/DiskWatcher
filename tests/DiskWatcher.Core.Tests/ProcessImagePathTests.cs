using DiskWatcher.Core.Processes;
using Xunit;

namespace DiskWatcher.Core.Tests;

public sealed class ProcessImagePathTests
{
    [Theory]
    [InlineData("git.exe", @"""C:\Program Files\Git\git.exe"" status", @"C:\Program Files\Git\git.exe")]
    [InlineData("git.exe", @"C:\Program Files\Git\git.exe status", @"C:\Program Files\Git\git.exe")]
    [InlineData("git.exe", @"C:\Git\git.exe", @"C:\Git\git.exe")]
    [InlineData("smss.exe", @"\??\C:\Windows\System32\smss.exe -x", @"C:\Windows\System32\smss.exe")]
    [InlineData(@"C:\Windows\notepad.exe", null, @"C:\Windows\notepad.exe")]
    [InlineData("GIT.EXE", @"""C:\Git\git.exe""", @"C:\Git\git.exe")]
    // 目录名恰好与文件名相同时，要取完整的可执行文件路径
    [InlineData("tool.exe", @"C:\tool.exe\tool.exe /x", @"C:\tool.exe\tool.exe")]
    // 以下情况无法可靠推断：相对路径、只有文件名、与映像名不一致、引号不闭合
    [InlineData("git.exe", "git.exe status", null)]
    [InlineData("git.exe", @".\bin\git.exe status", null)]
    [InlineData("evil.exe", @"""C:\Windows\System32\svchost.exe"" -k netsvcs", null)]
    [InlineData("cmd.exe", @"cmd.exe /c C:\scripts\run.bat", null)]
    [InlineData("git.exe", @"""C:\Git\git.exe", null)]
    [InlineData("git.exe", null, null)]
    [InlineData(null, @"C:\Git\git.exe", null)]
    [InlineData("", "", null)]
    public void Infer_ReturnsPathOnlyWhenReliable(string? imageName, string? commandLine, string? expected) =>
        Assert.Equal(expected, ProcessImagePath.Infer(imageName, commandLine));
}
