namespace WallArchivist.Services;

/// <summary>
/// Animated GIF playback policy inside the Workshop browser.
/// </summary>
internal enum WorkshopPreviewPlaybackMode
{
    HoverOnly,
    All,
    Off
}

/// <summary>
/// Diagnostic snapshot of cache usage and GC native memory pressure accounting.
/// </summary>
internal sealed record WorkshopPreviewCacheSnapshot(
    long TotalBytes,
    long DetailHeroBytes,
    int StaticEntryCount,
    int ActiveGifCount,
    long TrackedPressureBytes,
    long EvictedCount,
    long RejectedOversizeCount,
    bool LowMemory,
    WorkshopPreviewPlaybackMode RequestedPlaybackMode,
    WorkshopPreviewPlaybackMode EffectivePlaybackMode,
    int EffectiveDecodeHeight,
    long MaxTotalBytes,
    int MaxStaticEntries,
    int MaxActiveGifStreams);

/// <summary>
/// Loaded typed preview resource and its estimated native/managed footprint in bytes.
/// </summary>
internal sealed record WorkshopPreviewLoadResult<TResource>(
    TResource Resource,
    long EstimatedBytes,
    bool IsGif) where TResource : class;

/// <summary>
/// Deterministic native memory-pressure ledger wrapping <see cref="GC.AddMemoryPressure"/> /
/// <see cref="GC.RemoveMemoryPressure"/> so <see cref="Dispose"/> always zeroes tracked pressure.
/// </summary>
internal sealed class WorkshopPreviewMemoryPressure : IDisposable
{
    private readonly Action<long> _addPressure;
    private readonly Action<long> _removePressure;
    private readonly object _gate = new();
    private long _trackedBytes;

    public WorkshopPreviewMemoryPressure(
        Action<long>? addPressure = null,
        Action<long>? removePressure = null)
    {
        _addPressure = addPressure ?? GC.AddMemoryPressure;
        _removePressure = removePressure ?? GC.RemoveMemoryPressure;
    }

    public long TrackedBytes
    {
        get { lock (_gate) return _trackedBytes; }
    }

    public void Add(long bytes)
    {
        if (bytes <= 0) return;
        lock (_gate)
        {
            _trackedBytes += bytes;
            _addPressure(bytes);
        }
    }

    public void Remove(long bytes)
    {
        if (bytes <= 0) return;
        lock (_gate)
        {
            long delta = Math.Min(bytes, _trackedBytes);
            if (delta <= 0) return;
            _trackedBytes -= delta;
            _removePressure(delta);
        }
    }

    public void ReleaseAll()
    {
        lock (_gate)
        {
            if (_trackedBytes <= 0) return;
            long delta = _trackedBytes;
            _trackedBytes = 0;
            _removePressure(delta);
        }
    }

    public void Dispose() => ReleaseAll();
}

/// <summary>
/// Pure-.NET LRU budget and eviction policy engine for Workshop card thumbnails, active GIF streams,
/// and the single-slot detail hero preview. Zero WinUI dependency.
/// </summary>
internal sealed class WorkshopPreviewCachePolicy
{
    private sealed class PolicyEntry
    {
        public required ulong Id { get; init; }
        public required long EstimatedBytes { get; set; }
        public required bool IsGif { get; set; }
        public bool IsPinned { get; set; }
        public LinkedListNode<PolicyEntry>? Node { get; set; }
    }

    private readonly WorkshopPreviewCacheLimits _baseLimits;
    private readonly Dictionary<ulong, PolicyEntry> _entries = new();
    private readonly LinkedList<PolicyEntry> _lru = new();

    private bool _lowMemory;
    private WorkshopPreviewPlaybackMode _requestedMode = WorkshopPreviewPlaybackMode.HoverOnly;
    private long _cardBytes;
    private long _detailHeroBytes;
    private int _staticCount;
    private int _activeGifCount;
    private long _evictedCount;

    public WorkshopPreviewCachePolicy(WorkshopPreviewCacheLimits? limits = null)
    {
        _baseLimits = limits ?? new WorkshopPreviewCacheLimits();
    }

