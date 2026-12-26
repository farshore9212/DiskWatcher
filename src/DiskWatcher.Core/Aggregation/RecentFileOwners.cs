using DiskWatcher.Core.Collections;
using DiskWatcher.Core.Models;

namespace DiskWatcher.Core.Aggregation;

/// <summary>
/// 按路径记住最近读写过各文件的非 System 进程，为 System (PID 4) 的缓存刷写提供关联线索。
/// 写入方与读取方分开保存，避免只读扫描覆盖真正的写入方。
/// </summary>
internal sealed class RecentFileOwners
{
    private const int MaxPaths = 4096;
    private static readonly TimeSpan HintWindow = TimeSpan.FromMinutes(10);

    private readonly record struct Access(ProcessIdentity Process, DateTimeOffset SeenUtc);

    private sealed class PathOwners
    {
        public Access? Writer;
        public Access? Reader;
    }

    private readonly GenerationalCache<string, PathOwners> _paths = new(MaxPaths, StringComparer.OrdinalIgnoreCase);

    public void Record(string filePath, ProcessIdentity process, IoOperation operation, DateTimeOffset timestampUtc)
    {
        if (!_paths.TryGetValue(filePath, out var owners))
        {
            owners = new PathOwners();
            _paths.Set(filePath, owners);
        }

        var access = new Access(process, timestampUtc);
        if (operation == IoOperation.Write)
        {
            owners.Writer = access;
        }
        else
        {
            owners.Reader = access;
        }
    }

    public FileOwnerHint? Find(string filePath, IoOperation operation, DateTimeOffset timestampUtc)
    {
        return _paths.TryGetValue(filePath, out var owners)
            ? FileOwnerHint.Choose(
                operation,
                ToHint(owners.Writer, FileAccessRole.Writer),
                ToHint(owners.Reader, FileAccessRole.Reader))
            : null;

        FileOwnerHint? ToHint(Access? access, FileAccessRole role) =>
            access is { } found && timestampUtc - found.SeenUtc <= HintWindow ? new FileOwnerHint(found.Process, role) : null;
    }

    public void Clear() => _paths.Clear();
}
