using System.Windows;
using DiskWatcher.App.Infrastructure;
using DiskWatcher.Presentation.ViewModels;

namespace DiskWatcher.App.Views;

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
    }

    private void OnCopyExePathClick(object sender, RoutedEventArgs e) => Copy(_row.ExecutablePath);

    private void OnCopyCommandLineClick(object sender, RoutedEventArgs e) => Copy(_row.CommandLine);

    private void OnOpenFolderClick(object sender, RoutedEventArgs e) =>
        _mainViewModel.OpenExecutableFolderCommand.Execute(_row);

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void Copy(string? text)
    {
        if (!string.IsNullOrWhiteSpace(text))
        {
            ClipboardHelper.SetTextOrWarn(this, text);
        }
    }
}