    public WorkshopPreviewCacheLimits ActiveLimits => _lowMemory ? _baseLimits.ForLowMemory() : _baseLimits;
    public bool LowMemory => _lowMemory;
    public WorkshopPreviewPlaybackMode RequestedPlaybackMode => _requestedMode;
    public WorkshopPreviewPlaybackMode EffectivePlaybackMode => _lowMemory ? WorkshopPreviewPlaybackMode.Off : _requestedMode;
    public int EffectiveDecodeHeight => _lowMemory ? _baseLimits.LowMemoryDecodeHeight : _baseLimits.NormalDecodeHeight;
    public long TotalBytes => _cardBytes + _detailHeroBytes;
    public long DetailHeroBytes => _detailHeroBytes;
    public int StaticCount => _staticCount;
    public int ActiveGifCount => _activeGifCount;
    public long EvictedCount => _evictedCount;

    public static bool CanBindPreview(bool isDisposed, bool isAnimatedGif, WorkshopPreviewPlaybackMode playbackMode) =>
        !isDisposed && !(isAnimatedGif && playbackMode == WorkshopPreviewPlaybackMode.Off);

    /// <summary>
    /// Atomically reserves an in-flight animated GIF decode slot before hopping to the UI thread
    /// so concurrent download completions cannot burst past <paramref name="maxActiveGifStreams"/>.
    /// </summary>
    public static bool TryReserveGifDecodeSlot(ref int inFlightCount, int activeGifCount, int maxActiveGifStreams)
    {
        if (maxActiveGifStreams <= 0 || activeGifCount >= maxActiveGifStreams)
            return false;

        while (true)
        {
            int current = Volatile.Read(ref inFlightCount);
            if (current < 0) current = 0;
            if (current + activeGifCount >= maxActiveGifStreams)
                return false;
            if (Interlocked.CompareExchange(ref inFlightCount, current + 1, current) == current)
                return true;
        }
    }

    public bool ShouldPlayGif(bool isHovered, bool isInViewport) =>
        EffectivePlaybackMode switch
        {
            WorkshopPreviewPlaybackMode.Off => false,
            WorkshopPreviewPlaybackMode.All => isInViewport,
            _ => isHovered && isInViewport
        };

    public bool TryTouch(ulong itemId)
    {
        if (!_entries.TryGetValue(itemId, out var entry) || entry.Node is null)
            return false;
        _lru.Remove(entry.Node);
        _lru.AddLast(entry.Node);
        return true;
    }

    public bool SetPinned(ulong itemId, bool pinned)
    {
        if (!_entries.TryGetValue(itemId, out var entry))
            return false;
        entry.IsPinned = pinned;
        return true;
    }

    public long SetDetailHero(long estimatedBytes, out List<ulong> evictedCardIds)
    {
        long previous = _detailHeroBytes;
        _detailHeroBytes = Math.Max(0, estimatedBytes);
        evictedCardIds = [];
        var detailed = new List<(ulong Id, long FreedBytes, bool WasGif)>();
        EnforceBudgetsDetailed(incomingBytes: 0, incomingStatic: 0, incomingGif: 0, detailed);
        foreach (var item in detailed) evictedCardIds.Add(item.Id);
        return _detailHeroBytes - previous;
    }

    public long ClearDetailHero()
    {
        long freed = _detailHeroBytes;
        _detailHeroBytes = 0;
        return freed;
    }

    public bool TryAdmit(
        ulong itemId,
        long estimatedBytes,
        bool isGif,
        out List<(ulong Id, long FreedBytes, bool WasGif)> evicted)
    {
        evicted = [];
        long safeBytes = Math.Max(0, estimatedBytes);
        var limits = ActiveLimits;

        if (isGif && (EffectivePlaybackMode == WorkshopPreviewPlaybackMode.Off || limits.MaxActiveGifStreams <= 0))
            return false;

        if (safeBytes + _detailHeroBytes > limits.MaxTotalBytes)
            return false;

        if (_entries.TryGetValue(itemId, out var replacing))
        {
            RemoveEntry(replacing);
            evicted.Add((replacing.Id, replacing.EstimatedBytes, replacing.IsGif));
        }

        var evictedDetailed = new List<(ulong, long, bool)>();
        EnforceBudgetsDetailed(safeBytes, incomingStatic: isGif ? 0 : 1, incomingGif: isGif ? 1 : 0, evictedDetailed);
        evicted.AddRange(evictedDetailed);

        if (safeBytes + TotalBytes > limits.MaxTotalBytes)
            return false;

        var entry = new PolicyEntry { Id = itemId, EstimatedBytes = safeBytes, IsGif = isGif };
        entry.Node = _lru.AddLast(entry);
        _entries[itemId] = entry;
        _cardBytes += safeBytes;
        if (isGif) _activeGifCount++;
        else _staticCount++;
        return true;
    }

