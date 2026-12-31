using System.Runtime.InteropServices;
using DiskWatcher.Core.Diagnostics;
using DiskWatcher.Core.Models;
using DiskWatcher.Windows.Native;

namespace DiskWatcher.Windows.Disks;

/// <summary>枚举本机的固定、可移动与内存盘卷，包括仅挂载到目录或没有盘符的分区。</summary>
internal sealed class VolumeEnumerator(IDiagnosticsSink? diagnostics)
{
    private const string VolumePathPrefix = @"\\?\";
    private const int MaxExtentsPerVolume = 1024;

    public List<VolumeInfo> Enumerate(HashSet<int> sleepingDisks, IReadOnlySet<int> probedDisks)
    {
        var volumes = EnumerateByVolumeName(sleepingDisks, probedDisks);
        return volumes.Count > 0 ? volumes : EnumerateByDriveLetter(sleepingDisks, probedDisks);
    }

    private List<VolumeInfo> EnumerateByVolumeName(HashSet<int> sleepingDisks, IReadOnlySet<int> probedDisks)
    {
        var volumes = new List<VolumeInfo>();
        var name = new char[260];
        using var search = Kernel32Native.FindFirstVolumeW(name, (uint)name.Length);
        if (search.IsInvalid)
        {
            diagnostics?.Log(DiagnosticSeverity.Warning, "Topology", $"FindFirstVolumeW 失败 (Win32={Marshal.GetLastWin32Error()})，回退到盘符枚举。");
            return volumes;
        }

        do
        {
            // 形如 \\?\Volume{GUID}\：根路径类 API 需要尾部反斜杠，打开设备与查询 NT 路径时则必须去掉
            string root = NativeString.ReadTerminated(name);
            string devicePath = root.TrimEnd('\\');
            string dosName = devicePath.StartsWith(VolumePathPrefix, StringComparison.Ordinal) ? devicePath[VolumePathPrefix.Length..] : devicePath;
            if (TryDescribe(root, devicePath, dosName, root, QueryMountPaths(root), sleepingDisks, probedDisks) is { } volume)
            {
                volumes.Add(volume);
            }
        }
        while (Kernel32Native.FindNextVolumeW(search, name, (uint)name.Length));

        return volumes;
    }

    private static List<VolumeInfo> EnumerateByDriveLetter(HashSet<int> sleepingDisks, IReadOnlySet<int> probedDisks)
    {
        var volumes = new List<VolumeInfo>();
        var buffer = new char[512];
        uint length = Kernel32Native.GetLogicalDriveStringsW((uint)buffer.Length, buffer);
        foreach (string root in NativeString.ReadList(buffer.AsSpan(0, (int)Math.Min(length, (uint)buffer.Length))))
        {
            string driveLetter = root.TrimEnd('\\');
            if (TryDescribe(root, $@"\\.\{driveLetter}", driveLetter, string.Empty, [root], sleepingDisks, probedDisks) is { } volume)
            {
                volumes.Add(volume);
            }
        }

        return volumes;
    }

    private static bool IsSupported(string root) =>
        Kernel32Native.GetDriveTypeW(root) is Kernel32Native.DRIVE_FIXED or Kernel32Native.DRIVE_REMOVABLE or Kernel32Native.DRIVE_RAMDISK;

    /// <returns>既没有挂载位置、也不占用任何硬盘区段时返回 null，例如没有插卡的读卡器。</returns>
    private static VolumeInfo? TryDescribe(
        string root,
        string devicePath,
        string dosName,
        string volumeGuidPath,
        string[] mountPaths,
        HashSet<int> sleepingDisks,
        IReadOnlySet<int> probedDisks)
    {
        // 先用零权限查询区段，再判断是否落在休眠盘上，绝不在检查休眠前调用可能触发文件系统挂载的 GetDriveTypeW
        var extents = QueryExtents(devicePath);
        if (extents.Count == 0 && mountPaths.Length == 0)
        {
            return null;
        }

        bool isSleeping = IsOnSleepingDisk(extents, sleepingDisks, probedDisks);
        if (!isSleeping && mountPaths.Length > 0 && !IsSupported(root))
        {
            return null;
        }

        // 未挂载卷（如恢复/EFI 分区）或所在物理盘正处于休眠状态时，绝不调用 GetVolumeInformationW / GetDiskFreeSpaceExW，避免惊醒停转机械盘
        bool safeToQueryFileSystem = mountPaths.Length > 0 && !isSleeping;
        var (label, fileSystem) = safeToQueryFileSystem ? QueryLabels(root) : (string.Empty, string.Empty);

        long extentBytes = extents.Sum(static extent => extent.ExtentLength);
        long totalBytes = extentBytes;
        long freeBytes = 0;
        bool spaceKnown = safeToQueryFileSystem && TryQuerySpace(mountPaths[0], out totalBytes, out freeBytes);
        if (!spaceKnown)
        {
            totalBytes = extentBytes;
            freeBytes = 0;
        }

        return new VolumeInfo
        {
            DriveLetter = mountPaths.FirstOrDefault(static path => path.Length is 2 or 3 && path[1] == ':')?.TrimEnd('\\') ?? string.Empty,
            MountPaths = mountPaths,
            VolumeLabel = label,
            FileSystem = fileSystem,
            NtDevicePath = QueryNtDevicePath(dosName),
            VolumeGuidPath = volumeGuidPath,
            TotalSizeBytes = totalBytes,
            FreeSpaceBytes = freeBytes,
            IsSpaceKnown = spaceKnown,
            Extents = extents
        };
    }

