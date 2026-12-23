using System.Windows;
using System.Windows.Controls;
using DiskWatcher.App.Infrastructure;
using DiskWatcher.Presentation.ViewModels;

namespace DiskWatcher.App.Views;

/// <summary>程序的静态信息（路径、命令行、服务）。它读写的文件已在主窗口的明细面板中列出，这里不再重复。</summary>
public partial class ProcessDetailsDialog : Window
{
    private readonly ProcessRowViewModel _row;
    private readonly MainViewModel _mainViewModel;

    public ProcessDetailsDialog(ProcessRowViewModel row, MainViewModel mainViewModel)
    {
        InitializeComponent();
        _row = row;
        _mainViewModel = mainViewModel;
        DataContext = row;
        Loaded += (_, _) => CloseButton.Focus();
    }

    private void OnCopyPathClick(object sender, RoutedEventArgs e) => ClipboardHelper.CopyWithFeedback((Button)sender, _row.ExecutablePath);

    private void OnCopyCommandLineClick(object sender, RoutedEventArgs e) => ClipboardHelper.CopyWithFeedback((Button)sender, _row.CommandLine);

    private void OnOpenFolderClick(object sender, RoutedEventArgs e) =>
        _mainViewModel.OpenExecutableFolderCommand.Execute(_row);
}
