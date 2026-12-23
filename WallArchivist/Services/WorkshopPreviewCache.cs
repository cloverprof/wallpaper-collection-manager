using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Http;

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
/// Hard memory/count/download budgets for <see cref="WorkshopPreviewCachePolicy"/> and
/// <see cref="WorkshopPreviewStreamDownloader"/>.
/// </summary>
internal sealed record WorkshopPreviewCacheLimits
{
    public const long DefaultMaxTotalBytes = 48L * 1024 * 1024;
    public const int DefaultMaxStaticEntries = 96;
    public const int DefaultMaxActiveGifStreams = 24;
    public const int DefaultMaxStaticDownloadBytes = 2 * 1024 * 1024;
    public const int DefaultMaxGifDownloadBytes = 4 * 1024 * 1024;
    public const int DefaultCardPreviewDimension = 512;
    public const int DefaultDetailPreviewDimension = 1280;
    public const int DefaultNormalDecodeHeight = 240;
    public const int DefaultLowMemoryDecodeHeight = 160;

    public long MaxTotalBytes { get; init; } = DefaultMaxTotalBytes;
    public int MaxStaticEntries { get; init; } = DefaultMaxStaticEntries;
    public int MaxActiveGifStreams { get; init; } = DefaultMaxActiveGifStreams;
    public int MaxStaticDownloadBytes { get; init; } = DefaultMaxStaticDownloadBytes;
    public int MaxGifDownloadBytes { get; init; } = DefaultMaxGifDownloadBytes;
    public int CardPreviewDimension { get; init; } = DefaultCardPreviewDimension;
    public int DetailPreviewDimension { get; init; } = DefaultDetailPreviewDimension;
    public int NormalDecodeHeight { get; init; } = DefaultNormalDecodeHeight;
    public int LowMemoryDecodeHeight { get; init; } = DefaultLowMemoryDecodeHeight;

    public WorkshopPreviewCacheLimits ForLowMemory() => this with
    {
        MaxTotalBytes = Math.Max(1024, MaxTotalBytes / 2),
        MaxStaticEntries = Math.Max(1, MaxStaticEntries / 2),
        MaxActiveGifStreams = 0
    };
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
/// Result of a bounded streaming preview download.
/// </summary>
internal sealed record WorkshopPreviewDownloadResult(
    byte[]? Bytes,
    bool IsGif,
    bool RejectedOversize,
    long? ContentLength,
    string? FailureReason,
    string ResolvedUrl,
    bool UsedFallbackChannel);

/// <summary>
/// Loaded typed preview resource and its estimated native/managed footprint in bytes.
/// </summary>
internal sealed record WorkshopPreviewLoadResult<TResource>(
    TResource Resource,
    long EstimatedBytes,
    bool IsGif) where TResource : class;

/// <summary>
/// URL normalization and image-format sniffing helpers shared across preview cache and downloader.
/// </summary>
internal static class WorkshopPreviewFormatHelper
{
    public static bool IsGifBytes(ReadOnlySpan<byte> data) =>
        data.Length >= 6
        && data[0] == (byte)'G'
        && data[1] == (byte)'I'
        && data[2] == (byte)'F'
        && data[3] == (byte)'8'
        && (data[4] == (byte)'7' || data[4] == (byte)'9')
        && data[5] == (byte)'a';

    public static bool IsGifContentType(string? mediaType) =>
        string.Equals(mediaType?.Trim(), "image/gif", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Builds a letterbox-free card preview URL (default 512px) eliminating Steam black sidebars.
    /// </summary>
    public static string BuildCardPreviewUrl(string? rawPreviewUrl, int maxDimension = WorkshopPreviewCacheLimits.DefaultCardPreviewDimension) =>
        WorkshopSubscriptions.BuildCardPreviewUrl(rawPreviewUrl, maxDimension);

    /// <summary>
    /// Builds a letterbox-free on-demand detail hero URL (default 1280px).
    /// </summary>
    public static string BuildDetailPreviewUrl(string? rawPreviewUrl, int maxDimension = WorkshopPreviewCacheLimits.DefaultDetailPreviewDimension)
    {
        int dim = Math.Clamp(maxDimension, 512, 2048);
        return WorkshopSubscriptions.BuildResizedPreviewUrl(rawPreviewUrl, dim, dim, letterbox: false);
    }
}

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

