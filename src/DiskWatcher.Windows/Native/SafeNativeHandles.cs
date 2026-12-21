using Microsoft.Win32.SafeHandles;

namespace DiskWatcher.Windows.Native;

internal sealed class SafeKernelHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public SafeKernelHandle() : base(ownsHandle: true) { }

    protected override bool ReleaseHandle() => Kernel32Native.CloseHandle(handle);
}

internal sealed class SafeScmHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public SafeScmHandle() : base(ownsHandle: true) { }

    protected override bool ReleaseHandle() => Advapi32Native.CloseServiceHandle(handle);
}

internal sealed class SafeFindVolumeHandle : SafeHandleMinusOneIsInvalid
{
    public SafeFindVolumeHandle() : base(ownsHandle: true) { }

    protected override bool ReleaseHandle() => Kernel32Native.FindVolumeClose(handle);
}
