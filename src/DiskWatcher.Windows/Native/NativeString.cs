namespace DiskWatcher.Windows.Native;

/// <summary>读取 Win32 API 写入缓冲区的字符串。</summary>
internal static class NativeString
{
    /// <summary>取缓冲区中第一个空字符之前的内容。</summary>
    public static string ReadTerminated(ReadOnlySpan<char> buffer)
    {
        int end = buffer.IndexOf('\0');
        return new string(end >= 0 ? buffer[..end] : buffer);
    }

    /// <summary>拆分以空字符分隔的字符串列表（REG_MULTI_SZ 格式）。</summary>
    public static string[] ReadList(ReadOnlySpan<char> buffer) =>
        new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries);
}
