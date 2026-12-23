using System.Windows;
using DiskWatcher.Presentation;

namespace DiskWatcher.App.Views;

/// <summary>危险操作的确认框。初始焦点在“取消”上，误按回车或空格不会造成后果。</summary>
public partial class ConfirmDialog : Window
{
    private ConfirmDialog(ConfirmationRequest request)
    {
        InitializeComponent();
        TitleText.Text = request.Title;
        MessageText.Text = request.Message;
        ConfirmButton.Content = request.ConfirmLabel;
        Loaded += (_, _) => CancelButton.Focus();
    }

    public static bool Ask(Window owner, ConfirmationRequest request) =>
        new ConfirmDialog(request) { Owner = owner }.ShowDialog() == true;

    private void OnConfirmClick(object sender, RoutedEventArgs e) => DialogResult = true;
}
