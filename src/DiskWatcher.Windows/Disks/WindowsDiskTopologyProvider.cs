using System.Runtime.InteropServices;
using System.Text;
using DiskWatcher.Core.Diagnostics;
using DiskWatcher.Core.Interfaces;
using DiskWatcher.Core.Models;
using DiskWatcher.Windows.Native;
using Microsoft.Win32.SafeHandles;

namespace DiskWatcher.Windows.Disks;

/// <summary>
/// 通过纯 Win32 Storage/Volume IOCTL + FindFirstVolumeW 枚举本机全部物理硬盘与逻辑卷（含盘符、NTFS 目录挂载点与无盘符分区）。
/// 默认优先使用 access=0 打开设备句柄查询属性，尽量避免惊醒处于休眠状态的机械硬盘。
/// </summary>
public sealed class WindowsDiskTopologyProvider : IDiskTopologyProvider
{
    private const int DefaultPhysicalDriveProbeCount = 32;
    private readonly IDiagnosticsSink? _diagnostics;

    public WindowsDiskTopologyProvider(IDiagnosticsSink? diagnostics = null)
    {
        _diagnostics = diagnostics;
    }

    public IReadOnlyList<DiskInfo> GetDisks()
    {
        var volumes = EnumerateAllVolumes();
        if (volumes.Count == 0)
        {
            volumes = EnumerateLogicalDriveVolumesFallback();
        }

        var volumesByDisk = new Dictionary<int, List<VolumeInfo>>();
        var discoveredDiskNumbers = new SortedSet<int>();

        foreach (var vol in volumes)
        {
            foreach (var extent in vol.Extents)
            {
                discoveredDiskNumbers.Add(extent.DiskNumber);
                if (!volumesByDisk.TryGetValue(extent.DiskNumber, out var list))
                {
                    list = [];
                    volumesByDisk[extent.DiskNumber] = list;
                }

                if (!list.Any(existing =>
                        string.Equals(existing.NtDevicePath, vol.NtDevicePath, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(existing.PrimaryMountPrefix, vol.PrimaryMountPrefix, StringComparison.OrdinalIgnoreCase)))
                {
                    list.Add(vol);
                }
            }
        }

        // 同时探测 PhysicalDrive0..31，确保无卷/原始分区的物理硬盘也能被发现并监控
        for (int diskNum = 0; diskNum < DefaultPhysicalDriveProbeCount; diskNum++)
        {
            discoveredDiskNumbers.Add(diskNum);
        }

        var disks = new List<DiskInfo>();
        foreach (int diskNum in discoveredDiskNumbers)
        {
            var probe = ProbePhysicalDisk(diskNum);
            volumesByDisk.TryGetValue(diskNum, out var diskVolumes);

            if (probe is null && (diskVolumes is null || diskVolumes.Count == 0))
            {
                continue;
            }

            var orderedVolumes = (diskVolumes ?? [])
                .OrderBy(v => string.IsNullOrEmpty(v.PrimaryMountPrefix) ? 1 : 0)
                .ThenBy(v => v.PrimaryMountPrefix, StringComparer.OrdinalIgnoreCase)
                .ThenBy(v => v.NtDevicePath, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            disks.Add(new DiskInfo
            {
                DiskNumber = diskNum,
                Model = probe?.Model ?? string.Empty,
                SerialNumber = probe?.SerialNumber ?? string.Empty,
                BusType = probe?.BusType ?? "Unknown",
                SizeBytes = probe?.SizeBytes ?? orderedVolumes.Sum(v => v.TotalSizeBytes),
                Volumes = orderedVolumes
            });
        }

        _diagnostics?.Log(DiagnosticSeverity.Info, "Topology", $"拓扑枚举完成：{disks.Count} 块物理硬盘，{volumes.Count} 个卷。");
        return disks;
    }

    private List<VolumeInfo> EnumerateAllVolumes()
    {
        var results = new List<VolumeInfo>();
        var volNameBuf = new char[260];

        using var findHandle = Kernel32Native.FindFirstVolumeW(volNameBuf, (uint)volNameBuf.Length);
        if (findHandle.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            _diagnostics?.Log(DiagnosticSeverity.Warning, "Topology", $"FindFirstVolumeW 失败 (Win32={err})，回退到盘符枚举。");
            return results;
        }

        do
        {
            string volumeGuidPath = ReadNullTerminated(volNameBuf);
            if (string.IsNullOrWhiteSpace(volumeGuidPath))
            {
                continue;
            }

            uint driveType = Kernel32Native.GetDriveTypeW(volumeGuidPath);
            if (driveType is not (Kernel32Native.DRIVE_FIXED or Kernel32Native.DRIVE_REMOVABLE or Kernel32Native.DRIVE_RAMDISK))
            {
                continue;
            }

            // 去除前缀 \\?\ 和尾随 \ 后传给 QueryDosDeviceW 获取 \Device\HarddiskVolumeX
            string dosDeviceKey = volumeGuidPath;
            if (dosDeviceKey.StartsWith(@"\\?\", StringComparison.Ordinal))
            {
                dosDeviceKey = dosDeviceKey[4..];
            }
            dosDeviceKey = dosDeviceKey.TrimEnd('\\');

            string ntDevicePath = QueryNtDevicePath(dosDeviceKey);
            var mountPaths = QueryVolumeMountPaths(volumeGuidPath);
            string driveLetter = mountPaths
                .FirstOrDefault(p => p.Length is 2 or 3 && p[1] == ':')
                ?.TrimEnd('\\') ?? string.Empty;

            // 查询区段使用无尾斜杠的卷 GUID 路径（\\?\Volume{...}）
            string volumeDevicePath = volumeGuidPath.TrimEnd('\\');
            var extents = QueryVolumeExtents(volumeDevicePath);

            // 若既无盘符/挂载点，也无物理区段，则跳过（如空可移动槽位）
            if (extents.Count == 0 && mountPaths.Length == 0)
            {
                continue;
            }

            // 对未分配挂载点的卷不强行调 GetDiskFreeSpaceExW，避免触碰休眠/BitLocker 锁定卷
            var (label, fileSystem) = QueryVolumeLabels(volumeGuidPath);
            var (totalBytes, freeBytes) = mountPaths.Length > 0
                ? QuerySpace(mountPaths[0])
                : (extents.Sum(e => e.ExtentLength), 0L);

            results.Add(new VolumeInfo
            {
                DriveLetter = driveLetter,
                MountPaths = mountPaths,
                VolumeLabel = label,
                FileSystem = fileSystem,
                NtDevicePath = ntDevicePath,
                TotalSizeBytes = totalBytes,
                FreeSpaceBytes = freeBytes,
                Extents = extents
            });
        }
        while (Kernel32Native.FindNextVolumeW(findHandle, volNameBuf, (uint)volNameBuf.Length));

        return results;
    }

    private List<VolumeInfo> EnumerateLogicalDriveVolumesFallback()
    {
        var results = new List<VolumeInfo>();
        var buffer = new char[512];
        uint len = Kernel32Native.GetLogicalDriveStringsW((uint)buffer.Length, buffer);
        if (len == 0)
        {
            return results;
        }

        var driveRoots = new string(buffer, 0, (int)Math.Min(len, (uint)buffer.Length))
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);

        foreach (string root in driveRoots)
        {
            uint driveType = Kernel32Native.GetDriveTypeW(root);
            if (driveType is not (Kernel32Native.DRIVE_FIXED or Kernel32Native.DRIVE_REMOVABLE or Kernel32Native.DRIVE_RAMDISK))
            {
                continue;
            }

            string driveLetter = root.TrimEnd('\\');
            string ntDevicePath = QueryNtDevicePath(driveLetter);
            var (label, fileSystem) = QueryVolumeLabels(root);
            var (totalBytes, freeBytes) = QuerySpace(root);
            var extents = QueryVolumeExtents($@"\\.\{driveLetter}");

            if (extents.Count == 0 && string.IsNullOrWhiteSpace(ntDevicePath))
            {
                continue;
            }

            results.Add(new VolumeInfo
            {
                DriveLetter = driveLetter,
                MountPaths = [root],
                VolumeLabel = label,
                FileSystem = fileSystem,
                NtDevicePath = ntDevicePath,
                TotalSizeBytes = totalBytes,
                FreeSpaceBytes = freeBytes,
                Extents = extents
            });
        }

        return results;
    }

    private static string[] QueryVolumeMountPaths(string volumeGuidPath)
    {
        uint capacity = 512;
        var buffer = new char[capacity];
        if (!Kernel32Native.GetVolumePathNamesForVolumeNameW(volumeGuidPath, buffer, capacity, out uint needed))
        {
            if (Marshal.GetLastWin32Error() != Kernel32Native.ERROR_MORE_DATA || needed == 0 || needed > 65536)
            {
                return [];
            }

            buffer = new char[needed];
            if (!Kernel32Native.GetVolumePathNamesForVolumeNameW(volumeGuidPath, buffer, needed, out needed))
            {
                return [];
            }
        }

        if (needed <= 1)
        {
            return [];
        }

        return new string(buffer, 0, (int)Math.Min(needed, (uint)buffer.Length))
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    private static string QueryNtDevicePath(string dosDeviceName)
    {
        var target = new char[512];
        uint chars = Kernel32Native.QueryDosDeviceW(dosDeviceName, target, (uint)target.Length);
        if (chars == 0)
        {
            return string.Empty;
        }

        int nulIndex = Array.IndexOf(target, '\0', 0, (int)Math.Min(chars, (uint)target.Length));
        return nulIndex > 0 ? new string(target, 0, nulIndex) : new string(target, 0, (int)chars).TrimEnd('\0');
    }

    private static (string Label, string FileSystem) QueryVolumeLabels(string root)
    {
        var labelBuf = new char[261];
        var fsBuf = new char[64];
        if (!Kernel32Native.GetVolumeInformationW(
                root,
                labelBuf,
                (uint)labelBuf.Length,
                out _,
                out _,
                out _,
                fsBuf,
                (uint)fsBuf.Length))
        {
            return (string.Empty, string.Empty);
        }

        return (ReadNullTerminated(labelBuf), ReadNullTerminated(fsBuf));
    }

    private static (long TotalBytes, long FreeBytes) QuerySpace(string root)
    {
        if (!Kernel32Native.GetDiskFreeSpaceExW(root, out _, out ulong total, out ulong free))
        {
            return (0, 0);
        }

        return ((long)Math.Min(total, long.MaxValue), (long)Math.Min(free, long.MaxValue));
    }

    private IReadOnlyList<DiskExtent> QueryVolumeExtents(string volumeDevicePath)
    {
        // 优先 access=0 打开卷句柄查询区段，避免触发不必要磁盘访问
        using var handle = OpenDeviceHandle(volumeDevicePath, preferredAccess: 0, fallbackAccess: Kernel32Native.GENERIC_READ);
        if (handle is null || handle.IsInvalid)
        {
            return [];
        }

        const int extentsOffset = 8;
        int extentSize = Marshal.SizeOf<Kernel32Native.DISK_EXTENT>();
        int capacity = 16;

        for (int attempt = 0; attempt < 3; attempt++)
        {
            int bufferSize = extentsOffset + capacity * extentSize;
            IntPtr outBuffer = Marshal.AllocHGlobal(bufferSize);
            try
            {
                bool ok = Kernel32Native.DeviceIoControl(
                    handle,
                    Kernel32Native.IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS,
                    IntPtr.Zero,
                    0,
                    outBuffer,
                    (uint)bufferSize,
                    out uint bytesReturned,
                    IntPtr.Zero);

                int err = ok ? 0 : Marshal.GetLastWin32Error();
                if (!ok && err == Kernel32Native.ERROR_MORE_DATA && bytesReturned >= 4)
                {
                    uint neededExtents = unchecked((uint)Marshal.ReadInt32(outBuffer, 0));
                    capacity = (int)Math.Clamp(neededExtents, 32, 1024);
                    continue;
                }

                if (!ok || bytesReturned < extentsOffset)
                {
                    return [];
                }

                uint count = unchecked((uint)Marshal.ReadInt32(outBuffer, 0));
                var extents = new List<DiskExtent>((int)Math.Min(count, (uint)capacity));

                for (int i = 0; i < count && extentsOffset + (i + 1) * extentSize <= bytesReturned; i++)
                {
                    var raw = Marshal.PtrToStructure<Kernel32Native.DISK_EXTENT>(
                        IntPtr.Add(outBuffer, extentsOffset + i * extentSize));
                    extents.Add(new DiskExtent((int)raw.DiskNumber, raw.StartingOffset, raw.ExtentLength));
                }

                return extents;
            }
            finally
            {
                Marshal.FreeHGlobal(outBuffer);
            }
        }

        return [];
    }

    private sealed record PhysicalDiskProbe(string Model, string SerialNumber, string BusType, long SizeBytes);

    private PhysicalDiskProbe? ProbePhysicalDisk(int diskNumber)
    {
        string devicePath = $@"\\.\PhysicalDrive{diskNumber}";

        // 优先以 access=0 打开查询设备描述符（不惊醒休眠机械硬盘）
        using var metaHandle = OpenDeviceHandle(devicePath, preferredAccess: 0, fallbackAccess: Kernel32Native.GENERIC_READ);
        if (metaHandle is null || metaHandle.IsInvalid)
        {
            return null;
        }

        var (model, serial, busType) = QueryStorageDeviceDescriptor(metaHandle);
        long sizeBytes = QueryDiskLength(metaHandle);

        // 仅在 access=0 拿不到容量时，才以 GENERIC_READ 回退查询一次长度
        if (sizeBytes <= 0)
        {
            using var readHandle = OpenDeviceHandle(devicePath, preferredAccess: Kernel32Native.GENERIC_READ, fallbackAccess: 0);
            if (readHandle is not null && !readHandle.IsInvalid)
            {
                sizeBytes = QueryDiskLength(readHandle);
            }
        }

        return new PhysicalDiskProbe(model, serial, busType, sizeBytes);
    }

    private static (string Model, string Serial, string BusType) QueryStorageDeviceDescriptor(SafeFileHandle handle)
    {
        var query = new Kernel32Native.STORAGE_PROPERTY_QUERY
        {
            PropertyId = 0, // StorageDeviceProperty
            QueryType = 0   // PropertyStandardQuery
        };

        int querySize = Marshal.SizeOf<Kernel32Native.STORAGE_PROPERTY_QUERY>();
        const int outSize = 4096;

        IntPtr inBuf = Marshal.AllocHGlobal(querySize);
        IntPtr outBuf = Marshal.AllocHGlobal(outSize);
        try
        {
            Marshal.StructureToPtr(query, inBuf, false);

            bool ok = Kernel32Native.DeviceIoControl(
                handle,
                Kernel32Native.IOCTL_STORAGE_QUERY_PROPERTY,
                inBuf,
                (uint)querySize,
                outBuf,
                outSize,
                out uint bytesReturned,
                IntPtr.Zero);

            if (!ok || bytesReturned < Marshal.SizeOf<Kernel32Native.STORAGE_DEVICE_DESCRIPTOR_HEADER>())
            {
                return (string.Empty, string.Empty, "Unknown");
            }

            var header = Marshal.PtrToStructure<Kernel32Native.STORAGE_DEVICE_DESCRIPTOR_HEADER>(outBuf);
            var rawBytes = new byte[bytesReturned];
            Marshal.Copy(outBuf, rawBytes, 0, (int)bytesReturned);

            string vendor = SanitizeDeviceString(ReadAsciiZ(rawBytes, header.VendorIdOffset));
            string product = SanitizeDeviceString(ReadAsciiZ(rawBytes, header.ProductIdOffset));
            string serial = SanitizeDeviceString(ReadAsciiZ(rawBytes, header.SerialNumberOffset));

            string model = string.IsNullOrWhiteSpace(vendor)
                ? product
                : product.StartsWith(vendor, StringComparison.OrdinalIgnoreCase)
                    ? product
                    : $"{vendor} {product}".Trim();

            return (model, serial, MapBusType(header.BusType));
        }
        finally
        {
            Marshal.FreeHGlobal(inBuf);
            Marshal.FreeHGlobal(outBuf);
        }
    }

    private static long QueryDiskLength(SafeFileHandle handle)
    {
        IntPtr outBuf = Marshal.AllocHGlobal(sizeof(long));
        try
        {
            bool ok = Kernel32Native.DeviceIoControl(
                handle,
                Kernel32Native.IOCTL_DISK_GET_LENGTH_INFO,
                IntPtr.Zero,
                0,
                outBuf,
                sizeof(long),
                out uint bytesReturned,
                IntPtr.Zero);

            return ok && bytesReturned >= sizeof(long) ? Marshal.ReadInt64(outBuf) : 0;
        }
        finally
        {
            Marshal.FreeHGlobal(outBuf);
        }
    }

    private static SafeFileHandle? OpenDeviceHandle(string devicePath, uint preferredAccess, uint fallbackAccess)
    {
        const uint share = Kernel32Native.FILE_SHARE_READ | Kernel32Native.FILE_SHARE_WRITE | Kernel32Native.FILE_SHARE_DELETE;
        var handle = Kernel32Native.CreateFileW(
            devicePath,
            preferredAccess,
            share,
            IntPtr.Zero,
            Kernel32Native.OPEN_EXISTING,
            0,
            IntPtr.Zero);

        if (!handle.IsInvalid)
        {
            return handle;
        }

        handle.Dispose();

        if (fallbackAccess != preferredAccess)
        {
            var fallback = Kernel32Native.CreateFileW(
                devicePath,
                fallbackAccess,
                share,
                IntPtr.Zero,
                Kernel32Native.OPEN_EXISTING,
                0,
                IntPtr.Zero);
            if (!fallback.IsInvalid)
            {
                return fallback;
            }

            fallback.Dispose();
        }

        return null;
    }

    private static string ReadNullTerminated(char[] chars)
    {
        int idx = Array.IndexOf(chars, '\0');
        return idx >= 0 ? new string(chars, 0, idx) : new string(chars);
    }

    private static string ReadAsciiZ(byte[] data, uint offset)
    {
        if (offset == 0 || offset >= data.Length)
        {
            return string.Empty;
        }

        int start = (int)offset;
        int end = start;
        while (end < data.Length && data[end] != 0)
        {
            end++;
        }

        return end > start
            ? Encoding.ASCII.GetString(data, start, end - start)
            : string.Empty;
    }

    private static string SanitizeDeviceString(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(input.Length);
        bool prevSpace = false;
        foreach (char c in input.Trim())
        {
            if (char.IsControl(c))
            {
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(c);
                prevSpace = false;
            }
        }

        return sb.ToString().Trim();
    }

    private static string MapBusType(uint busType) => busType switch
    {
        1 => "SCSI",
        2 => "ATAPI",
        3 => "ATA",
        4 => "1394",
        7 => "USB",
        8 => "RAID",
        9 => "iSCSI",
        10 => "SAS",
        11 => "SATA",
        12 => "SD",
        13 => "MMC",
        14 => "Virtual",
        15 => "VHD",
        16 => "Storage Spaces",
        17 => "NVMe",
        18 => "SCM",
        19 => "UFS",
        _ => "Unknown"
    };
}
