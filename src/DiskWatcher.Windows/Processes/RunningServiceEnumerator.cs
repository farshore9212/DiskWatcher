using System.Runtime.InteropServices;
using DiskWatcher.Core.Diagnostics;
using DiskWatcher.Windows.Native;

namespace DiskWatcher.Windows.Processes;

/// <summary>从服务控制管理器读取全部正在运行的 Win32 服务及其所在进程。</summary>
internal static class RunningServiceEnumerator
{
    private const int InitialBufferSize = 64 * 1024;
    private const int MaxBufferSize = 4 * 1024 * 1024;

    /// <returns>发生错误时返回已经读到的部分。</returns>
    public static List<WindowsServiceCatalog.ServiceEntry> Enumerate(IDiagnosticsSink? diagnostics)
    {
        var services = new List<WindowsServiceCatalog.ServiceEntry>();
        using var manager = Advapi32Native.OpenSCManagerW(null, null, Advapi32Native.SC_MANAGER_ENUMERATE_SERVICE);
        if (manager.IsInvalid)
        {
            diagnostics?.Log(DiagnosticSeverity.Warning, "ServiceCatalog", $"OpenSCManagerW 失败 (Win32={Marshal.GetLastWin32Error()})。");
            return services;
        }

        var buffer = new byte[InitialBufferSize];
        uint resumeHandle = 0;
        while (true)
        {
            // 服务很多时一次取不完，凭 resumeHandle 分批继续
            int error = ReadBatch(manager, buffer, ref resumeHandle, services, out int added, out uint remainingBytes);
            if (error is not (0 or Advapi32Native.ERROR_MORE_DATA))
            {
                diagnostics?.Log(DiagnosticSeverity.Warning, "ServiceCatalog", $"EnumServicesStatusExW 失败 (Win32={error})。");
                return services;
            }

            if (error == 0)
            {
                return services;
            }

            if (added == 0)
            {
                // 缓冲区连一条记录都放不下，按系统给出的大小扩容
                if (remainingBytes <= buffer.Length || remainingBytes > MaxBufferSize)
                {
                    return services;
                }

                buffer = new byte[remainingBytes + 4096];
            }
        }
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

            var records = new ReadOnlySpan<Advapi32Native.ENUM_SERVICE_STATUS_PROCESS>(pointer, (int)returned);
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
