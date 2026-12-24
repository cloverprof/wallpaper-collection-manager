using System.Collections.Concurrent;

namespace WallArchivist.Services;

/// <summary>
/// Thread-safe bounded dictionary with FIFO eviction for transient session caches.
/// </summary>
internal sealed class BoundedFifoCache<TKey, TValue> where TKey : notnull
{
    private readonly ConcurrentDictionary<TKey, TValue> _entries;
    private readonly Queue<TKey> _order = new();
    private readonly object _gate = new();
    private readonly int _maxEntries;

    public BoundedFifoCache(int maxEntries, IEqualityComparer<TKey>? comparer = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEntries, 1);
        _maxEntries = maxEntries;
        _entries = comparer is null ? new() : new(comparer);
    }

    public bool TryGetValue(TKey key, out TValue value) => _entries.TryGetValue(key, out value!);

    public bool ContainsKey(TKey key) => _entries.ContainsKey(key);

    public void Set(TKey key, TValue value)
    {
        lock (_gate)
        {
            bool existed = _entries.ContainsKey(key);
            _entries[key] = value;
            if (!existed)
            {
                _order.Enqueue(key);
                while (_order.Count > _maxEntries)
                {
                    var oldest = _order.Dequeue();
                    _entries.TryRemove(oldest, out _);
                }
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
            _order.Clear();
        }
    }
}
