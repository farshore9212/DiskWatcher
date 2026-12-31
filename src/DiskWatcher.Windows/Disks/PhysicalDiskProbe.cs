using System.Runtime.InteropServices;
using System.Text;
using DiskWatcher.Windows.Native;
using Microsoft.Win32.SafeHandles;

namespace DiskWatcher.Windows.Disks;

/// <summary>物理硬盘自身报告的型号、序列号、总线类型、容量与供电休眠状态。</summary>
internal sealed record PhysicalDiskProbe(string Model, string SerialNumber, string BusType, long SizeBytes, bool IsSleeping)
{
    private const string UnknownBus = "Unknown";

    private static readonly string[] BusTypeNames =
    [
        UnknownBus,        // 0: Unknown
        "SCSI",            // 1
        "ATAPI",           // 2
        "ATA",             // 3
        "1394",            // 4
        "SSA",             // 5
        "Fibre",           // 6
        "USB",             // 7
        "RAID",            // 8
        "iSCSI",           // 9
        "SAS",             // 10
        "SATA",            // 11
        "SD",              // 12
        "MMC",             // 13
        "Virtual",         // 14
        "VHD",             // 15
        "Storage Spaces",  // 16
        "NVMe",            // 17
        "SCM",             // 18
        "UFS",             // 19
        "NVMe-oF"          // 20
    ];

    /// <returns>没有这块硬盘时返回 null。</returns>
    public static PhysicalDiskProbe? TryProbe(int diskNumber)
    {
        using var device = StorageDevice.OpenForQuery($@"\\.\PhysicalDrive{diskNumber}");
        if (device is null)
        {
            return null;
        }

        // 先检测供电状态；已休眠的机械盘不发 IOCTL_DISK_GET_DRIVE_GEOMETRY_EX（部分 SATA/USB 桥接会因此发送 READ CAPACITY 唤醒盘片）
        bool isSleeping = Kernel32Native.GetDevicePowerState(device, out bool isOn) && !isOn;
        var (model, serial, busType) = QueryDescriptor(device);
        long sizeBytes = isSleeping ? 0 : QuerySize(device);
        return new PhysicalDiskProbe(model, serial, busType, sizeBytes, isSleeping);
    }

    /// <summary>轻量检测指定编号硬盘是否处于休眠状态（用于编号 >= 32 的硬盘按需延迟探测）。</summary>
    public static bool IsDiskSleeping(int diskNumber)
    {
        using var device = StorageDevice.OpenForQuery($@"\\.\PhysicalDrive{diskNumber}");
        return device is not null && Kernel32Native.GetDevicePowerState(device, out bool isOn) && !isOn;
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

    internal static string GetBusName(uint busType) =>
        busType < (uint)BusTypeNames.Length ? BusTypeNames[busType] : UnknownBus;
}
