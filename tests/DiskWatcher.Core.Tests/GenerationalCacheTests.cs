using DiskWatcher.Core.Collections;
using Xunit;

namespace DiskWatcher.Core.Tests;

public sealed class GenerationalCacheTests
{
    [Fact]
    public void NeverExceedsCapacity_AndKeepsMostRecentEntries()
    {
        var cache = new GenerationalCache<int, int>(capacity: 100);
        for (int i = 0; i < 10_000; i++)
        {
            cache.Set(i, i * 2);
            Assert.InRange(cache.Count, 1, 100);
        }

        // 至少保留最近一代（容量的一半）的条目
        for (int i = 9_950; i < 10_000; i++)
        {
            Assert.True(cache.TryGetValue(i, out int value));
            Assert.Equal(i * 2, value);
        }

        Assert.False(cache.TryGetValue(0, out _));
    }

    [Fact]
    public void FrequentlyReadEntries_SurviveEviction()
    {
        var cache = new GenerationalCache<int, string>(capacity: 10);
        cache.Set(-1, "热点");
        for (int i = 0; i < 1_000; i++)
        {
            cache.Set(i, "冷数据");
            Assert.True(cache.TryGetValue(-1, out _));
        }
    }

    [Fact]
    public void UpdatingAnEntryInTheOlderGeneration_DoesNotLeaveStaleCopy()
    {
        var cache = new GenerationalCache<string, int>(capacity: 4, StringComparer.OrdinalIgnoreCase);
        cache.Set("a", 1);
        cache.Set("b", 1);
        cache.Set("c", 1); // a、b 降为上一代
        cache.Set("A", 2);

        Assert.Equal(3, cache.Count);
        Assert.True(cache.TryGetValue("a", out int value));
        Assert.Equal(2, value);

        Assert.True(cache.Remove("a"));
        Assert.False(cache.TryGetValue("a", out _));
        Assert.False(cache.Remove("a"));

        cache.Clear();
        Assert.Equal(0, cache.Count);
    }
}
