using System.Diagnostics;
using DiskWatcher.Core.Diagnostics;
using DiskWatcher.Windows.Diagnostics;
using Xunit;

namespace DiskWatcher.Windows.Tests;

public sealed class WindowsErrorLogTests
{
    [ElevatedFact]
    public void Write_CanBeReadBackFromApplicationLog()
    {
        string marker = $"DiskWatcher 集成测试 {Guid.NewGuid():N}";
        string message = marker.PadRight(UnexpectedErrorLog.MaxPersistedLength, '测');

        WindowsErrorLog.Write(message);

        using var log = new EventLog("Application");
        EventLogEntry? entry = null;
        for (int i = log.Entries.Count - 1, oldest = Math.Max(0, i - 200); i >= oldest && entry is null; i--)
        {
            entry = log.Entries[i] is { Source: WindowsErrorLog.SourceName } candidate && candidate.Message.Contains(marker, StringComparison.Ordinal)
                ? candidate
                : null;
        }

        Assert.NotNull(entry);
        Assert.Equal(message, entry.Message.TrimEnd());
        Assert.Equal(EventLogEntryType.Error, entry.EntryType);
    }
}
