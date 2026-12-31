using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// 强制主程序所有 P/Invoke 仅从 System32 加载系统 DLL，防止以管理员权限运行时遭受 DLL 搜索顺序劫持。
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace DiskWatcher.App.Infrastructure;

/// <summary>
/// 进程启动最早期移除当前工作目录（CWD）出原生 DLL 搜索路径，
/// 防止第三方依赖（如 TraceEvent 或原生库）以管理员权限加载被植入到当前目录的恶意 DLL。
/// </summary>
internal static class AssemblySecurity
{
    [ModuleInitializer]
    internal static void HardenDllSearchPath()
    {
        if (OperatingSystem.IsWindows())
        {
            _ = SetDllDirectory(string.Empty);
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "SetDllDirectoryW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetDllDirectory(string pathName);
}
