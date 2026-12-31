using System.Runtime.InteropServices;
using DiskWatcher.Windows.Native;

namespace DiskWatcher.Windows.Processes;

/// <summary>
/// 读取线程所属服务的标签（TEB.SubProcessTag）。共享 svchost.exe 为每个服务的线程写入各自的标签，凭它可以分辨 I/O 来自哪个服务。
/// </summary>
internal static class ThreadServiceTag
{
    private const int MaxWowTebOffsetMagnitude = 0x10000;

    /// <returns>线程已退出、进程受保护或线程不属于任何服务时返回 0。</returns>
    public static uint TryRead(int processId, int threadId, out bool processAccessDenied)
    {
        processAccessDenied = false;

        // 先打开目标进程：若该进程为 PPL/受保护宿主，立即通过 ERROR_ACCESS_DENIED 触发负缓存，避免先调 OpenThread 反复失败
        using var process = Kernel32Native.OpenProcess(
            Kernel32Native.PROCESS_VM_READ | Kernel32Native.PROCESS_QUERY_LIMITED_INFORMATION,
            false,
            processId);
        if (process.IsInvalid)
        {
            processAccessDenied = Marshal.GetLastWin32Error() == Kernel32Native.ERROR_ACCESS_DENIED;
            return 0;
        }

        using var thread = Kernel32Native.OpenThread(Kernel32Native.THREAD_QUERY_LIMITED_INFORMATION, false, threadId);
        if (thread.IsInvalid)
        {
            return 0;
        }

        var information = new NtdllNative.THREAD_BASIC_INFORMATION();
        int status = NtdllNative.NtQueryInformationThread(
            thread,
            NtdllNative.ThreadBasicInformation,
            ref information,
            Marshal.SizeOf<NtdllNative.THREAD_BASIC_INFORMATION>(),
            out _);

        // 核对线程当前确实仍归属于 processId，防止 TID 快速复用导致跨进程误读其他进程的 TEB 地址
        if (status != 0 ||
            information.TebBaseAddress == IntPtr.Zero ||
            information.ClientId.UniqueProcess != (IntPtr)processId)
        {
            return 0;
        }

        uint nativeTag = ReadNativeTag(process, information.TebBaseAddress);
        if (nativeTag != 0)
        {
            return nativeTag;
        }

        // 32 位 WOW64 服务宿主在 64 位系统上会将 SubProcessTag 写入 TEB32
        return NtdllNative.TryIsWow64Process(process)
            ? ReadWow64Tag(process, information.TebBaseAddress)
            : 0;
    }

    private static uint ReadNativeTag(SafeKernelHandle process, IntPtr tebBaseAddress) =>
        Kernel32Native.ReadProcessMemory(
            process,
            IntPtr.Add(tebBaseAddress, NtdllNative.TebSubProcessTagOffset),
            out IntPtr tag,
            (nuint)IntPtr.Size,
            out nuint bytesRead) && bytesRead == (nuint)IntPtr.Size
            ? unchecked((uint)tag.ToInt64())
            : 0;

    private static uint ReadWow64Tag(SafeKernelHandle process, IntPtr teb64BaseAddress)
    {
        if (!TryResolveWowTebOffset(process, teb64BaseAddress, out int wowTebOffset))
        {
            return 0;
        }

        IntPtr teb32Base = IntPtr.Add(teb64BaseAddress, wowTebOffset);
        IntPtr teb32TagAddress = IntPtr.Add(teb32Base, NtdllNative.Teb32SubProcessTagOffset);
        return Kernel32Native.ReadProcessMemoryUInt32(
            process,
            teb32TagAddress,
            out uint tag,
            sizeof(uint),
            out nuint bytesRead) && bytesRead == sizeof(uint)
            ? tag
            : 0;
    }

    private static bool TryResolveWowTebOffset(SafeKernelHandle process, IntPtr teb64BaseAddress, out int offset)
    {
        if (Kernel32Native.ReadProcessMemoryInt32(
                process,
                IntPtr.Add(teb64BaseAddress, NtdllNative.Teb64WowTebOffsetField),
                out int rawOffset,
                sizeof(int),
                out nuint bytesRead) &&
            bytesRead == sizeof(int) &&
            IsValidWowTebOffset(rawOffset))
        {
            offset = rawOffset;
            return true;
        }

        // 仅在 x64 下允许回退至经典 2 页位移，避免 ARM64 误读
        if (RuntimeInformation.ProcessArchitecture == Architecture.X64)
        {
            offset = NtdllNative.Teb64ToTeb32FallbackOffsetX64;
            return true;
        }

        offset = 0;
        return false;
    }

    internal static bool IsValidWowTebOffset(int offset) =>
        offset != 0 && (offset & 0xFFF) == 0 && Math.Abs(offset) <= MaxWowTebOffsetMagnitude;
}
