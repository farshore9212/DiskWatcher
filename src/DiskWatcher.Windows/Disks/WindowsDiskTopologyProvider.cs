using System.Runtime.InteropServices;
using System.Text;
using DiskWatcher.Core.Interfaces;
using DiskWatcher.Core.Models;
using DiskWatcher.Windows.Native;
using Microsoft.Win32.SafeHandles;

namespace DiskWatcher.Windows.Disks;

/// <summary>
/// 通过纯 Win32 Storage/Volume IOCTL 枚举本机物理硬盘与逻辑盘符拓扑（无需 WMI，毫秒级响应）。
/// </summary>
public sealed class WindowsDiskTopologyProvider : IDiskTopologyProvider
{
    private const int DefaultPhysicalDriveProbeCount = 32;

    public IReadOnlyList<DiskInfo> GetDisks()
    {
        var volumes = EnumerateMountedVolumes();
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
                        string.Equals(existing.DriveLetter, vol.DriveLetter, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(existing.NtDevicePath, vol.NtDevicePath, StringComparison.OrdinalIgnoreCase)))
                {
                    list.Add(vol);
                }
            }
        }

        // 同时探测 PhysicalDrive0..31，确保无盘符/原始分区的物理硬盘也能被发现并监控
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
                .OrderBy(v => v.DriveLetter, StringComparer.OrdinalIgnoreCase)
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

        return disks;
    }

    private static List<VolumeInfo> EnumerateMountedVolumes()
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
            var extents = QueryVolumeExtents(driveLetter);

            if (extents.Count == 0 && string.IsNullOrWhiteSpace(ntDevicePath))
            {
                continue;
            }

            results.Add(new VolumeInfo
            {
                DriveLetter = driveLetter,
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

    private static string QueryNtDevicePath(string driveLetter)
    {
        var target = new char[512];
        uint chars = Kernel32Native.QueryDosDeviceW(driveLetter, target, (uint)target.Length);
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

    private static IReadOnlyList<DiskExtent> QueryVolumeExtents(string driveLetter)
    {
        using var handle = OpenDeviceHandle($@"\\.\{driveLetter}", Kernel32Native.GENERIC_READ);
        if (handle is null || handle.IsInvalid)
        {
            return [];
        }

        // 支持最多 64 个跨区/动态卷区段（HEADER 8B + 64 * 24B = 1544B）
        const int maxExtents = 64;
        const int extentsOffset = 8;
        int extentSize = Marshal.SizeOf<Kernel32Native.DISK_EXTENT>();
        int bufferSize = extentsOffset + maxExtents * extentSize;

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

            if (!ok || bytesReturned < extentsOffset)
            {
                return [];
            }

            uint count = unchecked((uint)Marshal.ReadInt32(outBuffer, 0));
            var extents = new List<DiskExtent>((int)Math.Min(count, (uint)maxExtents));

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

    private sealed record PhysicalDiskProbe(string Model, string SerialNumber, string BusType, long SizeBytes);

    private static PhysicalDiskProbe? ProbePhysicalDisk(int diskNumber)
    {
        using var handle = OpenDeviceHandle($@"\\.\PhysicalDrive{diskNumber}", Kernel32Native.GENERIC_READ);
        if (handle is null || handle.IsInvalid)
        {
            return null;
        }

        var (model, serial, busType) = QueryStorageDeviceDescriptor(handle);
        long sizeBytes = QueryDiskLength(handle);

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

            string vendor = ReadAsciiZ(rawBytes, header.VendorIdOffset);
            string product = ReadAsciiZ(rawBytes, header.ProductIdOffset);
            string serial = ReadAsciiZ(rawBytes, header.SerialNumberOffset);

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

    private static SafeFileHandle? OpenDeviceHandle(string devicePath, uint preferredAccess)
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

        // 无读权限时回退以 0（仅查询元数据）尝试打开
        if (preferredAccess != 0)
        {
            var fallback = Kernel32Native.CreateFileW(
                devicePath,
                0,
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
            ? Encoding.ASCII.GetString(data, start, end - start).Trim()
            : string.Empty;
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
