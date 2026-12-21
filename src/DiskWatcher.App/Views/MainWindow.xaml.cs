using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DiskWatcher.App.ViewModels;
using Microsoft.Win32;

namespace DiskWatcher.App.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;

        viewModel.ConfirmAction = (title, message) =>
            MessageBox.Show(this, message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;

        viewModel.PickSaveCsvPath = defaultFileName =>
        {
            var dialog = new SaveFileDialog
            {
                Title = "导出 CSV 报告",
                Filter = "CSV 文件 (*.csv)|*.csv|所有文件 (*.*)|*.*",
                FileName = defaultFileName,
                DefaultExt = ".csv",
                AddExtension = true
            };
            return dialog.ShowDialog(this) == true ? dialog.FileName : null;
        };

        viewModel.ShowProcessDetails = row =>
        {
            var dlg = new ProcessDetailsDialog(row, r => viewModel.OpenExecutableFolderCommand.Execute(r))
            {
                Owner = this
            };
            dlg.ShowDialog();
        };

        viewModel.CopyToClipboard = text =>
        {
            try
            {
                Clipboard.SetText(text);
            }
            catch
            {
                // 剪贴板短暂被占用时安全忽略
            }
        };

        viewModel.ApplyThemeMode = ApplyFluentThemeMode;
    }

    private void ApplyFluentThemeMode(string modeKey)
    {
#pragma warning disable WPF0001
        Application.Current.ThemeMode = modeKey switch
        {
            "Light" => ThemeMode.Light,
            "Dark" => ThemeMode.Dark,
            _ => ThemeMode.System
        };
#pragma warning restore WPF0001
    }

    /// <summary>
    /// 右键点击表格未选中行时先选中该行，确保右键上下文菜单作用于光标所在行。
    /// </summary>
    private void OnDataGridPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not DataGrid grid)
        {
            return;
        }

        var dep = e.OriginalSource as DependencyObject;
        while (dep is not null && dep is not DataGridRow)
        {
            dep = VisualTreeHelper.GetParent(dep);
        }

        if (dep is DataGridRow row)
        {
            grid.SelectedItem = row.Item;
            row.Focus();
        }
    }

    private void OnProcessGridMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_viewModel.SelectedProcess is not null)
        {
            _viewModel.OpenDetailsCommand.Execute(_viewModel.SelectedProcess);
        }
    }
}
