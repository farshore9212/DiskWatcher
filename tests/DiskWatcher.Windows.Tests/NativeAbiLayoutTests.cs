using System.Reflection;
using System.Runtime.InteropServices;
using DiskWatcher.Core.Formatting;
using DiskWatcher.Core.Models;
using DiskWatcher.Windows.Disks;
using DiskWatcher.Windows.Etw;
using DiskWatcher.Windows.Native;
using DiskWatcher.Windows.Processes;
using Xunit;

namespace DiskWatcher.Windows.Tests;

/// <summary>
/// 无需管理员权限且可在 Linux/Windows CI 上直接执行的 Win32 ABI 布局、安全属性与解析器纯逻辑回归测试。
/// </summary>
public sealed class NativeAbiLayoutTests
{
    [Fact]
    public void WindowsAssembly_EnforcesSystem32DllImportSearchPath()
    {
        var attr = typeof(EtwDiskIoMonitor).Assembly.GetCustomAttribute<DefaultDllImportSearchPathsAttribute>();

        Assert.NotNull(attr);
        Assert.Equal(DllImportSearchPath.System32, attr!.Paths);
    }

    [Fact]
    public void Win32Structs_MatchExpected64BitNativeAbiLayout()
    {
        Assert.Equal(24, Marshal.SizeOf<Kernel32Native.DISK_EXTENT>());
        Assert.Equal(0, Marshal.OffsetOf<Kernel32Native.DISK_EXTENT>(nameof(Kernel32Native.DISK_EXTENT.DiskNumber)).ToInt32());
        Assert.Equal(8, Marshal.OffsetOf<Kernel32Native.DISK_EXTENT>(nameof(Kernel32Native.DISK_EXTENT.StartingOffset)).ToInt32());
        Assert.Equal(16, Marshal.OffsetOf<Kernel32Native.DISK_EXTENT>(nameof(Kernel32Native.DISK_EXTENT.ExtentLength)).ToInt32());

        Assert.Equal(36, Marshal.SizeOf<Kernel32Native.STORAGE_DEVICE_DESCRIPTOR_HEADER>());
        Assert.Equal(28, Marshal.OffsetOf<Kernel32Native.STORAGE_DEVICE_DESCRIPTOR_HEADER>(nameof(Kernel32Native.STORAGE_DEVICE_DESCRIPTOR_HEADER.BusType)).ToInt32());

        Assert.Equal(36, Marshal.SizeOf<Advapi32Native.SERVICE_STATUS_PROCESS>());
        Assert.Equal(12, Marshal.SizeOf<Advapi32Native.LUID_AND_ATTRIBUTES>());
        Assert.Equal(16, Marshal.SizeOf<Advapi32Native.TOKEN_PRIVILEGES>());

        if (IntPtr.Size == 8)
        {
            Assert.Equal(16, Marshal.SizeOf<NtdllNative.UNICODE_STRING>());
            Assert.Equal(8, Marshal.OffsetOf<NtdllNative.UNICODE_STRING>(nameof(NtdllNative.UNICODE_STRING.Buffer)).ToInt32());
            Assert.Equal(48, Marshal.SizeOf<NtdllNative.THREAD_BASIC_INFORMATION>());
            Assert.Equal(24, Marshal.SizeOf<Advapi32Native.TAG_INFO_NAME_FROM_TAG>());
            Assert.Equal(56, Marshal.SizeOf<Advapi32Native.ENUM_SERVICE_STATUS_PROCESS>());
        }
    }

    [Fact]
    public void IsUnicodeStringWithinBuffer_RejectsHeaderOverlapOutOfBoundsOddAndOverflowingSlices()
    {
        const nuint baseAddr = 0x1000_0000;
        const int bufferLength = 128;
        int headerSize = Marshal.SizeOf<NtdllNative.UNICODE_STRING>();

        var valid = new NtdllNative.UNICODE_STRING { Buffer = (nint)(baseAddr + (nuint)headerSize), Length = 32, MaximumLength = 34 };
        Assert.True(ProcessQuery.IsUnicodeStringWithinBuffer(valid, baseAddr, bufferLength));

        var overlapsHeader = new NtdllNative.UNICODE_STRING { Buffer = (nint)(baseAddr + 4), Length = 16 };
        Assert.False(ProcessQuery.IsUnicodeStringWithinBuffer(overlapsHeader, baseAddr, bufferLength));

        var beforeBase = new NtdllNative.UNICODE_STRING { Buffer = (nint)(baseAddr - 2), Length = 4 };
        Assert.False(ProcessQuery.IsUnicodeStringWithinBuffer(beforeBase, baseAddr, bufferLength));

        var pastEnd = new NtdllNative.UNICODE_STRING { Buffer = (nint)(baseAddr + 120), Length = 16 };
        Assert.False(ProcessQuery.IsUnicodeStringWithinBuffer(pastEnd, baseAddr, bufferLength));

        var oddLength = new NtdllNative.UNICODE_STRING { Buffer = (nint)(baseAddr + (nuint)headerSize), Length = 5 };
        Assert.False(ProcessQuery.IsUnicodeStringWithinBuffer(oddLength, baseAddr, bufferLength));

        var nullPtr = new NtdllNative.UNICODE_STRING { Buffer = IntPtr.Zero, Length = 8 };
        Assert.False(ProcessQuery.IsUnicodeStringWithinBuffer(nullPtr, baseAddr, bufferLength));
    }

