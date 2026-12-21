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
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return false;
        }

        IntPtr pidl = IntPtr.Zero;
        try
        {
            int hr = SHParseDisplayName(fullPath, IntPtr.Zero, out pidl, 0, out _);
            if (hr != 0 || pidl == IntPtr.Zero)
            {
                return false;
            }

            hr = SHOpenFolderAndSelectItems(pidl, 0, IntPtr.Zero, 0);
            return hr == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (pidl != IntPtr.Zero)
            {
                ILFree(pidl);
            }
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
