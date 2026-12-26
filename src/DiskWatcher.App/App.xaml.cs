using System.Windows;
using System.Windows.Threading;
using DiskWatcher.App.Infrastructure;
using DiskWatcher.App.Views;
using DiskWatcher.Core.Diagnostics;
using DiskWatcher.Core.Engine;
using DiskWatcher.Presentation.ViewModels;
using DiskWatcher.Windows.Actions;
using DiskWatcher.Windows.Disks;
using DiskWatcher.Windows.Etw;
using DiskWatcher.Windows.Processes;

namespace DiskWatcher.App;

public sealed partial class App : Application, IDisposable
{
    private const string ProductName = "DiskWatcher";

    private readonly DiagnosticsLogBuffer _diagnostics = new(capacity: 500);
    private readonly HashSet<string> _reportedErrors = [];
    private SingleInstanceGuard? _instanceGuard;
    private MainViewModel? _mainViewModel;
    private bool _isErrorDialogOpen;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _instanceGuard = SingleInstanceGuard.TryAcquire();
        if (_instanceGuard is null)
        {
            if (!SingleInstanceGuard.SignalExistingInstance())
            {
                MessageBox.Show(
                    "DiskWatcher 已在本机的其他用户会话中运行。ETW 内核会话同一时间只能由一个实例使用，请先关闭那个实例。",
                    ProductName,
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }

            Shutdown();
            return;
        }

        AppDomain.CurrentDomain.ProcessExit += (_, _) => Dispose();
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        _diagnostics.Info("App", $"DiskWatcher 启动（PID={Environment.ProcessId}，.NET {Environment.Version}）。");

        var topologyProvider = new WindowsDiskTopologyProvider(_diagnostics);
        var ioMonitor = new EtwDiskIoMonitor(_diagnostics);
        var serviceCatalog = new WindowsServiceCatalog(_diagnostics);
        var metadataResolver = new WindowsProcessMetadataResolver(serviceCatalog, _diagnostics);
        var actionService = new WindowsProcessActionService(serviceCatalog, _diagnostics);
        var engine = new DiskMonitorEngine(ioMonitor, metadataResolver, diagnostics: _diagnostics);

        _mainViewModel = new MainViewModel(topologyProvider, engine, actionService, _diagnostics, new DispatcherUiScheduler(Dispatcher));

        var mainWindow = new MainWindow(_mainViewModel);
        MainWindow = mainWindow;
        mainWindow.Show();
        _instanceGuard.OnActivationRequested(() => Dispatcher.BeginInvoke(() => BringToFront(mainWindow)));

        _ = _mainViewModel.InitializeAsync();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Dispose();
        base.OnExit(e);
    }

    private static void BringToFront(Window window)
    {
        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }

        window.Activate();
    }

    /// <summary>
    /// 界面异常一律写入诊断日志，但同一错误只弹窗一次，且同一时刻最多一个弹窗：
    /// 弹窗期间消息循环仍在运行，每秒触发的定时器若持续报错会不断叠加新弹窗。
    /// </summary>
    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _diagnostics.Error("UI", $"未捕获 UI 异常：{e.Exception}");
        e.Handled = true;

        string signature = $"{e.Exception.GetType().FullName}|{e.Exception.TargetSite}|{e.Exception.Message}";
        if (!_isErrorDialogOpen && _reportedErrors.Add(signature))
        {
            _isErrorDialogOpen = true;
            try
            {
                MessageBox.Show(
                    $"发生未预期错误：{e.Exception.Message}\n\n相同错误不会再次弹出，可在“运行诊断”中查看详情。",
                    "DiskWatcher 错误",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            finally
            {
                _isErrorDialogOpen = false;
            }
        }

        if (MainWindow is not { IsLoaded: true })
        {
            // 启动阶段就失败时没有可用窗口，必须退出，否则残留的后台进程会阻止再次启动
            Shutdown(exitCode: 1);
        }
    }

    /// <summary>正常退出与进程被要求结束时都会调用：不停止会话的话，它会在程序退出后继续占用系统资源。</summary>
    public void Dispose()
    {
        Interlocked.Exchange(ref _mainViewModel, null)?.Dispose();
        Interlocked.Exchange(ref _instanceGuard, null)?.Dispose();
    }
}
