using System.Globalization;
using System.Text;
using System.Windows;
using DiskWatcher.Core.Diagnostics;

namespace DiskWatcher.App.Views;

public partial class DiagnosticsDialog : Window
{
    private readonly DiagnosticsLogBuffer _buffer;
    private readonly long _etwLost;
    private readonly long _queueDropped;

    public DiagnosticsDialog(DiagnosticsLogBuffer buffer, long etwLost, long queueDropped)
    {
        InitializeComponent();
        _buffer = buffer;
        _etwLost = etwLost;
        _queueDropped = queueDropped;
        LoadData();
    }

    private void LoadData()
    {
        var entries = _buffer.GetLatest(500);
        DiagnosticsGrid.ItemsSource = entries;
        EtwLostText.Text = _etwLost.ToString("N0", CultureInfo.InvariantCulture);
        QueueDroppedText.Text = _queueDropped.ToString("N0", CultureInfo.InvariantCulture);
        LogCountText.Text = entries.Count.ToString("N0", CultureInfo.InvariantCulture);
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e) => LoadData();

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        _buffer.Clear();
        LoadData();
    }

    private void OnCopyAllClick(object sender, RoutedEventArgs e)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"ETW EventsLost={_etwLost}, QueueDropped={_queueDropped}");
        foreach (var entry in _buffer.GetLatest(500))
        {
            sb.AppendLine($"[{entry.TimestampUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss.fff}] [{entry.Severity}] [{entry.Component}] {entry.Message}");
        }

        try
        {
            Clipboard.SetText(sb.ToString());
        }
        catch
        {
            // 忽略剪贴板忙碌
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
