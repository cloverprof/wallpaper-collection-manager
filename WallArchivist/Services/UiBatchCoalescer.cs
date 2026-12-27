namespace WallArchivist.Services;

/// <summary>
/// Lock-protected latest-wins keyed batch queue for coalescing cross-thread UI notifications
/// (e.g. Bilibili/Steam AssetReady broadcasts) into a single UI dispatcher turn without timers.
/// </summary>
internal sealed class KeyedLatestBatchQueue<TKey, TValue> where TKey : notnull
{
    private readonly object _gate = new();
    private readonly Dictionary<TKey, TValue> _pending;
    private bool _flushScheduled;

    public KeyedLatestBatchQueue(IEqualityComparer<TKey>? comparer = null)
    {
        _pending = new Dictionary<TKey, TValue>(comparer);
    }

    /// <summary>
    /// Enqueues or upgrades the pending item for <paramref name="key"/>.
    /// Returns <see langword="true"/> only when the caller must schedule a UI flush.
    /// </summary>
    public bool Enqueue(TKey key, TValue value, Func<TValue, TValue, bool>? shouldReplace = null)
    {
        lock (_gate)
        {
            if (_pending.TryGetValue(key, out var existing))
            {
                if (shouldReplace is null || shouldReplace(existing, value))
                    _pending[key] = value;
            }
            else
            {
                _pending[key] = value;
            }

            if (_flushScheduled)
                return false;

            _flushScheduled = true;
            return true;
        }
    }

    /// <summary>
    /// Drains all currently queued items into <paramref name="destination"/> and resets the
    /// scheduled flag atomically so concurrent enqueues never get stranded.
    /// </summary>
    public int DrainInto(List<TValue> destination)
    {
        destination.Clear();
        lock (_gate)
        {
            if (_pending.Count > 0)
            {
                foreach (var value in _pending.Values)
                    destination.Add(value);
                _pending.Clear();
            }
            _flushScheduled = false;
            return destination.Count;
        }
    }

    /// <summary>
    /// Resets the scheduled flag if a dispatcher enqueue attempt failed, keeping queued items intact.
    /// </summary>
    public void MarkScheduleFailed()
    {
        lock (_gate)
        {
            _flushScheduled = false;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _pending.Clear();
            _flushScheduled = false;
        }
    }
}

/// <summary>
/// Lock-protected FIFO batch queue that coalesces worker-thread completions into bounded
/// per-frame UI thread turns (zero timers; guarantees no stranded items under concurrent enqueue/drain).
/// </summary>
internal sealed class BoundedWorkCoalescer<TItem>
{
    private readonly object _gate = new();
    private readonly Queue<TItem> _queue = new();
    private bool _pumpScheduled;

    /// <summary>
    /// Enqueues <paramref name="item"/> and returns <see langword="true"/> only if the caller
    /// should schedule a UI pump turn.
    /// </summary>
    public bool Enqueue(TItem item)
    {
        lock (_gate)
        {
            _queue.Enqueue(item);
            if (_pumpScheduled)
                return false;

            _pumpScheduled = true;
            return true;
        }
    }

    /// <summary>
    /// Drains up to <paramref name="maxBatchSize"/> items into <paramref name="destination"/>.
    /// Returns <see langword="true"/> if more items remain and the caller should schedule a follow-up turn
    /// (leaving the pump marked scheduled); otherwise resets the scheduled flag atomically.
    /// </summary>
    public bool DrainBatch(List<TItem> destination, int maxBatchSize)
    {
        destination.Clear();
        int limit = Math.Max(1, maxBatchSize);
        lock (_gate)
        {
            while (destination.Count < limit && _queue.Count > 0)
                destination.Add(_queue.Dequeue());

            if (_queue.Count > 0)
                return true;

            _pumpScheduled = false;
            return false;
        }
    }

    /// <summary>
    /// Drains all remaining items (e.g., on window hide/close cleanup) and resets the scheduled flag.
    /// </summary>
    public int DrainAll(List<TItem> destination)
    {
        destination.Clear();
        lock (_gate)
        {
            while (_queue.Count > 0)
                destination.Add(_queue.Dequeue());
            _pumpScheduled = false;
            return destination.Count;
        }
    }

    public void MarkScheduleFailed()
    {
        lock (_gate)
        {
            _pumpScheduled = false;
        }
    }
}
