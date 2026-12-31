using System.Runtime.InteropServices;
using DiskWatcher.Core.Diagnostics;
using DiskWatcher.Windows.Native;

namespace DiskWatcher.Windows.Processes;

/// <summary>从服务控制管理器读取全部正在运行的 Win32 服务及其所在进程。</summary>
internal static class RunningServiceEnumerator
{
    private const int InitialBufferSize = 64 * 1024;
    private const int MaxBufferSize = 4 * 1024 * 1024;
    private const int MaxPages = 64;

    /// <returns>完整读取所有正在运行的服务时返回 true；SCM 不可用或中途失败时返回 false，避免覆盖既有目录。</returns>
    public static bool TryEnumerate(IDiagnosticsSink? diagnostics, out List<WindowsServiceCatalog.ServiceEntry> services)
    {
        services = [];
        using var manager = Advapi32Native.OpenSCManagerW(null, null, Advapi32Native.SC_MANAGER_ENUMERATE_SERVICE);
        if (manager.IsInvalid)
        {
            diagnostics?.Log(DiagnosticSeverity.Warning, "ServiceCatalog", $"OpenSCManagerW 失败 (Win32={Marshal.GetLastWin32Error()})。");
            return false;
        }

        var buffer = new byte[InitialBufferSize];
        uint resumeHandle = 0;
        for (int page = 0; page < MaxPages; page++)
        {
            // 服务很多时一次取不完，凭 resumeHandle 分批继续
            int error = ReadBatch(manager, buffer, ref resumeHandle, services, out int added, out uint remainingBytes);
            if (error == 0)
            {
                return true;
            }

            if (error != Advapi32Native.ERROR_MORE_DATA)
            {
                diagnostics?.Log(DiagnosticSeverity.Warning, "ServiceCatalog", $"EnumServicesStatusExW 失败 (Win32={error})。");
                return false;
            }

            if (added == 0)
            {
                // 缓冲区连一条记录都放不下，按系统给出的大小扩容
                if (remainingBytes <= buffer.Length || remainingBytes > MaxBufferSize)
                {
                    return false;
                }

                buffer = new byte[remainingBytes + 4096];
            }
        }

        diagnostics?.Log(DiagnosticSeverity.Warning, "ServiceCatalog", $"EnumServicesStatusExW 超过最大分页上限 ({MaxPages})，保留旧服务目录。");
        return false;
    }

    private static unsafe int ReadBatch(
        SafeScmHandle manager,
        byte[] buffer,
        ref uint resumeHandle,
        List<WindowsServiceCatalog.ServiceEntry> services,
        out int count,
        out uint remainingBytes)
    {
        // 记录中的名称是指向同一缓冲区的指针，读完之前缓冲区必须固定
        fixed (byte* pointer = buffer)
        {
            bool completed = Advapi32Native.EnumServicesStatusExW(
                manager,
                Advapi32Native.SC_ENUM_PROCESS_INFO,
                Advapi32Native.SERVICE_WIN32,
                Advapi32Native.SERVICE_ACTIVE,
                (IntPtr)pointer,
                (uint)buffer.Length,
                out remainingBytes,
                out uint returned,
                ref resumeHandle,
                null);
            int error = completed ? 0 : Marshal.GetLastWin32Error();
            if (!completed && error != Advapi32Native.ERROR_MORE_DATA)
            {
                count = 0;
                return error;
            }

            int maxRecords = buffer.Length / Marshal.SizeOf<Advapi32Native.ENUM_SERVICE_STATUS_PROCESS>();
            int safeReturned = (int)Math.Min(returned, (uint)maxRecords);
            var records = new ReadOnlySpan<Advapi32Native.ENUM_SERVICE_STATUS_PROCESS>(pointer, safeReturned);
            foreach (ref readonly var record in records)
            {
                string? name = Marshal.PtrToStringUni(record.lpServiceName);
                int processId = (int)record.ServiceStatusProcess.dwProcessId;
                if (processId > 0 && !string.IsNullOrWhiteSpace(name))
                {
                    services.Add(new WindowsServiceCatalog.ServiceEntry(name, Marshal.PtrToStringUni(record.lpDisplayName) ?? name, processId));
                }
            }

            count = records.Length;
            return error;
        }
    }
}