    private static bool IsOnSleepingDisk(List<DiskExtent> extents, HashSet<int> sleepingDisks, IReadOnlySet<int> probedDisks)
    {
        for (int i = 0; i < extents.Count; i++)
        {
            int diskNumber = extents[i].DiskNumber;
            if (sleepingDisks.Contains(diskNumber))
            {
                return true;
            }

            if (!probedDisks.Contains(diskNumber) && PhysicalDiskProbe.IsDiskSleeping(diskNumber))
            {
                sleepingDisks.Add(diskNumber);
                return true;
            }
        }

        return false;
    }

    private static string[] QueryMountPaths(string root)
    {
        var buffer = new char[512];
        if (!Kernel32Native.GetVolumePathNamesForVolumeNameW(root, buffer, (uint)buffer.Length, out uint length))
        {
            if (Marshal.GetLastWin32Error() != Kernel32Native.ERROR_MORE_DATA || length is 0 or > 65536)
            {
                return [];
            }

            buffer = new char[length];
            if (!Kernel32Native.GetVolumePathNamesForVolumeNameW(root, buffer, length, out length))
            {
                return [];
            }
        }

        return NativeString.ReadList(buffer.AsSpan(0, (int)Math.Min(length, (uint)buffer.Length)));
    }

    /// <summary>由盘符或 Volume{GUID} 查询内核设备路径，例如 \Device\HarddiskVolume3；它可能对应多个路径，第一个是当前生效的。</summary>
    private static string QueryNtDevicePath(string dosName)
    {
        var buffer = new char[512];
        return Kernel32Native.QueryDosDeviceW(dosName, buffer, (uint)buffer.Length) > 0
            ? NativeString.ReadTerminated(buffer)
            : string.Empty;
    }

    private static (string Label, string FileSystem) QueryLabels(string root)
    {
        var label = new char[261];
        var fileSystem = new char[64];
        return Kernel32Native.GetVolumeInformationW(root, label, (uint)label.Length, out _, out _, out _, fileSystem, (uint)fileSystem.Length)
            ? (NativeString.ReadTerminated(label), NativeString.ReadTerminated(fileSystem))
            : (string.Empty, string.Empty);
    }

    private static bool TryQuerySpace(string root, out long totalBytes, out long freeBytes)
    {
        if (Kernel32Native.GetDiskFreeSpaceExW(root, out _, out ulong total, out ulong free))
        {
            totalBytes = (long)Math.Min(total, long.MaxValue);
            freeBytes = (long)Math.Min(free, long.MaxValue);
            return true;
        }

        totalBytes = 0;
        freeBytes = 0;
        return false;
    }

    /// <summary>查询卷占用的物理区段（VOLUME_DISK_EXTENTS：4 字节数量，对齐到 8 字节后是 DISK_EXTENT 数组）。</summary>
    private static List<DiskExtent> QueryExtents(string devicePath)
    {
        const int headerSize = 8;
        int extentSize = Marshal.SizeOf<Kernel32Native.DISK_EXTENT>();
        using var device = StorageDevice.OpenForQuery(devicePath);
        if (device is null)
        {
            return [];
        }

        // 绝大多数卷只有一个区段；跨区卷与存储空间可能很多，放不下时直接改用上限重试
        foreach (int capacity in (ReadOnlySpan<int>)[16, MaxExtentsPerVolume])
        {
            var buffer = new byte[headerSize + capacity * extentSize];
            if (StorageDevice.TryQuery(device, Kernel32Native.IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS, [], buffer, out int length))
            {
                return ReadExtents(buffer.AsSpan(0, length));
            }

            int error = Marshal.GetLastWin32Error();
            if (error is not (Kernel32Native.ERROR_MORE_DATA or Kernel32Native.ERROR_INSUFFICIENT_BUFFER))
            {
                break;
            }
        }

        return [];

        List<DiskExtent> ReadExtents(ReadOnlySpan<byte> data)
        {
            var extents = new List<DiskExtent>();
            uint count = data.Length >= headerSize ? MemoryMarshal.Read<uint>(data) : 0;
            for (int i = 0; i < count && headerSize + (i + 1) * extentSize <= data.Length; i++)
            {
                var extent = MemoryMarshal.Read<Kernel32Native.DISK_EXTENT>(data[(headerSize + i * extentSize)..]);
                extents.Add(new DiskExtent((int)extent.DiskNumber, extent.StartingOffset, extent.ExtentLength));
            }

            return extents;
        }
    }
}