    public WorkshopPreviewPlaybackMode EffectivePlaybackMode =>
        _lowMemory ? WorkshopPreviewPlaybackMode.Off : _requestedMode;

    public int EffectiveDecodeHeight =>
        _lowMemory ? _baseLimits.LowMemoryDecodeHeight : _baseLimits.NormalDecodeHeight;

    public long TotalBytes => _cardBytes + _detailHeroBytes;
    public long DetailHeroBytes => _detailHeroBytes;
    public int StaticCount => _staticCount;
    public int ActiveGifCount => _activeGifCount;
    public long EvictedCount => _evictedCount;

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
        EnforceBudgets(incomingBytes: 0, incomingIsGif: false, evictedCardIds);
        return _detailHeroBytes - previous;
    }

    public long ClearDetailHero()
    {
        long freed = _detailHeroBytes;
        _detailHeroBytes = 0;
        return freed;
    }

    /// <summary>
    /// Plans and applies eviction before admitting a card entry. Returns false if the single entry
    /// itself cannot fit inside the hard byte budget (or GIF playback is disabled).
    /// </summary>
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
        EnforceBudgetsDetailed(safeBytes, isGif, evictedDetailed);
        evicted.AddRange(evictedDetailed);

        if (safeBytes + TotalBytes > limits.MaxTotalBytes)
            return false;

        var entry = new PolicyEntry
        {
            Id = itemId,
            EstimatedBytes = safeBytes,
            IsGif = isGif
        };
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
        EnforceBudgetsDetailed(incomingBytes: 0, incomingIsGif: false, evicted);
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

    private void EnforceBudgets(long incomingBytes, bool incomingIsGif, List<ulong> evictedIds)
    {
        var detailed = new List<(ulong Id, long FreedBytes, bool WasGif)>();
        EnforceBudgetsDetailed(incomingBytes, incomingIsGif, detailed);
        foreach (var item in detailed)
            evictedIds.Add(item.Id);
    }

