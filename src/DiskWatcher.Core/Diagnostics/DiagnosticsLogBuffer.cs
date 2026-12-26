using DiskWatcher.Core.Collections;

namespace DiskWatcher.Core.Diagnostics;

public enum DiagnosticSeverity
{
    Info = 0,
    Warning = 1,
    Error = 2
}

public sealed record DiagnosticEntry(
    DateTimeOffset TimestampUtc,
    DiagnosticSeverity Severity,
    string Component,
    string Message);

public interface IDiagnosticsSink
{
    void Log(DiagnosticSeverity severity, string component, string message);
}

/// <summary>
/// 线程安全的有界诊断日志，记录 ETW 会话状态、提权结果、IOCTL 降级与丢包告警，供“运行诊断”查看。
/// </summary>
public sealed class DiagnosticsLogBuffer(int capacity = 500) : IDiagnosticsSink
{
    private readonly object _sync = new();
    private readonly RingBuffer<DiagnosticEntry> _entries = new(capacity);

    public int Count
    {
        get
        {
            lock (_sync)
            {
                return _entries.Count;
            }
        }
    }

    public void Log(DiagnosticSeverity severity, string component, string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        var entry = new DiagnosticEntry(DateTimeOffset.UtcNow, severity, component, message);
        lock (_sync)
        {
            _entries.Add(entry);
        }
    }

    public void Info(string component, string message) => Log(DiagnosticSeverity.Info, component, message);
    public void Error(string component, string message) => Log(DiagnosticSeverity.Error, component, message);

    /// <summary>按时间倒序（最新在前）返回最近的诊断记录。</summary>
    public IReadOnlyList<DiagnosticEntry> GetLatest(int maxCount = 200)
    {
        lock (_sync)
        {
            var latest = new DiagnosticEntry[Math.Clamp(maxCount, 0, _entries.Count)];
            for (int i = 0; i < latest.Length; i++)
            {
                latest[i] = _entries[_entries.Count - 1 - i];
            }

            return latest;
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _entries.Clear();
        }
    }
}
