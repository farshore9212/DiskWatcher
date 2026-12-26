using System.Runtime.InteropServices;
using System.Text;
using DiskWatcher.Windows.Native;
using Microsoft.Win32.SafeHandles;

namespace DiskWatcher.Windows.Disks;

/// <summary>物理硬盘自身报告的型号、序列号、总线类型与容量。</summary>
internal sealed record PhysicalDiskProbe(string Model, string SerialNumber, string BusType, long SizeBytes)
{
    private const string UnknownBus = "Unknown";

    /// <returns>没有这块硬盘时返回 null。</returns>
    public static PhysicalDiskProbe? TryProbe(int diskNumber)
    {
        using var device = StorageDevice.OpenForQuery($@"\\.\PhysicalDrive{diskNumber}");
        if (device is null)
        {
            return null;
        }

        var (model, serial, busType) = QueryDescriptor(device);
        return new PhysicalDiskProbe(model, serial, busType, QuerySize(device));
    }

    private static (string Model, string Serial, string BusType) QueryDescriptor(SafeFileHandle device)
    {
        // 全零即为 StorageDeviceProperty + PropertyStandardQuery
        ReadOnlySpan<byte> query = stackalloc byte[Marshal.SizeOf<Kernel32Native.STORAGE_PROPERTY_QUERY>()];
        var buffer = new byte[4096];
        if (!StorageDevice.TryQuery(device, Kernel32Native.IOCTL_STORAGE_QUERY_PROPERTY, query, buffer, out int length) ||
            length < Marshal.SizeOf<Kernel32Native.STORAGE_DEVICE_DESCRIPTOR_HEADER>())
        {
            return (string.Empty, string.Empty, UnknownBus);
        }

        var descriptor = buffer.AsSpan(0, length);
        var header = MemoryMarshal.Read<Kernel32Native.STORAGE_DEVICE_DESCRIPTOR_HEADER>(descriptor);
        string vendor = ReadString(descriptor, header.VendorIdOffset);
        string product = ReadString(descriptor, header.ProductIdOffset);

        // 不少硬盘的产品名本身就以厂商名开头
        string model = product.StartsWith(vendor, StringComparison.OrdinalIgnoreCase) ? product : $"{vendor} {product}".Trim();
        return (model, ReadString(descriptor, header.SerialNumberOffset), GetBusName(header.BusType));
    }

    /// <summary>
    /// 通过 DISK_GEOMETRY_EX 读取容量。IOCTL_DISK_GET_LENGTH_INFO 要求读权限，这里特意不用它。
    /// </summary>
    private static long QuerySize(SafeFileHandle device)
    {
        const int sizeOffset = 24;           // 紧跟在 24 字节的 DISK_GEOMETRY 之后
        Span<byte> buffer = stackalloc byte[256]; // 结构尾部还带有变长的分区与检测信息
        return StorageDevice.TryQuery(device, Kernel32Native.IOCTL_DISK_GET_DRIVE_GEOMETRY_EX, [], buffer, out int length) &&
               length >= sizeOffset + sizeof(long)
            ? MemoryMarshal.Read<long>(buffer[sizeOffset..])
            : 0;
    }

    /// <summary>读取描述符中以空字符结尾的 ASCII 字段；去掉控制字符，并把厂商用来补齐长度的连续空格合并为一个。</summary>
    private static string ReadString(ReadOnlySpan<byte> descriptor, uint offset)
    {
        if (offset == 0 || offset >= descriptor.Length)
        {
            return string.Empty;
        }

        var field = descriptor[(int)offset..];
        int end = field.IndexOf((byte)0);
        string text = Encoding.ASCII.GetString(end >= 0 ? field[..end] : field);
        string printable = string.Concat(text.Where(static c => !char.IsControl(c)));
        return string.Join(' ', printable.Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static string GetBusName(uint busType) => busType switch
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
        _ => UnknownBus
    };
}
