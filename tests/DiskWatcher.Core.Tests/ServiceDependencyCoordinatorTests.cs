using DiskWatcher.Core.Services;
using Xunit;

namespace DiskWatcher.Core.Tests;

public sealed class ServiceDependencyCoordinatorTests
{
    /// <summary>模拟 SCM：服务仍有运行中的依赖方时拒绝停止；所依赖的服务未运行时拒绝启动。</summary>
    private sealed class FakeServices : IServiceControlClient
    {
        private readonly Dictionary<string, string[]> _dependsOn = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _running = new(StringComparer.OrdinalIgnoreCase);

        public List<string> Log { get; } = [];
        public HashSet<string> FailToStop { get; } = [];
        public HashSet<string> FailToStart { get; } = [];
        public HashSet<string> Protected { get; } = [];

        public FakeServices Add(string name, bool running, params string[] dependsOn)
        {
            _dependsOn[name] = dependsOn;
            if (running) _running.Add(name);
            return this;
        }

        public string[] Running => _running.Order(StringComparer.Ordinal).ToArray();

        public bool IsStopped(string serviceName) => !_running.Contains(serviceName);
        public bool CanStop(string serviceName) => !Protected.Contains(serviceName);
        public string GetDisplayName(string serviceName) => $"{serviceName} 服务";

        public IReadOnlyList<string> GetDependentServices(string serviceName) =>
            _dependsOn.Where(kv => kv.Value.Contains(serviceName)).Select(kv => kv.Key).ToArray();

        public void Stop(string serviceName)
        {
            if (FailToStop.Contains(serviceName)) throw new InvalidOperationException("等待服务停止超过 15 秒");
            if (GetDependentServices(serviceName).Any(_running.Contains)) throw new InvalidOperationException("仍有依赖服务在运行");
            _running.Remove(serviceName);
            Log.Add($"-{serviceName}");
        }

        public void Start(string serviceName)
        {
            if (FailToStart.Contains(serviceName)) throw new InvalidOperationException("拒绝访问");
            if (!_dependsOn[serviceName].All(_running.Contains)) throw new InvalidOperationException("所依赖的服务未运行");
            _running.Add(serviceName);
            Log.Add($"+{serviceName}");
        }
    }

    // Base ← Mid ← Leaf，Base ← Side；Idle 依赖 Base 但本来就没有运行
    private static FakeServices CreateChain() => new FakeServices()
        .Add("Base", running: true)
        .Add("Mid", running: true, "Base")
        .Add("Leaf", running: true, "Mid", "Base")
        .Add("Side", running: true, "Base")
        .Add("Idle", running: false, "Base")
        .Add("Unrelated", running: true);

    [Fact]
    public void GetActiveDependents_ListsRunningOnesOuterFirst()
    {
        var dependents = new ServiceDependencyCoordinator(CreateChain()).GetActiveDependents("Base");

        Assert.Equal(["Leaf", "Mid", "Side"], dependents.Select(d => d.ServiceName));
        Assert.Equal("Leaf 服务", dependents[0].DisplayName);
    }

    [Fact]
    public void Restart_RestoresDependentsInReverseOrder()
    {
        var services = CreateChain();
        string[] before = services.Running;

        var result = new ServiceDependencyCoordinator(services).Restart("Base");

        Assert.True(result.Success, result.Message);
        Assert.Equal(before, services.Running);
        Assert.Equal(["-Leaf", "-Mid", "-Side", "-Base", "+Base", "+Side", "+Mid", "+Leaf"], services.Log);
    }

    [Fact]
    public void Restart_ReportsDependentsThatCouldNotBeRestored()
    {
        var services = CreateChain();
        services.FailToStart.Add("Side");

        var result = new ServiceDependencyCoordinator(services).Restart("Base");

        Assert.False(result.Success);
        Assert.Contains("Side", result.Message);
        Assert.Equal(["Base", "Leaf", "Mid", "Unrelated"], services.Running);
    }

    [Fact]
    public void Restart_ReportsStoppedDependentsWhenServiceDoesNotComeBack()
    {
        var services = CreateChain();
        services.FailToStart.Add("Base");

        var result = new ServiceDependencyCoordinator(services).Restart("Base");

        Assert.False(result.Success);
        Assert.Contains("重新启动失败", result.Message);
        Assert.Contains("Leaf", result.Message);
    }

    [Theory]
    [InlineData("Mid")]
    [InlineData("Base")]
    public void WhenAnyStopFails_AlreadyStoppedDependentsAreRestored(string failing)
    {
        var services = CreateChain();
        services.FailToStop.Add(failing);
        string[] before = services.Running;
        var coordinator = new ServiceDependencyCoordinator(services);

        foreach (var operation in new[] { coordinator.Stop, new Func<string, Core.Interfaces.ActionResult>(coordinator.Restart) })
        {
            var result = operation("Base");
            Assert.False(result.Success);
            Assert.Contains(failing, result.Message);
            Assert.Equal(before, services.Running);
        }
    }

    [Fact]
    public void Stop_StopsDependentsAndSaysSo()
    {
        var services = CreateChain();

        var result = new ServiceDependencyCoordinator(services).Stop("Base");

        Assert.True(result.Success);
        Assert.Contains("Leaf", result.Message);
        Assert.Equal(["Unrelated"], services.Running);
    }

    [Fact]
    public void ProtectedService_IsNeverTouched()
    {
        var services = CreateChain();
        services.Protected.Add("Base");
        var coordinator = new ServiceDependencyCoordinator(services);

        Assert.False(coordinator.Stop("Base").Success);
        Assert.False(coordinator.Restart("Base").Success);
        Assert.Empty(services.Log);
    }

    [Fact]
    public void ProtectedDependent_AbortsBeforeStoppingAnyService()
    {
        var services = CreateChain();
        services.Protected.Add("Mid");
        var coordinator = new ServiceDependencyCoordinator(services);

        var stopResult = coordinator.Stop("Base");
        var restartResult = coordinator.Restart("Base");

        Assert.False(stopResult.Success);
        Assert.Contains("Mid", stopResult.Message);
        Assert.False(restartResult.Success);
        Assert.Contains("Mid", restartResult.Message);
        // 前置校验发现不可停止的依赖服务时，连外层 Leaf 也不应被提前停止
        Assert.Empty(services.Log);
    }
}
