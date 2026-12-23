namespace DiskWatcher.Core.Collections;

/// <summary>
/// 有界的两代缓存，近似 LRU：新条目写入当前代，当前代写满后整体降为上一代，并丢弃更旧的一代；
/// 命中上一代的条目会重新提升到当前代。
/// 所有操作均摊 O(1)，达到上限时只会淘汰较久未使用的条目，不会像整表 Clear 那样一次性丢失全部关联。
/// 非线程安全，由调用方保证单线程访问或自行加锁。
/// </summary>
public sealed class GenerationalCache<TKey, TValue>
    where TKey : notnull
{
    private readonly int _generationCapacity;
    private Dictionary<TKey, TValue> _current;
    private Dictionary<TKey, TValue> _previous;

    /// <param name="capacity">两代合计的条目上限，至少为 2。</param>
    /// <param name="comparer">键比较器。</param>
    public GenerationalCache(int capacity, IEqualityComparer<TKey>? comparer = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 2);

        _generationCapacity = capacity / 2;
        _current = new Dictionary<TKey, TValue>(comparer);
        _previous = new Dictionary<TKey, TValue>(comparer);
    }

    public int Count => _current.Count + _previous.Count;

    public bool TryGetValue(TKey key, out TValue value)
    {
        if (_current.TryGetValue(key, out value!))
        {
            return true;
        }

        if (_previous.TryGetValue(key, out value!))
        {
            Set(key, value);
            return true;
        }

        return false;
    }

    public void Set(TKey key, TValue value)
    {
        if (_current.ContainsKey(key))
        {
            _current[key] = value;
            return;
        }

        if (_current.Count >= _generationCapacity)
        {
            // 复用被淘汰一代的内部存储，避免反复扩容分配
            (_previous, _current) = (_current, _previous);
            _current.Clear();
        }

        _previous.Remove(key);
        _current[key] = value;
    }

    public bool Remove(TKey key) => _current.Remove(key) | _previous.Remove(key);

    public void Clear()
    {
        _current.Clear();
        _previous.Clear();
    }
}