    public bool TryRemove(ulong itemId, out long freedBytes, out bool wasGif)
    {
        if (!_entries.TryGetValue(itemId, out var entry))
        {
            freedBytes = 0;
            wasGif = false;
            return false;
        }
        freedBytes = entry.EstimatedBytes;
        wasGif = entry.IsGif;
        RemoveEntry(entry);
        return true;
    }

    public List<(ulong Id, long FreedBytes, bool WasGif)> SetPlaybackMode(WorkshopPreviewPlaybackMode mode)
    {
        _requestedMode = mode;
        var evicted = new List<(ulong, long, bool)>();
        if (EffectivePlaybackMode == WorkshopPreviewPlaybackMode.Off)
            EvictAllGifs(evicted);
        return evicted;
    }

    public List<(ulong Id, long FreedBytes, bool WasGif)> SetLowMemory(bool enabled)
    {
        _lowMemory = enabled;
        var evicted = new List<(ulong, long, bool)>();
        if (EffectivePlaybackMode == WorkshopPreviewPlaybackMode.Off)
            EvictAllGifs(evicted);
        EnforceBudgetsDetailed(incomingBytes: 0, incomingStatic: 0, incomingGif: 0, evicted);
        return evicted;
    }

    public List<(ulong Id, long FreedBytes, bool WasGif)> ClearAll()
    {
        var evicted = new List<(ulong, long, bool)>(_entries.Count);
        foreach (var entry in _entries.Values)
            evicted.Add((entry.Id, entry.EstimatedBytes, entry.IsGif));
        _entries.Clear();
        _lru.Clear();
        _cardBytes = 0;
        _detailHeroBytes = 0;
        _staticCount = 0;
        _activeGifCount = 0;
        return evicted;
    }

    private void EvictAllGifs(List<(ulong Id, long FreedBytes, bool WasGif)> evicted)
    {
        var node = _lru.First;
        while (node is not null)
        {
            var next = node.Next;
            if (node.Value.IsGif)
            {
                var entry = node.Value;
                RemoveEntry(entry);
                evicted.Add((entry.Id, entry.EstimatedBytes, true));
                _evictedCount++;
            }
            node = next;
        }
    }

    private void EnforceBudgetsDetailed(
        long incomingBytes,
        int incomingStatic,
        int incomingGif,
        List<(ulong Id, long FreedBytes, bool WasGif)> evicted)
    {
        var limits = ActiveLimits;

        while (incomingGif > 0 && _activeGifCount + incomingGif > limits.MaxActiveGifStreams)
        {
            var victim = FindOldest(requireGif: true, requireStatic: false);
            if (victim is null) break;
            RemoveEntry(victim);
            evicted.Add((victim.Id, victim.EstimatedBytes, victim.IsGif));
            _evictedCount++;
        }

        while (limits.MaxStaticEntries > 0 && _staticCount + incomingStatic > limits.MaxStaticEntries)
        {
            var victim = FindOldest(requireGif: false, requireStatic: true);
            if (victim is null) break;
            RemoveEntry(victim);
            evicted.Add((victim.Id, victim.EstimatedBytes, victim.IsGif));
            _evictedCount++;
        }

        while (TotalBytes + incomingBytes > limits.MaxTotalBytes)
        {
            var victim = FindOldest(requireGif: false, requireStatic: false);
            if (victim is null) break;
            RemoveEntry(victim);
            evicted.Add((victim.Id, victim.EstimatedBytes, victim.IsGif));
            _evictedCount++;
        }
    }

    private PolicyEntry? FindOldest(bool requireGif, bool requireStatic)
    {
        PolicyEntry? pinnedFallback = null;
        for (var node = _lru.First; node is not null; node = node.Next)
        {
            var entry = node.Value;
            if (requireGif && !entry.IsGif) continue;
            if (requireStatic && entry.IsGif) continue;
            if (!entry.IsPinned) return entry;
            pinnedFallback ??= entry;
        }
        return pinnedFallback;
    }

