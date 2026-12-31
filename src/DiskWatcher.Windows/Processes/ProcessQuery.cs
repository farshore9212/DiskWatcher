using System.Buffers;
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

    private static readonly long MaxStartTimeSkewTicks = TimeSpan.FromSeconds(5).Ticks;

    public LiveProcess FillMissing(ProcessStartRecord record)
    {
        // 若实时进程已有明确创建时间或映像路径，必须确认 ETW 启动记录属于同一个进程，防止将复用前旧进程的命令行错误拼接上来
        if (StartTimeTicks != 0)
        {
            long recordedTicks = record.StartedAtUtc.ToFileTime();
            if (Math.Abs(StartTimeTicks - recordedTicks) > MaxStartTimeSkewTicks)
            {
                return this;
            }

            if (!string.IsNullOrWhiteSpace(ExecutablePath) &&
                !string.IsNullOrWhiteSpace(record.ImageName) &&
                !string.Equals(Path.GetFileName(ExecutablePath), Path.GetFileName(record.ImageName), StringComparison.OrdinalIgnoreCase))
            {
                return this;
            }
        }

        return this with
        {
            StartTimeTicks = StartTimeTicks != 0 ? StartTimeTicks : record.StartedAtUtc.ToFileTime(),
            ExecutablePath = ExecutablePath ?? record.ImagePath,
            CommandLine = CommandLine ?? record.CommandLine
        };
    }
}

/// <summary>通过已打开的进程句柄查询信息，只需要 PROCESS_QUERY_LIMITED_INFORMATION 权限。</summary>
internal static class ProcessQuery
{
    private const int InitialImagePathChars = 1024;
    private const int MaxImagePathChars = 32768;
    private const int MaxCommandLineBytes = 65536 + 64;

    public static string? GetImagePath(SafeKernelHandle process)
    {
        int capacity = InitialImagePathChars;
        while (capacity <= MaxImagePathChars)
        {
            char[] buffer = ArrayPool<char>.Shared.Rent(capacity);
            try
            {
                uint size = (uint)buffer.Length;
                if (Kernel32Native.QueryFullProcessImageNameW(process, 0, buffer, ref size))
                {
                    return size > 0 ? new string(buffer, 0, (int)size) : null;
                }

                if (Marshal.GetLastWin32Error() != Kernel32Native.ERROR_INSUFFICIENT_BUFFER)
                {
                    return null;
                }
            }
            finally
            {
                ArrayPool<char>.Shared.Return(buffer);
            }

            capacity *= 2;
        }

        return null;
    }

    /// <summary>用 NtQueryInformationProcess(ProcessCommandLineInformation) 读取，不需要读取目标进程的内存。</summary>
    public static unsafe string? GetCommandLine(SafeKernelHandle process)
    {
        int size = 2048;
        while (size <= MaxCommandLineBytes)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(size);
            try
            {
                // 返回的 UNICODE_STRING 指向缓冲区自身，读完之前必须固定；归还时必须清零以防命令行凭据残留在池中
                fixed (byte* pointer = buffer)
                {
                    int status = NtdllNative.NtQueryInformationProcess(
                        process,
                        NtdllNative.ProcessCommandLineInformation,
                        (IntPtr)pointer,
                        size,
                        out int requiredSize);
                    if (status == 0)
                    {
                        return ReadUnicodeStringBounded((IntPtr)pointer, size);
                    }

                    if (requiredSize <= size)
                    {
                        return null;
                    }

                    size = requiredSize;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
        }

        return null;
    }

    private static string? ReadUnicodeStringBounded(IntPtr baseAddress, int bufferLength)
    {
        if (bufferLength < Marshal.SizeOf<NtdllNative.UNICODE_STRING>())
        {
            return null;
        }

        var value = Marshal.PtrToStructure<NtdllNative.UNICODE_STRING>(baseAddress);
        if (!IsUnicodeStringWithinBuffer(value, (nuint)baseAddress.ToInt64(), bufferLength))
        {
            return null;
        }

        string text = Marshal.PtrToStringUni(value.Buffer, value.Length / sizeof(char));
        int nul = text.IndexOf('\0');
        if (nul >= 0)
        {
            text = text[..nul];
        }

        text = text.Trim();
        return text.Length > 0 ? text : null;
    }

    /// <summary>严格校验 UNICODE_STRING.Buffer 与 Length 完全落在结构体尾部之后的已分配缓冲区边界内，防止越界或头部重叠读取。</summary>
    internal static bool IsUnicodeStringWithinBuffer(NtdllNative.UNICODE_STRING value, nuint bufferBase, int bufferLength)
    {
        int headerSize = Marshal.SizeOf<NtdllNative.UNICODE_STRING>();
        if (bufferLength <= headerSize || value.Length == 0 || (value.Length & 1) != 0 || value.Buffer == IntPtr.Zero)
        {
            return false;
        }

        nuint minStart = unchecked(bufferBase + (nuint)headerSize);
        nuint start = unchecked((nuint)value.Buffer.ToInt64());
        nuint end = unchecked(bufferBase + (nuint)bufferLength);
        if (end < bufferBase || minStart < bufferBase || start < minStart || start > end)
        {
            return false;
        }

        return value.Length <= end - start;
    }
}
