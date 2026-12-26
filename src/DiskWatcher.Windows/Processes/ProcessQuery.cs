using System.Runtime.InteropServices;
using DiskWatcher.Core.Models;
using DiskWatcher.Windows.Native;

namespace DiskWatcher.Windows.Processes;

/// <summary>运行中进程的基本信息。无权读取的字段为 null（创建时间为 0）。</summary>
internal readonly record struct LiveProcess(long StartTimeTicks, string? ExecutablePath, string? CommandLine, bool IsCritical)
{
    public bool IsComplete => StartTimeTicks != 0 && ExecutablePath is not null && CommandLine is not null;

    /// <returns>进程已退出或拒绝访问时，全部字段都为默认值。</returns>
    public static LiveProcess Query(int processId)
    {
        using var handle = Kernel32Native.OpenProcess(Kernel32Native.PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
        if (handle.IsInvalid)
        {
            return default;
        }

        return new LiveProcess(
            Kernel32Native.GetProcessTimes(handle, out long created, out _, out _, out _) ? created : 0,
            ProcessQuery.GetImagePath(handle),
            ProcessQuery.GetCommandLine(handle),
            Kernel32Native.IsProcessCritical(handle, out bool critical) && critical);
    }

    public LiveProcess FillMissing(ProcessStartRecord record) => this with
    {
        StartTimeTicks = StartTimeTicks != 0 ? StartTimeTicks : record.StartedAtUtc.ToFileTime(),
        ExecutablePath = ExecutablePath ?? record.ImagePath,
        CommandLine = CommandLine ?? record.CommandLine
    };
}

/// <summary>通过已打开的进程句柄查询信息，只需要 PROCESS_QUERY_LIMITED_INFORMATION 权限。</summary>
internal static class ProcessQuery
{
    private const int MaxCommandLineBytes = 65536 + 64;

    public static string? GetImagePath(SafeKernelHandle process)
    {
        var buffer = new char[1024];
        uint size = (uint)buffer.Length;
        return Kernel32Native.QueryFullProcessImageNameW(process, 0, buffer, ref size) && size > 0
            ? new string(buffer, 0, (int)size)
            : null;
    }

    /// <summary>用 NtQueryInformationProcess(ProcessCommandLineInformation) 读取，不需要读取目标进程的内存。</summary>
    public static unsafe string? GetCommandLine(SafeKernelHandle process)
    {
        int size = 2048;
        while (size <= MaxCommandLineBytes)
        {
            // 返回的 UNICODE_STRING 指向缓冲区自身，读完之前必须固定
            fixed (byte* pointer = GC.AllocateUninitializedArray<byte>(size))
            {
                int status = NtdllNative.NtQueryInformationProcess(
                    process,
                    NtdllNative.ProcessCommandLineInformation,
                    (IntPtr)pointer,
                    size,
                    out int requiredSize);
                if (status == 0)
                {
                    return ReadUnicodeString((IntPtr)pointer);
                }

                if (requiredSize <= size)
                {
                    return null;
                }

                size = requiredSize;
            }
        }

        return null;
    }

    private static string? ReadUnicodeString(IntPtr address)
    {
        var value = Marshal.PtrToStructure<NtdllNative.UNICODE_STRING>(address);
        return value.Length > 0 && value.Buffer != IntPtr.Zero
            ? Marshal.PtrToStringUni(value.Buffer, value.Length / sizeof(char)).Trim()
            : null;
    }
}
