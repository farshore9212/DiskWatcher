using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using DiskWatcher.Core.Models;

namespace DiskWatcher.Core.Engine;

/// <summary>
/// 把 ETW 高频泵线程与事件处理解耦的有界队列：入队绝不阻塞，写满时丢弃最旧的 I/O 事件；事件与生命周期控制操作由单个后台任务严格按因果顺序处理。
/// 每条事件都带有入队时的统计代次，处理方据此丢弃清零之前的旧事件。
/// </summary>
internal sealed class IoEventPipeline : IDisposable
{
    public delegate void EventHandler(in DiskIoEvent ioEvent, int generation);

    private readonly record struct QueuedItem(long Sequence, int Generation, DiskIoEvent Event, bool IsWakeOnly);

    private readonly EventHandler _process;
    private readonly Action<Exception> _onProcessingFailed;
    private readonly Channel<QueuedItem> _channel;
    private readonly ConcurrentQueue<(long Sequence, Action Action)> _controls = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _consumerTask;

    private long _nextSequence;
    private long _dropped;
    private long _enqueued;
    private long _completed;
    private int _disposed;

    /// <param name="onProcessingFailed">单条事件处理失败时在消费线程上调用；该事件会被跳过，其余事件照常处理。</param>
    public IoEventPipeline(int capacity, EventHandler process, Action<Exception> onProcessingFailed)
    {
        _process = process;
        _onProcessingFailed = onProcessingFailed;
        _channel = Channel.CreateBounded<QueuedItem>(
            new BoundedChannelOptions(capacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest
            },
            itemDropped: OnItemDropped);
        _consumerTask = Task.Run(() => ConsumeAsync(_cts.Token));
    }

    public bool IsConsuming => !_consumerTask.IsCompleted;

    public long DroppedEvents => Interlocked.Read(ref _dropped);

    public void ResetDroppedEvents() => Interlocked.Exchange(ref _dropped, 0);

    public void Enqueue(DiskIoEvent ioEvent, int generation)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        // 队列满时会丢弃最旧的事件，因此写入只会在释放后失败
        long seq = Interlocked.Increment(ref _nextSequence);
        Interlocked.Increment(ref _enqueued);
        if (!_channel.Writer.TryWrite(new QueuedItem(seq, generation, ioEvent, IsWakeOnly: false)))
        {
            Interlocked.Increment(ref _completed);
        }
    }

    /// <summary>
    /// 按严格因果序号入队进程/线程生命周期控制操作，确保全部在单一消费线程上执行：
    /// 即使背压导致唤醒标记被 DropOldest 挤出，控制操作本身也保存在独立队列中绝不丢失、绝不抢跑、绝不阻塞 ETW 泵线程。
    /// </summary>
    public void EnqueueControl(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        long seq = Interlocked.Increment(ref _nextSequence);
        Interlocked.Increment(ref _enqueued);
        _controls.Enqueue((seq, action));
        if (!_channel.Writer.TryWrite(new QueuedItem(seq, 0, default, IsWakeOnly: true)))
        {
            DrainControls(execute: false, CancellationToken.None);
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
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _channel.Writer.TryComplete();
        _cts.Cancel();

        bool completed = false;
        try
        {
            completed = _consumerTask.Wait(TimeSpan.FromSeconds(1));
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
            // 消费线程若仍卡在慢速外部调用中，延后至任务退出后再释放 CTS，避免 ObjectDisposedException 成为未观察任务异常
            _ = _consumerTask.ContinueWith(
                static (_, state) => ((CancellationTokenSource)state!).Dispose(),
                _cts,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private void OnItemDropped(QueuedItem dropped)
    {
        if (dropped.IsWakeOnly)
        {
            // 控制操作仍保留在 _controls 中，等待后续事件唤醒消费线程按序执行，不计入 I/O 丢包
            return;
        }

        Interlocked.Increment(ref _dropped);
        Interlocked.Increment(ref _completed);
    }

    private async Task ConsumeAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (await _channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                while (!cancellationToken.IsCancellationRequested && _channel.Reader.TryRead(out var queued))
                {
                    DrainControlsUpTo(queued.Sequence, cancellationToken);
                    if (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }

                    if (!queued.IsWakeOnly)
                    {
                        ProcessOne(in queued);
                    }
                }

                if (!cancellationToken.IsCancellationRequested)
                {
                    DrainControls(execute: true, cancellationToken);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常退出
        }
        finally
        {
            // 释放退出时标记剩余未执行控制项已完成，避免并发 DrainAsync 悬挂
            DrainControls(execute: false, CancellationToken.None);
        }
    }

    private void DrainControlsUpTo(long maxSequence, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested &&
               _controls.TryPeek(out var head) &&
               head.Sequence <= maxSequence &&
               _controls.TryDequeue(out var item))
        {
            RunControl(item.Action);
        }
    }

    private void DrainControls(bool execute, CancellationToken cancellationToken)
    {
        while ((!execute || !cancellationToken.IsCancellationRequested) && _controls.TryDequeue(out var item))
        {
            if (execute)
            {
                RunControl(item.Action);
            }
            else
            {
                Interlocked.Increment(ref _completed);
            }
        }
    }

    private void RunControl(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            _onProcessingFailed(ex);
        }
        finally
        {
            Interlocked.Increment(ref _completed);
        }
    }

    private void ProcessOne(in QueuedItem queued)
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