    private void RemoveEntry(PolicyEntry entry)
    {
        if (entry.Node is not null)
        {
            _lru.Remove(entry.Node);
            entry.Node = null;
        }
        _entries.Remove(entry.Id);
        _cardBytes = Math.Max(0, _cardBytes - entry.EstimatedBytes);
        if (entry.IsGif) _activeGifCount = Math.Max(0, _activeGifCount - 1);
        else _staticCount = Math.Max(0, _staticCount - 1);
    }
}

/// <summary>
/// Pure-.NET budgeted preview resource cache with single-flight deduplication (caller cancellation
/// isolated from shared loaders), strict byte/static/GIF caps, independent single-slot detail hero
/// management, LowMemory degradation, deterministic GC memory-pressure accounting, and full one-shot
/// <see cref="Dispose"/> cleanup.
/// </summary>
internal sealed class WorkshopPreviewCache<TResource> : IDisposable where TResource : class
{
    private sealed class InflightEntry
    {
        public required Task<TResource?> Task { get; init; }
        public required CancellationTokenSource Cts { get; init; }
    }

    private readonly WorkshopPreviewCachePolicy _policy;
    private readonly WorkshopPreviewMemoryPressure _pressure;
    private readonly Action<TResource> _disposeResource;
    private readonly Action<ulong, TResource>? _stopGifCallback;
    private CancellationTokenSource _cycleCts = new();
    private readonly object _gate = new();

    private readonly Dictionary<ulong, (TResource Resource, long Bytes, bool IsGif)> _resources = new();
    private readonly Dictionary<ulong, InflightEntry> _inflight = new();

    private (ulong Id, TResource Resource, long Bytes)? _detailHero;
    private ulong? _hoveredItemId;
    private int _generation;
    private long _rejectedOversizeCount;
    private volatile bool _disposed;

    public WorkshopPreviewCache(
        WorkshopPreviewCacheLimits? limits = null,
        Action<TResource>? disposeResource = null,
        Action<ulong, TResource>? stopGifCallback = null,
        WorkshopPreviewMemoryPressure? memoryPressure = null)
    {
        _policy = new WorkshopPreviewCachePolicy(limits);
        _pressure = memoryPressure ?? new WorkshopPreviewMemoryPressure();
        _disposeResource = disposeResource ?? (static r => (r as IDisposable)?.Dispose());
        _stopGifCallback = stopGifCallback;
    }

    public bool TryGet(ulong itemId, out TResource resource)
    {
        lock (_gate)
        {
            if (!_disposed && _resources.TryGetValue(itemId, out var entry))
            {
                _policy.TryTouch(itemId);
                resource = entry.Resource;
                return true;
            }
        }
        resource = null!;
        return false;
    }

