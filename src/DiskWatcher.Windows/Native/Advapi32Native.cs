using System.Runtime.InteropServices;

namespace DiskWatcher.Windows.Native;

internal static class Advapi32Native
{
    public const uint SC_MANAGER_ENUMERATE_SERVICE = 0x0004;
    public const int SC_ENUM_PROCESS_INFO = 0;
    public const uint SERVICE_WIN32 = 0x00000030;
    public const uint SERVICE_ACTIVE = 0x00000001;
    public const int ERROR_MORE_DATA = 234;

    public const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
    public const uint TOKEN_QUERY = 0x0008;
    public const uint SE_PRIVILEGE_ENABLED = 0x00000002;

    public const int TagInfoLevelNameFromTag = 1;

    [StructLayout(LayoutKind.Sequential)]
    public struct SERVICE_STATUS_PROCESS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
        public uint dwProcessId;
        public uint dwServiceFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ENUM_SERVICE_STATUS_PROCESS
    {
        public IntPtr lpServiceName;
        public IntPtr lpDisplayName;
        public SERVICE_STATUS_PROCESS ServiceStatusProcess;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct TAG_INFO_NAME_FROM_TAG
    {
        public uint ProcessId;
        public uint ServiceTag;
        public uint TagType;
        public IntPtr Name;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct LUID_AND_ATTRIBUTES
    {
        public LUID Luid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct TOKEN_PRIVILEGES
    {
        public uint PrivilegeCount;
        public LUID_AND_ATTRIBUTES Privileges;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Unicode)]
    private delegate uint QueryTagInformationDelegate(
        IntPtr pszServerName,
        int eInfoLevel,
        ref TAG_INFO_NAME_FROM_TAG pTagInfo);

    private static readonly Lazy<QueryTagInformationDelegate?> QueryTagInformationFunc = new(ResolveQueryTagInformation);

    private static QueryTagInformationDelegate? ResolveQueryTagInformation()
    {
        // Windows 8.1 / 10 / 11 优先从 sechost.dll 加载，回退至 advapi32.dll
        foreach (string dllName in new[] { "sechost.dll", "advapi32.dll" })
        {
            if (NativeLibrary.TryLoad(dllName, out var moduleHandle))
            {
                if (NativeLibrary.TryGetExport(moduleHandle, "I_QueryTagInformation", out var procAddress))
                {
                    return Marshal.GetDelegateForFunctionPointer<QueryTagInformationDelegate>(procAddress);
                }

                NativeLibrary.Free(moduleHandle);
            }
        }

        return null;
    }

    /// <summary>
    /// 通过 Windows 未公开但稳定的服务标签查询接口（资源监视器同款机制）将 (PID, SubProcessTag) 映射为具体服务名。
    /// </summary>
    public static string? TryQueryServiceNameFromTag(int processId, uint serviceTag)
    {
        if (processId <= 0 || serviceTag == 0)
        {
            return null;
        }

        var fn = QueryTagInformationFunc.Value;
        if (fn is null)
        {
            return null;
        }

        var query = new TAG_INFO_NAME_FROM_TAG
        {
            ProcessId = unchecked((uint)processId),
            ServiceTag = serviceTag
        };

        try
        {
            uint status = fn(IntPtr.Zero, TagInfoLevelNameFromTag, ref query);
            if (status == 0 && query.Name != IntPtr.Zero)
            {
                try
                {
                    return Marshal.PtrToStringUni(query.Name);
                }
                finally
                {
                    Kernel32Native.LocalFree(query.Name);
                }
            }
        }
        catch
        {
            // 受保护服务或瞬态线程安全忽略
        }

        return null;
    }

    /// <summary>
    /// 尝试启用 SeDebugPrivilege 并严格校验 GetLastWin32Error() == 0（避免 ERROR_NOT_ALL_ASSIGNED 误判成功）。
    /// </summary>
    public static bool TryEnableDebugPrivilege(out int win32Error)
    {
        win32Error = 0;

        if (!OpenProcessToken(
                Kernel32Native.GetCurrentProcess(),
                TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY,
                out var tokenHandle) || tokenHandle.IsInvalid)
        {
            win32Error = Marshal.GetLastWin32Error();
            tokenHandle?.Dispose();
            return false;
        }

        using (tokenHandle)
        {
            if (!LookupPrivilegeValueW(null, "SeDebugPrivilege", out var luid))
            {
                win32Error = Marshal.GetLastWin32Error();
                return false;
            }

            var privileges = new TOKEN_PRIVILEGES
            {
                PrivilegeCount = 1,
                Privileges = new LUID_AND_ATTRIBUTES
                {
                    Luid = luid,
                    Attributes = SE_PRIVILEGE_ENABLED
                }
            };

            bool adjusted = AdjustTokenPrivileges(tokenHandle, false, ref privileges, 0, IntPtr.Zero, IntPtr.Zero);
            win32Error = Marshal.GetLastWin32Error();
            return adjusted && win32Error == 0;
        }
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern SafeScmHandle OpenSCManagerW(
        string? lpMachineName,
        string? lpDatabaseName,
        uint dwDesiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool EnumServicesStatusExW(
        SafeScmHandle hSCManager,
        int infoLevel,
        uint dwServiceType,
        uint dwServiceState,
        IntPtr lpServices,
        uint cbBufSize,
        out uint pcbBytesNeeded,
        out uint lpServicesReturned,
        ref uint lpResumeHandle,
        string? pszGroupName);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CloseServiceHandle(IntPtr hSCObject);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool OpenProcessToken(
        IntPtr processHandle,
        uint desiredAccess,
        out SafeKernelHandle tokenHandle);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool LookupPrivilegeValueW(
        string? lpSystemName,
        string lpName,
        out LUID lpLuid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool AdjustTokenPrivileges(
        SafeKernelHandle tokenHandle,
        [MarshalAs(UnmanagedType.Bool)] bool disableAllPrivileges,
        ref TOKEN_PRIVILEGES newState,
        uint bufferLength,
        IntPtr previousState,
        IntPtr returnLength);
}