    [Theory]
    [InlineData(@"\Device\NamedPipe\mojo.1234", true)]
    [InlineData(@"\Device\Afd", true)]
    [InlineData(@"\Device\ConDrv\CurrentIn", true)]
    [InlineData(@"\Device\Mailslot\net\netlogon", true)]
    [InlineData(@"\Device\Null", true)]
    [InlineData(@"\Device\KsecDD", true)]
    [InlineData(@"\Device\Nsi", true)]
    [InlineData(@"\Device\HarddiskVolume3\Windows\explorer.exe", false)]
    [InlineData(@"\Device\NamedPipeExtra\file.bin", false)]
    [InlineData(@"C:\data.bin", false)]
    [InlineData("", false)]
    public void IsNonStorageDevicePath_FiltersOnlyPseudoDevices(string path, bool expected) =>
        Assert.Equal(expected, KernelTraceSession.IsNonStorageDevicePath(path));

    [Fact]
    public void ToUtcOffset_HandlesDefaultPre1970UtcAndLocalDatesSafely()
    {
        var utc = new DateTime(2026, 6, 15, 12, 30, 0, DateTimeKind.Utc);
        Assert.Equal(new DateTimeOffset(utc, TimeSpan.Zero), KernelTraceSession.ToUtcOffset(utc));

        var local = new DateTime(2026, 6, 15, 12, 30, 0, DateTimeKind.Local);
        Assert.Equal(new DateTimeOffset(local.ToUniversalTime(), TimeSpan.Zero), KernelTraceSession.ToUtcOffset(local));

        var fallback = KernelTraceSession.ToUtcOffset(default);
        Assert.InRange(Math.Abs((DateTimeOffset.UtcNow - fallback).TotalSeconds), 0, 5);

        // FILETIME 0（1601-01-01）或异常历史年份应回退到当前 UTC 时间
        var filetimeZero = KernelTraceSession.ToUtcOffset(new DateTime(1601, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Assert.InRange(Math.Abs((DateTimeOffset.UtcNow - filetimeZero).TotalSeconds), 0, 5);
    }

    [Theory]
    [InlineData(512UL, 4096L, IoOperation.Read, 512L)]
    [InlineData(4096UL, 4096L, IoOperation.Write, 4096L)]
    [InlineData(0UL, 4096L, IoOperation.Read, 0L)] // EOF / 0 字节完成读取不应放大为请求长度
    [InlineData(0UL, 4096L, IoOperation.Write, 4096L)]
    [InlineData(999_999UL, 4096L, IoOperation.Read, 4096L)] // 异常大 ExtraInfo（非字节数指针值）应钳制回请求长度
    [InlineData(100UL, 0L, IoOperation.Read, 0L)]
    public void ResolveFastIoBytes_ClampsToRequestedAndPreservesZeroByteRead(
        ulong extraInfo, long requestedBytes, IoOperation operation, long expected) =>
        Assert.Equal(expected, KernelTraceSession.ResolveFastIoBytes(extraInfo, requestedBytes, operation));

    [Theory]
    [InlineData(0x2000, true)]
    [InlineData(-0x2000, true)]
    [InlineData(0x1000, true)]
    [InlineData(0, false)]
    [InlineData(0x1234, false)]
    [InlineData(0x20000, false)]
    [InlineData(-0x20000, false)]
    public void IsValidWowTebOffset_ValidatesPageAlignedBoundedOffsets(int offset, bool expected) =>
        Assert.Equal(expected, ThreadServiceTag.IsValidWowTebOffset(offset));

    [Theory]
    [InlineData(5u, "SSA")]
    [InlineData(6u, "Fibre")]
    [InlineData(17u, "NVMe")]
    [InlineData(20u, "NVMe-oF")]
    [InlineData(999u, "Unknown")]
    public void PhysicalDiskProbe_GetBusName_CoversModernAndUnknownBusTypes(uint busType, string expected) =>
        Assert.Equal(expected, PhysicalDiskProbe.GetBusName(busType));

    [Theory]
    [InlineData(@"C:\Windows\notepad.exe", true)]
    [InlineData(@"\\fileserver\share\report.csv", false)]
    [InlineData(@"\\.\pipe\test", false)]
    [InlineData(@"D:\<原始扇区 / 文件系统元数据>", false)]
    [InlineData(@"\Device\HarddiskVolume3\Windows\notepad.exe", false)]
    [InlineData(@"\??\C:\Windows\notepad.exe", false)]
    [InlineData(@"\\?\Volume{11111111-2222-3333-4444-555555555555}\file.txt", false)]
    [InlineData(@"C:\Windows\notepad.exe:hidden", false)]
    [InlineData("C:\\foo\" /c calc.exe", false)]
    [InlineData("C:\\foo\nbar.txt", false)]
    [InlineData("", false)]
    public void IsNavigableFileSystemPath_AllowsOnlySafeLocalDrivePaths(string path, bool expected) =>
        Assert.Equal(expected, PathDisplay.IsNavigableFileSystemPath(path));
}