    public async Task<TResource?> GetOrLoadAsync(
        ulong itemId,
        Func<CancellationToken, Task<WorkshopPreviewLoadResult<TResource>?>> loader,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(loader);
        if (_disposed || ct.IsCancellationRequested || itemId == 0)
            return null;

        Task<TResource?> shared;
        lock (_gate)
        {
            if (_disposed) return null;
            if (_resources.TryGetValue(itemId, out var cached))
            {
                _policy.TryTouch(itemId);
                return cached.Resource;
            }

            if (!_inflight.TryGetValue(itemId, out var inflight))
            {
                int gen = _generation;
                var entryCts = CancellationTokenSource.CreateLinkedTokenSource(_cycleCts.Token);
                InflightEntry created = null!;
                var task = LoadSingleFlightAsync(itemId, gen, entryCts, loader, () => created);
                created = new InflightEntry { Task = task, Cts = entryCts };
                shared = task;
                if (!task.IsCompleted)
                    _inflight[itemId] = created;
            }
            else
            {
                shared = inflight.Task;
            }
        }

        try
        {
            // Every caller waits with its own ct so cancelling caller A does not abort caller B.
            return ct.CanBeCanceled
                ? await shared.WaitAsync(ct).ConfigureAwait(false)
                : await shared.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    public bool TryPut(ulong itemId, TResource resource, long estimatedBytes, bool isGif)
    {
        ArgumentNullException.ThrowIfNull(resource);
        var toDispose = new List<(ulong Id, TResource Resource, bool WasGif)>();
        bool admitted;

        lock (_gate)
        {
            if (_disposed || itemId == 0)
            {
                toDispose.Add((itemId, resource, isGif));
                admitted = false;
            }
            else
            {
                admitted = TryAdmitLocked(itemId, resource, estimatedBytes, isGif, toDispose);
                if (!admitted)
                {
                    Interlocked.Increment(ref _rejectedOversizeCount);
                    toDispose.Add((itemId, resource, isGif));
                }
            }
        }

        ReleaseDetachedResources(toDispose);
        return admitted;
    }

    public void SetDetailHero(ulong itemId, TResource resource, long estimatedBytes)
    {
        ArgumentNullException.ThrowIfNull(resource);
        (ulong Id, TResource Resource, long Bytes)? oldHero = null;
        var evictedCards = new List<(ulong Id, TResource Resource, bool WasGif)>();

        lock (_gate)
        {
            if (_disposed)
            {
                oldHero = (itemId, resource, 0);
            }
            else
            {
                long safeBytes = Math.Max(0, estimatedBytes);
                if (safeBytes > _policy.ActiveLimits.MaxTotalBytes)
                {
                    Interlocked.Increment(ref _rejectedOversizeCount);
                    oldHero = (itemId, resource, 0);
                }
                else
                {
                    oldHero = _detailHero;
                    long delta = _policy.SetDetailHero(safeBytes, out var evictedIds);
                    if (delta > 0) _pressure.Add(delta);
                    else if (delta < 0) _pressure.Remove(-delta);

                    foreach (ulong evictedId in evictedIds)
                        DetachCardLocked(evictedId, evictedCards);

                    _detailHero = (itemId, resource, safeBytes);
                }
            }
        }

        if (oldHero is { } hero)
            DisposeSafe(hero.Resource);
        ReleaseDetachedResources(evictedCards);
    }

    public void ClearDetailHero()
    {
        (ulong Id, TResource Resource, long Bytes)? oldHero;
        lock (_gate)
        {
            oldHero = _detailHero;
            _detailHero = null;
            long freed = _policy.ClearDetailHero();
            if (freed > 0) _pressure.Remove(freed);
        }

        if (oldHero is { } hero)
            DisposeSafe(hero.Resource);
    }

    public void SetPinned(ulong itemId, bool pinned)
    {
        lock (_gate) _policy.SetPinned(itemId, pinned);
    }

    public void SetHoveredItem(ulong? itemId)
    {
        lock (_gate) _hoveredItemId = itemId;
    }

    public bool ShouldPlayGif(ulong itemId, bool isInViewport)
    {
        lock (_gate) return !_disposed && _policy.ShouldPlayGif(_hoveredItemId == itemId, isInViewport);
    }

    public void SetPlaybackMode(WorkshopPreviewPlaybackMode mode)
    {
        var evicted = new List<(ulong Id, TResource Resource, bool WasGif)>();
        lock (_gate)
        {
            if (_disposed) return;
            if (mode == WorkshopPreviewPlaybackMode.Off) _generation++;
            foreach (var item in _policy.SetPlaybackMode(mode))
                DetachAlreadyRemovedFromPolicyLocked(item.Id, item.FreedBytes, item.WasGif, evicted);
        }
        ReleaseDetachedResources(evicted);
    }

    public void SetLowMemory(bool enabled)
    {
        var evicted = new List<(ulong Id, TResource Resource, bool WasGif)>();
        lock (_gate)
        {
            if (_disposed) return;
            if (enabled) _generation++;
            foreach (var item in _policy.SetLowMemory(enabled))
                DetachAlreadyRemovedFromPolicyLocked(item.Id, item.FreedBytes, item.WasGif, evicted);
        }
        ReleaseDetachedResources(evicted);
    }

    /// <summary>
    /// Immediately stops, evicts, and disposes previews for items hidden by rating revocation,
    /// and bumps generation so in-flight sensitive loads cannot re-enter cache or pressure accounting.
    /// </summary>
    public void RemoveItems(IEnumerable<ulong> itemIds)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        var detached = new List<(ulong Id, TResource Resource, bool WasGif)>();
        (ulong Id, TResource Resource, long Bytes)? oldHero = null;

        lock (_gate)
        {
            _generation++;
            foreach (ulong id in itemIds)
            {
                _inflight.Remove(id);
                if (_policy.TryRemove(id, out long freed, out bool wasGif))
                    DetachAlreadyRemovedFromPolicyLocked(id, freed, wasGif, detached);

                if (_detailHero is { } hero && hero.Id == id)
                {
                    oldHero = hero;
                    _detailHero = null;
                    long heroFreed = _policy.ClearDetailHero();
                    if (heroFreed > 0) _pressure.Remove(heroFreed);
                }
            }
        }

        if (oldHero is { } removedHero)
            DisposeSafe(removedHero.Resource);
        ReleaseDetachedResources(detached);
    }

    public void RecordOversizeRejection() => Interlocked.Increment(ref _rejectedOversizeCount);

    public WorkshopPreviewCacheSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            var limits = _policy.ActiveLimits;
            return new WorkshopPreviewCacheSnapshot(
                TotalBytes: _policy.TotalBytes,
                DetailHeroBytes: _policy.DetailHeroBytes,
                StaticEntryCount: _policy.StaticCount,
                ActiveGifCount: _policy.ActiveGifCount,
                TrackedPressureBytes: _pressure.TrackedBytes,
                EvictedCount: _policy.EvictedCount,
                RejectedOversizeCount: Interlocked.Read(ref _rejectedOversizeCount),
                LowMemory: _policy.LowMemory,
                RequestedPlaybackMode: _policy.RequestedPlaybackMode,
                EffectivePlaybackMode: _policy.EffectivePlaybackMode,
                EffectiveDecodeHeight: _policy.EffectiveDecodeHeight,
                MaxTotalBytes: limits.MaxTotalBytes,
                MaxStaticEntries: limits.MaxStaticEntries,
                MaxActiveGifStreams: limits.MaxActiveGifStreams);
        }
    }

    /// <summary>
    /// Cancels and removes in-flight loads whose item IDs are not in <paramref name="keepIds"/>
    /// while preserving already-cached entries for instant Back navigation.
    /// Freed CTS instances are disposed by each loader's <c>finally</c> block after unwinding.
    /// </summary>
    public int CancelInFlightExcept(IReadOnlySet<ulong> keepIds)
    {
        ArgumentNullException.ThrowIfNull(keepIds);
        List<CancellationTokenSource>? toCancel = null;
        lock (_gate)
        {
            if (_inflight.Count == 0) return 0;
            List<ulong>? removeIds = null;
            foreach (var kv in _inflight)
            {
                if (keepIds.Contains(kv.Key)) continue;
                removeIds ??= [];
                removeIds.Add(kv.Key);
                toCancel ??= [];
                toCancel.Add(kv.Value.Cts);
            }
            if (removeIds is not null)
            {
                for (int i = 0; i < removeIds.Count; i++)
                    _inflight.Remove(removeIds[i]);
            }
        }

        if (toCancel is null) return 0;
        for (int i = 0; i < toCancel.Count; i++)
        {
            try { toCancel[i].Cancel(); }
            catch (ObjectDisposedException) { }
        }
        return toCancel.Count;
    }

    public void Clear()
    {
        var detached = new List<(ulong Id, TResource Resource, bool WasGif)>();
        (ulong Id, TResource Resource, long Bytes)? oldHero;
        CancellationTokenSource? canceledCycle;
        List<CancellationTokenSource>? canceledInflight = null;

        lock (_gate)
        {
            _generation++;
            if (_inflight.Count > 0)
            {
                canceledInflight = new List<CancellationTokenSource>(_inflight.Count);
                foreach (var entry in _inflight.Values)
                    canceledInflight.Add(entry.Cts);
                _inflight.Clear();
            }
            canceledCycle = _cycleCts;
            if (!_disposed)
                _cycleCts = new CancellationTokenSource();
            oldHero = _detailHero;
            _detailHero = null;
            foreach (var item in _policy.ClearAll())
                DetachAlreadyRemovedFromPolicyLocked(item.Id, item.FreedBytes, item.WasGif, detached);
            _pressure.ReleaseAll();
        }

        // Cancel in-flight HTTP downloads & decodes immediately (do not Dispose timer-less CTS here to stay
        // 100% race-free with concurrent loader ct.Register calls; Dispose() cleans up the final _cycleCts).
        if (canceledInflight is not null)
        {
            for (int i = 0; i < canceledInflight.Count; i++)
            {
                try { canceledInflight[i].Cancel(); }
                catch (ObjectDisposedException) { }
            }
        }
        if (canceledCycle is not null)
        {
            try { canceledCycle.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        if (oldHero is { } hero)
            DisposeSafe(hero.Resource);
        ReleaseDetachedResources(detached);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Clear();
        _pressure.Dispose();
        try { _cycleCts.Dispose(); }
        catch (ObjectDisposedException) { }
    }

    private async Task<TResource?> LoadSingleFlightAsync(
        ulong itemId,
        int generation,
        CancellationTokenSource entryCts,
        Func<CancellationToken, Task<WorkshopPreviewLoadResult<TResource>?>> loader,
        Func<InflightEntry> selfProvider)
    {
        CancellationToken entryToken = entryCts.Token;
        try
        {
            var loaded = await loader(entryToken).ConfigureAwait(false);
            if (loaded is null) return null;

            var toDispose = new List<(ulong Id, TResource Resource, bool WasGif)>();
            TResource? winner;

            lock (_gate)
            {
                if (_disposed || generation != _generation || entryToken.IsCancellationRequested)
                {
                    toDispose.Add((itemId, loaded.Resource, loaded.IsGif));
                    winner = null;
                }
                else if (_resources.TryGetValue(itemId, out var existing))
                {
                    _policy.TryTouch(itemId);
                    toDispose.Add((itemId, loaded.Resource, loaded.IsGif));
                    winner = existing.Resource;
                }
                else if (TryAdmitLocked(itemId, loaded.Resource, loaded.EstimatedBytes, loaded.IsGif, toDispose))
                {
                    winner = loaded.Resource;
                }
                else
                {
                    Interlocked.Increment(ref _rejectedOversizeCount);
                    toDispose.Add((itemId, loaded.Resource, loaded.IsGif));
                    winner = null;
                }
            }

            ReleaseDetachedResources(toDispose);
            return winner;
        }
        catch (OperationCanceledException) when (entryToken.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            lock (_gate)
            {
                var self = selfProvider();
                if (self is not null && _inflight.TryGetValue(itemId, out var current) && ReferenceEquals(current, self))
                    _inflight.Remove(itemId);
            }
            try { entryCts.Dispose(); }
            catch (ObjectDisposedException) { }
        }
    }

    private bool TryAdmitLocked(
        ulong itemId,
        TResource resource,
        long estimatedBytes,
        bool isGif,
        List<(ulong Id, TResource Resource, bool WasGif)> evicted)
    {
        if (!_policy.TryAdmit(itemId, estimatedBytes, isGif, out var evictedItems))
            return false;

        foreach (var item in evictedItems)
            DetachAlreadyRemovedFromPolicyLocked(item.Id, item.FreedBytes, item.WasGif, evicted);

        long safeBytes = Math.Max(0, estimatedBytes);
        _resources[itemId] = (resource, safeBytes, isGif);
        _pressure.Add(safeBytes);
        return true;
    }

    private void DetachCardLocked(ulong itemId, List<(ulong Id, TResource Resource, bool WasGif)> detached)
    {
        if (!_resources.Remove(itemId, out var entry)) return;
        _pressure.Remove(entry.Bytes);
        detached.Add((itemId, entry.Resource, entry.IsGif));
    }

    private void DetachAlreadyRemovedFromPolicyLocked(
        ulong itemId,
        long freedBytes,
        bool wasGif,
        List<(ulong Id, TResource Resource, bool WasGif)> detached)
    {
        if (_resources.Remove(itemId, out var entry))
        {
            _pressure.Remove(entry.Bytes);
            detached.Add((itemId, entry.Resource, entry.IsGif));
        }
        else if (freedBytes > 0)
        {
            _pressure.Remove(freedBytes);
        }
    }

    private void ReleaseDetachedResources(List<(ulong Id, TResource Resource, bool WasGif)> detached)
    {
        foreach (var item in detached)
        {
            if (item.WasGif)
            {
                try { _stopGifCallback?.Invoke(item.Id, item.Resource); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { }
            }
            DisposeSafe(item.Resource);
        }
    }

    private void DisposeSafe(TResource resource)
    {
        try { _disposeResource(resource); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
    }
}
