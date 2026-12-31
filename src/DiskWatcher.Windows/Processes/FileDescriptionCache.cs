using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using DiskWatcher.Core.Diagnostics;
using DiskWatcher.Core.Formatting;

namespace DiskWatcher.Windows.Processes;

/// <summary>
/// 可执行文件的描述（版本信息中的 FileDescription）。首次请求时在后台读取，绝不让磁盘 I/O 阻塞事件处理线程。
/// </summary>
internal sealed class FileDescriptionCache : IDisposable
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
    private readonly Channel<(string Path, Slot Slot)> _requests = Channel.CreateBounded<(string Path, Slot Slot)>(
        new BoundedChannelOptions(MaxEntries)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });
    private readonly CancellationTokenSource _cts = new();
    private readonly IDiagnosticsSink? _diagnostics;
    private readonly Task _workerTask;
    private int _disposed;

    /// <summary>读取到描述时在后台线程上触发，参数依次为可执行文件路径与描述。</summary>
    public event Action<string, string>? Resolved;

    public FileDescriptionCache(IDiagnosticsSink? diagnostics)
    {
        _diagnostics = diagnostics;
        _workerTask = Task.Run(() => LoadAsync(_cts.Token));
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

        var candidate = new Slot();
        if (_slots.TryAdd(executablePath, candidate))
        {
            // 仅对本地盘符路径读取版本信息，避免提权进程向 UNC 共享发起外连 SMB NTLM 认证或长时间卡死
            if (PathDisplay.IsNavigableFileSystemPath(executablePath))
            {
                _requests.Writer.TryWrite((executablePath, candidate));
            }

            return candidate;
        }

        return _slots.GetOrAdd(executablePath, candidate);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _requests.Writer.TryComplete();
        _cts.Cancel();

        bool completed = false;
        try
        {
            completed = _workerTask.Wait(TimeSpan.FromMilliseconds(500));
        }
        catch (AggregateException)
        {
            completed = true;
        }

        if (completed)
        {
            _cts.Dispose();
        }
        else
        {
            _ = _workerTask.ContinueWith(
                static (_, state) => ((CancellationTokenSource)state!).Dispose(),
                _cts,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private async Task LoadAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var (path, slot) in _requests.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    string? description = File.Exists(path) ? FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim() : null;
                    if (!string.IsNullOrEmpty(description))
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
        catch (OperationCanceledException)
        {
            // 正常释放退出
        }
    }
}
