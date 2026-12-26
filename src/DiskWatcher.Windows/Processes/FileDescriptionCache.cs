using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using DiskWatcher.Core.Diagnostics;

namespace DiskWatcher.Windows.Processes;

/// <summary>
/// 可执行文件的描述（版本信息中的 FileDescription）。首次请求时在后台读取，绝不让磁盘 I/O 阻塞事件处理线程。
/// </summary>
internal sealed class FileDescriptionCache
{
    /// <summary>同一可执行文件的描述由所有相关进程共享，后台读取完成后自动对它们全部生效。</summary>
    public sealed class Slot
    {
        private volatile string? _value;

        public string? Value
        {
            get => _value;
            set => _value = value;
        }
    }

    private const int MaxEntries = 4096;

    private readonly ConcurrentDictionary<string, Slot> _slots = new(StringComparer.OrdinalIgnoreCase);
    private readonly Channel<string> _requests = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
    private readonly IDiagnosticsSink? _diagnostics;

    /// <summary>读取到描述时在后台线程上触发，参数依次为可执行文件路径与描述。</summary>
    public event Action<string, string>? Resolved;

    public FileDescriptionCache(IDiagnosticsSink? diagnostics)
    {
        _diagnostics = diagnostics;
        _ = Task.Run(LoadAsync);
    }

    public Slot GetOrRequest(string executablePath)
    {
        if (_slots.TryGetValue(executablePath, out var slot))
        {
            return slot;
        }

        if (_slots.Count >= MaxEntries)
        {
            _slots.Clear();
        }

        slot = _slots.GetOrAdd(executablePath, static _ => new Slot());
        _requests.Writer.TryWrite(executablePath);
        return slot;
    }

    private async Task LoadAsync()
    {
        await foreach (string path in _requests.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                string? description = File.Exists(path) ? FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim() : null;
                if (!string.IsNullOrEmpty(description) && _slots.TryGetValue(path, out var slot))
                {
                    slot.Value = description;
                    Resolved?.Invoke(path, description);
                }
            }
            catch (Exception ex)
            {
                // 单个文件无法读取（无权限、已删除等）不影响其余文件
                _diagnostics?.Log(DiagnosticSeverity.Warning, "Metadata", $"读取文件描述失败 ({path})：{ex.Message}");
            }
        }
    }
}
