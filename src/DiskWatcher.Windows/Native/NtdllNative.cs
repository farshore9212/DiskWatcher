using System.Runtime.InteropServices;

namespace DiskWatcher.Windows.Native;

internal static class NtdllNative
{
    public const int ThreadBasicInformation = 0;
    public const int ProcessCommandLineInformation = 60;

    /// <summary>
    /// 64 位 Windows 10/11 下 TEB.SubProcessTag 的稳定字段偏移；32 位进程对应 0x0F60。
    /// </summary>
    public static readonly int TebSubProcessTagOffset = IntPtr.Size == 8 ? 0x1720 : 0x0F60;

    [StructLayout(LayoutKind.Sequential)]
    public struct CLIENT_ID
    {
        public IntPtr UniqueProcess;
        public IntPtr UniqueThread;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct THREAD_BASIC_INFORMATION
    {
        public int ExitStatus;
        public IntPtr TebBaseAddress;
        public CLIENT_ID ClientId;
        public nuint AffinityMask;
        public int Priority;
        public int BasePriority;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct UNICODE_STRING
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [DllImport("ntdll.dll")]
    public static extern int NtQueryInformationThread(
        SafeKernelHandle threadHandle,
        int threadInformationClass,
        ref THREAD_BASIC_INFORMATION threadInformation,
        int threadInformationLength,
        out int returnLength);

    [DllImport("ntdll.dll")]
    public static extern int NtQueryInformationProcess(
        SafeKernelHandle processHandle,
        int processInformationClass,
        IntPtr processInformation,
        int processInformationLength,
        out int returnLength);
}
