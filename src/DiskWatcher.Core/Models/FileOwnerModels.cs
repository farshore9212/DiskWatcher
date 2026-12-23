namespace DiskWatcher.Core.Models;

/// <summary>
/// 某个进程与文件的已知关系，用于为 System (PID 4) 的延迟落盘 / 预读 I/O 寻找关联进程。
/// </summary>
public enum FileAccessRole
{
    /// <summary>只知道有关联，不清楚具体访问方式。</summary>
    Unknown = 0,

    Reader = 1,
    Creator = 2,
    Writer = 3
}

/// <summary>
/// System I/O 的关联进程线索。写入时优先采信真正写过该文件的进程，避免把只读扫描的杀毒 / 索引程序误标为写入方。
/// </summary>
public readonly record struct FileOwnerHint(ProcessIdentity Owner, FileAccessRole Role)
{
    /// <summary>在两条线索中选出对当前 I/O 方向更可信的一条；同等可信时取 <paramref name="first"/>。</summary>
    public static FileOwnerHint? Choose(IoOperation operation, FileOwnerHint? first, FileOwnerHint? second)
    {
        if (first is not { } a) return second;
        if (second is not { } b) return first;
        return Rank(b.Role, operation) > Rank(a.Role, operation) ? b : a;
    }

    /// <summary>值越大表示该关系对给定 I/O 方向的解释力越强。</summary>
    public static int Rank(FileAccessRole role, IoOperation operation) => operation == IoOperation.Write
        ? role switch
        {
            FileAccessRole.Writer => 3,
            FileAccessRole.Creator => 2,
            FileAccessRole.Unknown => 1,
            _ => 0
        }
        : role switch
        {
            FileAccessRole.Reader => 3,
            FileAccessRole.Writer => 2,
            FileAccessRole.Creator => 1,
            _ => 0
        };

    /// <summary>生成界面文案；写入时若只见过该进程读取文件，会明确标注，避免被理解为写入方。</summary>
    public string Format(IoOperation operation) =>
        operation == IoOperation.Write && Role == FileAccessRole.Reader
            ? $"{Owner.DisplayName} (PID {Owner.ProcessId}，仅见读取)"
            : $"{Owner.DisplayName} (PID {Owner.ProcessId})";
}
