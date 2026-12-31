using System.Buffers;

namespace DiskWatcher.Core.Formatting;

/// <summary>
/// 把完整路径拆成“文件名 + 所在目录”两段展示：列宽不足时从末尾截断，最有辨识度的文件名始终可见；
/// 同时提供全项目统一的本地文件可定位路径校验（拒绝 \\.\ 管道、UNC 共享、内核路径与 ADS 流）。
/// </summary>
public static class PathDisplay
{
    private static readonly SearchValues<char> InvalidNavigationChars = SearchValues.Create("<>\"|*?");

    public static string GetName(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return string.Empty;
        }

        int separator = FindSeparator(path);
        return separator < 0 ? path : path[(separator + 1)..];
    }

    public static string GetDirectory(string? path)
    {
        int separator = string.IsNullOrEmpty(path) ? -1 : FindSeparator(path);
        return separator < 0 ? string.Empty : path![..separator];
    }

    /// <summary>
    /// 仅允许标准本地盘符绝对路径（如 <c>C:\Dir\file.txt</c>），严格拒绝：
    /// <c>\\.\</c> 命名管道/设备路径（防提权管道模拟 LPE）、UNC 网络路径（防提权 NTLM 凭据泄露与界面卡死）、
    /// 内核路径（<c>\Device\</c>、<c>\??\</c>）、占位说明、控制字符及 NTFS 备用数据流冒号。
    /// </summary>
    public static bool IsNavigableFileSystemPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        ReadOnlySpan<char> trimmed = path.AsSpan().Trim();
        if (trimmed.Length < 3 ||
            !char.IsAsciiLetter(trimmed[0]) ||
            trimmed[1] != ':' ||
            trimmed[2] is not ('\\' or '/'))
        {
            return false;
        }

        if (trimmed.IndexOfAny(InvalidNavigationChars) >= 0)
        {
            return false;
        }

        // 禁止控制字符（含 \0、\r、\n、\t）以及盘符之后出现冒号（NTFS ADS 流）
        for (int i = 2; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (c < 0x20 || c == ':')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>以分隔符结尾的路径（例如卷根目录）以及 &lt;占位说明&gt; 不拆分，整体作为名称显示。</summary>
    private static int FindSeparator(string path)
    {
        int separator = path.LastIndexOf('\\');
        return separator == path.Length - 1 || path[0] == '<' ? -1 : separator;
    }
}
