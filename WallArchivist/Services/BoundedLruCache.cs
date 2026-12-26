namespace WallArchivist.Services;

/// <summary>Thread-safe entry limit with an optional byte budget. Reads promote in place.</summary>
internal class BoundedLruCache<T>(
    int maxEntries, int maxBytes = int.MaxValue, Func<T, int>? sizeOf = null,
    StringComparer? comparer = null) where T : class
{
    private readonly record struct Entry(string Key, T Value, int Bytes);
    private readonly object _sync = new();
    private readonly Dictionary<string, LinkedListNode<Entry>> _map = new(comparer ?? StringComparer.Ordinal);
    private readonly LinkedList<Entry> _lru = new();
    private long _totalBytes;

    public int MaxBytes { get; } = Math.Max(1, maxBytes);
    public int MaxEntries { get; } = Math.Max(1, maxEntries);
    public int Count { get { lock (_sync) return _map.Count; } }
    public long TotalBytes { get { lock (_sync) return _totalBytes; } }

    public bool TryGet(string? key, out T? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(key)) return false;
        lock (_sync)
        {
            if (!_map.TryGetValue(key, out var node)) return false;
            Promote(node);
            value = node.Value.Value;
            return true;
        }
    }

    public void Set(string? key, T? value)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        int bytes = value is null ? 0 : sizeOf?.Invoke(value) ?? 0;
        lock (_sync)
        {
            // Invalid replacements also invalidate the old value for this key.
            if (value is null || bytes > MaxBytes || (sizeOf is not null && bytes <= 0))
            {
                if (_map.Remove(key, out var old))
                {
                    _totalBytes -= old.Value.Bytes;
                    _lru.Remove(old);
                }
                return;
            }

            var entry = new Entry(key, value, bytes);
            if (_map.TryGetValue(key, out var node))
            {
                _totalBytes -= node.Value.Bytes;
                node.Value = entry;
                Promote(node);
            }
            else
            {
                _map.Add(key, _lru.AddFirst(entry));
            }
            _totalBytes += bytes;
            while (_map.Count > MaxEntries || _totalBytes > MaxBytes)
            {
                var tail = _lru.Last!.Value;
                _map.Remove(tail.Key);
                _lru.RemoveLast();
                _totalBytes -= tail.Bytes;
            }
        }
    }

    private void Promote(LinkedListNode<Entry> node)
    {
        if (ReferenceEquals(node, _lru.First)) return;
        _lru.Remove(node);
        _lru.AddFirst(node);
    }

    public void Clear()
    {
        lock (_sync)
        {
            _map.Clear();
            _lru.Clear();
            _totalBytes = 0;
        }
    }
}
