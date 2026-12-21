using System.Windows;
using DiskWatcher.App.ViewModels;
using DiskWatcher.App.Views;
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

        var topologyProvider = new WindowsDiskTopologyProvider();
        var ioMonitor = new EtwDiskIoMonitor();
        var serviceCatalog = new WindowsServiceCatalog();
        var metadataResolver = new WindowsProcessMetadataResolver(serviceCatalog);
        var actionService = new WindowsProcessActionService();

        _mainViewModel = new MainViewModel(topologyProvider, ioMonitor, metadataResolver, actionService);

        var mainWindow = new MainWindow(_mainViewModel);
        MainWindow = mainWindow;
        mainWindow.Show();

        _mainViewModel.Initialize();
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
