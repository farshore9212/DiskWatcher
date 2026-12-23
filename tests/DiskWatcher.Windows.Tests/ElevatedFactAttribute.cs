using Xunit;

// ETW 会话名全系统唯一，测试必须依次执行
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace DiskWatcher.Windows.Tests;

/// <summary>访问真实 Windows 内核接口的集成测试；不在 Windows 上或没有管理员权限时自动跳过。</summary>
public sealed class ElevatedFactAttribute : FactAttribute
{
    public ElevatedFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "仅在 Windows 上运行";
        }
        else if (!Environment.IsPrivilegedProcess)
        {
            Skip = "需要以管理员身份运行";
        }
    }
}

/// <summary>会真实停启系统服务的测试，只在一次性的 GitHub Actions 虚拟机上运行，绝不影响开发者的电脑。</summary>
public sealed class DisposableMachineFactAttribute : FactAttribute
{
    public DisposableMachineFactAttribute()
    {
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
        {
            Skip = "仅在 GitHub Actions 的 Windows 虚拟机上运行";
        }
    }
}
