using System.Collections.Concurrent;
using System.Diagnostics;
using DiskWatcher.Core.Engine;
using DiskWatcher.Core.Models;
using DiskWatcher.Tests.Shared;
using Xunit;

namespace DiskWatcher.Core.Tests;

public sealed class IoEventPipelineTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task WhenFull_OldestEventsAreDropped_AndCounted()
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var processed = new ConcurrentQueue<int>();
        using var pipeline = new IoEventPipeline(
            capacity: 4,
            (in DiskIoEvent ioEvent, int _) =>
            {
                started.Set();
                release.Wait();
                processed.Enqueue(ioEvent.ProcessId);
            },
            _ => { });

        pipeline.Enqueue(SampleData.CreateEvent(0), 0);
        Assert.True(started.Wait(Timeout));
        for (int i = 1; i <= 10; i++)
        {
            pipeline.Enqueue(SampleData.CreateEvent(i), 0); // 处理线程被卡住，队列只容得下 4 条
        }

        Assert.Equal(6, pipeline.DroppedEvents);
        Assert.False(await pipeline.DrainAsync(TimeSpan.FromMilliseconds(30)));

        release.Set();
        Assert.True(await pipeline.DrainAsync(Timeout));
        Assert.Equal([0, 7, 8, 9, 10], processed);

        pipeline.ResetDroppedEvents();
        Assert.Equal(0, pipeline.DroppedEvents);
    }

    [Fact]
    public async Task FailedEvents_AreReported_AndDoNotStopTheRest()
    {
        var failures = new ConcurrentQueue<string>();
        var processed = new ConcurrentQueue<(int ProcessId, int Generation)>();
        using var pipeline = new IoEventPipeline(
            capacity: 100,
            (in DiskIoEvent ioEvent, int generation) =>
            {
                if (ioEvent.ProcessId == 2)
                {
                    throw new InvalidOperationException("坏事件");
                }

                processed.Enqueue((ioEvent.ProcessId, generation));
            },
            ex => failures.Enqueue(ex.Message));

        pipeline.Enqueue(SampleData.CreateEvent(1), 7);
        pipeline.Enqueue(SampleData.CreateEvent(2), 7);
        pipeline.Enqueue(SampleData.CreateEvent(3), 8);

        Assert.True(await pipeline.DrainAsync(Timeout));
        Assert.True(pipeline.IsConsuming);
        Assert.Equal([(1, 7), (3, 8)], processed);
        Assert.Equal(["坏事件"], failures);
    }

    [Fact]
    public async Task AfterDispose_LateEventsAreIgnored()
    {
        var pipeline = new IoEventPipeline(capacity: 4, (in DiskIoEvent _, int _) => { }, _ => { });
        pipeline.Dispose();
        pipeline.Enqueue(SampleData.CreateEvent(1), 0);

        Assert.True(await pipeline.DrainAsync(Timeout));

        // 处理任务收到停止信号后才退出；线程池繁忙时可能晚于 Dispose 返回
        var watch = Stopwatch.StartNew();
        while (pipeline.IsConsuming && watch.Elapsed < Timeout)
        {
            await Task.Delay(5);
        }

        Assert.False(pipeline.IsConsuming);
    }

    [Fact]
    public async Task ControlActions_RunInFifoOrderOnConsumerThread_AndAreNotLostOrCountedAsDroppedWhenFull()
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var log = new ConcurrentQueue<string>();

        using var pipeline = new IoEventPipeline(
            capacity: 2,
            (in DiskIoEvent ioEvent, int _) =>
            {
                started.Set();
                release.Wait();
                log.Enqueue($"io:{ioEvent.ProcessId}");
            },
            _ => { });

        pipeline.Enqueue(SampleData.CreateEvent(1), 0);
        Assert.True(started.Wait(Timeout));

        int controlExecuted = 0;
        int producerThreadId = Environment.CurrentManagedThreadId;
        int controlThreadId = -1;
        pipeline.EnqueueControl(() =>
        {
            controlThreadId = Environment.CurrentManagedThreadId;
            Interlocked.Increment(ref controlExecuted);
            log.Enqueue("ctrl");
        });
        pipeline.Enqueue(SampleData.CreateEvent(2), 0);
        pipeline.Enqueue(SampleData.CreateEvent(3), 0); // 容量已满，控制动作改由独立有序队列由消费线程执行

        // 绝不能在生产者线程上内联执行控制动作
        Assert.Equal(0, Volatile.Read(ref controlExecuted));
        Assert.Equal(0, pipeline.DroppedEvents);

        release.Set();
        Assert.True(await pipeline.DrainAsync(Timeout));
        Assert.Equal(1, Volatile.Read(ref controlExecuted));
        Assert.NotEqual(producerThreadId, controlThreadId);
        Assert.Equal(["io:1", "ctrl", "io:2", "io:3"], log);
    }

    [Fact]
    public void DoubleDispose_IsIdempotent_AndIgnoresLateControlActions()
    {
        var pipeline = new IoEventPipeline(capacity: 4, (in DiskIoEvent _, int _) => { }, _ => { });
        pipeline.Dispose();
        pipeline.Dispose();

        bool executed = false;
        pipeline.EnqueueControl(() => executed = true);
        Assert.False(executed);
    }
}
