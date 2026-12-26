using Microsoft.Win32.SafeHandles;

namespace DiskWatcher.Windows.Native;

/// <summary>打开物理硬盘或卷设备并发送 IOCTL 查询。</summary>
internal static class StorageDevice
{
    /// <summary>
    /// 优先以 access=0 打开：查询属性不需要读权限，也不会惊醒处于休眠状态的机械硬盘。个别驱动不支持时才改用读权限。
    /// </summary>
    /// <returns>设备不存在或无法打开时返回 null。</returns>
    public static SafeFileHandle? OpenForQuery(string devicePath) =>
        TryOpen(devicePath, access: 0) ?? TryOpen(devicePath, Kernel32Native.GENERIC_READ);

    /// <returns>失败时可通过 Marshal.GetLastWin32Error 取得原因；缓冲区不足时 <paramref name="output"/> 中仍有已写入的部分。</returns>
    public static unsafe bool TryQuery(SafeFileHandle device, uint controlCode, ReadOnlySpan<byte> input, Span<byte> output, out int bytesReturned)
    {
        fixed (byte* inputPointer = input)
        fixed (byte* outputPointer = output)
        {
            bool succeeded = Kernel32Native.DeviceIoControl(
                device,
                controlCode,
                (IntPtr)inputPointer,
                (uint)input.Length,
                (IntPtr)outputPointer,
                (uint)output.Length,
                out uint returned,
                IntPtr.Zero);
            bytesReturned = (int)returned;
            return succeeded;
        }
    }

    private static SafeFileHandle? TryOpen(string devicePath, uint access)
    {
        var handle = Kernel32Native.CreateFileW(
            devicePath,
            access,
            Kernel32Native.FILE_SHARE_READ | Kernel32Native.FILE_SHARE_WRITE | Kernel32Native.FILE_SHARE_DELETE,
            IntPtr.Zero,
            Kernel32Native.OPEN_EXISTING,
            0,
            IntPtr.Zero);
        if (!handle.IsInvalid)
        {
            return handle;
        }

        handle.Dispose();
        return null;
    }
}
