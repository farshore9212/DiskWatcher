using System.Diagnostics;
using System.ServiceProcess;
using DiskWatcher.Core.Models;
using DiskWatcher.Windows.Actions;
using DiskWatcher.Windows.Disks;
using DiskWatcher.Windows.Processes;
using Xunit;
using Xunit.Abstractions;

namespace DiskWatcher.Windows.Tests;

public sealed class ProcessAndServiceTests(ITestOutputHelper output)
{
    [ElevatedFact]
    public void Topology_ReadsDiskCapacityWithoutReadAccess()
    {
        var disks = new WindowsDiskTopologyProvider().GetDisks();

        Assert.NotEmpty(disks);
        foreach (var disk in disks)
        {
            output.WriteLine($"{disk.DisplayTitle}: {disk.SizeBytes / 1e9:0.0} GB, {disk.BusType}, 卷 {disk.Volumes.Count} 个");
        }

        string systemDrive = Path.GetPathRoot(Environment.SystemDirectory)!.TrimEnd('\\');
        var systemDisk = disks.Single(d => d.Volumes.Any(v => v.DriveLetter == systemDrive));
        Assert.True(systemDisk.SizeBytes >= new DriveInfo(systemDrive).TotalSize);
    }

    [ElevatedFact]
    public void Resolve_LoadsFileDescriptionInBackground()
    {
        using var resolver = new WindowsProcessMetadataResolver();
        using var resolved = new ManualResetEventSlim();
        resolver.FileDescriptionResolved += (_, _) => resolved.Set();
        int explorerLike = Process.GetProcessesByName("services").Single().Id;

        var first = resolver.Resolve(explorerLike, 0);
        Assert.Equal("services.exe", first.ProcessName, ignoreCase: true);
        Assert.False(first.CanBeTerminated);

        Assert.True(resolved.Wait(TimeSpan.FromSeconds(20)));
        Assert.False(string.IsNullOrWhiteSpace(resolver.Resolve(explorerLike, 0).FileDescription));
    }

    [ElevatedFact]
    public void Resolve_IdentifiesProcessThatAlreadyExited()
    {
        using var resolver = new WindowsProcessMetadataResolver();
        string cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        int processId;
        using (var process = Process.Start(new ProcessStartInfo(cmd, "/c exit 0") { UseShellExecute = false, CreateNoWindow = true })!)
        {
            processId = process.Id;
            process.WaitForExit();
        }

        resolver.NotifyProcessStarted(new ProcessStartRecord(processId, Environment.ProcessId, "cmd.exe", cmd, "cmd /c exit 0", DateTimeOffset.UtcNow));
        resolver.NotifyProcessStopped(processId);
        var identity = resolver.Resolve(processId, 0);

        Assert.Equal(("cmd.exe", cmd, "cmd /c exit 0"), (identity.ProcessName, identity.ExecutablePath, identity.CommandLine));
        Assert.NotEqual(0, identity.ProcessStartTimeTicks);
    }

    [ElevatedFact]
    public void SharedServiceHosts_CannotBeTerminated()
    {
        var catalog = new WindowsServiceCatalog();
        using var resolver = new WindowsProcessMetadataResolver(catalog);
        var hosts = Process.GetProcessesByName("svchost").Select(p => p.Id).ToArray();
        var shared = hosts.Where(id => catalog.GetHostedServices(id).Count > 1).ToArray();

        foreach (int id in hosts)
        {
            var identity = resolver.Resolve(id, 0);
            if (identity.IsSharedServiceHost || identity.IsCriticalSystemProcess)
            {
                output.WriteLine($"PID {id}: critical={identity.IsCriticalSystemProcess}, shared={identity.SharedHostServices}, {identity.DisplayName}");
            }
        }

        Assert.NotEmpty(shared); // RpcSs 与 RpcEptMapper 始终共享宿主
        Assert.All(shared, id => Assert.False(resolver.Resolve(id, 0).CanBeTerminated));
    }

    [ElevatedFact]
    public void TerminateProcess_KillsOnlyTheExactProcess()
    {
        var catalog = new WindowsServiceCatalog();
        var actions = new WindowsProcessActionService(catalog);
        using var resolver = new WindowsProcessMetadataResolver(catalog);
        using var child = Process.Start(new ProcessStartInfo("ping.exe", "-n 120 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true })!;
        try
        {
            var identity = resolver.Resolve(child.Id, 0);
            Assert.True(identity.CanBeTerminated);

            Assert.False(actions.TerminateProcess(identity with { ProcessStartTimeTicks = identity.ProcessStartTimeTicks - 1 }).Success);
            Assert.False(actions.TerminateProcess(identity with { ProcessName = "notepad.exe" }).Success);
            Assert.False(actions.TerminateProcess(identity with { SharedHostServices = "A, B" }).Success);
            Assert.False(child.HasExited);

            var result = actions.TerminateProcess(identity);
            Assert.True(result.Success, result.Message);
            Assert.True(child.WaitForExit(10_000));
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill();
            }
        }

        Assert.False(actions.TerminateProcess(new ProcessIdentity
        {
            ProcessId = 0x7FFFFFFC,
            ProcessName = "gone.exe",
            Category = ProcessCategory.Application
        }).Success);
    }

    [DisposableMachineFact]
    public async Task RestartService_BringsRunningDependentsBack()
    {
        var actions = new WindowsProcessActionService(new WindowsServiceCatalog());
        const string service = "Winmgmt";
        var dependents = await actions.GetActiveDependentServicesAsync(service);
        output.WriteLine($"{service} 的运行中依赖服务：{string.Join(", ", dependents.Select(d => d.ServiceName))}");

        var result = await actions.RestartServiceAsync(service);
        output.WriteLine(result.Message);

        Assert.True(result.Success, result.Message);
        Assert.All(dependents.Select(d => d.ServiceName).Append(service), name =>
        {
            using var controller = new ServiceController(name);
            Assert.Equal(ServiceControllerStatus.Running, controller.Status);
        });
    }
}
