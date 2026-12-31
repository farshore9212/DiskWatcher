using System.Runtime.InteropServices;

namespace DiskWatcher.Windows.Native;

internal static class NtdllNative
{
    public const int ThreadBasicInformation = 0;
    public const int ProcessWow64Information = 26;
    public const int ProcessCommandLineInformation = 60;

    /// <summary>
    /// 64 位 Windows 10/11 下 TEB.SubProcessTag 的稳定字段偏移；32 位进程对应 0x0F60。
    /// </summary>
    public static readonly int TebSubProcessTagOffset = IntPtr.Size == 8 ? 0x1720 : 0x0F60;

    /// <summary>64 位 TEB (TEB64) 中 WowTebOffset 字段偏移，指示 TEB32 相对 TEB64 的有符号字节位移。</summary>
    public const int Teb64WowTebOffsetField = 0x180C;

    /// <summary>x64 下 WowTebOffset 不可读时的兜底偏移（TEB32 紧跟在 2 页 8 KB 的 TEB64 之后）。</summary>
    public const int Teb64ToTeb32FallbackOffsetX64 = 0x2000;

    /// <summary>32 位 TEB (TEB32) 中 SubProcessTag 的字段偏移。</summary>
    public const int Teb32SubProcessTagOffset = 0x0F60;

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

    public static bool TryIsWow64Process(SafeKernelHandle processHandle)
    {
        if (IntPtr.Size != 8)
        {
            return false;
        }

        int status = NtQueryInformationProcess(
            processHandle,
            ProcessWow64Information,
            out IntPtr wow64Peb,
            IntPtr.Size,
            out _);
        return status == 0 && wow64Peb != IntPtr.Zero;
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

    [DllImport("ntdll.dll")]
    public static extern int NtQueryInformationProcess(
        SafeKernelHandle processHandle,
        int processInformationClass,
        out IntPtr processInformation,
        int processInformationLength,
        out int returnLength);
}
