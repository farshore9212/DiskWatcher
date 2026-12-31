using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Input;
using DiskWatcher.App.Infrastructure;
using DiskWatcher.Core.Diagnostics;

namespace DiskWatcher.App.Views;

public partial class DiagnosticsDialog : Window
{
    private readonly DiagnosticsLogBuffer _buffer;
    private readonly Func<(long EtwLost, long QueueDropped)> _getDropCounters;

    public DiagnosticsDialog(DiagnosticsLogBuffer buffer, Func<(long EtwLost, long QueueDropped)> getDropCounters)
    {
        InitializeComponent();
        _buffer = buffer;
        _getDropCounters = getDropCounters;
        LoadData();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (!e.Handled && e.Key == Key.F5)
        {
            LoadData();
            e.Handled = true;
        }
    }

    private (long EtwLost, long QueueDropped, IReadOnlyList<DiagnosticEntry> Entries) LoadData()
    {
        var (etwLost, queueDropped) = _getDropCounters();
        var entries = _buffer.GetLatest(500);
        DiagnosticsGrid.ItemsSource = entries;
        EtwLostText.Text = etwLost.ToString("N0", CultureInfo.InvariantCulture);
        QueueDroppedText.Text = queueDropped.ToString("N0", CultureInfo.InvariantCulture);
        return (etwLost, queueDropped, entries);
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e) => LoadData();

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        _buffer.Clear();
        LoadData();
    }

    private void OnCopyAllClick(object sender, RoutedEventArgs e)
    {
        var (etwLost, queueDropped, entries) = LoadData();
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"ETW EventsLost={etwLost}, QueueDropped={queueDropped}");
        foreach (var entry in entries)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"[{entry.TimestampUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss.fff}] [{entry.Severity}] [{entry.Component}] {entry.Message}");
        }

        ClipboardHelper.CopyWithFeedback(CopyButton, sb.ToString());
    }
}
