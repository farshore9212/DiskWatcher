using DiskWatcher.Core.Collections;
using Xunit;

namespace DiskWatcher.Core.Tests;

public sealed class RingBufferTests
{
    [Fact]
    public void OldestItemsAreOverwritten_WhenFull()
    {
        var buffer = new RingBuffer<int>(3);
        for (int i = 1; i <= 7; i++)
        {
            buffer.Add(i);
        }

        Assert.Equal(3, buffer.Count);
        Assert.Equal([5, 6, 7], Enumerable.Range(0, buffer.Count).Select(i => buffer[i]));
    }

    [Fact]
    public void Clear_MakesItReusable()
    {
        var buffer = new RingBuffer<string>(2);
        buffer.Add("a");
        buffer.Add("b");
        buffer.Add("c");
        buffer.Clear();
        Assert.Equal(0, buffer.Count);

        buffer.Add("d");
        Assert.Equal("d", buffer[0]);
    }

    [Fact]
    public void OutOfRangeAccess_Throws()
    {
        var buffer = new RingBuffer<int>(2);
        buffer.Add(1);
        Assert.Throws<ArgumentOutOfRangeException>(() => buffer[1]);
        Assert.Throws<ArgumentOutOfRangeException>(() => buffer[-1]);
        Assert.Throws<ArgumentOutOfRangeException>(() => new RingBuffer<int>(0));
    }
}
