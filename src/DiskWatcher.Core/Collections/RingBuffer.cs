namespace DiskWatcher.Core.Collections;

/// <summary>定长环形缓冲：写满后覆盖最旧的条目。本身不加锁，由使用方保证线程安全。</summary>
internal sealed class RingBuffer<T>
{
    private readonly T[] _items;
    private int _head;

    public RingBuffer(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _items = new T[capacity];
    }

    public int Capacity => _items.Length;

    public int Count { get; private set; }

    /// <param name="index">按写入先后，0 为最旧的条目。</param>
    public T this[int index]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfNegative(index);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Count);
            return _items[(_head + index) % _items.Length];
        }
    }

    public void Add(T item)
    {
        _items[(_head + Count) % _items.Length] = item;
        if (Count == _items.Length)
        {
            _head = (_head + 1) % _items.Length;
        }
        else
        {
            Count++;
        }
    }

    public void Clear()
    {
        Array.Clear(_items);
        _head = 0;
        Count = 0;
    }
}
