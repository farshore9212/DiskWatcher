using System.Runtime.InteropServices;
using DiskWatcher.Windows.Native;

namespace DiskWatcher.Windows.Processes;

/// <summary>
/// 读取线程所属服务的标签（TEB.SubProcessTag）。共享 svchost.exe 为每个服务的线程写入各自的标签，凭它可以分辨 I/O 来自哪个服务。
/// </summary>
internal static class ThreadServiceTag
{
    /// <returns>线程已退出、进程受保护或线程不属于任何服务时返回 0。</returns>
    public static uint TryRead(int processId, int threadId)
    {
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
        if (status != 0 || information.TebBaseAddress == IntPtr.Zero)
        {
            return 0;
        }

        using var process = Kernel32Native.OpenProcess(
            Kernel32Native.PROCESS_VM_READ | Kernel32Native.PROCESS_QUERY_LIMITED_INFORMATION,
            false,
            processId);
        if (process.IsInvalid)
        {
            return 0;
        }

        return Kernel32Native.ReadProcessMemory(
                   process,
                   IntPtr.Add(information.TebBaseAddress, NtdllNative.TebSubProcessTagOffset),
                   out IntPtr tag,
                   (nuint)IntPtr.Size,
                   out nuint bytesRead) && bytesRead == (nuint)IntPtr.Size
            ? unchecked((uint)tag.ToInt64())
            : 0;
    }
}
