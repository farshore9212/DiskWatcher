using DiskWatcher.Core.Models;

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
/// 线程安全有界内存诊断日志缓冲，用于记录 ETW 会话状态、提权结果、IOCTL 降级与丢包告警，替代静默 catch。
/// </summary>
public sealed class DiagnosticsLogBuffer : IDiagnosticsSink
{
    private readonly object _sync = new();
    private readonly DiagnosticEntry[] _ring;
    private int _head;
    private int _count;

    public DiagnosticsLogBuffer(int capacity = 500)
    {
        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity));
        }

        _ring = new DiagnosticEntry[capacity];
    }

    public int Count
    {
        get
        {
            lock (_sync)
            {
                return _count;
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
            int idx = (_head + _count) % _ring.Length;
            _ring[idx] = entry;
            if (_count == _ring.Length)
            {
                _head = (_head + 1) % _ring.Length;
            }
            else
            {
                _count++;
            }
        }
    }

    public void Info(string component, string message) => Log(DiagnosticSeverity.Info, component, message);
    public void Warning(string component, string message) => Log(DiagnosticSeverity.Warning, component, message);
    public void Error(string component, string message) => Log(DiagnosticSeverity.Error, component, message);

    public IReadOnlyList<DiagnosticEntry> GetLatest(int maxCount = 200)
    {
        if (maxCount <= 0)
        {
            return [];
        }

        lock (_sync)
        {
            int take = Math.Min(_count, maxCount);
            var list = new DiagnosticEntry[take];
            for (int i = 0; i < take; i++)
            {
                list[i] = _ring[(_head + _count - 1 - i) % _ring.Length];
            }

            return list;
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            Array.Clear(_ring, 0, _ring.Length);
            _head = 0;
            _count = 0;
        }
    }
}
