namespace DiskWatcher.Core.Formatting;

/// <summary>
/// 把完整路径拆成“文件名 + 所在目录”两段展示：列宽不足时从末尾截断，最有辨识度的文件名始终可见。
/// </summary>
public static class PathDisplay
{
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

    /// <summary>以分隔符结尾的路径（例如卷根目录）以及 &lt;占位说明&gt; 不拆分，整体作为名称显示。</summary>
    private static int FindSeparator(string path)
    {
        int separator = path.LastIndexOf('\\');
        return separator == path.Length - 1 || path[0] == '<' ? -1 : separator;
    }
}
