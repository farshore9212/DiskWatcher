using System.Windows;
using DiskWatcher.App.ViewModels;

namespace DiskWatcher.App.Views;

public partial class ProcessDetailsDialog : Window
{
    private readonly ProcessRowViewModel _row;
    private readonly Action<ProcessRowViewModel> _openFolderAction;

    public ProcessDetailsDialog(ProcessRowViewModel row, Action<ProcessRowViewModel> openFolderAction)
    {
        InitializeComponent();
        _row = row;
        _openFolderAction = openFolderAction;
        DataContext = row;
    }

    private void OnCopyExePathClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_row.ExecutablePath))
        {
            Clipboard.SetText(_row.ExecutablePath);
        }
    }

    private void OnCopyCommandLineClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_row.CommandLine))
        {
            Clipboard.SetText(_row.CommandLine);
        }
    }

    private void OnOpenFolderClick(object sender, RoutedEventArgs e)
    {
        _openFolderAction(_row);
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
