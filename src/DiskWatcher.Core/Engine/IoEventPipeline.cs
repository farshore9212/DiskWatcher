using System.Diagnostics;
using System.Threading.Channels;
using DiskWatcher.Core.Models;

namespace DiskWatcher.Core.Engine;

/// <summary>
/// 把 ETW 高频泵线程与事件处理解耦的有界队列：入队绝不阻塞，写满时丢弃最旧的事件；事件由单个后台任务依次处理。
/// 每条事件都带有入队时的统计代次，处理方据此丢弃清零之前的旧事件。
/// </summary>
internal sealed class IoEventPipeline : IDisposable
{
    public delegate void EventHandler(in DiskIoEvent ioEvent, int generation);

    private readonly record struct QueuedEvent(int Generation, DiskIoEvent Event);

    private readonly EventHandler _process;
    private readonly Action<Exception> _onProcessingFailed;
    private readonly Channel<QueuedEvent> _channel;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _consumerTask;

    private long _dropped;
    private long _enqueued;
    private long _completed;

    /// <param name="onProcessingFailed">单条事件处理失败时在消费线程上调用；该事件会被跳过，其余事件照常处理。</param>
    public IoEventPipeline(int capacity, EventHandler process, Action<Exception> onProcessingFailed)
    {
        _process = process;
        _onProcessingFailed = onProcessingFailed;
        _channel = Channel.CreateBounded<QueuedEvent>(
            new BoundedChannelOptions(capacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest
            },
            itemDropped: _ =>
            {
                Interlocked.Increment(ref _dropped);
                Interlocked.Increment(ref _completed);
            });
        _consumerTask = Task.Run(() => ConsumeAsync(_cts.Token));
    }

    public bool IsConsuming => !_consumerTask.IsCompleted;

    public long DroppedEvents => Interlocked.Read(ref _dropped);

    public void ResetDroppedEvents() => Interlocked.Exchange(ref _dropped, 0);

    public void Enqueue(DiskIoEvent ioEvent, int generation)
    {
        // 队列满时会丢弃最旧的事件，因此写入只会在释放后失败
        Interlocked.Increment(ref _enqueued);
        if (!_channel.Writer.TryWrite(new QueuedEvent(generation, ioEvent)))
        {
            Interlocked.Increment(ref _completed);
        }
    }

    /// <summary>等待调用前已入队的事件全部处理完成（包含正在处理的那一条）。</summary>
    /// <returns>超时前全部处理完成则为 true。</returns>
    public async Task<bool> DrainAsync(TimeSpan timeout)
    {
        long target = Interlocked.Read(ref _enqueued);
        long startedAt = Stopwatch.GetTimestamp();
        while (Interlocked.Read(ref _completed) < target)
        {
            if (Stopwatch.GetElapsedTime(startedAt) >= timeout)
            {
                return false;
            }

            await Task.Delay(5).ConfigureAwait(false);
        }

        return true;
    }

    public void Dispose()
    {
        _channel.Writer.TryComplete();
        _cts.Cancel();
        ((IAsyncResult)_consumerTask).AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(1));
        _cts.Dispose();
    }

    private async Task ConsumeAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (await _channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                while (_channel.Reader.TryRead(out var queued))
                {
                    ProcessOne(in queued);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常退出
        }
    }

    private void ProcessOne(in QueuedEvent queued)
    {
        try
        {
            var ioEvent = queued.Event;
            _process(in ioEvent, queued.Generation);
        }
        catch (Exception ex)
        {
            // 单条事件失败只跳过该事件，绝不能让整条管线停摆
            _onProcessingFailed(ex);
        }
        finally
        {
            Interlocked.Increment(ref _completed);
        }
    }
}
