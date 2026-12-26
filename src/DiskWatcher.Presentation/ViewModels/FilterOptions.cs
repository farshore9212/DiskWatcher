using DiskWatcher.Core.Models;

namespace DiskWatcher.Presentation.ViewModels;

public enum CategoryFilterOption
{
    All = 0,
    Application = 1,
    WindowsService = 2,
    SystemKernel = 3
}

public enum LogOperationFilterOption
{
    All = 0,
    ReadOnly = 1,
    WriteOnly = 2
}

internal static class FilterOptionExtensions
{
    /// <returns>对应的进程分类；“全部”返回 null。</returns>
    public static ProcessCategory? ToCategory(this CategoryFilterOption option) => option switch
    {
        CategoryFilterOption.Application => ProcessCategory.Application,
        CategoryFilterOption.WindowsService => ProcessCategory.WindowsService,
        CategoryFilterOption.SystemKernel => ProcessCategory.SystemKernel,
        _ => null
    };

    /// <returns>对应的读写方向；“全部”返回 null。</returns>
    public static IoOperation? ToOperation(this LogOperationFilterOption option) => option switch
    {
        LogOperationFilterOption.ReadOnly => IoOperation.Read,
        LogOperationFilterOption.WriteOnly => IoOperation.Write,
        _ => null
    };
}
