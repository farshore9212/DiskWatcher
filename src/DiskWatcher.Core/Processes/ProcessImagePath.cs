namespace DiskWatcher.Core.Processes;

/// <summary>
/// 从 ETW 进程启动事件推断映像完整路径。内核事件通常只给出短文件名，完整路径要从命令行首个参数中取，
/// 并且必须与映像文件名一致才采信（命令行可由父进程任意指定）。
/// </summary>
public static class ProcessImagePath
{
    public static string? Infer(string? imageName, string? commandLine)
    {
        string image = StripNtPrefix(imageName?.Trim() ?? string.Empty);
        if (IsRootedDosPath(image))
        {
            return image;
        }

        string fileName = FileNameOf(image);
        if (fileName.Length == 0 || string.IsNullOrWhiteSpace(commandLine))
        {
            return null;
        }

        string? candidate = ExtractExecutable(commandLine.Trim(), fileName);
        if (candidate is null)
        {
            return null;
        }

        candidate = StripNtPrefix(candidate);
        return IsRootedDosPath(candidate) &&
               string.Equals(FileNameOf(candidate), fileName, StringComparison.OrdinalIgnoreCase)
            ? candidate
            : null;
    }

    /// <summary>取路径最后一段；不依赖 <see cref="Path"/>，保证在非 Windows 平台上行为一致。</summary>
    public static string FileNameOf(string path)
    {
        int separator = path.LastIndexOfAny(['\\', '/']);
        return separator >= 0 ? path[(separator + 1)..] : path;
    }

    private static string? ExtractExecutable(string commandLine, string fileName)
    {
        if (commandLine[0] == '"')
        {
            int closing = commandLine.IndexOf('"', 1);
            return closing > 1 ? commandLine[1..closing] : null;
        }

        // 未加引号的路径可能包含空格，因此以“文件名后紧跟空白或结尾”定位可执行文件的结束位置
        int searchFrom = 0;
        while (searchFrom < commandLine.Length)
        {
            int index = commandLine.IndexOf(fileName, searchFrom, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                return null;
            }

            int end = index + fileName.Length;
            bool startsSegment = index > 0 && commandLine[index - 1] is '\\' or '/';
            if (startsSegment && (end == commandLine.Length || char.IsWhiteSpace(commandLine[end])))
            {
                return commandLine[..end];
            }

            searchFrom = end;
        }

        return null;
    }

    private static string StripNtPrefix(string path) =>
        path.StartsWith(@"\??\", StringComparison.Ordinal) || path.StartsWith(@"\\?\", StringComparison.Ordinal)
            ? path[4..]
            : path;

    private static bool IsRootedDosPath(string path) =>
        path.Length > 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/';
}
