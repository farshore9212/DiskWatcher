using System.Runtime.InteropServices;

namespace DiskWatcher.App.Infrastructure;

/// <summary>
/// 保证整台计算机上只运行一个 DiskWatcher：ETW 会话名是全系统唯一的，第二个实例会停掉第一个实例的会话。
/// 重复启动时通知同一登录会话中的已有实例，让它把窗口带到前台。
/// </summary>
internal sealed class SingleInstanceGuard : IDisposable
{
    private const string MutexName = @"Global\DiskWatcher.SingleInstance";
    private const string ActivateEventName = @"Local\DiskWatcher.Activate";
    private const int AnyProcess = -1; // ASFW_ANY

    private readonly Mutex _mutex;
    private readonly EventWaitHandle? _activateEvent;
    private RegisteredWaitHandle? _activateRegistration;

    private SingleInstanceGuard(Mutex mutex, EventWaitHandle? activateEvent)
    {
        _mutex = mutex;
        _activateEvent = activateEvent;
    }

    /// <summary>尝试成为唯一实例；已有实例在运行时返回 null。</summary>
    public static SingleInstanceGuard? TryAcquire()
    {
        Mutex mutex;
        try
        {
            // 只依靠互斥体是否存在来判断，不获取所有权，因此无需在同一线程上释放；进程崩溃时系统会自动清理
            mutex = new Mutex(initiallyOwned: false, MutexName, out bool createdNew);
            if (!createdNew)
            {
                mutex.Dispose();
                return null;
            }
        }
        catch (UnauthorizedAccessException)
        {
            // 由其他用户的实例创建，无权打开，同样说明已有实例在运行
            return null;
        }

        // 局部激活事件仅用于唤起已有窗口；若命名对象被同会话低权限进程抢占，降级为不支持重复唤起，但不阻止主实例启动，也不泄漏互斥体
        EventWaitHandle? activateEvent = null;
        try
        {
            activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
        {
            activateEvent = null;
        }
        catch
        {
            mutex.Dispose();
            throw;
        }

        return new SingleInstanceGuard(mutex, activateEvent);
    }

    /// <summary>请求已有实例显示窗口。</summary>
    /// <returns>已有实例属于其他登录会话、无法通知时返回 false。</returns>
    public static bool SignalExistingInstance()
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(ActivateEventName, out var activateEvent))
            {
                return false;
            }

            using (activateEvent)
            {
                // 系统只允许前台进程转让前台权限；当前进程刚由用户启动，因此可以授权给已有实例
                AllowSetForegroundWindow(AnyProcess);
                return activateEvent.Set();
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
        {
            return false;
        }
    }

    /// <summary>注册重复启动时的回调，在线程池线程上触发。</summary>
    public void OnActivationRequested(Action callback)
    {
        if (_activateEvent is null)
        {
            return;
        }

        _activateRegistration = ThreadPool.RegisterWaitForSingleObject(
            _activateEvent,
            (_, _) => callback(),
            state: null,
            Timeout.Infinite,
            executeOnlyOnce: false);
    }

    public void Dispose()
    {
        _activateRegistration?.Unregister(null);
        _activateEvent?.Dispose();
        _mutex.Dispose();
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int processId);
}
