using System.Windows;
using DiskWatcher.App.ViewModels;
using DiskWatcher.App.Views;
using DiskWatcher.Core.Diagnostics;
using DiskWatcher.Core.Engine;
using DiskWatcher.Windows.Actions;
using DiskWatcher.Windows.Disks;
using DiskWatcher.Windows.Etw;
using DiskWatcher.Windows.Processes;

namespace DiskWatcher.App;

public partial class App : Application
{
    private MainViewModel? _mainViewModel;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        var diagnostics = new DiagnosticsLogBuffer(capacity: 500);
        diagnostics.Info("App", $"DiskWatcher 启动（PID={Environment.ProcessId}，.NET {Environment.Version}）。");

        var topologyProvider = new WindowsDiskTopologyProvider(diagnostics);
        var ioMonitor = new EtwDiskIoMonitor(diagnostics);
        var serviceCatalog = new WindowsServiceCatalog(diagnostics);
        var metadataResolver = new WindowsProcessMetadataResolver(serviceCatalog, diagnostics);
        var actionService = new WindowsProcessActionService(diagnostics);
        var engine = new DiskMonitorEngine(ioMonitor, metadataResolver, diagnostics: diagnostics);

        _mainViewModel = new MainViewModel(topologyProvider, engine, actionService, diagnostics, Dispatcher);

        var mainWindow = new MainWindow(_mainViewModel);
        MainWindow = mainWindow;
        mainWindow.Show();

        _ = _mainViewModel.InitializeAsync();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        CleanupMonitor();
        base.OnExit(e);
    }

    private void OnProcessExit(object? sender, EventArgs e)
    {
        CleanupMonitor();
    }

    private void OnDispatcherUnhandledException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
    {
        _mainViewModel?.Diagnostics.Error("UI", $"未捕获 UI 异常：{e.Exception}");
        MessageBox.Show(
            $"发生未预期错误：{e.Exception.Message}",
            "DiskWatcher 错误",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }

    private void CleanupMonitor()
    {
        var vm = Interlocked.Exchange(ref _mainViewModel, null);
        vm?.Dispose();
    }
}
