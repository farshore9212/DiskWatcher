using DiskWatcher.Core.Collections;
using DiskWatcher.Core.Models;

namespace DiskWatcher.Core.Correlation;

/// <summary>
/// 按内核 FileKey 记录文件的写入 / 创建 / 读取进程以及所在物理盘，供 System (PID 4) I/O 归因、逻辑模式补全盘号与去除重复计数使用。
/// 每个 ETW 会话独占一个实例，且只在该会话的泵线程上访问，因此无需任何锁。
/// </summary>
public sealed class FileActivityCorrelator
{
    public const int DefaultCapacity = 32_768;

    private readonly record struct Owners(int WriterPid, int CreatorPid, int ReaderPid);

    private readonly record struct DirectAccess(bool Read, bool Written);

    private readonly GenerationalCache<ulong, Owners> _owners;
    private readonly GenerationalCache<ulong, int> _diskNumbers;
    private readonly GenerationalCache<ulong, DirectAccess> _directAccesses;

    public FileActivityCorrelator(int capacity = DefaultCapacity)
    {
        _owners = new GenerationalCache<ulong, Owners>(capacity);
        _diskNumbers = new GenerationalCache<ulong, int>(capacity);
        _directAccesses = new GenerationalCache<ulong, DirectAccess>(capacity);
    }

    /// <summary>记录一次文件访问；System 自身（PID ≤ 4）不能作为关联线索，会被忽略。</summary>
    public void RecordAccess(ulong fileKey, int processId, FileAccessRole role)
    {
        if (fileKey == 0 || processId <= 4)
        {
            return;
        }

        _owners.TryGetValue(fileKey, out var owners);
        var updated = role switch
        {
            FileAccessRole.Writer => owners with { WriterPid = processId },
            FileAccessRole.Creator => owners with { CreatorPid = processId },
            FileAccessRole.Reader => owners with { ReaderPid = processId },
            _ => owners
        };

        if (updated != owners)
        {
            _owners.Set(fileKey, updated);
        }
    }

    public void RecordAccess(ulong fileKey, int processId, IoOperation operation) =>
        RecordAccess(fileKey, processId, operation == IoOperation.Write ? FileAccessRole.Writer : FileAccessRole.Reader);

    /// <summary>查找对给定 I/O 方向最有解释力的关联进程。</summary>
    public bool TryGetOwner(ulong fileKey, IoOperation operation, out int processId, out FileAccessRole role)
    {
        processId = -1;
        role = FileAccessRole.Unknown;

        if (fileKey == 0 || !_owners.TryGetValue(fileKey, out var owners))
        {
            return false;
        }

        int bestRank = -1;
        Consider(owners.WriterPid, FileAccessRole.Writer, operation, ref bestRank, ref processId, ref role);
        Consider(owners.CreatorPid, FileAccessRole.Creator, operation, ref bestRank, ref processId, ref role);
        Consider(owners.ReaderPid, FileAccessRole.Reader, operation, ref bestRank, ref processId, ref role);
        return bestRank >= 0;
    }

    public void RecordDiskNumber(ulong fileKey, int diskNumber)
    {
        if (fileKey == 0 || diskNumber < 0 ||
            (_diskNumbers.TryGetValue(fileKey, out int known) && known == diskNumber))
        {
            return;
        }

        _diskNumbers.Set(fileKey, diskNumber);
    }

    public bool TryGetDiskNumber(ulong fileKey, out int diskNumber)
    {
        if (fileKey != 0 && _diskNumbers.TryGetValue(fileKey, out diskNumber))
        {
            return true;
        }

        diskNumber = -1;
        return false;
    }

    /// <summary>
    /// 判断逻辑模式下的一次文件 I/O 是否与已统计的 I/O 重复：程序读写缓存时已记过一次，缓存管理器随后刷盘或填充缓存又会产生 paging I/O。
    /// 内存映射文件只有 paging I/O，因此仅当同一文件出现过同方向的直接读写时才视为重复。
    /// </summary>
    public bool IsDuplicateFileIo(ulong fileKey, IoOperation operation, bool isPagingIo)
    {
        if (fileKey == 0)
        {
            return false;
        }

        _directAccesses.TryGetValue(fileKey, out var access);
        if (isPagingIo)
        {
            return operation == IoOperation.Write ? access.Written : access.Read;
        }

        var updated = operation == IoOperation.Write ? access with { Written = true } : access with { Read = true };
        if (updated != access)
        {
            _directAccesses.Set(fileKey, updated);
        }

        return false;
    }

    /// <summary>文件对象销毁后 FileKey 会被内核复用，必须立即忘记旧关联。</summary>
    public void Forget(ulong fileKey)
    {
        _owners.Remove(fileKey);
        _diskNumbers.Remove(fileKey);
        _directAccesses.Remove(fileKey);
    }

    private static void Consider(
        int candidatePid,
        FileAccessRole candidateRole,
        IoOperation operation,
        ref int bestRank,
        ref int processId,
        ref FileAccessRole role)
    {
        int rank = FileOwnerHint.Rank(candidateRole, operation);
        if (candidatePid > 4 && rank > bestRank)
        {
            bestRank = rank;
            processId = candidatePid;
            role = candidateRole;
        }
    }
}
