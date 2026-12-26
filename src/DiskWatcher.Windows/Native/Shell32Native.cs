using System.Runtime.InteropServices;

namespace DiskWatcher.Windows.Native;

/// <summary>
/// 封装 Shell32 SHOpenFolderAndSelectItems，避免 explorer.exe /select 在路径包含逗号时的解析缺陷，
/// 并支持复用已有资源管理器窗口精准高亮目标文件。
/// </summary>
internal static class Shell32Native
{
    public static bool TryOpenFolderAndSelectFile(string fullPath)
    {
        if (SHParseDisplayName(fullPath, IntPtr.Zero, out var item, 0, out _) != 0 || item == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            return SHOpenFolderAndSelectItems(item, 0, IntPtr.Zero, 0) == 0;
        }
        finally
        {
            ILFree(item);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(
        string pszName,
        IntPtr pbc,
        out IntPtr ppidl,
        uint sfgaoIn,
        out uint psfgaoOut);

    [DllImport("shell32.dll")]
    private static extern int SHOpenFolderAndSelectItems(
        IntPtr pidlFolder,
        uint cidl,
        IntPtr apidl,
        uint dwFlags);

    [DllImport("shell32.dll")]
    private static extern void ILFree(IntPtr pidl);
}