    private void EnforceBudgetsDetailed(
        long incomingBytes,
        bool incomingIsGif,
        List<(ulong Id, long FreedBytes, bool WasGif)> evicted)
    {
        var limits = ActiveLimits;

        while (incomingIsGif && _activeGifCount >= limits.MaxActiveGifStreams)
        {
            var victim = FindOldest(requireGif: true, requireStatic: false);
            if (victim is null) break;
            RemoveEntry(victim);
            evicted.Add((victim.Id, victim.EstimatedBytes, victim.IsGif));
            _evictedCount++;
        }

        while (!incomingIsGif && _staticCount >= limits.MaxStaticEntries && limits.MaxStaticEntries > 0)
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
/// Bounded streaming HTTP preview downloader enforcing strict static (2 MB) and GIF (4 MB) byte caps
/// via <see cref="HttpCompletionOption.ResponseHeadersRead"/> (never calls unbounded <c>ReadAsByteArrayAsync</c>).
/// Remembers the recently healthy channel (system proxy vs direct) and rewrites Steam CDN URLs without letterboxing.
/// </summary>
internal sealed class WorkshopPreviewStreamDownloader : IDisposable
{
    private const int ReadBufferSize = 8192;
    private static readonly TimeSpan ChannelPreferenceTtl = TimeSpan.FromMinutes(5);

    private readonly HttpClient _primaryClient;
    private readonly HttpClient? _fallbackClient;
    private readonly bool _ownsClients;
    private readonly TimeProvider _timeProvider;
    private readonly WorkshopPreviewCacheLimits _limits;
    private readonly SemaphoreSlim _concurrencyGate = new(6);

    private bool _preferFallbackChannel;
    private DateTimeOffset _fallbackPreferredUntilUtc;
    private long _rejectedOversizeCount;
    private volatile bool _disposed;

    public WorkshopPreviewStreamDownloader(
        WorkshopPreviewCacheLimits? limits = null,
        TimeProvider? timeProvider = null)
    {
        _limits = limits ?? new WorkshopPreviewCacheLimits();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _primaryClient = CreateDefaultClient(useProxy: true);
        _fallbackClient = CreateDefaultClient(useProxy: false);
        _ownsClients = true;
    }

    internal WorkshopPreviewStreamDownloader(
        HttpClient primaryClient,
        HttpClient? fallbackClient = null,
        WorkshopPreviewCacheLimits? limits = null,
        TimeProvider? timeProvider = null,
        bool ownsClients = false)
    {
        ArgumentNullException.ThrowIfNull(primaryClient);
        _primaryClient = primaryClient;
        _fallbackClient = fallbackClient;
        _limits = limits ?? new WorkshopPreviewCacheLimits();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _ownsClients = ownsClients;
    }

    public long RejectedOversizeCount => Interlocked.Read(ref _rejectedOversizeCount);

    public async Task<WorkshopPreviewDownloadResult> DownloadCardPreviewAsync(string? rawPreviewUrl, CancellationToken ct = default)
    {
        string url = WorkshopPreviewFormatHelper.BuildCardPreviewUrl(rawPreviewUrl, _limits.CardPreviewDimension);
        return await DownloadBoundedAsync(url, ct).ConfigureAwait(false);
    }

    public async Task<WorkshopPreviewDownloadResult> DownloadDetailPreviewAsync(string? rawPreviewUrl, CancellationToken ct = default)
    {
        string url = WorkshopPreviewFormatHelper.BuildDetailPreviewUrl(rawPreviewUrl, _limits.DetailPreviewDimension);
        return await DownloadBoundedAsync(url, ct).ConfigureAwait(false);
    }

    public async Task<WorkshopPreviewDownloadResult> DownloadBoundedAsync(string url, CancellationToken ct = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(url))
            return new(null, false, false, null, "Empty or disposed URL.", url ?? "", false);

        bool acquired = false;
        try
        {
            await _concurrencyGate.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;

            bool tryFallbackFirst = _fallbackClient is not null
                && _preferFallbackChannel
                && _timeProvider.GetUtcNow() < _fallbackPreferredUntilUtc;

            var firstClient = tryFallbackFirst ? _fallbackClient! : _primaryClient;
            var secondClient = tryFallbackFirst ? _primaryClient : _fallbackClient;

            var first = await FetchOnceAsync(firstClient, url, usedFallback: tryFallbackFirst, ct).ConfigureAwait(false);
            if (first.Bytes is not null || first.RejectedOversize || ct.IsCancellationRequested || secondClient is null)
                return first;

            var second = await FetchOnceAsync(secondClient, url, usedFallback: !tryFallbackFirst, ct).ConfigureAwait(false);
            if (second.Bytes is not null && !tryFallbackFirst)
            {
                _preferFallbackChannel = true;
                _fallbackPreferredUntilUtc = _timeProvider.GetUtcNow() + ChannelPreferenceTtl;
            }
            else if (second.Bytes is not null && tryFallbackFirst)
            {
                _preferFallbackChannel = false;
            }
            return second;
        }
        catch (OperationCanceledException)
        {
            return new(null, false, false, null, "Cancelled.", url, false);
        }
        catch (ObjectDisposedException)
        {
            return new(null, false, false, null, "Downloader disposed.", url, false);
        }
        finally
        {
            if (acquired)
            {
                try { _concurrencyGate.Release(); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    private async Task<WorkshopPreviewDownloadResult> FetchOnceAsync(
        HttpClient client,
        string url,
        bool usedFallback,
        CancellationToken ct)
    {
        try
        {
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return new(null, false, false, response.Content.Headers.ContentLength, $"HTTP {(int)response.StatusCode}", url, usedFallback);

            string? mediaType = response.Content.Headers.ContentType?.MediaType;
            bool headerIndicatesGif = WorkshopPreviewFormatHelper.IsGifContentType(mediaType);
            bool headerClearlyStatic = !string.IsNullOrWhiteSpace(mediaType)
                && mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                && !headerIndicatesGif;

            long? contentLength = response.Content.Headers.ContentLength;
            int maxGif = Math.Max(64, _limits.MaxGifDownloadBytes);
            int maxStatic = Math.Max(64, _limits.MaxStaticDownloadBytes);
            int upfrontCap = headerClearlyStatic ? maxStatic : maxGif;

            if (contentLength is { } declared && declared > upfrontCap)
            {
                Interlocked.Increment(ref _rejectedOversizeCount);
                return new(null, headerIndicatesGif, true, declared,
                    $"Content-Length {declared} exceeds {upfrontCap} byte limit.", url, usedFallback);
            }

            using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            byte[] rented = ArrayPool<byte>.Shared.Rent(ReadBufferSize);
            int initialCapacity = contentLength is > 0 and <= int.MaxValue
                ? (int)Math.Min(contentLength.Value, upfrontCap)
                : 16 * 1024;
            using var ms = new MemoryStream(initialCapacity);
            bool sniffed = false;
            bool isGif = headerIndicatesGif;
            int activeCap = headerClearlyStatic ? maxStatic : maxGif;

            try
            {
                while (true)
                {
                    int read = await stream.ReadAsync(rented.AsMemory(0, ReadBufferSize), ct).ConfigureAwait(false);
                    if (read == 0) break;

                    if (ms.Length + read > activeCap)
                    {
                        Interlocked.Increment(ref _rejectedOversizeCount);
                        return new(null, isGif, true, contentLength,
                            $"Stream exceeded {activeCap} byte limit.", url, usedFallback);
                    }

                    ms.Write(rented, 0, read);

                    if (!sniffed && ms.Length >= 6)
                    {
                        sniffed = true;
                        var headerSpan = ms.GetBuffer().AsSpan(0, 6);
                        isGif = headerIndicatesGif || WorkshopPreviewFormatHelper.IsGifBytes(headerSpan);
                        activeCap = isGif ? maxGif : maxStatic;
                        if (ms.Length > activeCap)
                        {
                            Interlocked.Increment(ref _rejectedOversizeCount);
                            return new(null, isGif, true, contentLength,
                                $"Static preview exceeded {activeCap} byte limit.", url, usedFallback);
                        }
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }

            if (ms.Length == 0)
                return new(null, isGif, false, 0, "Empty preview response.", url, usedFallback);

            byte[] resultBytes = ms.ToArray();
            if (!sniffed)
                isGif = headerIndicatesGif || WorkshopPreviewFormatHelper.IsGifBytes(resultBytes);

            int finalCap = isGif ? maxGif : maxStatic;
            if (resultBytes.Length > finalCap)
            {
                Interlocked.Increment(ref _rejectedOversizeCount);
                return new(null, isGif, true, contentLength,
                    $"Preview exceeded {finalCap} byte limit.", url, usedFallback);
            }

            return new(resultBytes, isGif, false, contentLength, null, url, usedFallback);
        }
        catch (HttpRequestException ex)
        {
            return new(null, false, false, null, ex.Message, url, usedFallback);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(null, false, false, null, "Timeout.", url, usedFallback);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _concurrencyGate.Dispose(); }
        catch (ObjectDisposedException) { }
        if (_ownsClients)
        {
            _primaryClient.Dispose();
            _fallbackClient?.Dispose();
        }
    }

    private static HttpClient CreateDefaultClient(bool useProxy)
    {
        var handler = new SocketsHttpHandler
        {
            UseCookies = false,
            UseProxy = useProxy,
            Proxy = useProxy ? HttpClient.DefaultProxy : null,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(4),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
    }
}

/// <summary>
/// Pure-.NET budgeted preview resource cache with single-flight deduplication, strict byte/static/GIF caps,
/// independent single-slot detail hero management, LowMemory degradation, deterministic GC memory-pressure
/// accounting, and full one-shot <see cref="Dispose"/> cleanup.
/// </summary>
internal sealed class WorkshopPreviewCache<TResource> : IDisposable where TResource : class
{
    private readonly WorkshopPreviewCachePolicy _policy;
    private readonly WorkshopPreviewMemoryPressure _pressure;
    private readonly Action<TResource> _disposeResource;
    private readonly Action<ulong, TResource>? _stopGifCallback;
    private readonly object _gate = new();

    private readonly Dictionary<ulong, (TResource Resource, long Bytes, bool IsGif)> _resources = new();
    private readonly Dictionary<ulong, Task<TResource?>> _inflight = new();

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

        int gen;
        Task<TResource?> shared;
        bool startedNew = false;

        lock (_gate)
        {
            if (_disposed) return null;
            if (_resources.TryGetValue(itemId, out var cached))
            {
                _policy.TryTouch(itemId);
                return cached.Resource;
            }

            gen = _generation;
            if (!_inflight.TryGetValue(itemId, out shared!))
            {
                startedNew = true;
                shared = LoadSingleFlightAsync(itemId, gen, loader, ct);
                if (!shared.IsCompleted)
                    _inflight[itemId] = shared;
            }
        }

        try
        {
            return ct.CanBeCanceled && !startedNew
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
                    _rejectedOversizeCount++;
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
                    _rejectedOversizeCount++;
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
        lock (_gate)
            _policy.SetPinned(itemId, pinned);
    }

    public void SetHoveredItem(ulong? itemId)
    {
        lock (_gate)
            _hoveredItemId = itemId;
    }

    public bool ShouldPlayGif(ulong itemId, bool isInViewport)
    {
        lock (_gate)
            return !_disposed && _policy.ShouldPlayGif(_hoveredItemId == itemId, isInViewport);
    }

    public void SetPlaybackMode(WorkshopPreviewPlaybackMode mode)
    {
        var evicted = new List<(ulong Id, TResource Resource, bool WasGif)>();
        lock (_gate)
        {
            if (_disposed) return;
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
    /// Immediately stops, evicts, and disposes previews for items hidden by rating revocation.
    /// </summary>
    public void RemoveItems(IEnumerable<ulong> itemIds)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        var detached = new List<(ulong Id, TResource Resource, bool WasGif)>();
        (ulong Id, TResource Resource, long Bytes)? oldHero = null;

        lock (_gate)
        {
            foreach (ulong id in itemIds)
            {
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

    public void RecordOversizeRejection() =>
        Interlocked.Increment(ref _rejectedOversizeCount);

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

    public void Clear()
    {
        var detached = new List<(ulong Id, TResource Resource, bool WasGif)>();
        (ulong Id, TResource Resource, long Bytes)? oldHero;

        lock (_gate)
        {
            _generation++;
            _inflight.Clear();
            oldHero = _detailHero;
            _detailHero = null;
            foreach (var item in _policy.ClearAll())
                DetachAlreadyRemovedFromPolicyLocked(item.Id, item.FreedBytes, item.WasGif, detached);
            _pressure.ReleaseAll();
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
    }

    private async Task<TResource?> LoadSingleFlightAsync(
        ulong itemId,
        int generation,
        Func<CancellationToken, Task<WorkshopPreviewLoadResult<TResource>?>> loader,
        CancellationToken ct)
    {
        WorkshopPreviewLoadResult<TResource>? loaded = null;
        try
        {
            loaded = await loader(ct).ConfigureAwait(false);
            if (loaded is null) return null;

            var toDispose = new List<(ulong Id, TResource Resource, bool WasGif)>();
            TResource? winner;

            lock (_gate)
            {
                if (_disposed || generation != _generation || ct.IsCancellationRequested)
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
                    _rejectedOversizeCount++;
                    toDispose.Add((itemId, loaded.Resource, loaded.IsGif));
                    winner = null;
                }
            }

            ReleaseDetachedResources(toDispose);
            return winner;
        }
        finally
        {
            lock (_gate)
                _inflight.Remove(itemId);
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
