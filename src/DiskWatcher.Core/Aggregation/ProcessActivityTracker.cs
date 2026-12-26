using DiskWatcher.Core.Models;

namespace DiskWatcher.Core.Aggregation;

/// <summary>
/// 单个进程（或服务）的读写累计与文件明细。文件条目数有上限，写满后淘汰最久未访问的文件。
/// </summary>
internal sealed class ProcessActivityTracker(ProcessIdentity identity, int windowSlots)
{
    private const int MaxFiles = 150;
    private const int TopFilesPerSnapshot = 25;

    private sealed class FileTally
    {
        public IoTally Total;
        public DateTimeOffset LastActiveUtc;
        public string? AttributedOwnerHint;
    }

    private readonly Dictionary<string, FileTally> _files = new(StringComparer.OrdinalIgnoreCase);
    private string _lastFilePath = string.Empty;
    private IoTally _cumulative;

    public ProcessIdentity Identity { get; set; } = identity;
    public RateWindow Window { get; } = new(windowSlots);
    public DateTimeOffset LastActiveUtc { get; private set; }

    public void Record(in DiskIoEvent ioEvent, long bytes, string filePath, string? ownerHint)
    {
        Window.Pending.AddTransfer(ioEvent.Operation, bytes);
        Window.Pending.AddLatency(ioEvent.ElapsedTimeMs);
        _cumulative.AddTransfer(ioEvent.Operation, bytes);

        if (ioEvent.TimestampUtc >= LastActiveUtc)
        {
            LastActiveUtc = ioEvent.TimestampUtc;
        }

        if (!string.IsNullOrWhiteSpace(filePath))
        {
            _lastFilePath = filePath;
            RecordFile(filePath, ioEvent.Operation, bytes, ioEvent.TimestampUtc, ownerHint);
        }
    }

    /// <summary>用后来得到的更完整的身份信息替换现有身份。</summary>
    public void UpgradeIdentity(ProcessIdentity incoming)
    {
        if (IsMoreComplete(incoming))
        {
            Identity = incoming;
        }
    }

    public ProcessActivitySummary CreateSummary(ProcessKey key, IoRates rates)
    {
        var activeFiles = _files
            .OrderByDescending(static file => file.Value.LastActiveUtc)
            .ThenByDescending(static file => file.Value.Total.ReadBytes + file.Value.Total.WriteBytes)
            .Take(TopFilesPerSnapshot)
            .Select(static file => new FileActivityEntry(
                file.Key,
                file.Value.Total.ReadBytes,
                file.Value.Total.WriteBytes,
                file.Value.Total.ReadOps,
                file.Value.Total.WriteOps,
                file.Value.LastActiveUtc,
                file.Value.AttributedOwnerHint))
            .ToArray();

        return new ProcessActivitySummary
        {
            Key = key,
            Identity = Identity,
            ReadBytesPerSec = rates.ReadBytesPerSec,
            WriteBytesPerSec = rates.WriteBytesPerSec,
            ReadIops = rates.ReadIops,
            WriteIops = rates.WriteIops,
            CumulativeReadBytes = _cumulative.ReadBytes,
            CumulativeWriteBytes = _cumulative.WriteBytes,
            CumulativeOperations = _cumulative.ReadOps + _cumulative.WriteOps,
            AverageLatencyMs = rates.AverageLatencyMs,
            PrimaryFilePath = activeFiles.Length > 0 ? activeFiles[0].FilePath : _lastFilePath,
            PrimaryFileOwnerHint = activeFiles.Length > 0 ? activeFiles[0].AttributedOwnerHint : null,
            ActiveFiles = activeFiles,
            LastActiveUtc = LastActiveUtc
        };
    }

    private void RecordFile(string filePath, IoOperation operation, long bytes, DateTimeOffset timestampUtc, string? ownerHint)
    {
        if (!_files.TryGetValue(filePath, out var file))
        {
            if (_files.Count >= MaxFiles)
            {
                _files.Remove(_files.MinBy(static candidate => candidate.Value.LastActiveUtc).Key);
            }

            _files[filePath] = file = new FileTally();
        }

        file.Total.AddTransfer(operation, bytes);
        if (timestampUtc >= file.LastActiveUtc)
        {
            file.LastActiveUtc = timestampUtc;
        }

        if (!string.IsNullOrWhiteSpace(ownerHint))
        {
            file.AttributedOwnerHint = ownerHint;
        }
    }

    private bool IsMoreComplete(ProcessIdentity incoming) =>
        FillsGap(Identity.ExecutablePath, incoming.ExecutablePath) ||
        FillsGap(Identity.CommandLine, incoming.CommandLine) ||
        FillsGap(Identity.ServiceDisplayName, incoming.ServiceDisplayName) ||
        FillsGap(Identity.FileDescription, incoming.FileDescription) ||
        // 宿主承载的服务可能随时增减，必须及时更新，否则“禁止终止共享宿主”会依据过期信息判断
        !string.Equals(Identity.SharedHostServices, incoming.SharedHostServices, StringComparison.Ordinal);

    private static bool FillsGap(string? existing, string? incoming) =>
        string.IsNullOrWhiteSpace(existing) && !string.IsNullOrWhiteSpace(incoming);
}
