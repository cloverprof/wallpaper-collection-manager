using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using WallArchivist.Classification;

namespace WallArchivist.Services;

internal sealed record BilibiliHarvestOptions(
    bool IsDryRun = false,
    bool FetchDetailsAndPinnedComments = true,
    bool EnableCoverOcrFallback = true,
    int MaxCandidatesPerVideo = BilibiliHarvestCoordinator.MaxRetainedCandidatesPerVideo,
    int MaxVideosToScan = 0,
    WorkshopSearchSort Sort = WorkshopSearchSort.Relevance,
    WallpaperRatingFilter RatingFilter = WallpaperRatingFilter.All,
    WorkshopCandidateFilter? CandidateFilter = null);

internal sealed record BilibiliExecutionOptions(
    bool IsDryRun = false,
    bool AllowCleanupWatchLater = true,
    bool AllowCleanupFavorites = true,
    bool AllowCleanupSuspectedFakeCloudOnly = false,
    bool AllowCleanupAlreadyOwned = false,
    bool TriggerSteamDownload = true);

internal sealed class BilibiliHarvestItem
{
    public required string Key { get; init; }
    public required BilibiliVideoItem Video { get; set; }
    public BilibiliVideoClassification SourceClassification { get; set; } = BilibiliVideoClassification.IgnoredNonWallpaper;
    public BilibiliHarvestBucket Bucket { get; set; } = BilibiliHarvestBucket.IgnoredNonWallpaper;
    public BilibiliMatchTier MatchedTier { get; set; } = BilibiliMatchTier.None;
    public BilibiliFakeShareAssessment FakeShare { get; set; } = new(false, [], [], null);
    public DirectWorkshopIdExtraction DirectIds { get; set; } = new([], [], false);
    public BilibiliCleanedTitle CleanedTitle { get; set; } = new("", "", [], []);
    public string[] AliasQueriesUsed { get; set; } = [];
    public string? CoverOcrText { get; set; }
    public IReadOnlyList<RankedCandidateResult> Candidates { get; set; } = [];
    public List<ulong> SelectedWorkshopIds { get; } = [];
    public ulong[] AlreadyOwnedWorkshopIds { get; set; } = [];
    public string[] ParsedCompilationItems { get; set; } = [];
    public bool CompilationResolved { get; set; }
    public bool ShouldSubscribe { get; set; }
    public bool ShouldCleanup { get; set; }
    public string StatusNote { get; set; } = "";
    public string? ErrorMessage { get; set; }
    public bool SubscribedInSession { get; set; }
    public bool CleanedInSession { get; set; }
    public CandidateSelectionIntent SelectionIntent { get; set; } = CandidateSelectionIntent.Auto;
    public ulong? ManualWorkshopId { get; set; }
    public ulong? ActiveWorkshopId { get; set; }
    public CleanupIntent CleanupIntent { get; set; } = CleanupIntent.None;
    public bool CleanupUserTouched { get; set; }
    public bool IsManualPickFilteredOut { get; set; }
    public Dictionary<ulong, CandidateMatchOrigin> CandidateMatchOrigins { get; set; } = [];
    public Dictionary<ulong, CandidateExclusionReasonKind[]> ManualSoftOverrides { get; set; } = [];

    public CandidateMatchOrigin GetCandidateMatchOrigin(RankedCandidateResult candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (CandidateMatchOrigins.TryGetValue(candidate.Item.Id, out var origin))
            return origin;
        if (candidate.IsExactIdMatch)
        {
            if (MatchedTier == BilibiliMatchTier.AiHint)
                return CandidateMatchOrigin.AiProvidedId;
            if (DirectIds.ContextualBareIds.Contains(candidate.Item.Id) && !DirectIds.ExplicitIds.Contains(candidate.Item.Id))
                return CandidateMatchOrigin.ContextualBareId;
            return CandidateMatchOrigin.TrustedDirectId;
        }
        if (Bucket == BilibiliHarvestBucket.SuspectedCompilation)
            return CandidateMatchOrigin.CompilationItem;
        return CandidateMatchOrigin.SearchMatch;
    }

    public bool NeedsCompilationResolution =>
        Bucket == BilibiliHarvestBucket.SuspectedCompilation
        && ParsedCompilationItems.Length > 0
        && !CompilationResolved
        && Candidates.Count == 0;

    public bool IsDirectIdHighConfidence =>
        Bucket == BilibiliHarvestBucket.HighConfidence
        && MatchedTier is BilibiliMatchTier.Tier1DirectId or BilibiliMatchTier.AiHint
        && DirectIds.HasExplicitId;

    public bool CanCleanOnBilibili =>
        Bucket != BilibiliHarvestBucket.IgnoredNonWallpaper
        && Video.Aid > 0
        && (Video.SourceKind == BilibiliSourceKind.WatchLater
            || (Video.SourceKind == BilibiliSourceKind.FavoriteFolder && Video.FavoriteMediaId is > 0));
}

internal sealed record BilibiliHarvestAnalysisSummary(
    int TotalScanned,
    int WallpaperVideosFound,
    int IgnoredNonWallpaperCount,
    int DirectIdMatchedCount,
    int VisualHighConfidenceCount,
    int HighConfidenceTotalCount,
    int NeedsReviewCount,
    int AlreadyOwnedCount,
    int SuspectedFakeCloudOnlyCount,
    int UnmatchedCount,
    int SuspectedCompilationCount,
    int SelectedToSubscribeVideoCount,
    int UniqueWorkshopIdsToSubscribe,
    int SelectedToCleanupVideoCount,
    bool IsDryRun);

internal sealed record BilibiliHarvestExecutionResult(
    bool WasDryRun,
    WorkshopSubscribeResult SubscribeResult,
    int CleanedWatchLaterCount,
    int CleanedFavoriteCount,
    int CleanupFailedCount,
    int SkippedCleanupCount,
    IReadOnlyList<BilibiliCleanupHistoryEntry> RecordedHistory,
    string[] Errors);

internal sealed record BucketSelectionItemSnapshot(
    string ItemKey,
    ulong[] SelectedWorkshopIds,
    bool ShouldSubscribe,
    bool ShouldCleanup,
    CandidateSelectionIntent SelectionIntent,
    ulong? ManualWorkshopId,
    ulong? ActiveWorkshopId,
    CleanupIntent CleanupIntent,
    bool CleanupUserTouched,
    bool IsManualPickFilteredOut,
    Dictionary<ulong, CandidateExclusionReasonKind[]>? ManualSoftOverrides = null);

internal sealed record BucketSelectionUndoSnapshot(
    BilibiliHarvestBucket Bucket,
    BucketSelectionItemSnapshot[] Items);

internal sealed record BucketBatchActionResult(
    BilibiliHarvestBucket Bucket,
    int TotalItemsInBucket,
    int EligibleItemCount,
    int SelectedVideoCount,
    int UniqueWorkshopIdCount,
    int IneligibleItemCount,
    BucketSelectionUndoSnapshot UndoSnapshot);

/// <summary>
/// Thread-safe byte-budgeted LRU cache shared between Bilibili covers and Steam Workshop preview bytes.
/// Guarantees bounded RAM (default 16 MB / 80 entries) while keeping visible rows fast on scroll.
/// </summary>
internal sealed class BilibiliImageByteLruCache
{
    public const int DefaultMaxBytes = 16 * 1024 * 1024;
    public const int DefaultMaxEntries = 80;

    private sealed class Entry
    {
        public required string Key { get; init; }
        public required byte[] Bytes { get; set; }
    }

    private readonly object _sync = new();
    private readonly Dictionary<string, LinkedListNode<Entry>> _map;
    private readonly LinkedList<Entry> _lru = new();
    private long _totalBytes;

    public int MaxBytes { get; }
    public int MaxEntries { get; }

    public BilibiliImageByteLruCache(int maxBytes = DefaultMaxBytes, int maxEntries = DefaultMaxEntries)
    {
        MaxBytes = Math.Max(1, maxBytes);
        MaxEntries = Math.Max(1, maxEntries);
        _map = new Dictionary<string, LinkedListNode<Entry>>(StringComparer.OrdinalIgnoreCase);
    }

    public int Count
    {
        get { lock (_sync) return _map.Count; }
    }

    public long TotalBytes
    {
        get { lock (_sync) return _totalBytes; }
    }

    public bool TryGet(string key, out byte[]? bytes)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            bytes = null;
            return false;
        }

        lock (_sync)
        {
            if (_map.TryGetValue(key, out var node))
            {
                if (!ReferenceEquals(_lru.First, node))
                {
                    _lru.Remove(node);
                    _lru.AddFirst(node);
                }
                bytes = node.Value.Bytes;
                return true;
            }
            bytes = null;
            return false;
        }
    }

    public void Set(string key, byte[]? bytes)
    {
        if (string.IsNullOrWhiteSpace(key)) return;

        lock (_sync)
        {
            if (bytes is not { Length: > 0 } || bytes.Length > MaxBytes)
            {
                if (_map.Remove(key, out var existing))
                {
                    _totalBytes -= existing.Value.Bytes.Length;
                    _lru.Remove(existing);
                }
                return;
            }

            if (_map.TryGetValue(key, out var existingNode))
            {
                _totalBytes += bytes.Length - existingNode.Value.Bytes.Length;
                existingNode.Value.Bytes = bytes;
                if (!ReferenceEquals(_lru.First, existingNode))
                {
                    _lru.Remove(existingNode);
                    _lru.AddFirst(existingNode);
                }
            }
            else
            {
                var node = new LinkedListNode<Entry>(new Entry { Key = key, Bytes = bytes });
                _lru.AddFirst(node);
                _map[key] = node;
                _totalBytes += bytes.Length;
            }

            while (_map.Count > MaxEntries || _totalBytes > MaxBytes)
            {
                var tail = _lru.Last;
                if (tail is null) break;
                _lru.RemoveLast();
                _map.Remove(tail.Value.Key);
                _totalBytes -= tail.Value.Bytes.Length;
            }
        }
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

internal enum CompilationResolveState
{
    Idle,
    Queued,
    Resolving,
    Resolved
}

/// <summary>
/// Thread-safe FIFO + promote-to-front priority queue for Stage 3 background Steam compilation resolution.
/// Ensures each unresolved compilation key is queued at most once and allows instant click-to-prioritize
/// promotion without duplicating or dropping pending items.
/// </summary>
internal sealed class BilibiliCompilationPriorityQueue
{
    private readonly object _sync = new();
    private readonly List<string> _pending = [];
    private string? _currentKey;
    private string? _prioritizedKey;

    public int PendingCount
    {
        get { lock (_sync) return _pending.Count; }
    }

    public string? CurrentKey
    {
        get { lock (_sync) return _currentKey; }
    }

    public string? PrioritizedKey
    {
        get { lock (_sync) return _prioritizedKey; }
    }

    public string[] SnapshotPendingKeys()
    {
        lock (_sync) return _pending.ToArray();
    }

    public int EnqueueRange(IEnumerable<string> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        int added = 0;
        lock (_sync)
        {
            foreach (string raw in keys)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                if (string.Equals(_currentKey, raw, StringComparison.Ordinal)) continue;
                if (_pending.Contains(raw, StringComparer.Ordinal)) continue;
                _pending.Add(raw);
                added++;
            }
        }
        return added;
    }

    /// <summary>
    /// Promotes <paramref name="key"/> to the very front of the queue (index 0) so it resolves next.
    /// Returns false only if <paramref name="key"/> is invalid or already actively resolving.
    /// </summary>
    public bool Prioritize(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        lock (_sync)
        {
            if (string.Equals(_currentKey, key, StringComparison.Ordinal))
                return false;
            int idx = _pending.FindIndex(k => string.Equals(k, key, StringComparison.Ordinal));
            if (idx > 0)
                _pending.RemoveAt(idx);
            if (idx != 0)
                _pending.Insert(0, key);
            _prioritizedKey = key;
            return true;
        }
    }

    public bool TryDequeue(out string? key)
    {
        lock (_sync)
        {
            if (_pending.Count == 0)
            {
                _currentKey = null;
                key = null;
                return false;
            }
            key = _pending[0];
            _pending.RemoveAt(0);
            _currentKey = key;
            if (string.Equals(_prioritizedKey, key, StringComparison.Ordinal))
                _prioritizedKey = null;
            return true;
        }
    }

    public void CompleteCurrent(string key)
    {
        lock (_sync)
        {
            if (string.Equals(_currentKey, key, StringComparison.Ordinal))
                _currentKey = null;
        }
    }

    public bool IsPrioritizedNext(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        lock (_sync)
        {
            return string.Equals(_prioritizedKey, key, StringComparison.Ordinal)
                && _pending.Count > 0
                && string.Equals(_pending[0], key, StringComparison.Ordinal);
        }
    }

    public CompilationResolveState GetState(string key, BilibiliHarvestItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.CompilationResolved || item.Candidates.Count > 0)
            return CompilationResolveState.Resolved;

        lock (_sync)
        {
            if (string.Equals(_currentKey, key, StringComparison.Ordinal))
                return CompilationResolveState.Resolving;
            if (_pending.Contains(key, StringComparer.Ordinal))
                return CompilationResolveState.Queued;
            return CompilationResolveState.Idle;
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _pending.Clear();
            _currentKey = null;
            _prioritizedKey = null;
        }
    }
}

internal sealed class BilibiliHarvestCoordinator : IDisposable
{
    private const uint WallpaperEngineAppId = 431960u;
    private const int DefaultVideoConcurrency = 8;
    private const int PreviewDownloadConcurrency = 8;
    private const int CoverOcrConcurrency = 2;
    private const int MaxImageCacheBytes = BilibiliImageByteLruCache.DefaultMaxBytes;
    private const int MaxImageCacheEntries = BilibiliImageByteLruCache.DefaultMaxEntries;
    private const int MaxCachedSearchEntries = 512;
    private const int MaxShortTagProbesPerScan = 25;
    internal const int MaxRetainedCandidatesPerVideo = 10;
    private const int MaxVisualCandidatesPerVideo = 10;
    private const int MaxTotalVisualDownloadsPerVideo = 10;
    private const int MaxVoteHydrationIds = 50;
    internal const int MaxCompilationItemsPerVideo = 12;
    internal const float FakeShareVisualSkipTitleThreshold = 0.30f;
    private const float Tier2EarlyStopVisualThreshold = 0.75f;
    private const float Tier3SkipVisualThreshold = 0.72f;
    private const float Tier4OcrTriggerMaxVisual = 0.50f;
    private const float PlausibleCandidateVisualThreshold = 0.45f;
    private const float ContextualBareIdPromotionThreshold = 0.45f;

    private readonly record struct PreclassifiedVideo(
        int Index,
        BilibiliVideoItem Video,
        BilibiliVideoClassification PrelimClass,
        DirectWorkshopIdExtraction InitialDirectIds,
        BilibiliFakeShareAssessment InitialFake);

    private readonly IBilibiliApiClient _biliClient;
    private readonly IWorkshopSearchGateway _workshopGateway;
    private readonly ClassificationRules? _rules;
    private readonly Func<DecodedImageBuffer, CancellationToken, Task<string?>>? _coverOcrAsync;
    private readonly BilibiliHarvestHistoryStore _historyStore;

    private readonly object _itemsSync = new();
    private readonly object _callbackSync = new();
    private readonly List<BilibiliHarvestItem> _items = [];
    private BilibiliVideoItem[] _pendingVideoQueue = [];
    private static readonly Regex ManualBareWorkshopIdRegex = new(
        @"(?<![\dA-Za-z_])(\d{9,11})(?![\dA-Za-z_])",
        RegexOptions.Compiled);

    private readonly ConcurrentDictionary<string, IReadOnlyList<WorkshopRemoteItem>> _searchCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<ulong, WorkshopRemoteItem?> _idCache = new();
    private readonly ConcurrentDictionary<ulong, ulong[]> _collectionChildrenCache = new();
    private readonly ConcurrentDictionary<ulong, bool> _nonWallpaperAppIds = new();
    private readonly BilibiliImageByteLruCache _imageByteCache = new(MaxImageCacheBytes, MaxImageCacheEntries);
    private readonly BilibiliCoverFeatureCache _coverFeatureCache = new();
    private readonly SemaphoreSlim _previewGate = new(PreviewDownloadConcurrency);
    private readonly SemaphoreSlim _ocrGate = new(CoverOcrConcurrency, CoverOcrConcurrency);
    private readonly ConcurrentDictionary<ulong, byte> _subscribedThisSession = new();

    private volatile WorkshopCandidateFilter _activeFilter = WorkshopCandidateFilter.Default;
    private volatile BilibiliCandidatePreferences _activePreferences = BilibiliCandidatePreferences.Default;
    private bool _lastScanWasDryRun;
    private volatile int _currentScanTotal;
    private volatile int _currentScanCompleted;
    private volatile int _currentWallpaperTotal;
    private volatile int _currentWallpaperCompleted;
    private volatile int _currentIgnoredCount;
    private int _disposed;

    internal TimeSpan NetworkStepTimeout { get; set; } = TimeSpan.FromSeconds(12);
    internal TimeSpan PreviewDownloadTimeout { get; set; } = TimeSpan.FromSeconds(4.5);
    internal TimeSpan ReplyStepTimeout { get; set; } = TimeSpan.FromSeconds(5);
    internal bool EnableNativeVoteHydration { get; set; } = true;
    internal int MaxVideoConcurrency { get; set; } = DefaultVideoConcurrency;

    public BilibiliHarvestCoordinator(
        IBilibiliApiClient biliClient,
        IWorkshopSearchGateway workshopGateway,
        ClassificationRules? rules = null,
        Func<DecodedImageBuffer, CancellationToken, Task<string?>>? coverOcrAsync = null,
        BilibiliHarvestHistoryStore? historyStore = null)
    {
        _biliClient = biliClient ?? throw new ArgumentNullException(nameof(biliClient));
        _workshopGateway = workshopGateway ?? throw new ArgumentNullException(nameof(workshopGateway));
        _rules = rules;
        _coverOcrAsync = coverOcrAsync;
        _historyStore = historyStore ?? new BilibiliHarvestHistoryStore();
    }

    public IReadOnlyList<BilibiliHarvestItem> Items
    {
        get
        {
            lock (_itemsSync) return _items.ToArray();
        }
    }

    public IReadOnlyList<BilibiliVideoItem> PendingVideoQueue
    {
        get
        {
            lock (_itemsSync) return _pendingVideoQueue;
        }
    }

    public WorkshopCandidateFilter ActiveFilter => _activeFilter;
    public BilibiliCandidatePreferences ActivePreferences => _activePreferences;
    public BilibiliHarvestHistoryStore HistoryStore => _historyStore;
    public int VisualScorerVersion { get; private set; } = BilibiliCoverMatcher.MatcherVersion;
    internal int CoverFeatureCacheCount => _coverFeatureCache.Count;
    internal long CoverFeatureCacheBytes => _coverFeatureCache.TotalBytes;
    public int CurrentScanTotal => _currentScanTotal;
    public int CurrentScanCompleted => _currentScanCompleted;
    public int CurrentWallpaperTotal => _currentWallpaperTotal;
    public int CurrentWallpaperCompleted => _currentWallpaperCompleted;
    public int CurrentIgnoredCount => _currentIgnoredCount;

    internal static string GetVideoKey(BilibiliVideoItem video) =>
        !string.IsNullOrWhiteSpace(video.Bvid) ? video.Bvid : $"av{video.Aid}";

    internal static BilibiliVideoItem[] FilterRemainingVideos(
        IReadOnlyList<BilibiliVideoItem> pendingQueue,
        IEnumerable<string> completedKeys)
    {
        ArgumentNullException.ThrowIfNull(pendingQueue);
        var done = new HashSet<string>(completedKeys, StringComparer.OrdinalIgnoreCase);
        var remaining = new List<BilibiliVideoItem>();
        foreach (var video in pendingQueue)
        {
            if (!done.Contains(GetVideoKey(video)))
                remaining.Add(video);
        }
        return remaining.ToArray();
    }

    // Keep display thumbnails separate from the 320px letterboxed scoring input, within the same LRU budget.
    internal bool TryGetCardPreview(ulong workshopId, out byte[]? bytes) =>
        _imageByteCache.TryGet($"card:{workshopId}", out bytes);

    internal void CacheCardPreview(ulong workshopId, byte[] bytes) =>
        _imageByteCache.Set($"card:{workshopId}", bytes);

    public bool TryGetCachedPreviewBytes(ulong workshopId, out byte[]? bytes) =>
        TryGetCardPreview(workshopId, out bytes) ||
        _imageByteCache.TryGet($"ws:{workshopId}", out bytes);

    public bool TryGetCachedCoverBytes(string? coverUrl, out byte[]? bytes)
    {
        if (string.IsNullOrWhiteSpace(coverUrl))
        {
            bytes = null;
            return false;
        }
        return _imageByteCache.TryGet($"bili:{coverUrl}", out bytes);
    }

    public bool TryGetDisplayCoverBytes(string? coverUrl, int targetWidth, out byte[]? bytes)
    {
        if (string.IsNullOrWhiteSpace(coverUrl))
        {
            bytes = null;
            return false;
        }
        if (targetWidth > 320 && _imageByteCache.TryGet($"bili-d{targetWidth}:{coverUrl}", out bytes))
            return true;
        return _imageByteCache.TryGet($"bili:{coverUrl}", out bytes);
    }

    public void CacheDisplayCoverBytes(string? coverUrl, int targetWidth, byte[]? bytes)
    {
        if (string.IsNullOrWhiteSpace(coverUrl) || bytes is not { Length: > 0 })
            return;
        string prefix = targetWidth > 320 ? $"bili-d{targetWidth}:" : "bili:";
        _imageByteCache.Set(prefix + coverUrl, bytes);
    }

    public void CacheCoverBytes(string? coverUrl, byte[]? bytes)
    {
        if (!string.IsNullOrWhiteSpace(coverUrl) && bytes is { Length: > 0 })
            _imageByteCache.Set($"bili:{coverUrl}", bytes);
    }

    public void CachePreviewBytes(ulong workshopId, byte[]? bytes)
    {
        if (workshopId > 0 && bytes is { Length: > 0 })
            _imageByteCache.Set($"ws:{workshopId}", bytes);
    }

    public void RestoreFromCheckpoint(BilibiliHarvestCheckpoint checkpoint)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        if (checkpoint.PreferencesSnapshot is not null)
            _activePreferences = checkpoint.PreferencesSnapshot.Normalize();

        var restored = new List<BilibiliHarvestItem>(checkpoint.AnalyzedItems.Length);
        int ignored = 0;
        foreach (var snap in checkpoint.AnalyzedItems)
        {
            var item = BilibiliHarvestCheckpointStore.FromSnapshot(snap);
            restored.Add(item);
            if (item.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper)
                ignored++;
            if (item.SubscribedInSession)
            {
                foreach (ulong id in item.SelectedWorkshopIds)
                    _subscribedThisSession[id] = 1;
            }
        }

        var queue = checkpoint.PendingVideoQueue ?? [];
        int total = Math.Max(Math.Max(checkpoint.TotalQueuedVideos, queue.Length), restored.Count);
        int wpDone = Math.Max(0, restored.Count - ignored);
        int wpTotal = Math.Max(wpDone, total - ignored);

        lock (_itemsSync)
        {
            _items.Clear();
            _items.AddRange(restored);
            _pendingVideoQueue = queue;
        }

        _currentScanTotal = total;
        _currentScanCompleted = restored.Count;
        _currentIgnoredCount = ignored;
        _currentWallpaperTotal = wpTotal;
        _currentWallpaperCompleted = wpDone;
        VisualScorerVersion = checkpoint.VisualScorerVersion ?? 1;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _coverFeatureCache.Clear();
        _previewGate.Dispose();
        _ocrGate.Dispose();
    }

    public void Clear()
    {
        lock (_itemsSync)
        {
            _items.Clear();
            _pendingVideoQueue = [];
        }
        _imageByteCache.Clear();
        _coverFeatureCache.Clear();
        _searchCache.Clear();
        _idCache.Clear();
        _collectionChildrenCache.Clear();
        _nonWallpaperAppIds.Clear();
        _currentScanTotal = 0;
        _currentScanCompleted = 0;
        _currentWallpaperTotal = 0;
        _currentWallpaperCompleted = 0;
        _currentIgnoredCount = 0;
        VisualScorerVersion = BilibiliCoverMatcher.MatcherVersion;
    }

    public void SetCandidatePreferences(BilibiliCandidatePreferences? preferences)
    {
        _activePreferences = (preferences ?? BilibiliCandidatePreferences.Default).Normalize();
    }

    public CandidateEvaluation EvaluateItem(BilibiliHarvestItem item, BilibiliCandidatePolicy? policyOverride = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        var policy = (policyOverride ?? _activePreferences.GetPolicyForBucket(item.Bucket))
            .Normalize(BilibiliCandidatePolicy.GetDefaultMinVisualPercent(item.Bucket));

        var owned = new HashSet<ulong>(item.AlreadyOwnedWorkshopIds);
        var subscribed = new HashSet<ulong>();
        for (int i = 0; i < item.Candidates.Count; i++)
        {
            var ws = item.Candidates[i].Item;
            if (ws.Id == 0) continue;
            if (_workshopGateway.IsLocallyInstalled(ws.Id) || ws.IsInstalledOnSteam)
                owned.Add(ws.Id);
            else if (ws.IsSubscribedOnSteam || _subscribedThisSession.ContainsKey(ws.Id))
                subscribed.Add(ws.Id);
        }

        return BilibiliCandidateRanker.Evaluate(item, policy, owned, subscribed);
    }

    public void SetCandidateFilter(WorkshopCandidateFilter? filter)
    {
        _activeFilter = filter ?? WorkshopCandidateFilter.Default;
        BilibiliHarvestItem[] snapshot;
        lock (_itemsSync) snapshot = _items.ToArray();
        foreach (var item in snapshot)
        {
            if (item.SelectedWorkshopIds.Count == 0) continue;
            int removed = item.SelectedWorkshopIds.RemoveAll(id =>
            {
                var cand = item.Candidates.FirstOrDefault(c => c.Item.Id == id);
                return cand is not null && !_activeFilter.Allows(cand.Item);
            });
            if (removed > 0)
            {
                if (item.SelectedWorkshopIds.Count == 0)
                    item.ShouldSubscribe = false;
                if (item.CleanupIntent != CleanupIntent.ExplicitRemoval)
                {
                    item.ShouldCleanup = false;
                    item.CleanupIntent = CleanupIntent.None;
                }
            }
        }
    }

    public bool IsSubscribedInSession(ulong workshopId) =>
        workshopId != 0 && _subscribedThisSession.ContainsKey(workshopId);

    /// <summary>
    /// Validates the candidate before mutating SelectedWorkshopIds so invalid/filtered selections
    /// never wipe an existing valid selection. Tracks SelectionIntent and non-fighting CleanupIntent.
    /// </summary>
    public bool TrySelectCandidate(BilibiliHarvestItem item, ulong? workshopId) =>
        TrySelectCandidate(item, workshopId, autoCleanupOnSelect: null);

    public bool TrySelectCandidate(BilibiliHarvestItem item, ulong? workshopId, bool? autoCleanupOnSelect)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper)
            return false;

        NormalizeLegacyCleanupIntent(item);

        if (workshopId is null)
        {
            item.SelectedWorkshopIds.Clear();
            item.ShouldSubscribe = false;
            item.SelectionIntent = CandidateSelectionIntent.ManualNone;
            item.ManualWorkshopId = null;
            item.IsManualPickFilteredOut = false;
            SyncCleanupAfterSelectionChange(item, autoCleanupOnSelect: false);
            return true;
        }

        if (!CanSelectCandidate(item, workshopId.Value))
            return false;

        item.SelectedWorkshopIds.Clear();
        item.SelectedWorkshopIds.Add(workshopId.Value);
        item.ShouldSubscribe = true;
        item.SubscribedInSession = false;
        item.SelectionIntent = CandidateSelectionIntent.ManualPick;
        item.ManualWorkshopId = workshopId.Value;
        item.ActiveWorkshopId = workshopId.Value;
        item.IsManualPickFilteredOut = false;
        item.ManualSoftOverrides.Remove(workshopId.Value);
        SyncCleanupAfterSelectionChange(item, autoCleanupOnSelect ?? _activePreferences.AutoCleanupOnSelect);
        return true;
    }

    /// <summary>
    /// Direct soft-limit override ("仍选此项") with zero modal confirmation popup (Opus #437 #5).
    /// Records the exact soft exclusion reasons overridden, never alters global filters/presets,
    /// NEVER auto-adds Bilibili cleanup intent (Astra 3.3), and strictly refuses hard-blocked candidates.
    /// </summary>
    public bool TrySelectCandidateWithSoftOverride(
        BilibiliHarvestItem item,
        ulong workshopId,
        IReadOnlyCollection<CandidateExclusionReasonKind> softReasons,
        out BucketSelectionItemSnapshot? undoSnapshot)
    {
        ArgumentNullException.ThrowIfNull(item);
        undoSnapshot = null;

        if (workshopId == 0
            || item.Bucket is BilibiliHarvestBucket.IgnoredNonWallpaper or BilibiliHarvestBucket.SuspectedFakeCloudOnly)
        {
            return false;
        }

        var cand = item.Candidates.FirstOrDefault(c => c.Item.Id == workshopId);
        if (cand is null || !CanSelectCandidate(item, workshopId) || cand.HasTitleConflict)
            return false;

        if (softReasons is not null)
        {
            foreach (var r in softReasons)
            {
                if (BilibiliCandidateDecision.IsHardExclusion(r))
                    return false;
            }
        }

        var eval = EvaluateItem(item);
        var excluded = eval.Excluded.FirstOrDefault(e => e.Candidate.Item.Id == workshopId);
        var reasonsToRecord = excluded is not null
            ? excluded.AllReasons
            : (softReasons?.ToArray() ?? []);
        if (reasonsToRecord.Any(BilibiliCandidateDecision.IsHardExclusion))
            return false;

        undoSnapshot = CaptureSingleItemSnapshot(item);
        NormalizeLegacyCleanupIntent(item);

        item.SelectedWorkshopIds.Clear();
        item.SelectedWorkshopIds.Add(workshopId);
        item.ShouldSubscribe = true;
        item.SubscribedInSession = false;
        item.SelectionIntent = CandidateSelectionIntent.ManualPick;
        item.ManualWorkshopId = workshopId;
        item.ActiveWorkshopId = workshopId;
        item.IsManualPickFilteredOut = false;
        if (reasonsToRecord.Length > 0)
            item.ManualSoftOverrides[workshopId] = reasonsToRecord.Distinct().ToArray();
        else
            item.ManualSoftOverrides.Remove(workshopId);

        // Soft override must NOT automatically schedule source video cleanup.
        SyncCleanupAfterSelectionChange(item, autoCleanupOnSelect: false);
        return true;
    }

    internal static BucketSelectionItemSnapshot CaptureSingleItemSnapshot(BilibiliHarvestItem item) =>
        new(
            ItemKey: item.Key,
            SelectedWorkshopIds: item.SelectedWorkshopIds.ToArray(),
            ShouldSubscribe: item.ShouldSubscribe,
            ShouldCleanup: item.ShouldCleanup,
            SelectionIntent: item.SelectionIntent,
            ManualWorkshopId: item.ManualWorkshopId,
            ActiveWorkshopId: item.ActiveWorkshopId,
            CleanupIntent: item.CleanupIntent,
            CleanupUserTouched: item.CleanupUserTouched,
            IsManualPickFilteredOut: item.IsManualPickFilteredOut,
            ManualSoftOverrides: item.ManualSoftOverrides.Count > 0
                ? new Dictionary<ulong, CandidateExclusionReasonKind[]>(item.ManualSoftOverrides)
                : null);

    public bool RestoreSingleItemSnapshot(BucketSelectionItemSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        BilibiliHarvestItem? item = FindItemByKey(snapshot.ItemKey);
        if (item is null)
            return false;
        ApplyItemSnapshot(item, snapshot);
        return true;
    }

    private static void ApplyItemSnapshot(BilibiliHarvestItem item, BucketSelectionItemSnapshot entry)
    {
        item.SelectedWorkshopIds.Clear();
        foreach (ulong id in entry.SelectedWorkshopIds)
            item.SelectedWorkshopIds.Add(id);
        item.ShouldSubscribe = entry.ShouldSubscribe;
        item.ShouldCleanup = entry.ShouldCleanup;
        item.SelectionIntent = entry.SelectionIntent;
        item.ManualWorkshopId = entry.ManualWorkshopId;
        item.ActiveWorkshopId = entry.ActiveWorkshopId;
        item.CleanupIntent = entry.CleanupIntent;
        item.CleanupUserTouched = entry.CleanupUserTouched;
        item.IsManualPickFilteredOut = entry.IsManualPickFilteredOut;
        item.ManualSoftOverrides = entry.ManualSoftOverrides is { Count: > 0 }
            ? new Dictionary<ulong, CandidateExclusionReasonKind[]>(entry.ManualSoftOverrides)
            : [];
    }

    public void SelectCandidate(BilibiliHarvestItem item, ulong? workshopId) =>
        TrySelectCandidate(item, workshopId);

    private bool CanSelectCandidate(BilibiliHarvestItem item, ulong id) =>
        id != 0 && !item.AlreadyOwnedWorkshopIds.Contains(id)
        && item.Candidates.FirstOrDefault(c => c.Item.Id == id) is { } candidate
        && _activeFilter.Allows(candidate.Item) && !IsOwned(candidate.Item);

    private bool IsSelectedIdEligibleForExecution(BilibiliHarvestItem item, ulong id)
    {
        if (id == 0 || item.AlreadyOwnedWorkshopIds.Contains(id))
            return false;
        var cand = item.Candidates.FirstOrDefault(c => c.Item.Id == id);
        if (cand is null)
            return false;
        if (IsOwned(cand.Item) || !_activeFilter.Allows(cand.Item) || cand.HasTitleConflict)
            return false;
        return true;
    }

    public bool TryToggleCandidate(BilibiliHarvestItem item, ulong id) =>
        TryToggleCandidate(item, id, autoCleanupOnSelect: null);

    public bool TryToggleCandidate(BilibiliHarvestItem item, ulong id, bool? autoCleanupOnSelect)
    {
        ArgumentNullException.ThrowIfNull(item);
        var template = BilibiliCompareViewModel.ResolveCardTemplate(item);
        if (template == BilibiliCardTemplateKind.Comparison)
        {
            if (!item.SelectedWorkshopIds.Contains(id)) return TrySelectCandidate(item, id, autoCleanupOnSelect);
            return CanSelectCandidate(item, id) && TrySelectCandidate(item, null, autoCleanupOnSelect: false);
        }
        if (template != BilibiliCardTemplateKind.Compilation || !CanSelectCandidate(item, id)) return false;

        NormalizeLegacyCleanupIntent(item);

        bool removed = item.SelectedWorkshopIds.Remove(id);
        if (!removed)
        {
            item.SelectedWorkshopIds.Add(id);
            item.ActiveWorkshopId = id;
        }
        item.ShouldSubscribe = item.SelectedWorkshopIds.Count > 0;
        item.SubscribedInSession = false;
        item.SelectionIntent = item.ShouldSubscribe
            ? CandidateSelectionIntent.ManualPick
            : CandidateSelectionIntent.ManualNone;
        item.ManualWorkshopId = item.ShouldSubscribe ? item.SelectedWorkshopIds[0] : null;
        item.IsManualPickFilteredOut = false;
        SyncCleanupAfterSelectionChange(item, item.ShouldSubscribe && (autoCleanupOnSelect ?? _activePreferences.AutoCleanupOnSelect));
        return true;
    }

    public void SetItemCleanup(BilibiliHarvestItem item, bool enabled)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper || !item.CanCleanOnBilibili || item.CleanedInSession)
        {
            item.ShouldCleanup = false;
            item.CleanupIntent = CleanupIntent.None;
            return;
        }
        item.CleanupUserTouched = true;
        item.ShouldCleanup = enabled;
        item.CleanupIntent = enabled ? CleanupIntent.ExplicitRemoval : CleanupIntent.None;
    }

    public int SetCleanupForBucket(BilibiliHarvestBucket bucket, bool enabled)
    {
        if (bucket == BilibiliHarvestBucket.IgnoredNonWallpaper)
            return 0;

        int updated = 0;
        BilibiliHarvestItem[] snapshot;
        lock (_itemsSync) snapshot = _items.ToArray();
        foreach (var item in snapshot)
        {
            if (item.Bucket != bucket || !item.CanCleanOnBilibili || item.CleanedInSession) continue;
            item.CleanupUserTouched = true;
            item.ShouldCleanup = enabled;
            item.CleanupIntent = enabled ? CleanupIntent.ExplicitRemoval : CleanupIntent.None;
            updated++;
        }
        return updated;
    }

    /// <summary>
    /// Applies <paramref name="policy"/> across ALL items in <paramref name="bucket"/> (including unrealized rows)
    /// without ever re-bucketing items. Preserves ManualPick (pausing subscription cleanly if filtered out and
    /// restoring once eligible again) and preserves ManualNone.
    /// </summary>
    public BucketBatchActionResult ApplyPolicyToBucket(
        BilibiliHarvestBucket bucket,
        BilibiliCandidatePolicy policy,
        bool? autoCleanupOnSelect = null)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var normPolicy = policy.Normalize(BilibiliCandidatePolicy.GetDefaultMinVisualPercent(bucket));
        bool effectiveAutoCleanup = autoCleanupOnSelect ?? _activePreferences.AutoCleanupOnSelect;

        BilibiliHarvestItem[] bucketItems = SnapshotBucketItems(bucket);
        var undo = CaptureBucketSnapshot(bucket, bucketItems);

        int eligibleItems = 0;
        int selectedVideos = 0;
        int ineligibleItems = 0;
        var uniqueIds = new HashSet<ulong>();

        foreach (var item in bucketItems)
        {
            ApplyPolicyToSingleItem(item, normPolicy, effectiveAutoCleanup, out bool hasAnyEligible);
            if (hasAnyEligible) eligibleItems++;
            else ineligibleItems++;

            if (item.ShouldSubscribe && item.SelectedWorkshopIds.Count > 0)
            {
                selectedVideos++;
                foreach (ulong id in item.SelectedWorkshopIds)
                    uniqueIds.Add(id);
            }
        }

        return new BucketBatchActionResult(
            Bucket: bucket,
            TotalItemsInBucket: bucketItems.Length,
            EligibleItemCount: eligibleItems,
            SelectedVideoCount: selectedVideos,
            UniqueWorkshopIdCount: uniqueIds.Count,
            IneligibleItemCount: ineligibleItems,
            UndoSnapshot: undo);
    }

    /// <summary>
    /// Selects the #1 ranked eligible candidate across items in <paramref name="bucket"/>.
    /// Existing 3-arg overload preserves <c>includeManualRows: true</c> for backward contract;
    /// UI defaults to <c>includeManualRows: false</c> so batch operations protect user's manual picks.
    /// </summary>
    public BucketBatchActionResult BatchSelectFirstInBucket(
        BilibiliHarvestBucket bucket,
        BilibiliCandidatePolicy policy,
        bool? autoCleanupOnSelect = null) =>
        BatchSelectFirstInBucket(bucket, policy, autoCleanupOnSelect, includeManualRows: true);

    public BucketBatchActionResult BatchSelectFirstInBucket(
        BilibiliHarvestBucket bucket,
        BilibiliCandidatePolicy policy,
        bool? autoCleanupOnSelect,
        bool includeManualRows)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var normPolicy = policy.Normalize(BilibiliCandidatePolicy.GetDefaultMinVisualPercent(bucket));
        bool effectiveAutoCleanup = autoCleanupOnSelect ?? _activePreferences.AutoCleanupOnSelect;

        BilibiliHarvestItem[] bucketItems = SnapshotBucketItems(bucket);
        var undo = CaptureBucketSnapshot(bucket, bucketItems);

        int eligibleItems = 0;
        int selectedVideos = 0;
        int ineligibleItems = 0;
        var uniqueIds = new HashSet<ulong>();

        foreach (var item in bucketItems)
        {
            if (!includeManualRows && item.SelectionIntent != CandidateSelectionIntent.Auto)
            {
                var curEval = EvaluateItem(item, normPolicy);
                if (curEval.Eligible.Length > 0) eligibleItems++;
                else ineligibleItems++;
                if (item.ShouldSubscribe && item.SelectedWorkshopIds.Count > 0)
                {
                    selectedVideos++;
                    foreach (ulong id in item.SelectedWorkshopIds)
                        uniqueIds.Add(id);
                }
                continue;
            }

            NormalizeLegacyCleanupIntent(item);
            var eval = EvaluateItem(item, normPolicy);

            item.SelectionIntent = CandidateSelectionIntent.Auto;
            item.ManualWorkshopId = null;
            item.IsManualPickFilteredOut = false;
            item.ManualSoftOverrides.Clear();
            item.SelectedWorkshopIds.Clear();

            if (eval.Eligible.Length > 0)
            {
                eligibleItems++;
                if (BilibiliCompareViewModel.ResolveCardTemplate(item) == BilibiliCardTemplateKind.Compilation
                    && item.DirectIds.ExplicitIds.Length >= 2)
                {
                    foreach (var cand in eval.Eligible)
                    {
                        var origin = item.GetCandidateMatchOrigin(cand);
                        if (origin is CandidateMatchOrigin.TrustedDirectId or CandidateMatchOrigin.AiProvidedId)
                        {
                            item.SelectedWorkshopIds.Add(cand.Item.Id);
                            uniqueIds.Add(cand.Item.Id);
                        }
                    }
                    if (item.SelectedWorkshopIds.Count == 0)
                    {
                        ulong topId = eval.Eligible[0].Item.Id;
                        item.SelectedWorkshopIds.Add(topId);
                        uniqueIds.Add(topId);
                    }
                    item.ShouldSubscribe = true;
                    item.SubscribedInSession = false;
                    item.ActiveWorkshopId = item.SelectedWorkshopIds[0];
                    selectedVideos++;
                    SyncCleanupAfterSelectionChange(item, effectiveAutoCleanup);
                }
                else
                {
                    ulong topId = eval.Eligible[0].Item.Id;
                    item.SelectedWorkshopIds.Add(topId);
                    item.ShouldSubscribe = true;
                    item.SubscribedInSession = false;
                    item.ActiveWorkshopId = topId;
                    selectedVideos++;
                    uniqueIds.Add(topId);
                    SyncCleanupAfterSelectionChange(item, effectiveAutoCleanup);
                }
            }
            else
            {
                ineligibleItems++;
                item.ShouldSubscribe = false;
                item.ActiveWorkshopId = item.Candidates.FirstOrDefault()?.Item.Id;
                SyncCleanupAfterSelectionChange(item, autoCleanupOnSelect: false);
            }
        }

        return new BucketBatchActionResult(
            Bucket: bucket,
            TotalItemsInBucket: bucketItems.Length,
            EligibleItemCount: eligibleItems,
            SelectedVideoCount: selectedVideos,
            UniqueWorkshopIdCount: uniqueIds.Count,
            IneligibleItemCount: ineligibleItems,
            UndoSnapshot: undo);
    }

    /// <summary>
    /// Unselects all subscriptions across ALL items in <paramref name="bucket"/>, marks them ManualNone,
    /// clears AfterSuccessfulSubscription cleanup (never accidentally deleting Bilibili videos!),
    /// and preserves ExplicitRemoval.
    /// </summary>
    public BucketBatchActionResult BatchClearSubscriptionsInBucket(BilibiliHarvestBucket bucket)
    {
        BilibiliHarvestItem[] bucketItems = SnapshotBucketItems(bucket);
        var undo = CaptureBucketSnapshot(bucket, bucketItems);

        foreach (var item in bucketItems)
        {
            NormalizeLegacyCleanupIntent(item);
            item.SelectedWorkshopIds.Clear();
            item.ShouldSubscribe = false;
            item.SelectionIntent = CandidateSelectionIntent.ManualNone;
            item.ManualWorkshopId = null;
            item.IsManualPickFilteredOut = false;
            SyncCleanupAfterSelectionChange(item, autoCleanupOnSelect: false);
        }

        return new BucketBatchActionResult(
            Bucket: bucket,
            TotalItemsInBucket: bucketItems.Length,
            EligibleItemCount: 0,
            SelectedVideoCount: 0,
            UniqueWorkshopIdCount: 0,
            IneligibleItemCount: bucketItems.Length,
            UndoSnapshot: undo);
    }

    /// <summary>
    /// Clears all manual selection locks and cleanup user-touched locks in <paramref name="bucket"/>,
    /// then recomputes automatic selections according to <paramref name="policy"/>.
    /// </summary>
    public BucketBatchActionResult BatchResetAutoInBucket(
        BilibiliHarvestBucket bucket,
        BilibiliCandidatePolicy policy,
        bool? autoCleanupOnSelect = null)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var normPolicy = policy.Normalize(BilibiliCandidatePolicy.GetDefaultMinVisualPercent(bucket));
        bool effectiveAutoCleanup = autoCleanupOnSelect ?? _activePreferences.AutoCleanupOnSelect;

        BilibiliHarvestItem[] bucketItems = SnapshotBucketItems(bucket);
        var undo = CaptureBucketSnapshot(bucket, bucketItems);

        int eligibleItems = 0;
        int selectedVideos = 0;
        int ineligibleItems = 0;
        var uniqueIds = new HashSet<ulong>();

        foreach (var item in bucketItems)
        {
            item.SelectionIntent = CandidateSelectionIntent.Auto;
            item.ManualWorkshopId = null;
            item.IsManualPickFilteredOut = false;
            item.CleanupUserTouched = false;
            if (item.CleanupIntent == CleanupIntent.ExplicitRemoval)
            {
                item.CleanupIntent = CleanupIntent.None;
                item.ShouldCleanup = false;
            }

            ApplyPolicyToSingleItem(item, normPolicy, effectiveAutoCleanup, out bool hasAnyEligible);
            if (hasAnyEligible) eligibleItems++;
            else ineligibleItems++;

            if (item.ShouldSubscribe && item.SelectedWorkshopIds.Count > 0)
            {
                selectedVideos++;
                foreach (ulong id in item.SelectedWorkshopIds)
                    uniqueIds.Add(id);
            }
        }

        return new BucketBatchActionResult(
            Bucket: bucket,
            TotalItemsInBucket: bucketItems.Length,
            EligibleItemCount: eligibleItems,
            SelectedVideoCount: selectedVideos,
            UniqueWorkshopIdCount: uniqueIds.Count,
            IneligibleItemCount: ineligibleItems,
            UndoSnapshot: undo);
    }

    public CandidateEvaluation ResetItemToAuto(
        BilibiliHarvestItem item,
        BilibiliCandidatePolicy? policyOverride = null,
        bool? autoCleanupOnSelect = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        var policy = (policyOverride ?? _activePreferences.GetPolicyForBucket(item.Bucket))
            .Normalize(BilibiliCandidatePolicy.GetDefaultMinVisualPercent(item.Bucket));
        bool effectiveAutoCleanup = autoCleanupOnSelect ?? _activePreferences.AutoCleanupOnSelect;

        item.SelectionIntent = CandidateSelectionIntent.Auto;
        item.ManualWorkshopId = null;
        item.IsManualPickFilteredOut = false;
        item.ManualSoftOverrides.Clear();
        item.CleanupUserTouched = false;

        ApplyPolicyToSingleItem(item, policy, effectiveAutoCleanup, out _);
        return EvaluateItem(item, policy);
    }

    public int RestoreBucketSelectionSnapshot(BucketSelectionUndoSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var byKey = new Dictionary<string, BilibiliHarvestItem>(StringComparer.Ordinal);
        lock (_itemsSync)
        {
            for (int i = 0; i < _items.Count; i++)
                byKey[_items[i].Key] = _items[i];
        }

        int restored = 0;
        foreach (var entry in snapshot.Items)
        {
            if (!byKey.TryGetValue(entry.ItemKey, out var item))
                continue;
            ApplyItemSnapshot(item, entry);
            restored++;
        }
        return restored;
    }

    private BilibiliHarvestItem[] SnapshotBucketItems(BilibiliHarvestBucket bucket)
    {
        lock (_itemsSync)
            return _items.Where(i => i.Bucket == bucket).ToArray();
    }

    private static BucketSelectionUndoSnapshot CaptureBucketSnapshot(
        BilibiliHarvestBucket bucket,
        BilibiliHarvestItem[] items)
    {
        var entries = new BucketSelectionItemSnapshot[items.Length];
        for (int i = 0; i < items.Length; i++)
            entries[i] = CaptureSingleItemSnapshot(items[i]);
        return new BucketSelectionUndoSnapshot(bucket, entries);
    }

    internal bool ApplyActivePolicy(BilibiliHarvestItem item)
    {
        var preferences = _activePreferences;
        // A completed subscription may still be waiting for its cleanup retry. Re-ranking
        // must not replace its dependency with the next unowned wallpaper.
        if (item.SubscribedInSession || item.CleanedInSession)
            return EvaluateItem(item).Eligible.Length > 0;
        ApplyPolicyToSingleItem(item, preferences.GetPolicyForBucket(item.Bucket), preferences.AutoCleanupOnSelect, out bool eligible);
        return eligible;
    }

    private void ApplyPolicyToSingleItem(
        BilibiliHarvestItem item,
        BilibiliCandidatePolicy normPolicy,
        bool autoCleanupOnSelect,
        out bool hasAnyEligible)
    {
        NormalizeLegacyCleanupIntent(item);
        var eval = EvaluateItem(item, normPolicy);
        hasAnyEligible = eval.Eligible.Length > 0;

        if (BilibiliCompareViewModel.ResolveCardTemplate(item) == BilibiliCardTemplateKind.Compilation)
        {
            ApplyPolicyToCompilationItem(item, eval, normPolicy, autoCleanupOnSelect);
            return;
        }

        switch (item.SelectionIntent)
        {
            case CandidateSelectionIntent.ManualNone:
                item.SelectedWorkshopIds.Clear();
                item.ShouldSubscribe = false;
                item.IsManualPickFilteredOut = false;
                if (!item.ActiveWorkshopId.HasValue || !item.Candidates.Any(c => c.Item.Id == item.ActiveWorkshopId.Value))
                    item.ActiveWorkshopId = eval.Eligible.FirstOrDefault()?.Item.Id ?? item.Candidates.FirstOrDefault()?.Item.Id;
                SyncCleanupAfterSelectionChange(item, autoCleanupOnSelect: false);
                break;

            case CandidateSelectionIntent.ManualPick:
            {
                ulong manualId = item.ManualWorkshopId ?? item.SelectedWorkshopIds.FirstOrDefault();
                item.ManualWorkshopId = manualId > 0 ? manualId : null;
                bool manualEligible = manualId > 0 && eval.Eligible.Any(c => c.Item.Id == manualId);
                bool softOverrideActive = false;
                if (!manualEligible && manualId > 0
                    && item.ManualSoftOverrides.TryGetValue(manualId, out var granted)
                    && granted is { Length: > 0 })
                {
                    var excluded = eval.Excluded.FirstOrDefault(e => e.Candidate.Item.Id == manualId);
                    if (excluded is not null
                        && BilibiliCandidateDecision.AreAllReasonsCoveredByOverride(excluded.AllReasons, granted))
                    {
                        softOverrideActive = true;
                    }
                }
                if (manualEligible || softOverrideActive)
                {
                    item.SelectedWorkshopIds.Clear();
                    item.SelectedWorkshopIds.Add(manualId);
                    item.ShouldSubscribe = true;
                    item.IsManualPickFilteredOut = false;
                    item.ActiveWorkshopId = manualId;
                    SyncCleanupAfterSelectionChange(item, autoCleanupOnSelect && !softOverrideActive);
                }
                else
                {
                    // Preserve ManualWorkshopId & ManualPick intent; pause effective subscription without replacing!
                    item.SelectedWorkshopIds.Clear();
                    item.ShouldSubscribe = false;
                    item.IsManualPickFilteredOut = manualId > 0;
                    SyncCleanupAfterSelectionChange(item, autoCleanupOnSelect: false);
                }
                break;
            }

            case CandidateSelectionIntent.Auto:
            default:
                item.IsManualPickFilteredOut = false;
                item.SelectedWorkshopIds.Clear();
                if (eval.RecommendedId is { } recId)
                {
                    item.SelectedWorkshopIds.Add(recId);
                    item.ShouldSubscribe = true;
                    item.SubscribedInSession = false;
                    item.ActiveWorkshopId = recId;
                    SyncCleanupAfterSelectionChange(item, autoCleanupOnSelect);
                }
                else
                {
                    item.ShouldSubscribe = false;
                    item.ActiveWorkshopId = eval.Eligible.FirstOrDefault()?.Item.Id ?? item.Candidates.FirstOrDefault()?.Item.Id;
                    SyncCleanupAfterSelectionChange(item, autoCleanupOnSelect: false);
                }
                break;
        }
    }

    private static void ApplyPolicyToCompilationItem(
        BilibiliHarvestItem item,
        CandidateEvaluation eval,
        BilibiliCandidatePolicy normPolicy,
        bool autoCleanupOnSelect)
    {
        var eligibleSet = new HashSet<ulong>(eval.Eligible.Select(c => c.Item.Id));

        switch (item.SelectionIntent)
        {
            case CandidateSelectionIntent.ManualNone:
                item.SelectedWorkshopIds.Clear();
                item.ShouldSubscribe = false;
                item.IsManualPickFilteredOut = false;
                if (!item.ActiveWorkshopId.HasValue || !item.Candidates.Any(c => c.Item.Id == item.ActiveWorkshopId.Value))
                    item.ActiveWorkshopId = eval.Eligible.FirstOrDefault()?.Item.Id ?? item.Candidates.FirstOrDefault()?.Item.Id;
                SyncCleanupAfterSelectionChange(item, autoCleanupOnSelect: false);
                break;

            case CandidateSelectionIntent.ManualPick:
            {
                // Preserve multi-select compilation choices instead of collapsing to 1 single Workshop ID.
                var kept = item.SelectedWorkshopIds.Where(id => eligibleSet.Contains(id)).Distinct().ToList();
                if (kept.Count == 0 && item.ManualWorkshopId is { } manualId and > 0 && eligibleSet.Contains(manualId))
                    kept.Add(manualId);

                item.SelectedWorkshopIds.Clear();
                foreach (ulong id in kept)
                    item.SelectedWorkshopIds.Add(id);

                if (item.SelectedWorkshopIds.Count > 0)
                {
                    item.ShouldSubscribe = true;
                    item.IsManualPickFilteredOut = false;
                    if (!item.ActiveWorkshopId.HasValue || !item.SelectedWorkshopIds.Contains(item.ActiveWorkshopId.Value))
                        item.ActiveWorkshopId = item.SelectedWorkshopIds[0];
                    SyncCleanupAfterSelectionChange(item, autoCleanupOnSelect);
                }
                else
                {
                    item.ShouldSubscribe = false;
                    item.IsManualPickFilteredOut = item.ManualWorkshopId is > 0;
                    SyncCleanupAfterSelectionChange(item, autoCleanupOnSelect: false);
                }
                break;
            }

            case CandidateSelectionIntent.Auto:
            default:
                item.IsManualPickFilteredOut = false;
                item.SelectedWorkshopIds.Clear();
                if (normPolicy.AutoSelectFirst && item.DirectIds.ExplicitIds.Length >= 2)
                {
                    foreach (var cand in eval.Eligible)
                    {
                        var origin = item.GetCandidateMatchOrigin(cand);
                        if (origin is CandidateMatchOrigin.TrustedDirectId or CandidateMatchOrigin.AiProvidedId)
                            item.SelectedWorkshopIds.Add(cand.Item.Id);
                    }
                    item.ShouldSubscribe = item.SelectedWorkshopIds.Count > 0;
                    if (item.ShouldSubscribe)
                    {
                        item.SubscribedInSession = false;
                        item.ActiveWorkshopId = item.SelectedWorkshopIds[0];
                        SyncCleanupAfterSelectionChange(item, autoCleanupOnSelect);
                    }
                    else
                    {
                        item.ActiveWorkshopId = eval.Eligible.FirstOrDefault()?.Item.Id ?? item.Candidates.FirstOrDefault()?.Item.Id;
                        SyncCleanupAfterSelectionChange(item, autoCleanupOnSelect: false);
                    }
                }
                else
                {
                    // Suspected multi-wallpaper compilations without explicit direct IDs stay unchecked by default.
                    item.ShouldSubscribe = false;
                    item.ActiveWorkshopId = eval.Eligible.FirstOrDefault()?.Item.Id ?? item.Candidates.FirstOrDefault()?.Item.Id;
                    SyncCleanupAfterSelectionChange(item, autoCleanupOnSelect: false);
                }
                break;
        }
    }

    private static void NormalizeLegacyCleanupIntent(BilibiliHarvestItem item)
    {
        if (item.ShouldCleanup && item.CleanupIntent == CleanupIntent.None)
        {
            item.CleanupIntent = item.ShouldSubscribe && item.SelectedWorkshopIds.Count > 0
                ? CleanupIntent.AfterSuccessfulSubscription
                : CleanupIntent.ExplicitRemoval;
        }
    }

    private static void SyncCleanupAfterSelectionChange(BilibiliHarvestItem item, bool autoCleanupOnSelect)
    {
        if (item.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper || !item.CanCleanOnBilibili || item.CleanedInSession)
        {
            item.ShouldCleanup = false;
            item.CleanupIntent = CleanupIntent.None;
            return;
        }

        if (item.ShouldSubscribe && item.SelectedWorkshopIds.Count > 0)
        {
            if (autoCleanupOnSelect
                && !item.CleanupUserTouched
                && item.CleanupIntent != CleanupIntent.ExplicitRemoval)
            {
                item.ShouldCleanup = true;
                item.CleanupIntent = CleanupIntent.AfterSuccessfulSubscription;
            }
        }
        else
        {
            if (item.CleanupIntent == CleanupIntent.AfterSuccessfulSubscription)
            {
                item.ShouldCleanup = false;
                item.CleanupIntent = CleanupIntent.None;
            }
        }
    }

    public async Task<BilibiliHarvestAnalysisSummary> ScanWatchLaterAsync(
        BilibiliHarvestOptions options,
        IProgress<string>? progress,
        Action<BilibiliHarvestItem>? onItemUpdated,
        CancellationToken ct)
    {
        progress?.Report(UiText.Get("正在读取稍后再看…"));
        var videos = await _biliClient.GetWatchLaterAsync(ct);
        int limit = options.MaxVideosToScan <= 0 ? int.MaxValue : options.MaxVideosToScan;
        return await AnalyzeVideosAsync(limit == int.MaxValue ? videos.ToArray() : videos.Take(limit).ToArray(), options, progress, onItemUpdated, ct);
    }

    public async Task<BilibiliHarvestAnalysisSummary> ScanFavoriteFolderAsync(
        long mediaId,
        string? folderName,
        BilibiliHarvestOptions options,
        IProgress<string>? progress,
        Action<BilibiliHarvestItem>? onItemUpdated,
        CancellationToken ct)
    {
        int limit = options.MaxVideosToScan <= 0 ? int.MaxValue : options.MaxVideosToScan;
        var collected = new List<BilibiliVideoItem>();
        int page = 1;

        int emptyPagesWithoutRaw = 0;
        while (collected.Count < limit)
        {
            ct.ThrowIfCancellationRequested();
            string folderLabel = folderName ?? mediaId.ToString(CultureInfo.InvariantCulture);
            progress?.Report(UiText.Format($"正在读取收藏夹「{folderLabel}」第 {page} 页…"));
            var batch = await _biliClient.GetFavoriteFolderItemsAsync(mediaId, page, pageSize: 20, ct);

            foreach (var v in batch.Items)
            {
                var normalized = string.IsNullOrWhiteSpace(folderName)
                    ? v
                    : v with { SourceName = folderName, FavoriteMediaId = mediaId };
                collected.Add(normalized);
                if (collected.Count >= limit) break;
            }

            if (!batch.HasMore || batch.RawCount == 0) break;
            if (batch.RawCount < 0 && batch.Items.Count == 0 && ++emptyPagesWithoutRaw >= 50) break;
            if (batch.Items.Count > 0) emptyPagesWithoutRaw = 0;
            page++;
        }

        return await AnalyzeVideosAsync(collected, options, progress, onItemUpdated, ct);
    }

    /// <summary>
    /// Scans Watch Later and/or multiple selected Bilibili favorite folders in a single pass,
    /// deduplicating repeated videos by Bvid/Aid while preserving source metadata.
    /// </summary>
    public async Task<BilibiliHarvestAnalysisSummary> ScanSelectedSourcesAsync(
        bool includeWatchLater,
        IReadOnlyList<BilibiliFavoriteFolder>? favoriteFolders,
        BilibiliHarvestOptions options,
        IProgress<string>? progress,
        Action<BilibiliHarvestItem>? onItemUpdated,
        CancellationToken ct,
        Action<IReadOnlyList<BilibiliVideoItem>>? onQueueFetched = null)
    {
        options ??= new BilibiliHarvestOptions();
        int limit = options.MaxVideosToScan <= 0 ? int.MaxValue : options.MaxVideosToScan;
        var collected = new List<BilibiliVideoItem>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(BilibiliVideoItem v)
        {
            string key = GetVideoKey(v);
            if (collected.Count < limit && seenKeys.Add(key))
                collected.Add(v);
        }

        if (includeWatchLater && collected.Count < limit)
        {
            progress?.Report(UiText.Get("正在读取 B 站「稍后再看」列表…"));
            var wl = await _biliClient.GetWatchLaterAsync(ct);
            foreach (var v in wl) TryAdd(v);
        }

        if (favoriteFolders is { Count: > 0 })
        {
            foreach (var folder in favoriteFolders)
            {
                if (collected.Count >= limit) break;
                int page = 1;
                int emptyPagesWithoutRaw = 0;
                while (collected.Count < limit)
                {
                    ct.ThrowIfCancellationRequested();
                    string folderTitle = folder.Title;
                    progress?.Report(UiText.Format($"正在读取收藏夹「{folderTitle}」第 {page} 页…"));
                    var batch = await _biliClient.GetFavoriteFolderItemsAsync(folder.MediaId, page, pageSize: 20, ct);
                    foreach (var v in batch.Items)
                    {
                        TryAdd(v with { SourceName = folder.Title, FavoriteMediaId = folder.MediaId });
                    }
                    if (!batch.HasMore || batch.RawCount == 0) break;
                    if (batch.RawCount < 0 && batch.Items.Count == 0 && ++emptyPagesWithoutRaw >= 50) break;
                    if (batch.Items.Count > 0) emptyPagesWithoutRaw = 0;
                    page++;
                }
            }
        }

        var queueSnapshot = collected.ToArray();
        lock (_itemsSync) _pendingVideoQueue = queueSnapshot;
        onQueueFetched?.Invoke(queueSnapshot);

        return await AnalyzeVideosAsync(queueSnapshot, options, progress, onItemUpdated, ct);
    }

    public string ExportAnalysisReportJson(bool? isDryRunOverride = null) =>
        BilibiliAiBridge.ExportAnalysisReportJson(BuildSummary(isDryRunOverride), Items);

    public async Task<BilibiliHarvestAnalysisSummary> AnalyzeVideosAsync(
        IReadOnlyList<BilibiliVideoItem> videos,
        BilibiliHarvestOptions options,
        IProgress<string>? progress,
        Action<BilibiliHarvestItem>? onItemUpdated,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(videos);
        options ??= new BilibiliHarvestOptions();
        if (options.CandidateFilter is not null)
            _activeFilter = options.CandidateFilter;
        _lastScanWasDryRun = options.IsDryRun;
        VisualScorerVersion = BilibiliCoverMatcher.MatcherVersion;

        int total = videos.Count;
        var resultSlots = new BilibiliHarvestItem?[total];
        var prelimClasses = new BilibiliVideoClassification[total];
        var wallpaperOwnerMids = new HashSet<long>();
        var wallpaperCandidates = new List<PreclassifiedVideo>();
        var shortTagProbeIndices = new List<int>();
        var batchDirectIds = new List<ulong>();
        var batchDirectIdSeen = new HashSet<ulong>();
        BilibiliHarvestItem? lastIgnoredItem = null;
        int ignoredCount = 0;

        // Stage 0a: Instant In-Memory Pre-Pass (< 5 ms) + collect confirmed wallpaper UP ownerMids
        for (int i = 0; i < total; i++)
        {
            ct.ThrowIfCancellationRequested();
            var video = videos[i];
            var prelimClass = BilibiliHarvestMatcher.ClassifyVideoSource(video);
            prelimClasses[i] = prelimClass;
            if (prelimClass != BilibiliVideoClassification.IgnoredNonWallpaper
                && video.OwnerMid > 0
                && BilibiliHarvestMatcher.HasStrongWallpaperIndicator(video))
            {
                wallpaperOwnerMids.Add(video.OwnerMid);
            }
        }

        // Stage 0b: Same-UP ownerMid recall boost (0ms, 0 FP) + collect bounded Stage-0d short-video Tag Probe set
        for (int i = 0; i < total; i++)
        {
            ct.ThrowIfCancellationRequested();
            var video = videos[i];
            var prelimClass = prelimClasses[i];
            if (prelimClass == BilibiliVideoClassification.IgnoredNonWallpaper)
            {
                if (wallpaperOwnerMids.Contains(video.OwnerMid)
                    && BilibiliHarvestMatcher.IsEligibleForSameUpBoost(video))
                {
                    prelimClass = BilibiliVideoClassification.GenuineSingleWallpaper;
                    prelimClasses[i] = prelimClass;
                }
                else
                {
                    if (options.FetchDetailsAndPinnedComments
                        && shortTagProbeIndices.Count < MaxShortTagProbesPerScan
                        && BilibiliHarvestMatcher.IsEligibleForShortTagProbe(video))
                    {
                        shortTagProbeIndices.Add(i);
                    }
                    var ignoredItem = CreateIgnoredHarvestItem(video);
                    resultSlots[i] = ignoredItem;
                    lastIgnoredItem = ignoredItem;
                    ignoredCount++;
                    continue;
                }
            }

            var initialDirectIds = BilibiliHarvestMatcher.ExtractDirectWorkshopIds(video);
            var initialFake = BilibiliHarvestMatcher.DetectFakeOrCloudShare(video);
            wallpaperCandidates.Add(new PreclassifiedVideo(i, video, prelimClass, initialDirectIds, initialFake));

            foreach (ulong id in initialDirectIds.AllIds)
            {
                if (id > 0 && !_idCache.ContainsKey(id) && batchDirectIdSeen.Add(id))
                    batchDirectIds.Add(id);
            }
        }

        // Stage 0d: Bounded short-video Tag probe (<= 25 ambiguous short art/game videos whose wallpaper intent is only in Bilibili Tags)
        if (shortTagProbeIndices.Count > 0)
        {
            var promotedFromProbe = new ConcurrentBag<(int Index, BilibiliVideoItem EnrichedVideo)>();
            await Parallel.ForEachAsync(shortTagProbeIndices, new ParallelOptions
            {
                MaxDegreeOfParallelism = 2,
                CancellationToken = ct
            }, async (idx, token) =>
            {
                var orig = videos[idx];
                try
                {
                    using var probeCts = CreateStepTimeoutCts(token);
                    var detail = await _biliClient.GetVideoDetailAsync(orig.Bvid, probeCts.Token);
                    if (detail is not null && BilibiliHarvestMatcher.HasWallpaperTagSignal(detail.Tags))
                    {
                        var enrichedProbe = orig with
                        {
                            Aid = detail.Aid > 0 ? detail.Aid : orig.Aid,
                            Title = !string.IsNullOrWhiteSpace(detail.Title) ? detail.Title : orig.Title,
                            CoverUrl = !string.IsNullOrWhiteSpace(detail.CoverUrl) ? detail.CoverUrl : orig.CoverUrl,
                            Description = !string.IsNullOrWhiteSpace(detail.Description) ? detail.Description : orig.Description,
                            CategoryName = !string.IsNullOrWhiteSpace(detail.CategoryName) ? detail.CategoryName : orig.CategoryName,
                            OwnerName = !string.IsNullOrWhiteSpace(detail.OwnerName) ? detail.OwnerName : orig.OwnerName,
                            OwnerMid = detail.OwnerMid > 0 ? detail.OwnerMid : orig.OwnerMid,
                            DurationSeconds = detail.DurationSeconds > 0 ? detail.DurationSeconds : orig.DurationSeconds,
                            Tags = detail.Tags.Length > 0 ? detail.Tags : orig.Tags
                        };
                        promotedFromProbe.Add((idx, enrichedProbe));
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    System.Diagnostics.Debug.WriteLine($"Short tag probe skipped for {orig.Bvid}: {ex.GetType().Name}");
                }
            });

            if (!promotedFromProbe.IsEmpty)
            {
                foreach (var (idx, enrichedProbe) in promotedFromProbe.OrderBy(p => p.Index))
                {
                    resultSlots[idx] = null;
                    ignoredCount = Math.Max(0, ignoredCount - 1);
                    var pClass = BilibiliHarvestMatcher.ClassifyVideoSource(enrichedProbe);
                    if (pClass == BilibiliVideoClassification.IgnoredNonWallpaper)
                        pClass = BilibiliVideoClassification.GenuineSingleWallpaper;
                    var pDirectIds = BilibiliHarvestMatcher.ExtractDirectWorkshopIds(enrichedProbe);
                    var pFake = BilibiliHarvestMatcher.DetectFakeOrCloudShare(enrichedProbe);
                    wallpaperCandidates.Add(new PreclassifiedVideo(idx, enrichedProbe, pClass, pDirectIds, pFake));
                    foreach (ulong id in pDirectIds.AllIds)
                    {
                        if (id > 0 && !_idCache.ContainsKey(id) && batchDirectIdSeen.Add(id))
                            batchDirectIds.Add(id);
                    }
                }
                wallpaperCandidates.Sort((a, b) => a.Index.CompareTo(b.Index));
                lastIgnoredItem = null;
                for (int i = total - 1; i >= 0; i--)
                {
                    if (resultSlots[i] is { Bucket: BilibiliHarvestBucket.IgnoredNonWallpaper } ign)
                    {
                        lastIgnoredItem = ign;
                        break;
                    }
                }
            }
        }

        int wpCount = wallpaperCandidates.Count;
        _currentScanTotal = total;
        _currentIgnoredCount = ignoredCount;
        _currentWallpaperTotal = wpCount;
        _currentWallpaperCompleted = 0;
        _currentScanCompleted = ignoredCount;

        lock (_itemsSync)
        {
            _pendingVideoQueue = videos as BilibiliVideoItem[] ?? videos.ToArray();
            _items.Clear();
            if (ignoredCount > 0)
            {
                for (int i = 0; i < total; i++)
                {
                    if (resultSlots[i] is { } pre)
                        _items.Add(pre);
                }
            }
        }

        if (wpCount == 0)
        {
            if (ignoredCount > 0)
            {
                progress?.Report(UiText.Format($"已跳过 {ignoredCount} 条普通视频，未发现壁纸视频。"));
                if (lastIgnoredItem is not null)
                    onItemUpdated?.Invoke(lastIgnoredItem);
            }
            return BuildSummary(options.IsDryRun);
        }

        if (ignoredCount > 0)
        {
            progress?.Report(UiText.Format($"已跳过 {ignoredCount} 条普通视频，正在匹配 {wpCount} 条壁纸视频 (0/{wpCount})…"));
            if (lastIgnoredItem is not null)
                onItemUpdated?.Invoke(lastIgnoredItem);
        }
        else
        {
            progress?.Report(UiText.Format($"正在匹配 {wpCount} 条壁纸视频 (0/{wpCount})…"));
        }

        // Batch Tier-1 Direct ID resolution: resolve all known description Workshop IDs in ONE single QueryByIdsAsync call!
        if (batchDirectIds.Count > 0)
        {
            await QueryIdsWithCacheAsync(batchDirectIds, expandCollections: true, ct);
        }

        // Batch Stage-1 fuzzy search warmup: uses concurrent HTTP SSR or fail-fast single persistent SteamWorkshopClient.BatchSearchParallel!
        await PreBatchStage1SearchesAsync(wallpaperCandidates, options, ct);

        int degree = Math.Clamp(MaxVideoConcurrency, 1, 10);
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = degree,
            CancellationToken = ct
        };

        try
        {
            await Parallel.ForEachAsync(wallpaperCandidates, parallelOptions, async (entry, token) =>
            {
                token.ThrowIfCancellationRequested();
                var item = await AnalyzeSingleVideoAsync(entry.Video, aiHint: null, options, token, entry);

                lock (_callbackSync)
                {
                    token.ThrowIfCancellationRequested();
                    lock (_itemsSync)
                    {
                        resultSlots[entry.Index] = item;
                        _items.Add(item);
                    }
                    int doneWp = Interlocked.Increment(ref _currentWallpaperCompleted);
                    Interlocked.Increment(ref _currentScanCompleted);

                    string shortTitle24 = TruncateLabel(entry.Video.Title, 24);
                    string shortTitle28 = TruncateLabel(entry.Video.Title, 28);
                    string statusText = ignoredCount > 0
                        ? UiText.Format($"已跳过 {ignoredCount} 条普通视频，正在匹配 {wpCount} 条壁纸视频 ({doneWp}/{wpCount})：{shortTitle24}")
                        : UiText.Format($"正在匹配壁纸视频 ({doneWp}/{wpCount})：{shortTitle28}");
                    progress?.Report(statusText);
                    onItemUpdated?.Invoke(item);
                }
            });
        }
        finally
        {
            // Restore exact deterministic original video ordering in _items (even if canceled mid-scan)
            lock (_itemsSync)
            {
                _items.Clear();
                for (int i = 0; i < total; i++)
                {
                    if (resultSlots[i] is { } completed)
                        _items.Add(completed);
                }
            }
        }

        await HydrateShortlistedVoteCountsAsync(onItemUpdated, ct);

        return BuildSummary(options.IsDryRun);
    }

    /// <summary>
    /// Resumes an interrupted scan by appending only the unanalyzed videos from <paramref name="pendingVideoQueue"/>
    /// without re-fetching Bilibili pages or losing any previously analyzed items or user selections.
    /// </summary>
    public async Task<BilibiliHarvestAnalysisSummary> ResumeScanAsync(
        IReadOnlyList<BilibiliVideoItem> pendingVideoQueue,
        BilibiliHarvestOptions options,
        IProgress<string>? progress,
        Action<BilibiliHarvestItem>? onItemUpdated,
        CancellationToken ct)
    {
        options ??= new BilibiliHarvestOptions();
        if (options.CandidateFilter is not null)
            _activeFilter = options.CandidateFilter;
        _lastScanWasDryRun = options.IsDryRun;

        BilibiliVideoItem[] queue;
        BilibiliHarvestItem[] existingSnapshot;
        lock (_itemsSync)
        {
            queue = pendingVideoQueue is { Count: > 0 }
                ? (pendingVideoQueue as BilibiliVideoItem[] ?? pendingVideoQueue.ToArray())
                : _pendingVideoQueue;
            _pendingVideoQueue = queue;
            existingSnapshot = _items.ToArray();
        }

        var existingByKey = new Dictionary<string, BilibiliHarvestItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var existing in existingSnapshot)
            existingByKey.TryAdd(existing.Key, existing);

        int queueCount = queue.Length;
        var resultSlots = new BilibiliHarvestItem?[queueCount];
        var usedExistingKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var remainingWallpaperCandidates = new List<PreclassifiedVideo>();
        var batchDirectIds = new List<ulong>();
        var batchDirectIdSeen = new HashSet<ulong>();
        var newlyIgnored = new List<BilibiliHarvestItem>();

        var wallpaperOwnerMids = new HashSet<long>();
        foreach (var existing in existingSnapshot)
        {
            if (existing.Bucket != BilibiliHarvestBucket.IgnoredNonWallpaper
                && existing.Video.OwnerMid > 0
                && BilibiliHarvestMatcher.HasStrongWallpaperIndicator(existing.Video))
            {
                wallpaperOwnerMids.Add(existing.Video.OwnerMid);
            }
        }
        for (int i = 0; i < queueCount; i++)
        {
            var v = queue[i];
            if (v.OwnerMid > 0 && BilibiliHarvestMatcher.HasStrongWallpaperIndicator(v))
                wallpaperOwnerMids.Add(v.OwnerMid);
        }

        int alreadyDoneCount = 0;
        int alreadyDoneWallpapers = 0;
        int ignoredCount = 0;

        for (int i = 0; i < queueCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            var video = queue[i];
            string key = GetVideoKey(video);

            if (existingByKey.TryGetValue(key, out var existing))
            {
                resultSlots[i] = existing;
                usedExistingKeys.Add(key);
                alreadyDoneCount++;
                if (existing.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper)
                    ignoredCount++;
                else
                    alreadyDoneWallpapers++;
                continue;
            }

            var prelimClass = BilibiliHarvestMatcher.ClassifyVideoSource(video);
            if (prelimClass == BilibiliVideoClassification.IgnoredNonWallpaper)
            {
                if (wallpaperOwnerMids.Contains(video.OwnerMid)
                    && BilibiliHarvestMatcher.IsEligibleForSameUpBoost(video))
                {
                    prelimClass = BilibiliVideoClassification.GenuineSingleWallpaper;
                }
                else
                {
                    var ignoredItem = CreateIgnoredHarvestItem(video);
                    resultSlots[i] = ignoredItem;
                    newlyIgnored.Add(ignoredItem);
                    ignoredCount++;
                    continue;
                }
            }

            var initialDirectIds = BilibiliHarvestMatcher.ExtractDirectWorkshopIds(video);
            var initialFake = BilibiliHarvestMatcher.DetectFakeOrCloudShare(video);
            remainingWallpaperCandidates.Add(new PreclassifiedVideo(i, video, prelimClass, initialDirectIds, initialFake));

            foreach (ulong id in initialDirectIds.AllIds)
            {
                if (id > 0 && !_idCache.ContainsKey(id) && batchDirectIdSeen.Add(id))
                    batchDirectIds.Add(id);
            }
        }

        // Preserve any prior items not present in pendingVideoQueue (never lose prior results)
        var extraExisting = existingSnapshot.Where(x => !usedExistingKeys.Contains(x.Key)).ToList();
        foreach (var extra in extraExisting)
        {
            if (extra.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper)
                ignoredCount++;
            else
                alreadyDoneWallpapers++;
        }

        int total = queueCount + extraExisting.Count;
        int wpTotal = alreadyDoneWallpapers + remainingWallpaperCandidates.Count;
        _currentScanTotal = total;
        _currentIgnoredCount = ignoredCount;
        _currentWallpaperTotal = wpTotal;
        _currentWallpaperCompleted = alreadyDoneWallpapers;
        _currentScanCompleted = alreadyDoneCount + extraExisting.Count + newlyIgnored.Count;

        if (newlyIgnored.Count > 0)
        {
            lock (_itemsSync)
            {
                foreach (var ign in newlyIgnored)
                    _items.Add(ign);
            }
            onItemUpdated?.Invoke(newlyIgnored[^1]);
        }

        if (remainingWallpaperCandidates.Count == 0)
        {
            lock (_itemsSync)
            {
                _items.Clear();
                for (int i = 0; i < queueCount; i++)
                {
                    if (resultSlots[i] is { } completed)
                        _items.Add(completed);
                }
                _items.AddRange(extraExisting);
            }
            return BuildSummary(options.IsDryRun);
        }

        int remainingWpCount = remainingWallpaperCandidates.Count;
        progress?.Report(UiText.Format($"继续扫描剩余 {remainingWpCount} 条壁纸视频 ({alreadyDoneWallpapers}/{wpTotal})…"));

        if (batchDirectIds.Count > 0)
            await QueryIdsWithCacheAsync(batchDirectIds, expandCollections: true, ct);

        await PreBatchStage1SearchesAsync(remainingWallpaperCandidates, options, ct);

        int degree = Math.Clamp(MaxVideoConcurrency, 1, 10);
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = degree,
            CancellationToken = ct
        };

        try
        {
            await Parallel.ForEachAsync(remainingWallpaperCandidates, parallelOptions, async (entry, token) =>
            {
                token.ThrowIfCancellationRequested();
                var item = await AnalyzeSingleVideoAsync(entry.Video, aiHint: null, options, token, entry);

                lock (_callbackSync)
                {
                    token.ThrowIfCancellationRequested();
                    lock (_itemsSync)
                    {
                        resultSlots[entry.Index] = item;
                        _items.Add(item);
                    }
                    int doneWp = Interlocked.Increment(ref _currentWallpaperCompleted);
                    Interlocked.Increment(ref _currentScanCompleted);

                    string shortTitle24 = TruncateLabel(entry.Video.Title, 24);
                    string shortTitle28 = TruncateLabel(entry.Video.Title, 28);
                    string statusText = ignoredCount > 0
                        ? UiText.Format($"已跳过 {ignoredCount} 条普通视频，正在匹配 {wpTotal} 条壁纸视频 ({doneWp}/{wpTotal})：{shortTitle24}")
                        : UiText.Format($"正在匹配壁纸视频 ({doneWp}/{wpTotal})：{shortTitle28}");
                    progress?.Report(statusText);
                    onItemUpdated?.Invoke(item);
                }
            });
        }
        finally
        {
            lock (_itemsSync)
            {
                _items.Clear();
                for (int i = 0; i < queueCount; i++)
                {
                    if (resultSlots[i] is { } completed)
                        _items.Add(completed);
                }
                _items.AddRange(extraExisting);
            }
        }

        await HydrateShortlistedVoteCountsAsync(onItemUpdated, ct);

        return BuildSummary(options.IsDryRun);
    }

    /// <summary>
    /// Validates AI-extracted JSON and runs every entry through the EXACT SAME verification,
    /// visual cover scoring, bucket classification, subscribe, and cleanup pipeline.
    /// </summary>
    public async Task<(BilibiliAiImportResult ImportInfo, BilibiliHarvestAnalysisSummary Summary)> ImportAiHarvestJsonAsync(
        string rawJsonOrClipboard,
        BilibiliHarvestOptions options,
        IProgress<string>? progress,
        Action<BilibiliHarvestItem>? onItemUpdated,
        CancellationToken ct)
    {
        options ??= new BilibiliHarvestOptions();
        if (options.CandidateFilter is not null)
            _activeFilter = options.CandidateFilter;
        _lastScanWasDryRun = options.IsDryRun;
        VisualScorerVersion = BilibiliCoverMatcher.MatcherVersion;

        var imported = BilibiliAiBridge.ImportAiHarvestJson(rawJsonOrClipboard);
        int total = imported.Entries.Count;
        var resultSlots = new BilibiliHarvestItem?[total];

        lock (_itemsSync) _items.Clear();
        _currentScanTotal = total;
        _currentScanCompleted = 0;
        _currentWallpaperTotal = total;
        _currentWallpaperCompleted = 0;
        _currentIgnoredCount = 0;

        if (total == 0)
            return (imported, BuildSummary(options.IsDryRun));

        var batchDirectIds = new List<ulong>();
        var batchDirectIdSeen = new HashSet<ulong>();
        var indexedEntries = new (int Index, BilibiliAiHarvestEntry Entry, BilibiliVideoItem Video)[total];

        for (int i = 0; i < total; i++)
        {
            var entry = imported.Entries[i];
            var video = new BilibiliVideoItem(
                Aid: entry.Aid,
                Bvid: entry.Bvid,
                Title: entry.Title,
                CoverUrl: entry.CoverUrl,
                Description: entry.Description ?? "",
                PinnedComment: entry.PinnedComment,
                Tags: [],
                CategoryName: "",
                OwnerName: "",
                OwnerMid: 0,
                DurationSeconds: 0,
                SourceKind: entry.SourceType,
                SourceName: entry.SourceName,
                FavoriteMediaId: entry.MediaId);

            indexedEntries[i] = (i, entry, video);

            foreach (ulong id in entry.WorkshopIds)
            {
                if (id > 0 && !_idCache.ContainsKey(id) && batchDirectIdSeen.Add(id))
                    batchDirectIds.Add(id);
            }
            foreach (ulong id in BilibiliHarvestMatcher.ExtractDirectWorkshopIds(video).AllIds)
            {
                if (id > 0 && !_idCache.ContainsKey(id) && batchDirectIdSeen.Add(id))
                    batchDirectIds.Add(id);
            }
        }

        lock (_itemsSync)
        {
            _pendingVideoQueue = indexedEntries.Select(x => x.Video).ToArray();
        }

        if (batchDirectIds.Count > 0)
            await QueryIdsWithCacheAsync(batchDirectIds, expandCollections: true, ct);

        int degree = Math.Clamp(MaxVideoConcurrency, 1, 10);
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = degree,
            CancellationToken = ct
        };

        try
        {
            await Parallel.ForEachAsync(indexedEntries, parallelOptions, async (row, token) =>
            {
                token.ThrowIfCancellationRequested();
                var item = await AnalyzeSingleVideoAsync(row.Video, aiHint: row.Entry, options, token);

                lock (_callbackSync)
                {
                    token.ThrowIfCancellationRequested();
                    lock (_itemsSync)
                    {
                        resultSlots[row.Index] = item;
                        _items.Add(item);
                    }
                    int done = Interlocked.Increment(ref _currentScanCompleted);
                    Interlocked.Increment(ref _currentWallpaperCompleted);
                    string shortTitle = TruncateLabel(row.Entry.Title, 28);
                    progress?.Report(UiText.Format($"正在核验 AI 导入条目 ({done}/{total})：{shortTitle}"));
                    onItemUpdated?.Invoke(item);
                }
            });
        }
        finally
        {
            lock (_itemsSync)
            {
                _items.Clear();
                for (int i = 0; i < total; i++)
                {
                    if (resultSlots[i] is { } completed)
                        _items.Add(completed);
                }
            }
        }

        return (imported, BuildSummary(options.IsDryRun));
    }

    public async Task ReSearchItemAsync(
        BilibiliHarvestItem item,
        string manualQuery,
        BilibiliHarvestOptions options,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper) return;

        string q = (manualQuery ?? "").Trim();
        if (q.Length == 0) return;

        var coverFeature = await LoadBiliCoverFeatureAsync(item, allowNetworkFetch: true, ct);
        var collected = new List<WorkshopRemoteItem>();
        var collectedIds = new HashSet<ulong>();
        var exactIds = new HashSet<ulong>();

        var extracted = BilibiliHarvestMatcher.ExtractDirectWorkshopIdsFromTexts(q);
        var manualExplicitList = new List<ulong>(extracted.ExplicitIds);
        var manualExplicitSeen = new HashSet<ulong>(extracted.ExplicitIds);
        foreach (Match m in ManualBareWorkshopIdRegex.Matches(q))
        {
            if (ulong.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong bareId)
                && bareId >= 100_000_000UL && bareId <= 99_999_999_999UL && bareId != WallpaperEngineAppId
                && manualExplicitSeen.Add(bareId))
            {
                manualExplicitList.Add(bareId);
            }
        }
        ulong[] manualLookupIds = manualExplicitList.Concat(extracted.AllIds).Distinct().ToArray();
        if (manualLookupIds.Length > 0)
        {
            var foundById = await QueryIdsWithCacheAsync(manualLookupIds, expandCollections: true, ct);
            foreach (var w in foundById)
            {
                if (collectedIds.Add(w.Id))
                {
                    collected.Add(w);
                    if (IsExplicitMatchOrCollectionChild(w.Id, manualExplicitList))
                        exactIds.Add(w.Id);
                }
            }
        }

        if (collected.Count == 0)
        {
            var hits = await SearchWithCacheAsync(q, options.Sort, requiredTypeTag: null, options.RatingFilter, ct);
            foreach (var w in hits.Take(12))
            {
                if (collectedIds.Add(w.Id))
                    collected.Add(w);
            }
        }

        var analysis = ScreenshotTitleCleaner.Analyze(q);
        var toScore = SelectCandidatesForVisualScoring(
            collected,
            alreadyLoadedIds: new Dictionary<ulong, CoverFeatureProfile>(),
            primaryQuery: analysis.CleanedQuery,
            normalizedTitle: analysis.NormalizedText,
            activeQueryTerm: q,
            bilibiliOwnerName: item.Video.OwnerName,
            creatorHints: null,
            getCreatorName: null,
            maxVisualCandidates: MaxVisualCandidatesPerVideo,
            alreadyScoredCount: 0,
            maxTotalVisualBudget: MaxVisualCandidatesPerVideo);
        var candFeatures = await LoadCandidateFeaturesParallelAsync(coverFeature, toScore, ct);
        var evidence = ComputeCoverEvidence(coverFeature, candFeatures);
        var ranking = ScreenshotVisualScorer.RankCandidatesWithEvidence(analysis, collected, evidence, exactIds);

        var directResolved = exactIds.Count > 0
            ? collected.Where(c => exactIds.Contains(c.Id)).ToArray()
            : Array.Empty<WorkshopRemoteItem>();

        int requestedCap = options.MaxCandidatesPerVideo <= 0
            ? MaxRetainedCandidatesPerVideo
            : Math.Clamp(options.MaxCandidatesPerVideo, 3, MaxRetainedCandidatesPerVideo);
        int cap = Math.Max(requestedCap, directResolved.Length);
        item.Candidates = ranking.Candidates.Take(cap).ToArray();
        item.CandidateMatchOrigins = BuildMatchOriginMap(
            item.Candidates,
            trustedDirectIds: exactIds,
            aiProvidedIds: null,
            contextualBarePromotedIds: null,
            isCompilation: false);

        if (directResolved.Length > 0)
        {
            ulong[] resolvedDirectIds = directResolved.Select(d => d.Id).Distinct().ToArray();
            item.DirectIds = new DirectWorkshopIdExtraction(resolvedDirectIds, item.DirectIds.ContextualBareIds, HasExplicitId: true);
            item.MatchedTier = BilibiliMatchTier.Tier1DirectId;
        }
        else if (ranking.Candidates.Count > 0)
        {
            item.MatchedTier = BilibiliMatchTier.Tier2CleanedTitle;
        }

        item.Bucket = BilibiliHarvestMatcher.ClassifyHarvestBucket(
            BilibiliVideoClassification.GenuineSingleWallpaper,
            directResolved,
            item.FakeShare,
            ranking.Candidates,
            IsOwned);

        ApplyDefaultSelections(item, directResolved);
    }

    public string[] GetUnresolvedCompilationKeys()
    {
        lock (_itemsSync)
        {
            return _items
                .Where(i => i.NeedsCompilationResolution)
                .Select(i => i.Key)
                .ToArray();
        }
    }

    public BilibiliHarvestItem? FindItemByKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        lock (_itemsSync)
        {
            for (int i = 0; i < _items.Count; i++)
            {
                if (string.Equals(_items[i].Key, key, StringComparison.Ordinal))
                    return _items[i];
            }
        }
        return null;
    }

    /// <summary>
    /// Stage 3 Steam-only compilation resolver (ZERO Bilibili API requests!):
    /// deduplicates &amp; caps parsed compilation titles (up to 12), runs a single batched Steam Workshop SSR search
    /// via <see cref="IWorkshopSearchGateway.BatchSearchGroupedAsync"/>, picks the best unique Steam candidate per title,
    /// detects already-owned IDs, preserves <c>ShouldCleanup = false</c>, hydrates vote counts in one batch if Steam is running,
    /// and marks <see cref="BilibiliHarvestItem.CompilationResolved"/> = true.
    /// </summary>
    public Task<bool> ResolveCompilationItemAsync(BilibiliHarvestItem item, CancellationToken ct) =>
        ResolveCompilationItemAsync(item, options: null, ct);

    public async Task<bool> ResolveCompilationItemAsync(
        BilibiliHarvestItem item,
        BilibiliHarvestOptions? options,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(item);
        ct.ThrowIfCancellationRequested();

        if (item.ParsedCompilationItems is not { Length: > 0 })
        {
            item.ShouldCleanup = false;
            item.CompilationResolved = true;
            if (item.Candidates.Count == 0)
                item.StatusNote = UiText.Get("未在工坊找到匹配条目");
            return false;
        }

        options ??= new BilibiliHarvestOptions();
        const string? requiredTypeTag = null;

        var parsedEntries = new List<(string RawTitle, string Query)>(Math.Min(item.ParsedCompilationItems.Length, MaxCompilationItemsPerVideo));
        var seenRawTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var uncachedQueries = new List<string>();
        var seenUncachedQueries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string raw in item.ParsedCompilationItems)
        {
            string trimmed = (raw ?? "").Trim();
            if (trimmed.Length < 2 || !seenRawTitles.Add(trimmed))
                continue;

            string cleaned = BilibiliTitleCleaner.Clean(trimmed).CleanedQuery;
            string query = cleaned.Length >= 2 ? cleaned : trimmed;
            parsedEntries.Add((trimmed, query));

            string cacheKey = $"{options.Sort}|{requiredTypeTag ?? ""}|{(int)options.RatingFilter}|{query}";
            if (!_searchCache.ContainsKey(cacheKey) && seenUncachedQueries.Add(query))
                uncachedQueries.Add(query);

            if (parsedEntries.Count >= MaxCompilationItemsPerVideo)
                break;
        }

        if (parsedEntries.Count == 0)
        {
            item.ShouldCleanup = false;
            item.CompilationResolved = true;
            if (item.Candidates.Count == 0)
                item.StatusNote = UiText.Get("未在工坊找到匹配条目");
            return false;
        }

        var localBatchResults = new Dictionary<string, IReadOnlyList<WorkshopRemoteItem>>(StringComparer.OrdinalIgnoreCase);
        if (uncachedQueries.Count > 0)
        {
            try
            {
                using var batchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                if (NetworkStepTimeout > TimeSpan.Zero)
                {
                    double batchSecs = Math.Clamp(uncachedQueries.Count * 2.0, Math.Max(12.0, NetworkStepTimeout.TotalSeconds), 35.0);
                    batchCts.CancelAfter(TimeSpan.FromSeconds(batchSecs));
                }

                var grouped = await _workshopGateway.BatchSearchGroupedAsync(
                    uncachedQueries,
                    maxPerQuery: 5,
                    options.Sort,
                    requiredTypeTag,
                    options.RatingFilter,
                    progress: null,
                    batchCts.Token);

                foreach (var (term, rawHits) in grouped)
                {
                    var filtered = rawHits.Where(IsWallpaperEngineItem).Take(5).ToArray();
                    localBatchResults[term] = filtered;
                    string cacheKey = $"{options.Sort}|{requiredTypeTag ?? ""}|{(int)options.RatingFilter}|{term}";
                    if (_searchCache.Count < MaxCachedSearchEntries)
                        _searchCache[cacheKey] = filtered;
                    foreach (var it in filtered)
                        _idCache[it.Id] = it;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"Compilation batch search degraded cleanly for {item.Key}: {ex.GetType().Name}");
            }
        }

        ct.ThrowIfCancellationRequested();

        var resolvedCandidates = new List<RankedCandidateResult>(parsedEntries.Count);
        var seenWorkshopIds = new HashSet<ulong>();

        foreach (var (rawTitle, query) in parsedEntries)
        {
            string cacheKey = $"{options.Sort}|{requiredTypeTag ?? ""}|{(int)options.RatingFilter}|{query}";
            if (!_searchCache.TryGetValue(cacheKey, out var hits)
                && !localBatchResults.TryGetValue(query, out hits))
            {
                continue;
            }

            if (hits is not { Count: > 0 })
                continue;

            var titleAnalysis = ScreenshotTitleCleaner.Analyze(query);
            WorkshopRemoteItem? best = null;
            float bestTitleSim = 0f;
            float bestScore = float.NegativeInfinity;

            for (int i = 0; i < hits.Count; i++)
            {
                var cand = hits[i];
                if (!IsWallpaperEngineItem(cand) || seenWorkshopIds.Contains(cand.Id))
                    continue;

                float titleSim = ScreenshotVisualScorer.ComputeBestTitleSimilarity(
                    query, titleAnalysis.NormalizedText, rawTitle, cand.Title);
                float rankBonus = 0.08f * MathF.Max(0f, 1f - i / 5f);
                float popBonus = MathF.Log10(cand.Subscriptions + 1f) * 0.01f;
                float totalScore = titleSim * 0.85f + rankBonus + popBonus;

                if (totalScore > bestScore)
                {
                    bestScore = totalScore;
                    bestTitleSim = titleSim;
                    best = cand;
                }
            }

            if (best is not null && seenWorkshopIds.Add(best.Id))
            {
                resolvedCandidates.Add(new RankedCandidateResult(
                    Item: best,
                    CombinedScore: bestTitleSim,
                    TitleScore: bestTitleSim,
                    VisualScore: null,
                    IsExactIdMatch: false,
                    HasTitleConflict: false,
                    PassedSimilarMatcher: bestTitleSim >= 0.45f,
                    Confidence: bestTitleSim >= 0.65f ? ScreenshotMatchConfidence.High : ScreenshotMatchConfidence.Review,
                    EvidenceSummary: UiText.Format($"合集条目「{rawTitle}」工坊匹配")));
            }
        }

        // Single-batch vote hydration for newly matched compilation wallpapers when Steam is running
        if (resolvedCandidates.Count > 0
            && EnableNativeVoteHydration
            && !ct.IsCancellationRequested
            && WorkshopSubscriptions.CanAttemptNativeVoteHydration)
        {
            var idsToHydrate = resolvedCandidates
                .Where(c => c.Item.Id != 0 && c.Item.HasVoteCounts != true)
                .Select(c => c.Item.Id)
                .Distinct()
                .Take(MaxVoteHydrationIds)
                .ToArray();

            if (idsToHydrate.Length > 0)
            {
                try
                {
                    var hydrated = await WorkshopSubscriptions.TryHydrateVoteCountsNativeAsync(
                        executable: null,
                        idsToHydrate,
                        ct);

                    if (hydrated.Count > 0)
                    {
                        for (int i = 0; i < resolvedCandidates.Count; i++)
                        {
                            var rc = resolvedCandidates[i];
                            if (rc.Item.HasVoteCounts != true && hydrated.TryGetValue(rc.Item.Id, out var votes))
                            {
                                var patched = rc.Item with
                                {
                                    VotesUp = votes.VotesUp,
                                    VotesDown = votes.VotesDown,
                                    Score = votes.Score,
                                    HasVoteCounts = true
                                };
                                resolvedCandidates[i] = rc with { Item = patched };
                                _idCache[patched.Id] = patched;
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    System.Diagnostics.Debug.WriteLine($"Compilation vote hydration skipped for {item.Key}: {ex.GetType().Name}");
                }
            }
        }

        ct.ThrowIfCancellationRequested();

        var ownedIds = new HashSet<ulong>(item.AlreadyOwnedWorkshopIds ?? []);
        foreach (var rc in resolvedCandidates)
        {
            if (IsOwned(rc.Item))
                ownedIds.Add(rc.Item.Id);
        }

        item.Candidates = resolvedCandidates.ToArray();
        item.CandidateMatchOrigins = BuildMatchOriginMap(
            item.Candidates,
            trustedDirectIds: null,
            aiProvidedIds: null,
            contextualBarePromotedIds: null,
            isCompilation: true);
        item.AlreadyOwnedWorkshopIds = ownedIds.ToArray();
        item.ShouldCleanup = false;
        item.CleanupIntent = CleanupIntent.None;
        item.CompilationResolved = true;
        item.StatusNote = resolvedCandidates.Count > 0
            ? UiText.Format($"已匹配 {resolvedCandidates.Count} 张工坊壁纸（可展开勾选订阅）")
            : UiText.Get("未在工坊找到匹配条目");

        return resolvedCandidates.Count > 0;
    }

    /// <summary>
    /// Drains unresolved compilation items sequentially from <paramref name="queue"/> using Steam-only searches.
    /// Respects live click-to-prioritize promotions on every iteration and stops immediately on cancellation.
    /// </summary>
    public async Task RunBackgroundCompilationQueueAsync(
        BilibiliCompilationPriorityQueue queue,
        BilibiliHarvestOptions? options,
        Action<BilibiliHarvestItem, CompilationResolveState>? onItemStateChanged,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(queue);
        options ??= new BilibiliHarvestOptions();

        while (!ct.IsCancellationRequested && queue.TryDequeue(out string? key) && key is not null)
        {
            var item = FindItemByKey(key);
            if (item is null || !item.NeedsCompilationResolution)
            {
                queue.CompleteCurrent(key);
                continue;
            }

            onItemStateChanged?.Invoke(item, CompilationResolveState.Resolving);
            try
            {
                await ResolveCompilationItemAsync(item, options, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                queue.CompleteCurrent(key);
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"Background compilation resolve skipped for {key}: {ex.GetType().Name}");
                item.ShouldCleanup = false;
                item.CompilationResolved = true;
                if (item.Candidates.Count == 0)
                    item.StatusNote = UiText.Get("未在工坊找到匹配条目");
            }
            finally
            {
                queue.CompleteCurrent(key);
            }

            onItemStateChanged?.Invoke(item, CompilationResolveState.Resolved);
        }
    }

    public IReadOnlyList<BilibiliVideoItem> GetPendingVideosForAiExport()
    {
        lock (_itemsSync)
        {
            return _items
                .Where(i => i.Bucket is BilibiliHarvestBucket.NeedsReview
                    or BilibiliHarvestBucket.Unmatched
                    or BilibiliHarvestBucket.SuspectedCompilation)
                .Select(i => i.Video)
                .ToArray();
        }
    }

    public BilibiliHarvestAnalysisSummary BuildSummary(bool? isDryRunOverride = null)
    {
        bool isDryRun = isDryRunOverride ?? _lastScanWasDryRun;
        BilibiliHarvestItem[] snapshot;
        lock (_itemsSync) snapshot = _items.ToArray();
        int total = snapshot.Length;
        int ignored = 0, directId = 0, visualHigh = 0, highTotal = 0;
        int needsReview = 0, owned = 0, fakeCloud = 0, unmatched = 0, compilation = 0;
        int subVideos = 0, cleanVideos = 0;
        var uniqueSubIds = new HashSet<ulong>();

        foreach (var item in snapshot)
        {
            switch (item.Bucket)
            {
                case BilibiliHarvestBucket.IgnoredNonWallpaper:
                    ignored++;
                    break;
                case BilibiliHarvestBucket.HighConfidence:
                    highTotal++;
                    if (item.IsDirectIdHighConfidence) directId++;
                    else visualHigh++;
                    break;
                case BilibiliHarvestBucket.NeedsReview:
                    needsReview++;
                    break;
                case BilibiliHarvestBucket.AlreadyOwned:
                    owned++;
                    break;
                case BilibiliHarvestBucket.SuspectedFakeCloudOnly:
                    fakeCloud++;
                    break;
                case BilibiliHarvestBucket.Unmatched:
                    unmatched++;
                    break;
                case BilibiliHarvestBucket.SuspectedCompilation:
                    compilation++;
                    break;
            }

            if (item.ShouldSubscribe && item.SelectedWorkshopIds.Count > 0
                && item.Bucket is not (BilibiliHarvestBucket.IgnoredNonWallpaper or BilibiliHarvestBucket.SuspectedFakeCloudOnly))
            {
                bool anyEligible = false;
                foreach (ulong id in item.SelectedWorkshopIds)
                {
                    if (!IsSelectedIdEligibleForExecution(item, id)) continue;
                    uniqueSubIds.Add(id);
                    anyEligible = true;
                }
                if (anyEligible) subVideos++;
            }

            if (item.ShouldCleanup && item.CanCleanOnBilibili && !item.CleanedInSession)
                cleanVideos++;
        }

        return new BilibiliHarvestAnalysisSummary(
            TotalScanned: total,
            WallpaperVideosFound: total - ignored,
            IgnoredNonWallpaperCount: ignored,
            DirectIdMatchedCount: directId,
            VisualHighConfidenceCount: visualHigh,
            HighConfidenceTotalCount: highTotal,
            NeedsReviewCount: needsReview,
            AlreadyOwnedCount: owned,
            SuspectedFakeCloudOnlyCount: fakeCloud,
            UnmatchedCount: unmatched,
            SuspectedCompilationCount: compilation,
            SelectedToSubscribeVideoCount: subVideos,
            UniqueWorkshopIdsToSubscribe: uniqueSubIds.Count,
            SelectedToCleanupVideoCount: cleanVideos,
            IsDryRun: isDryRun);
    }

    /// <summary>
    /// Executes user-confirmed Steam subscriptions and optional Bilibili Watch Later / Favorite cleanup.
    /// STRICTLY enforces Dry-Run zero-mutation guarantee and NEVER touches IgnoredNonWallpaper videos.
    /// </summary>
    public async Task<BilibiliHarvestExecutionResult> ExecuteConfirmedActionsAsync(
        BilibiliExecutionOptions execOptions,
        IProgress<string>? progress,
        CancellationToken ct,
        Action<int>? onSubscribed = null)
    {
        execOptions ??= new BilibiliExecutionOptions();

        var emptySub = new WorkshopSubscribeResult(
            new HashSet<ulong>(),
            new HashSet<ulong>(),
            new HashSet<ulong>(),
            new HashSet<ulong>(),
            new HashSet<ulong>());

        BilibiliHarvestItem[] snapshot;
        lock (_itemsSync) snapshot = _items.ToArray();

        // Hard Dry-Run zero-mutation guarantee: NEVER subscribes on Steam and NEVER deletes on Bilibili!
        if (execOptions.IsDryRun)
        {
            return new BilibiliHarvestExecutionResult(
                WasDryRun: true,
                SubscribeResult: emptySub,
                CleanedWatchLaterCount: 0,
                CleanedFavoriteCount: 0,
                CleanupFailedCount: 0,
                SkippedCleanupCount: snapshot.Count(i => i.ShouldCleanup),
                RecordedHistory: [],
                Errors: []);
        }

        var errors = new List<string>();

        // 1. Collect deduplicated eligible Workshop IDs for subscription (never IgnoredNonWallpaper or SuspectedFakeCloudOnly)
        var idsToSubscribe = new List<ulong>();
        var idSeen = new HashSet<ulong>();
        foreach (var item in snapshot)
        {
            if (item.Bucket is BilibiliHarvestBucket.IgnoredNonWallpaper or BilibiliHarvestBucket.SuspectedFakeCloudOnly)
                continue;
            if (!item.ShouldSubscribe || item.SelectedWorkshopIds.Count == 0)
                continue;

            foreach (ulong id in item.SelectedWorkshopIds)
            {
                if (!IsSelectedIdEligibleForExecution(item, id)) continue;
                if (idSeen.Add(id))
                    idsToSubscribe.Add(id);
            }
        }

        WorkshopSubscribeResult subResult = emptySub;
        if (idsToSubscribe.Count > 0)
        {
            int countToSub = idsToSubscribe.Count;
            progress?.Report(UiText.Format($"正在向 Steam 订阅 {countToSub} 个壁纸…"));
            subResult = await _workshopGateway.SubscribeAsync(
                idsToSubscribe,
                expandCollections: false,
                triggerDownload: execOptions.TriggerSteamDownload,
                progress: null,
                ct);

            foreach (ulong id in subResult.Succeeded.Concat(subResult.AlreadySubscribed).Concat(subResult.DownloadTriggered))
                _subscribedThisSession[id] = 1;

            int subCount = subResult.Succeeded.Union(subResult.DownloadTriggered).Count();
            if (subCount > 0)
                onSubscribed?.Invoke(subCount);
        }

        // Mark items whose selected Workshop IDs are all valid candidates and now subscribed/owned
        foreach (var item in snapshot)
        {
            if (item.ShouldSubscribe && item.SelectedWorkshopIds.Count > 0
                && item.SelectedWorkshopIds.All(id =>
                    item.Candidates.Any(c => c.Item.Id == id)
                    && (_subscribedThisSession.ContainsKey(id) || _workshopGateway.IsLocallyInstalled(id))))
            {
                item.SubscribedInSession = true;
            }
        }

        // 2. Safe Bilibili cleanup (ONLY for explicitly checked, eligible items!)
        int cleanedWatchLater = 0;
        int cleanedFav = 0;
        int cleanupFailed = 0;
        int skippedCleanup = 0;
        var historyBatch = new List<BilibiliCleanupHistoryEntry>();

        try
        {
            foreach (var item in snapshot)
            {
                ct.ThrowIfCancellationRequested();
                if (!item.ShouldCleanup || item.CleanedInSession) continue;

                // Absolute safety guard: NEVER delete IgnoredNonWallpaper or items without valid AID
                if (item.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper || !item.CanCleanOnBilibili)
                {
                    skippedCleanup++;
                    continue;
                }

                // Respect source-level permissions
                if (item.Video.SourceKind == BilibiliSourceKind.WatchLater && !execOptions.AllowCleanupWatchLater)
                {
                    skippedCleanup++;
                    continue;
                }
                if (item.Video.SourceKind == BilibiliSourceKind.FavoriteFolder && !execOptions.AllowCleanupFavorites)
                {
                    skippedCleanup++;
                    continue;
                }

                // Respect bucket safety policies
                if (item.Bucket == BilibiliHarvestBucket.SuspectedFakeCloudOnly && !execOptions.AllowCleanupSuspectedFakeCloudOnly)
                {
                    skippedCleanup++;
                    continue;
                }
                if (item.Bucket == BilibiliHarvestBucket.AlreadyOwned && !execOptions.AllowCleanupAlreadyOwned)
                {
                    skippedCleanup++;
                    continue;
                }

                // P0 Cleanup Safety Guard:
                // 1) CleanupIntent.AfterSuccessfulSubscription MUST NEVER run unless subscription actually succeeded!
                // 2) Subscribe-backed videos MUST NEVER clean unless Steam subscription succeeded or is already owned!
                if (item.CleanupIntent == CleanupIntent.AfterSuccessfulSubscription
                    && !(item.ShouldSubscribe && item.SelectedWorkshopIds.Count > 0 && item.SubscribedInSession))
                {
                    skippedCleanup++;
                    string skipTitle = TruncateLabel(item.Video.Title, 24);
                    errors.Add(UiText.Format($"跳过清理「{skipTitle}」：Steam 订阅尚未确认成功。"));
                    continue;
                }
                if (item.ShouldSubscribe && item.SelectedWorkshopIds.Count > 0 && !item.SubscribedInSession)
                {
                    skippedCleanup++;
                    string skipTitle = TruncateLabel(item.Video.Title, 24);
                    errors.Add(UiText.Format($"跳过清理「{skipTitle}」：Steam 订阅尚未确认成功。"));
                    continue;
                }

                string cleanTitle = TruncateLabel(item.Video.Title, 28);
                progress?.Report(UiText.Format($"正在安全清理：{cleanTitle}"));

                BilibiliCleanupResult cleanResult;
                string actionLabel;
                try
                {
                    if (item.Video.SourceKind == BilibiliSourceKind.WatchLater)
                    {
                        cleanResult = await _biliClient.RemoveFromWatchLaterAsync(item.Video.Aid, ct);
                        actionLabel = item.Bucket == BilibiliHarvestBucket.SuspectedFakeCloudOnly
                            ? "RemoveWatchLater(FakeCloudShare)"
                            : item.Bucket == BilibiliHarvestBucket.AlreadyOwned
                                ? "RemoveWatchLater(AlreadyOwned)"
                                : "RemoveWatchLater(Subscribed)";
                    }
                    else if (item.Video.SourceKind == BilibiliSourceKind.FavoriteFolder && item.Video.FavoriteMediaId is { } mediaId)
                    {
                        cleanResult = await _biliClient.RemoveFromFavoriteFolderAsync(item.Video.Aid, mediaId, ct);
                        actionLabel = item.Bucket == BilibiliHarvestBucket.SuspectedFakeCloudOnly
                            ? "RemoveFavorite(FakeCloudShare)"
                            : item.Bucket == BilibiliHarvestBucket.AlreadyOwned
                                ? "RemoveFavorite(AlreadyOwned)"
                                : "RemoveFavorite(Subscribed)";
                    }
                    else
                    {
                        skippedCleanup++;
                        continue;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    cleanupFailed++;
                    string failTitle = TruncateLabel(item.Video.Title, 24);
                    errors.Add(UiText.Format($"清理失败「{failTitle}」：{ex.Message}"));
                    continue;
                }

                if (cleanResult.Success)
                {
                    item.CleanedInSession = true;
                    item.ShouldCleanup = false;
                    item.CleanupIntent = CleanupIntent.None;
                    if (item.Video.SourceKind == BilibiliSourceKind.WatchLater) cleanedWatchLater++;
                    else cleanedFav++;

                    ulong[] recordedIds = item.SelectedWorkshopIds.Count > 0
                        ? item.SelectedWorkshopIds.ToArray()
                        : item.AlreadyOwnedWorkshopIds;

                    historyBatch.Add(new BilibiliCleanupHistoryEntry(
                        TimestampUtc: DateTimeOffset.UtcNow,
                        Bvid: item.Video.Bvid,
                        Aid: item.Video.Aid,
                        VideoUrl: item.Video.VideoUrl,
                        Title: item.Video.Title,
                        SourceName: item.Video.SourceName,
                        SourceKind: item.Video.SourceKind,
                        FavoriteMediaId: item.Video.FavoriteMediaId,
                        SubscribedWorkshopIds: recordedIds,
                        Action: actionLabel));
                }
                else
                {
                    cleanupFailed++;
                    string failTitle = TruncateLabel(item.Video.Title, 24);
                    errors.Add(UiText.Format($"清理失败「{failTitle}」：{cleanResult.Message}"));
                }
            }
        }
        finally
        {
            if (historyBatch.Count > 0)
            {
                try { _historyStore.AppendEntries(historyBatch); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    errors.Add(UiText.Format($"写入清理历史失败：{ex.Message}"));
                }
            }
        }

        return new BilibiliHarvestExecutionResult(
            WasDryRun: false,
            SubscribeResult: subResult,
            CleanedWatchLaterCount: cleanedWatchLater,
            CleanedFavoriteCount: cleanedFav,
            CleanupFailedCount: cleanupFailed,
            SkippedCleanupCount: skippedCleanup,
            RecordedHistory: historyBatch,
            Errors: errors.ToArray());
    }

    private static BilibiliHarvestItem CreateIgnoredHarvestItem(BilibiliVideoItem video)
    {
        string rawTitle = video.Title ?? "";
        return new BilibiliHarvestItem
        {
            Key = !string.IsNullOrWhiteSpace(video.Bvid) ? video.Bvid : $"av{video.Aid}",
            Video = video,
            SourceClassification = BilibiliVideoClassification.IgnoredNonWallpaper,
            Bucket = BilibiliHarvestBucket.IgnoredNonWallpaper,
            CleanedTitle = new BilibiliCleanedTitle(rawTitle, rawTitle, [], []),
            StatusNote = UiText.Get("普通非壁纸视频，已自动忽略且永不清理")
        };
    }

    private static DirectWorkshopIdExtraction MergeAiDirectIds(
        DirectWorkshopIdExtraction extracted,
        BilibiliAiHarvestEntry? aiHint)
    {
        if (aiHint is not { WorkshopIds.Length: > 0 })
            return extracted;
        var mergedExplicit = extracted.ExplicitIds.Concat(aiHint.WorkshopIds).Distinct().ToArray();
        return new DirectWorkshopIdExtraction(mergedExplicit, extracted.ContextualBareIds, HasExplicitId: true);
    }

    private static BilibiliFakeShareAssessment MergeAiFakeShare(
        BilibiliFakeShareAssessment detected,
        BilibiliAiHarvestEntry? aiHint)
    {
        if (aiHint is null || (!aiHint.IsFakeShare && aiHint.CloudLinks.Length == 0))
            return detected;
        var mergedLinks = detected.CloudLinks.Concat(aiHint.CloudLinks).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var mergedKws = detected.MatchedKeywords.ToList();
        if (aiHint.IsFakeShare && mergedKws.Count == 0 && mergedLinks.Length == 0)
            mergedKws.Add(UiText.Get("AI 标记为非工坊来源"));
        return new BilibiliFakeShareAssessment(
            HasCloudBait: true,
            CloudLinks: mergedLinks,
            MatchedKeywords: mergedKws.ToArray(),
            Reason: detected.Reason ?? UiText.Get("AI 检测到网盘引流或非创意工坊分享"));
    }

    internal static bool IsObviousQuarkFarmTemplate(BilibiliVideoItem video)
    {
        ArgumentNullException.ThrowIfNull(video);
        string desc = video.Description ?? "";
        if (!desc.Contains("pan.quark.cn", StringComparison.OrdinalIgnoreCase))
            return false;
        bool hasFarmPhrase = desc.Contains("夸夸", StringComparison.Ordinal)
            || desc.Contains("原图来源：", StringComparison.Ordinal)
            || desc.Contains("原图来源:", StringComparison.Ordinal);
        if (!hasFarmPhrase)
            return false;

        string owner = (video.OwnerName ?? "").Trim();
        bool isKnownFarmAccount = owner is "每日动态壁纸推荐" or "热门动态壁纸推荐" or "热门动态壁纸" or "每日动态壁纸";
        return isKnownFarmAccount || (video.DurationSeconds is > 0 and <= 25);
    }

    internal static bool ShouldFetchVideoDetail(
        BilibiliVideoItem video,
        DirectWorkshopIdExtraction directIds,
        BilibiliFakeShareAssessment fakeAssessment,
        BilibiliHarvestOptions options)
    {
        if (!options.FetchDetailsAndPinnedComments || string.IsNullOrWhiteSpace(video.Bvid))
            return false;

        // Already have an explicit Steam Workshop URL/ID -> no detail fetch needed
        if (directIds.HasExplicitId)
            return false;

        int descLen = (video.Description ?? "").Trim().Length;

        // Watch Later (/x/v2/history/toview/web) hard-truncates descriptions at 255 characters!
        // Always fetch full /view/detail when WatchLater desc is truncated (>= 240 chars), even if cloud keywords appeared earlier.
        if (video.SourceKind == BilibiliSourceKind.WatchLater && descLen >= 240)
            return true;

        // Clear cloud-drive link already present in complete non-truncated desc with no Workshop ID -> skip redundant detail call
        if (fakeAssessment.HasCloudBait && fakeAssessment.CloudLinks.Length > 0 && directIds.AllIds.Length == 0)
            return false;

        if (video.SourceKind == BilibiliSourceKind.WatchLater)
            return descLen < 20;

        // Favorite folders often return truncated/empty intro; fetch detail on Steam misses.
        return true;
    }

    internal static bool IsHighConfidenceFakeShare(
        BilibiliVideoItem video,
        BilibiliFakeShareAssessment fakeAssessment)
    {
        ArgumentNullException.ThrowIfNull(video);
        ArgumentNullException.ThrowIfNull(fakeAssessment);
        if (IsObviousQuarkFarmTemplate(video))
            return true;
        return fakeAssessment.HasCloudBait && fakeAssessment.CloudLinks.Length > 0;
    }

    internal static bool ShouldSkipVisualScoringForFakeShare(
        BilibiliVideoItem video,
        BilibiliFakeShareAssessment fakeAssessment,
        string? primaryQuery,
        string? normalizedTitle,
        string? activeQueryTerm,
        IReadOnlyList<WorkshopRemoteItem> candidates,
        string? bilibiliOwnerName = null,
        IReadOnlyList<string>? creatorHints = null,
        Func<ulong, string?>? getCreatorName = null)
    {
        if (!IsHighConfidenceFakeShare(video, fakeAssessment))
            return false;
        if (candidates.Count == 0)
            return true;

        for (int i = 0; i < candidates.Count; i++)
        {
            var cand = candidates[i];
            if ((bilibiliOwnerName is not null || creatorHints is { Count: > 0 })
                && ScreenshotVisualScorer.MatchesCreatorAttribution(cand, bilibiliOwnerName, creatorHints, getCreatorName))
            {
                return false;
            }

            float titleSim = ScreenshotVisualScorer.ComputeBestTitleSimilarity(
                primaryQuery, normalizedTitle, activeQueryTerm, cand.Title);
            if (titleSim >= FakeShareVisualSkipTitleThreshold)
                return false;
        }

        return true;
    }

    internal static IReadOnlyList<WorkshopRemoteItem> SelectCandidatesForVisualScoring(
        IReadOnlyList<WorkshopRemoteItem> collected,
        IReadOnlyDictionary<ulong, CoverFeatureProfile> alreadyLoadedIds,
        string? primaryQuery,
        string? normalizedTitle,
        string? activeQueryTerm,
        string? bilibiliOwnerName,
        IReadOnlyList<string>? creatorHints,
        Func<ulong, string?>? getCreatorName,
        int maxVisualCandidates = MaxVisualCandidatesPerVideo,
        int alreadyScoredCount = 0,
        int maxTotalVisualBudget = MaxTotalVisualDownloadsPerVideo)
    {
        if (collected.Count == 0 || maxVisualCandidates <= 0)
            return [];

        int remainingBudget = Math.Max(0, maxTotalVisualBudget - alreadyScoredCount);
        if (remainingBudget == 0)
            return [];

        var ranked = new List<(WorkshopRemoteItem Item, float Score, int Index)>(collected.Count);
        for (int i = 0; i < collected.Count; i++)
        {
            var cand = collected[i];
            float titleSim = ScreenshotVisualScorer.ComputeBestTitleSimilarity(
                primaryQuery, normalizedTitle, activeQueryTerm, cand.Title);
            bool creatorMatched = (bilibiliOwnerName is not null || creatorHints is { Count: > 0 })
                && ScreenshotVisualScorer.MatchesCreatorAttribution(cand, bilibiliOwnerName, creatorHints, getCreatorName);
            float rankBonus = 0.05f * MathF.Max(0f, 1f - i / 10f);
            float score = titleSim + (creatorMatched ? 0.35f : 0f) + rankBonus;
            ranked.Add((cand, score, i));
        }

        ranked.Sort((a, b) =>
        {
            int cmp = b.Score.CompareTo(a.Score);
            if (cmp != 0) return cmp;
            cmp = b.Item.Subscriptions.CompareTo(a.Item.Subscriptions);
            if (cmp != 0) return cmp;
            return a.Index.CompareTo(b.Index);
        });

        int topWindow = Math.Min(maxVisualCandidates, ranked.Count);
        var selected = new List<WorkshopRemoteItem>(Math.Min(topWindow, remainingBudget));
        for (int i = 0; i < topWindow && selected.Count < remainingBudget; i++)
        {
            var cand = ranked[i].Item;
            if (!alreadyLoadedIds.ContainsKey(cand.Id))
                selected.Add(cand);
        }
        return selected;
    }

    internal static bool ShouldFetchPinnedComment(
        BilibiliVideoItem video,
        DirectWorkshopIdExtraction directIds,
        BilibiliHarvestOptions options,
        bool isReplyRateLimited = false)
    {
        if (isReplyRateLimited || !options.FetchDetailsAndPinnedComments || video.Aid <= 0 || !string.IsNullOrWhiteSpace(video.PinnedComment))
            return false;

        // Explicit Workshop ID already available -> skip pinned comment
        if (directIds.HasExplicitId)
            return false;

        // Obvious single-link Quark-farm templates never post Steam Workshop IDs in comments; skip to avoid HTTP 412 rate limits.
        if (IsObviousQuarkFarmTemplate(video))
            return false;

        return true;
    }

    private static int CountPlausibleCandidates(IReadOnlyList<RankedCandidateResult> rankedCandidates)
    {
        int count = 0;
        for (int i = 0; i < rankedCandidates.Count; i++)
        {
            if ((rankedCandidates[i].VisualScore ?? 0f) >= PlausibleCandidateVisualThreshold
                || rankedCandidates[i].PassedSimilarMatcher)
            {
                count++;
            }
        }
        return count;
    }

    private static bool IsShortCleanTitle(string cleanedQuery)
    {
        string s = (cleanedQuery ?? "").Trim();
        return s.Length is >= 2 and <= 14
            && s.IndexOfAny([' ', '\t', '-', '_', '/', '|', '·', '—']) < 0;
    }

    private async Task<BilibiliHarvestItem> AnalyzeSingleVideoAsync(
        BilibiliVideoItem initialVideo,
        BilibiliAiHarvestEntry? aiHint,
        BilibiliHarvestOptions options,
        CancellationToken ct,
        PreclassifiedVideo? preclassified = null)
    {
        var item = new BilibiliHarvestItem
        {
            Key = !string.IsNullOrWhiteSpace(initialVideo.Bvid) ? initialVideo.Bvid : $"av{initialVideo.Aid}",
            Video = initialVideo
        };

        int timedOutSteps = 0;
        void RecordStepTimeout() => Interlocked.Increment(ref timedOutSteps);

        try
        {
            // Preliminary classification (reuses pre-pass result when available)
            var prelimClass = aiHint is not null
                ? BilibiliVideoClassification.GenuineSingleWallpaper
                : (preclassified?.PrelimClass ?? BilibiliHarvestMatcher.ClassifyVideoSource(initialVideo));

            if (prelimClass == BilibiliVideoClassification.IgnoredNonWallpaper)
                return CreateIgnoredHarvestItem(initialVideo);

            var enriched = initialVideo;
            var directIds = MergeAiDirectIds(
                preclassified?.InitialDirectIds ?? BilibiliHarvestMatcher.ExtractDirectWorkshopIds(enriched),
                aiHint);
            item.DirectIds = directIds;

            var fakeAssessment = MergeAiFakeShare(
                preclassified?.InitialFake ?? BilibiliHarvestMatcher.DetectFakeOrCloudShare(enriched),
                aiHint);
            item.FakeShare = fakeAssessment;

            // Stage 0c: Watch Later 255-char truncation early recovery!
            // If Watch Later truncated the description (>= 240 chars) and we don't have an explicit ID yet,
            // fetch full /view/detail BEFORE running Steam searches so chopped-off Steam URLs and numbered
            // compilation lists resolve immediately with 0 wasted searches.
            bool detailFetchedInStage0 = false;
            if (options.FetchDetailsAndPinnedComments
                && !directIds.HasExplicitId
                && enriched.SourceKind == BilibiliSourceKind.WatchLater
                && !string.IsNullOrWhiteSpace(enriched.Bvid)
                && (enriched.Description ?? "").Trim().Length >= 240)
            {
                detailFetchedInStage0 = true;
                try
                {
                    using var detailCts = CreateStepTimeoutCts(ct);
                    var detail = await _biliClient.GetVideoDetailAsync(enriched.Bvid, detailCts.Token);
                    if (detail is not null)
                    {
                        enriched = MergeVideoDetail(enriched, detail);
                        item.Video = enriched;
                        directIds = MergeAiDirectIds(BilibiliHarvestMatcher.ExtractDirectWorkshopIds(enriched), aiHint);
                        item.DirectIds = directIds;
                        fakeAssessment = MergeAiFakeShare(BilibiliHarvestMatcher.DetectFakeOrCloudShare(enriched), aiHint);
                        item.FakeShare = fakeAssessment;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
                {
                    RecordStepTimeout();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Truncated detail pre-fetch skipped for {enriched.Bvid}: {ex.GetType().Name}");
                }
            }

            var finalClass = aiHint is not null
                ? (BilibiliHarvestMatcher.ClassifyVideoSource(enriched) == BilibiliVideoClassification.SuspectedCompilation && directIds.ExplicitIds.Length < 2
                    ? BilibiliVideoClassification.SuspectedCompilation
                    : BilibiliVideoClassification.GenuineSingleWallpaper)
                : (detailFetchedInStage0 ? BilibiliHarvestMatcher.ClassifyVideoSource(enriched) : prelimClass);
            if (finalClass == BilibiliVideoClassification.IgnoredNonWallpaper && preclassified is not null)
                finalClass = prelimClass; // Keep Same-UP / Tag-probe promoted items actionable
            item.SourceClassification = finalClass;
            if (finalClass == BilibiliVideoClassification.SuspectedCompilation)
                item.ParsedCompilationItems = BilibiliHarvestMatcher.ParseCompilationItemList(enriched.Description);

            var cleaned = BilibiliTitleCleaner.Clean(enriched.Title);
            item.CleanedTitle = cleaned;

            var creatorHints = BilibiliHarvestMatcher.ExtractCreatorHints(enriched.Description, enriched.PinnedComment);
            var searchHints = BilibiliHarvestMatcher.ExtractWorkshopSearchHints(enriched.Description, enriched.PinnedComment);

            var collected = new List<WorkshopRemoteItem>();
            var collectedIds = new HashSet<ulong>();
            var explicitResolvedIds = new HashSet<ulong>();
            var trustedDirectIds = new HashSet<ulong>();
            var aiProvidedIds = new HashSet<ulong>();
            var contextualBarePromotedIds = new HashSet<ulong>();
            var aiHintIdSet = aiHint is { WorkshopIds.Length: > 0 }
                ? new HashSet<ulong>(aiHint.WorkshopIds)
                : null;
            var directResolvedExplicitItems = new List<WorkshopRemoteItem>();
            var triedQueries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var queriedDirectIds = new HashSet<ulong>();

            DecodedImageBuffer? decodedCover = null;
            CoverFeatureProfile? coverFeature = null;
            bool coverLoadAttempted = false;

            async Task EnsureCoverFeatureLoadedAsync()
            {
                if (coverLoadAttempted) return;
                coverLoadAttempted = true;
                coverFeature = await LoadBiliCoverFeatureAsync(item, allowNetworkFetch: true, ct, RecordStepTimeout);
            }

            CandidateRankingOutcome ranking = new([], null, ScreenshotMatchConfidence.None, null);
            var candFeatures = new Dictionary<ulong, CoverFeatureProfile>();
            var baseTitleAnalysis = ScreenshotTitleCleaner.Analyze(cleaned.CleanedQuery);
            int visualDownloadsUsed = 0;

            string? ResolveCreatorName(ulong ownerSteamId) =>
                ownerSteamId == 0
                    ? null
                    : (_workshopGateway.GetCachedAuthorName(ownerSteamId)
                       ?? (SteamWorkshopCatalog.TryGetCachedAuthorName(ownerSteamId, out var cached) ? cached : null));

            async Task ReRankAsync(bool requireVisualScoring, string? activeQueryTerm = null)
            {
                if (collected.Count == 0) return;

                bool effectiveVisual = requireVisualScoring;
                if (effectiveVisual && ShouldSkipVisualScoringForFakeShare(
                        enriched,
                        fakeAssessment,
                        cleaned.CleanedQuery,
                        baseTitleAnalysis.NormalizedText,
                        activeQueryTerm,
                        collected,
                        enriched.OwnerName,
                        creatorHints,
                        ResolveCreatorName))
                {
                    effectiveVisual = false;
                }

                if (effectiveVisual)
                {
                    var toScore = SelectCandidatesForVisualScoring(
                        collected,
                        candFeatures,
                        cleaned.CleanedQuery,
                        baseTitleAnalysis.NormalizedText,
                        activeQueryTerm,
                        enriched.OwnerName,
                        creatorHints,
                        ResolveCreatorName,
                        MaxVisualCandidatesPerVideo,
                        visualDownloadsUsed,
                        MaxTotalVisualDownloadsPerVideo);

                    if (toScore.Count > 0 || coverFeature is null)
                    {
                        await EnsureCoverFeatureLoadedAsync();
                        if (coverFeature is not null && toScore.Count > 0)
                        {
                            visualDownloadsUsed += toScore.Count;
                            var loaded = await LoadCandidateFeaturesParallelAsync(coverFeature, toScore, ct, RecordStepTimeout);
                            foreach (var (id, prof) in loaded) candFeatures[id] = prof;
                        }
                    }
                }
                var evidence = effectiveVisual && coverFeature is not null
                    ? ComputeCoverEvidence(coverFeature, candFeatures)
                    : new Dictionary<ulong, CoverMatchEvidence>();
                ranking = ScreenshotVisualScorer.RankCandidatesWithEvidence(
                    baseTitleAnalysis,
                    collected,
                    evidence,
                    explicitResolvedIds,
                    bilibiliOwnerName: enriched.OwnerName,
                    creatorHints: creatorHints,
                    getCreatorName: ResolveCreatorName);
            }

            float BestVisual() => ranking.Candidates.Count > 0 ? (ranking.Candidates[0].VisualScore ?? 0f) : 0f;
            bool TopAllowsHighConf() => ranking.Candidates.Count > 0 && ranking.Candidates[0].IsHighConfidenceEligible != false;

            void TryPromoteValidatedContextualBareIds(DirectWorkshopIdExtraction extraction)
            {
                if (directResolvedExplicitItems.Count > 0 || extraction.ContextualBareIds.Length == 0 || ranking.Candidates.Count == 0)
                    return;
                var bareSet = new HashSet<ulong>(extraction.ContextualBareIds);
                bool promotedAny = false;
                foreach (var ranked in ranking.Candidates)
                {
                    if (!bareSet.Contains(ranked.Item.Id) || !IsWallpaperEngineItem(ranked.Item))
                        continue;
                    if (ranked.TitleScore >= ContextualBareIdPromotionThreshold
                        || (ranked.VisualScore ?? 0f) >= ContextualBareIdPromotionThreshold
                        || ranked.IsCreatorMatched)
                    {
                        explicitResolvedIds.Add(ranked.Item.Id);
                        contextualBarePromotedIds.Add(ranked.Item.Id);
                        if (!directResolvedExplicitItems.Any(x => x.Id == ranked.Item.Id))
                            directResolvedExplicitItems.Add(ranked.Item);
                        promotedAny = true;
                    }
                }
                if (promotedAny)
                {
                    var mergedExplicit = item.DirectIds.ExplicitIds.Concat(explicitResolvedIds).Distinct().ToArray();
                    item.DirectIds = new DirectWorkshopIdExtraction(mergedExplicit, item.DirectIds.ContextualBareIds, HasExplicitId: true);
                    item.MatchedTier = BilibiliMatchTier.Tier1DirectId;
                }
            }

            async Task<bool> ResolveDirectIdsAsync(DirectWorkshopIdExtraction extraction)
            {
                ulong[] pendingIds = extraction.AllIds.Where(id => id > 0 && queriedDirectIds.Add(id)).ToArray();
                ulong[] toLookup = pendingIds.Length > 0 ? pendingIds : extraction.AllIds;
                bool timedOut = false;
                if (toLookup.Length > 0)
                {
                    var foundById = await QueryIdsWithCacheAsync(
                        toLookup,
                        expandCollections: true,
                        ct,
                        onTimeout: () => { timedOut = true; RecordStepTimeout(); });
                    foreach (var w in foundById)
                    {
                        if (collectedIds.Add(w.Id))
                            collected.Add(w);
                        if (IsExplicitMatchOrCollectionChild(w.Id, extraction.ExplicitIds))
                        {
                            explicitResolvedIds.Add(w.Id);
                            bool fromAiHint = aiHintIdSet is not null
                                && IsExplicitMatchOrCollectionChild(w.Id, aiHint!.WorkshopIds);
                            if (fromAiHint)
                                aiProvidedIds.Add(w.Id);
                            else
                                trustedDirectIds.Add(w.Id);
                            if (!directResolvedExplicitItems.Any(x => x.Id == w.Id))
                                directResolvedExplicitItems.Add(w);
                        }
                    }

                    // If any explicit collection ID expanded into child items, record child IDs in item.DirectIds.ExplicitIds
                    if (explicitResolvedIds.Any(id => !item.DirectIds.ExplicitIds.Contains(id)))
                    {
                        var mergedExplicit = item.DirectIds.ExplicitIds.Concat(explicitResolvedIds).Distinct().ToArray();
                        item.DirectIds = new DirectWorkshopIdExtraction(mergedExplicit, item.DirectIds.ContextualBareIds, HasExplicitId: true);
                    }
                }

                if (directResolvedExplicitItems.Count > 0)
                {
                    item.MatchedTier = aiHint is { WorkshopIds.Length: > 0 }
                        ? BilibiliMatchTier.AiHint
                        : BilibiliMatchTier.Tier1DirectId;
                    return false;
                }

                // Non-Wallpaper-Engine Workshop item (consumer_app_id != 431960) without wallpaper keywords -> ignore cleanly
                if (aiHint is null
                    && !timedOut
                    && extraction.ExplicitIds.Length > 0
                    && !BilibiliHarvestMatcher.HasWallpaperKeywordContext(enriched)
                    && extraction.ExplicitIds.All(id => _nonWallpaperAppIds.ContainsKey(id) || (_idCache.TryGetValue(id, out var cachedItem) && cachedItem is null)))
                {
                    item.SourceClassification = BilibiliVideoClassification.IgnoredNonWallpaper;
                    item.Bucket = BilibiliHarvestBucket.IgnoredNonWallpaper;
                    item.StatusNote = UiText.Get("Steam 创意工坊条目不属于 Wallpaper Engine，已自动忽略");
                    return true;
                }

                return false;
            }

            // =========================================================================
            // STAGE 0: Free In-Memory / Batch-Cached Direct Workshop IDs (Zero Bilibili calls, skip cover download!)
            // =========================================================================
            if (directIds.AllIds.Length > 0)
            {
                bool ignoredAsNonWe = await ResolveDirectIdsAsync(directIds);
                if (ignoredAsNonWe) return item;
            }

            // When Stage 0 already resolved explicit direct Workshop IDs, skip cover download, Steam search, and Bilibili detail/pinned!
            if (directResolvedExplicitItems.Count > 0)
            {
                await ReRankAsync(requireVisualScoring: false);
                return FinalizeHarvestItem(item, finalClass, directResolvedExplicitItems, fakeAssessment, ranking.Candidates, options, ref timedOutSteps, trustedDirectIds, aiProvidedIds, contextualBarePromotedIds);
            }

            if (collected.Count > 0)
            {
                await ReRankAsync(requireVisualScoring: true);
                TryPromoteValidatedContextualBareIds(directIds);
                if (directResolvedExplicitItems.Count > 0)
                {
                    await ReRankAsync(requireVisualScoring: false);
                    return FinalizeHarvestItem(item, finalClass, directResolvedExplicitItems, fakeAssessment, ranking.Candidates, options, ref timedOutSteps, trustedDirectIds, aiProvidedIds, contextualBarePromotedIds);
                }
            }

            // =========================================================================
            // STAGE 1: Steam Title Search FIRST (8-10x concurrent HTTP, INCLUDING cloud-link videos! Zero Bilibili wait!)
            // =========================================================================
            if (finalClass != BilibiliVideoClassification.SuspectedCompilation)
            {
                var stage1Queries = new List<string>(6);
                if (aiHint is { CandidateTitles.Length: > 0 })
                    stage1Queries.AddRange(aiHint.CandidateTitles);
                if (!string.IsNullOrWhiteSpace(cleaned.CleanedQuery))
                    stage1Queries.Add(cleaned.CleanedQuery);
                if (creatorHints.Length > 0 && !string.IsNullOrWhiteSpace(cleaned.CleanedQuery))
                    stage1Queries.Add($"{cleaned.FallbackQueries.FirstOrDefault() ?? cleaned.CleanedQuery} {creatorHints[0]}");
                foreach (string sh in searchHints.Take(1))
                    stage1Queries.Add(sh);
                stage1Queries.AddRange(cleaned.FallbackQueries.Take(1));

                int stage1Executed = 0;
                int maxStage1Queries = (creatorHints.Length > 0 || searchHints.Length > 0) ? 3 : 2;
                foreach (string q in stage1Queries)
                {
                    if (stage1Executed >= maxStage1Queries) break;
                    string term = (q ?? "").Trim();
                    if (term.Length < 2 || !triedQueries.Add(term)) continue;
                    stage1Executed++;

                    var hits = await SearchWithCacheAsync(
                        term, options.Sort, requiredTypeTag: null, options.RatingFilter, ct, RecordStepTimeout);
                    int added = 0;
                    foreach (var w in hits.Take(12))
                    {
                        if (collectedIds.Add(w.Id))
                        {
                            collected.Add(w);
                            added++;
                        }
                    }

                    if (added > 0)
                    {
                        await ReRankAsync(requireVisualScoring: true, activeQueryTerm: term);
                        if ((TopAllowsHighConf() && BestVisual() >= Tier2EarlyStopVisualThreshold)
                            || BilibiliHarvestMatcher.IsVisualHighConfidence(ranking.Candidates, cleaned.CleanedQuery))
                        {
                            item.MatchedTier = aiHint is { CandidateTitles.Length: > 0 } && aiHint.CandidateTitles.Contains(term, StringComparer.OrdinalIgnoreCase)
                                ? BilibiliMatchTier.AiHint
                                : BilibiliMatchTier.Tier2CleanedTitle;
                            break;
                        }
                    }
                }

                if (item.MatchedTier == BilibiliMatchTier.None && ranking.Candidates.Count > 0)
                    item.MatchedTier = BilibiliMatchTier.Tier2CleanedTitle;

                // If Stage 1 ALREADY reached High Confidence match (visual / exact-title / creator attribution),
                // STOP IMMEDIATELY — do NOT call Bilibili GetVideoDetailAsync or GetPinnedCommentTextAsync at all!
                if (BilibiliHarvestMatcher.IsVisualHighConfidence(ranking.Candidates, cleaned.CleanedQuery))
                {
                    return FinalizeHarvestItem(item, finalClass, directResolvedExplicitItems, fakeAssessment, ranking.Candidates, options, ref timedOutSteps, trustedDirectIds, aiProvidedIds, contextualBarePromotedIds);
                }
            }

            // =========================================================================
            // STAGE 2: Bilibili Detail + Pinned/UP Self-Reply ONLY on Stage 1 Misses!
            // =========================================================================
            bool enrichedChanged = false;
            if (!detailFetchedInStage0 && ShouldFetchVideoDetail(enriched, directIds, fakeAssessment, options))
            {
                try
                {
                    using var detailCts = CreateStepTimeoutCts(ct);
                    var detail = await _biliClient.GetVideoDetailAsync(enriched.Bvid, detailCts.Token);
                    if (detail is not null)
                    {
                        enriched = MergeVideoDetail(enriched, detail);
                        enrichedChanged = true;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
                {
                    RecordStepTimeout();
                    System.Diagnostics.Debug.WriteLine($"Video detail enrichment timed out for {enriched.Bvid}");
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Video detail enrichment skipped for {enriched.Bvid}: {ex.GetType().Name}");
                }
            }

            if (enrichedChanged)
            {
                directIds = MergeAiDirectIds(BilibiliHarvestMatcher.ExtractDirectWorkshopIds(enriched), aiHint);
                item.DirectIds = directIds;
            }

            if (ShouldFetchPinnedComment(enriched, directIds, options, isReplyRateLimited: _biliClient.IsReplyRateLimited))
            {
                try
                {
                    using var pinnedCts = CreateReplyTimeoutCts(ct);
                    string? pinned = await _biliClient.GetPinnedCommentTextAsync(enriched.Aid, enriched.OwnerMid, pinnedCts.Token);
                    if (!string.IsNullOrWhiteSpace(pinned))
                    {
                        enriched = enriched with { PinnedComment = pinned };
                        enrichedChanged = true;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
                {
                    RecordStepTimeout();
                    System.Diagnostics.Debug.WriteLine($"Pinned comment fetch timed out for aid={enriched.Aid}");
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Pinned comment fetch skipped for aid={enriched.Aid}: {ex.GetType().Name}");
                }
            }

            if (enrichedChanged)
            {
                item.Video = enriched;

                directIds = MergeAiDirectIds(BilibiliHarvestMatcher.ExtractDirectWorkshopIds(enriched), aiHint);
                item.DirectIds = directIds;

                fakeAssessment = MergeAiFakeShare(BilibiliHarvestMatcher.DetectFakeOrCloudShare(enriched), aiHint);
                item.FakeShare = fakeAssessment;

                string[] updatedCreatorHints = BilibiliHarvestMatcher.ExtractCreatorHints(enriched.Description, enriched.PinnedComment);
                bool hasNewCreatorHint = updatedCreatorHints.Length > creatorHints.Length
                    || updatedCreatorHints.Any(h => !creatorHints.Contains(h, StringComparer.OrdinalIgnoreCase));
                creatorHints = updatedCreatorHints;

                string[] updatedSearchHints = BilibiliHarvestMatcher.ExtractWorkshopSearchHints(enriched.Description, enriched.PinnedComment);
                string[] newSearchHints = updatedSearchHints
                    .Where(h => !searchHints.Contains(h, StringComparer.OrdinalIgnoreCase) && !triedQueries.Contains(h))
                    .ToArray();
                searchHints = updatedSearchHints;

                finalClass = aiHint is not null
                    ? (BilibiliHarvestMatcher.ClassifyVideoSource(enriched) == BilibiliVideoClassification.SuspectedCompilation && directIds.ExplicitIds.Length < 2
                        ? BilibiliVideoClassification.SuspectedCompilation
                        : BilibiliVideoClassification.GenuineSingleWallpaper)
                    : BilibiliHarvestMatcher.ClassifyVideoSource(enriched);
                if (finalClass == BilibiliVideoClassification.IgnoredNonWallpaper && preclassified is not null)
                    finalClass = prelimClass;
                item.SourceClassification = finalClass;

                if (finalClass == BilibiliVideoClassification.SuspectedCompilation)
                    item.ParsedCompilationItems = BilibiliHarvestMatcher.ParseCompilationItemList(enriched.Description);

                if (finalClass == BilibiliVideoClassification.IgnoredNonWallpaper)
                {
                    item.Bucket = BilibiliHarvestBucket.IgnoredNonWallpaper;
                    item.StatusNote = UiText.Get("普通非壁纸视频，已自动忽略且永不清理");
                    return item;
                }

                // Resolve any newly discovered direct Workshop IDs from full description or pinned/UP self-replies
                if (directIds.AllIds.Length > 0)
                {
                    bool ignoredAsNonWe = await ResolveDirectIdsAsync(directIds);
                    if (ignoredAsNonWe) return item;

                    if (directResolvedExplicitItems.Count > 0)
                    {
                        await ReRankAsync(requireVisualScoring: false);
                        return FinalizeHarvestItem(item, finalClass, directResolvedExplicitItems, fakeAssessment, ranking.Candidates, options, ref timedOutSteps, trustedDirectIds, aiProvidedIds, contextualBarePromotedIds);
                    }
                    if (collected.Count > 0)
                    {
                        await ReRankAsync(requireVisualScoring: true);
                        TryPromoteValidatedContextualBareIds(directIds);
                        if (directResolvedExplicitItems.Count > 0)
                        {
                            await ReRankAsync(requireVisualScoring: false);
                            return FinalizeHarvestItem(item, finalClass, directResolvedExplicitItems, fakeAssessment, ranking.Candidates, options, ref timedOutSteps, trustedDirectIds, aiProvidedIds, contextualBarePromotedIds);
                        }
                    }
                }

                // If detail or UP reply revealed a Steam creator / author hint (e.g. "steam名我有吉士先走了", "作者：Ziyv梓雨"),
                // re-rank existing candidates with creator fusion AND run a targeted creator query if still not HighConfidence!
                if (hasNewCreatorHint && finalClass != BilibiliVideoClassification.SuspectedCompilation)
                {
                    if (collected.Count > 0)
                    {
                        await ReRankAsync(requireVisualScoring: true);
                        if (BilibiliHarvestMatcher.IsVisualHighConfidence(ranking.Candidates, cleaned.CleanedQuery))
                            return FinalizeHarvestItem(item, finalClass, directResolvedExplicitItems, fakeAssessment, ranking.Candidates, options, ref timedOutSteps, trustedDirectIds, aiProvidedIds, contextualBarePromotedIds);
                    }

                    string hintQuery = !string.IsNullOrWhiteSpace(cleaned.CleanedQuery)
                        ? $"{cleaned.CleanedQuery} {creatorHints[0]}"
                        : creatorHints[0];
                    if (triedQueries.Add(hintQuery))
                    {
                        var hits = await SearchWithCacheAsync(
                            hintQuery, options.Sort, requiredTypeTag: null, options.RatingFilter, ct, RecordStepTimeout);
                        int added = 0;
                        foreach (var w in hits.Take(12))
                        {
                            if (collectedIds.Add(w.Id)) { collected.Add(w); added++; }
                        }
                        if (added > 0)
                        {
                            await ReRankAsync(requireVisualScoring: true, activeQueryTerm: hintQuery);
                            if (item.MatchedTier == BilibiliMatchTier.None)
                                item.MatchedTier = BilibiliMatchTier.Tier2CleanedTitle;
                            if (BilibiliHarvestMatcher.IsVisualHighConfidence(ranking.Candidates, cleaned.CleanedQuery))
                                return FinalizeHarvestItem(item, finalClass, directResolvedExplicitItems, fakeAssessment, ranking.Candidates, options, ref timedOutSteps, trustedDirectIds, aiProvidedIds, contextualBarePromotedIds);
                        }
                    }
                }

                // If detail or UP reply explicitly named a Workshop search term (e.g. "小红车搜 终焉之律者 可以搜到"),
                // run that targeted query so renamed/poetic Bilibili titles still recall their Workshop upload!
                if (newSearchHints.Length > 0 && finalClass != BilibiliVideoClassification.SuspectedCompilation)
                {
                    foreach (string sh in newSearchHints.Take(2))
                    {
                        if (!triedQueries.Add(sh)) continue;
                        var hits = await SearchWithCacheAsync(
                            sh, options.Sort, requiredTypeTag: null, options.RatingFilter, ct, RecordStepTimeout);
                        int added = 0;
                        foreach (var w in hits.Take(12))
                        {
                            if (collectedIds.Add(w.Id)) { collected.Add(w); added++; }
                        }
                        if (added > 0)
                        {
                            await ReRankAsync(requireVisualScoring: true, activeQueryTerm: sh);
                            if (item.MatchedTier == BilibiliMatchTier.None)
                                item.MatchedTier = BilibiliMatchTier.Tier2CleanedTitle;
                            if (BilibiliHarvestMatcher.IsVisualHighConfidence(ranking.Candidates, cleaned.CleanedQuery))
                                return FinalizeHarvestItem(item, finalClass, directResolvedExplicitItems, fakeAssessment, ranking.Candidates, options, ref timedOutSteps, trustedDirectIds, aiProvidedIds, contextualBarePromotedIds);
                        }
                    }
                }
            }

            // --- TIER 3: Bounded Cross-Language & Character/Work Alias Recall (max 2 queries) ---
            bool skipAliasForCloudLowRelevance = IsHighConfidenceFakeShare(enriched, fakeAssessment)
                && ShouldSkipVisualScoringForFakeShare(
                    enriched,
                    fakeAssessment,
                    cleaned.CleanedQuery,
                    baseTitleAnalysis.NormalizedText,
                    activeQueryTerm: null,
                    collected,
                    enriched.OwnerName,
                    creatorHints,
                    ResolveCreatorName);
            bool skipAliasForShortCleanHit = collected.Count > 0
                && BestVisual() >= BilibiliHarvestMatcher.NeedsReviewVisualThreshold
                && IsShortCleanTitle(cleaned.CleanedQuery);

            if (directResolvedExplicitItems.Count == 0
                && finalClass != BilibiliVideoClassification.SuspectedCompilation
                && !skipAliasForCloudLowRelevance
                && !skipAliasForShortCleanHit
                && (!TopAllowsHighConf() || BestVisual() < Tier3SkipVisualThreshold))
            {
                string[] aliasQueries = BilibiliHarvestMatcher.BuildAliasExpandedQueries(
                    enriched.Title,
                    cleaned.CleanedQuery,
                    enriched.Tags,
                    _rules,
                    triedQueries,
                    maxQueries: 2);

                var usedAliases = new List<string>(aliasQueries.Length);
                float beforeAliasBest = BestVisual();

                foreach (string aq in aliasQueries)
                {
                    if (!triedQueries.Add(aq)) continue;
                    usedAliases.Add(aq);

                    var hits = await SearchWithCacheAsync(
                        aq, options.Sort, requiredTypeTag: null, options.RatingFilter, ct, RecordStepTimeout);
                    int added = 0;
                    foreach (var w in hits.Take(12))
                    {
                        if (collectedIds.Add(w.Id))
                        {
                            collected.Add(w);
                            added++;
                        }
                    }

                    if (added > 0)
                    {
                        await ReRankAsync(requireVisualScoring: true, activeQueryTerm: aq);
                        if (BestVisual() > beforeAliasBest + 0.03f)
                            item.MatchedTier = BilibiliMatchTier.Tier3AliasRecall;
                        if (BilibiliHarvestMatcher.IsVisualHighConfidence(ranking.Candidates, cleaned.CleanedQuery))
                            break;
                    }
                }

                item.AliasQueriesUsed = usedAliases.ToArray();
            }

            // --- TIER 4: Selective Cover OCR Fallback (only when 0 candidates found and !HasCloudBait) ---
            if (options.EnableCoverOcrFallback
                && _coverOcrAsync is not null
                && directResolvedExplicitItems.Count == 0
                && finalClass != BilibiliVideoClassification.SuspectedCompilation
                && !fakeAssessment.HasCloudBait
                && collected.Count == 0
                && BestVisual() < Tier4OcrTriggerMaxVisual)
            {
                decodedCover ??= await DownloadAndDecodeBiliCoverAsync(item, ct, RecordStepTimeout);
                if (decodedCover is not null)
                {
                    string? ocrText = null;
                    bool ocrAcquired = false;
                    try
                    {
                        if (Volatile.Read(ref _disposed) == 0)
                        {
                            await _ocrGate.WaitAsync(ct);
                            ocrAcquired = true;
                            using var ocrCts = CreateStepTimeoutCts(ct);
                            ocrText = await _coverOcrAsync(decodedCover, ocrCts.Token);
                        }
                    }
                    catch (ObjectDisposedException)
                    {
                        ct.ThrowIfCancellationRequested();
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
                    {
                        RecordStepTimeout();
                        System.Diagnostics.Debug.WriteLine($"Cover OCR timed out for {item.Key}");
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"Cover OCR skipped for {item.Key}: {ex.GetType().Name}");
                    }
                    finally
                    {
                        if (ocrAcquired)
                        {
                            try { _ocrGate.Release(); }
                            catch (ObjectDisposedException) { }
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(ocrText))
                    {
                        item.CoverOcrText = ocrText.Trim();
                        float beforeOcrBest = BestVisual();
                        bool addedAny = false;

                        var ocrIds = BilibiliHarvestMatcher.ExtractDirectWorkshopIdsFromTexts(ocrText);
                        if (ocrIds.AllIds.Length > 0)
                        {
                            var found = await QueryIdsWithCacheAsync(ocrIds.AllIds, expandCollections: true, ct, RecordStepTimeout);
                            var ocrExplicitResolved = new List<ulong>();
                            foreach (var w in found)
                            {
                                if (collectedIds.Add(w.Id)) { collected.Add(w); addedAny = true; }
                                if (IsExplicitMatchOrCollectionChild(w.Id, ocrIds.ExplicitIds))
                                {
                                    explicitResolvedIds.Add(w.Id);
                                    trustedDirectIds.Add(w.Id);
                                    ocrExplicitResolved.Add(w.Id);
                                    if (!directResolvedExplicitItems.Any(x => x.Id == w.Id))
                                        directResolvedExplicitItems.Add(w);
                                }
                            }
                            if (ocrExplicitResolved.Count > 0)
                            {
                                var mergedExplicit = item.DirectIds.ExplicitIds.Concat(ocrExplicitResolved).Distinct().ToArray();
                                item.DirectIds = new DirectWorkshopIdExtraction(mergedExplicit, item.DirectIds.ContextualBareIds, HasExplicitId: true);
                            }
                        }

                        if (directResolvedExplicitItems.Count == 0)
                        {
                            var ocrCleaned = BilibiliTitleCleaner.Clean(ocrText);
                            if (ocrCleaned.CleanedQuery.Length >= 2 && triedQueries.Add(ocrCleaned.CleanedQuery))
                            {
                                var hits = await SearchWithCacheAsync(
                                    ocrCleaned.CleanedQuery, options.Sort, requiredTypeTag: null, options.RatingFilter, ct, RecordStepTimeout);
                                foreach (var w in hits.Take(12))
                                {
                                    if (collectedIds.Add(w.Id)) { collected.Add(w); addedAny = true; }
                                }
                            }
                        }

                        if (addedAny)
                        {
                            await ReRankAsync(requireVisualScoring: directResolvedExplicitItems.Count == 0);
                            if (directResolvedExplicitItems.Count > 0 || BestVisual() > beforeOcrBest + 0.03f)
                                item.MatchedTier = BilibiliMatchTier.Tier4CoverOcr;
                        }
                    }
                }
            }

            return FinalizeHarvestItem(item, finalClass, directResolvedExplicitItems, fakeAssessment, ranking.Candidates, options, ref timedOutSteps, trustedDirectIds, aiProvidedIds, contextualBarePromotedIds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException)
        {
            item.ErrorMessage = UiText.Get("网络请求超时");
            item.Bucket = BilibiliHarvestBucket.Unmatched;
            item.StatusNote = UiText.Get("部分网络请求超时，已跳过继续扫描");
            item.ShouldSubscribe = false;
            item.ShouldCleanup = false;
            return item;
        }
        catch (Exception ex)
        {
            item.ErrorMessage = ex.Message;
            item.Bucket = BilibiliHarvestBucket.Unmatched;
            item.StatusNote = UiText.Format($"分析时出错：{ex.Message}");
            item.ShouldSubscribe = false;
            item.ShouldCleanup = false;
            return item;
        }
    }

    private static BilibiliVideoItem MergeVideoDetail(BilibiliVideoItem source, BilibiliVideoDetail detail) =>
        source with
        {
            Aid = detail.Aid > 0 ? detail.Aid : source.Aid,
            Title = !string.IsNullOrWhiteSpace(detail.Title) ? detail.Title : source.Title,
            CoverUrl = !string.IsNullOrWhiteSpace(detail.CoverUrl) ? detail.CoverUrl : source.CoverUrl,
            Description = !string.IsNullOrWhiteSpace(detail.Description) ? detail.Description : source.Description,
            CategoryName = !string.IsNullOrWhiteSpace(detail.CategoryName) ? detail.CategoryName : source.CategoryName,
            OwnerName = !string.IsNullOrWhiteSpace(detail.OwnerName) ? detail.OwnerName : source.OwnerName,
            OwnerMid = detail.OwnerMid > 0 ? detail.OwnerMid : source.OwnerMid,
            DurationSeconds = detail.DurationSeconds > 0 ? detail.DurationSeconds : source.DurationSeconds,
            Tags = detail.Tags.Length > 0 ? detail.Tags : source.Tags
        };

    private BilibiliHarvestItem FinalizeHarvestItem(
        BilibiliHarvestItem item,
        BilibiliVideoClassification finalClass,
        IReadOnlyList<WorkshopRemoteItem> directResolvedExplicitItems,
        BilibiliFakeShareAssessment fakeAssessment,
        IReadOnlyList<RankedCandidateResult> rankedCandidates,
        BilibiliHarvestOptions options,
        ref int timedOutSteps,
        IReadOnlySet<ulong>? trustedDirectIds = null,
        IReadOnlySet<ulong>? aiProvidedIds = null,
        IReadOnlySet<ulong>? contextualBarePromotedIds = null)
    {
        int requestedCap = options.MaxCandidatesPerVideo <= 0
            ? MaxRetainedCandidatesPerVideo
            : Math.Clamp(options.MaxCandidatesPerVideo, 3, MaxRetainedCandidatesPerVideo);
        int candidateCap = Math.Max(requestedCap, directResolvedExplicitItems.Count);
        item.Candidates = rankedCandidates.Take(candidateCap).ToArray();

        item.Bucket = BilibiliHarvestMatcher.ClassifyHarvestBucket(
            finalClass,
            directResolvedExplicitItems,
            fakeAssessment,
            rankedCandidates,
            IsOwned,
            item.CleanedTitle.CleanedQuery);

        item.CandidateMatchOrigins = BuildMatchOriginMap(
            item.Candidates,
            trustedDirectIds: trustedDirectIds,
            aiProvidedIds: aiProvidedIds,
            contextualBarePromotedIds: contextualBarePromotedIds,
            isCompilation: item.Bucket == BilibiliHarvestBucket.SuspectedCompilation);

        ApplyDefaultSelections(item, directResolvedExplicitItems);
        if (Volatile.Read(ref timedOutSteps) > 0 && item.Bucket is BilibiliHarvestBucket.Unmatched or BilibiliHarvestBucket.NeedsReview)
        {
            string existingNote = item.StatusNote;
            item.StatusNote = string.IsNullOrWhiteSpace(existingNote)
                ? UiText.Get("部分网络请求超时，已跳过继续扫描")
                : UiText.Format($"{existingNote}（部分网络请求超时）");
        }
        return item;
    }

    private static Dictionary<ulong, CandidateMatchOrigin> BuildMatchOriginMap(
        IReadOnlyList<RankedCandidateResult> candidates,
        IReadOnlySet<ulong>? trustedDirectIds,
        IReadOnlySet<ulong>? aiProvidedIds,
        IReadOnlySet<ulong>? contextualBarePromotedIds,
        bool isCompilation)
    {
        var map = new Dictionary<ulong, CandidateMatchOrigin>(candidates.Count);
        for (int i = 0; i < candidates.Count; i++)
        {
            ulong id = candidates[i].Item.Id;
            CandidateMatchOrigin origin;
            if (trustedDirectIds is not null && trustedDirectIds.Contains(id))
                origin = CandidateMatchOrigin.TrustedDirectId;
            else if (aiProvidedIds is not null && aiProvidedIds.Contains(id))
                origin = CandidateMatchOrigin.AiProvidedId;
            else if (contextualBarePromotedIds is not null && contextualBarePromotedIds.Contains(id))
                origin = CandidateMatchOrigin.ContextualBareId;
            else if (isCompilation)
                origin = CandidateMatchOrigin.CompilationItem;
            else
                origin = CandidateMatchOrigin.SearchMatch;

            map[id] = origin;
        }
        return map;
    }

    private void ApplyDefaultSelections(
        BilibiliHarvestItem item,
        IReadOnlyList<WorkshopRemoteItem> directResolvedExplicitItems)
    {
        item.SelectedWorkshopIds.Clear();
        item.ShouldSubscribe = false;
        item.ShouldCleanup = false;
        item.SelectionIntent = CandidateSelectionIntent.Auto;
        item.ManualWorkshopId = null;
        item.IsManualPickFilteredOut = false;
        item.CleanupIntent = CleanupIntent.None;
        item.CleanupUserTouched = false;

        switch (item.Bucket)
        {
            case BilibiliHarvestBucket.HighConfidence:
            {
                if (directResolvedExplicitItems.Count > 0)
                {
                    var ownedIds = new List<ulong>();
                    foreach (var w in directResolvedExplicitItems)
                    {
                        if (IsOwned(w)) { ownedIds.Add(w.Id); continue; }
                        if (_activeFilter.Allows(w))
                            item.SelectedWorkshopIds.Add(w.Id);
                    }
                    item.AlreadyOwnedWorkshopIds = ownedIds.ToArray();
                    item.ShouldSubscribe = item.SelectedWorkshopIds.Count > 0;
                    bool allDirectAccountedFor = item.SelectedWorkshopIds.Count + ownedIds.Count == directResolvedExplicitItems.Count;
                    item.ShouldCleanup = _activePreferences.AutoCleanupOnSelect
                        && item.CanCleanOnBilibili
                        && !item.CleanedInSession
                        && item.SelectedWorkshopIds.Count > 0
                        && allDirectAccountedFor;
                    item.CleanupIntent = item.ShouldCleanup
                        ? CleanupIntent.AfterSuccessfulSubscription
                        : CleanupIntent.None;
                    int directCount = directResolvedExplicitItems.Count;
                    int selectedCount = item.SelectedWorkshopIds.Count;
                    int ownedCount = ownedIds.Count;
                    item.StatusNote = directCount > 1
                        ? UiText.Format($"直出 {directCount} 个工坊 ID（待订阅 {selectedCount}，已入库 {ownedCount}）")
                        : UiText.Get("工坊 ID 精确命中（100% 可信）");
                }
                else if (item.Candidates.Count > 0)
                {
                    var top = item.Candidates[0];
                    if (!IsOwned(top.Item) && _activeFilter.Allows(top.Item))
                    {
                        item.SelectedWorkshopIds.Add(top.Item.Id);
                        item.ShouldSubscribe = true;
                        item.ShouldCleanup = _activePreferences.AutoCleanupOnSelect
                            && item.CanCleanOnBilibili
                            && !item.CleanedInSession;
                        item.CleanupIntent = item.ShouldCleanup
                            ? CleanupIntent.AfterSuccessfulSubscription
                            : CleanupIntent.None;
                    }
                    int pct = Math.Clamp((int)MathF.Round((top.VisualScore ?? 0f) * 100f), 0, 100);
                    item.StatusNote = top.IsCreatorMatched
                        ? UiText.Get("作者信息与标题核验命中")
                        : item.MatchedTier == BilibiliMatchTier.Tier3AliasRecall
                            ? UiText.Format($"跨语言别名召回 + 封面视觉 {pct}% 命中")
                            : UiText.Format($"封面视觉 {pct}% 高可信命中");
                }
                break;
            }
            case BilibiliHarvestBucket.AlreadyOwned:
            {
                if (directResolvedExplicitItems.Count > 0)
                    item.AlreadyOwnedWorkshopIds = directResolvedExplicitItems.Select(x => x.Id).ToArray();
                else if (item.Candidates.Count > 0)
                    item.AlreadyOwnedWorkshopIds = [item.Candidates[0].Item.Id];
                item.StatusNote = UiText.Get("壁纸已在本地库中，无需重复订阅（可按需勾选清理视频）");
                break;
            }
            case BilibiliHarvestBucket.SuspectedFakeCloudOnly:
            {
                string? fakeReason = item.FakeShare.Reason;
                item.StatusNote = fakeReason is not null
                    ? UiText.Format($"仅检测到网盘链接（{fakeReason}），未自动订阅")
                    : UiText.Get("未提供工坊 ID，仅检测到网盘链接，未自动订阅");
                break;
            }
            case BilibiliHarvestBucket.NeedsReview:
            {
                int pct = item.Candidates.Count > 0
                    ? Math.Clamp((int)MathF.Round((item.Candidates[0].VisualScore ?? 0f) * 100f), 0, 100)
                    : 0;
                item.StatusNote = item.Candidates.Count > 1
                    ? UiText.Format($"封面相似度 {pct}%（待人工确认，共 {item.Candidates.Count} 个候选）")
                    : UiText.Format($"封面相似度 {pct}%（待人工确认）");
                break;
            }
            case BilibiliHarvestBucket.SuspectedCompilation:
            {
                int parsedCount = item.ParsedCompilationItems.Length;
                item.StatusNote = parsedCount >= 3
                    ? UiText.Format($"检测到 {parsedCount} 个合集条目（未列出工坊 ID），已默认取消自动清理以防误删")
                    : UiText.Get("疑似多壁纸合集/盘点且未列出多条工坊 ID，已默认取消自动清理以防误删");
                break;
            }
            case BilibiliHarvestBucket.Unmatched:
            {
                string? nonSteamNote = BilibiliHarvestMatcher.DetectExplicitNonSteamPlatformNote(item.Video);
                item.StatusNote = nonSteamNote ?? (item.Candidates.Count > 0
                    ? UiText.Get("候选封面相似度偏低，建议手动改词重搜或导出给 AI 助手")
                    : UiText.Get("创意工坊未找到匹配条目，可手动改词重搜或导出给 AI 助手"));
                break;
            }
            case BilibiliHarvestBucket.IgnoredNonWallpaper:
            {
                item.StatusNote = UiText.Get("普通非壁纸视频，已自动忽略且永不清理");
                break;
            }
        }

        item.ActiveWorkshopId = item.SelectedWorkshopIds.Count > 0
            ? item.SelectedWorkshopIds[0]
            : item.Candidates.FirstOrDefault()?.Item.Id;
    }

    private bool IsOwned(WorkshopRemoteItem item) =>
        _workshopGateway.IsLocallyInstalled(item.Id)
        || item.IsInstalledOnSteam
        || item.IsSubscribedOnSteam
        || _subscribedThisSession.ContainsKey(item.Id);

    private CancellationTokenSource CreateStepTimeoutCts(CancellationToken callerCt)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(callerCt);
        if (NetworkStepTimeout > TimeSpan.Zero)
            linked.CancelAfter(NetworkStepTimeout);
        return linked;
    }

    private CancellationTokenSource CreatePreviewTimeoutCts(CancellationToken callerCt)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(callerCt);
        TimeSpan timeout = PreviewDownloadTimeout;
        if (NetworkStepTimeout > TimeSpan.Zero && (timeout <= TimeSpan.Zero || NetworkStepTimeout < timeout))
            timeout = NetworkStepTimeout;
        if (timeout > TimeSpan.Zero)
            linked.CancelAfter(timeout);
        return linked;
    }

    private CancellationTokenSource CreateReplyTimeoutCts(CancellationToken callerCt)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(callerCt);
        TimeSpan timeout = ReplyStepTimeout;
        if (NetworkStepTimeout > TimeSpan.Zero && (timeout <= TimeSpan.Zero || NetworkStepTimeout < timeout))
            timeout = NetworkStepTimeout;
        if (timeout > TimeSpan.Zero)
            linked.CancelAfter(timeout);
        return linked;
    }

    /// <summary>
    /// Allocates native vote-hydration budget round-robin across candidate ranks
    /// (rank 1 of all shortlisted videos, then rank 2, then rank 3... up to <paramref name="budget"/> IDs)
    /// so early videos never starve later videos.
    /// </summary>
    internal static ulong[] CollectRoundRobinVoteHydrationIds(
        IReadOnlyList<BilibiliHarvestItem> shortlisted,
        int budget = MaxVoteHydrationIds)
    {
        if (shortlisted.Count == 0 || budget <= 0)
            return [];

        int maxDepth = 0;
        for (int i = 0; i < shortlisted.Count; i++)
        {
            int c = shortlisted[i].Candidates.Count;
            if (c > maxDepth) maxDepth = c;
        }
        maxDepth = Math.Min(maxDepth, MaxRetainedCandidatesPerVideo);

        var idsToHydrate = new List<ulong>(Math.Min(budget, shortlisted.Count * 2));
        var seenIds = new HashSet<ulong>();

        for (int rank = 0; rank < maxDepth && idsToHydrate.Count < budget; rank++)
        {
            for (int i = 0; i < shortlisted.Count; i++)
            {
                var cands = shortlisted[i].Candidates;
                if (rank >= cands.Count) continue;
                var cand = cands[rank].Item;
                if (cand.Id != 0 && cand.HasVoteCounts != true && seenIds.Add(cand.Id))
                {
                    idsToHydrate.Add(cand.Id);
                    if (idsToHydrate.Count >= budget) break;
                }
            }
        }

        return idsToHydrate.ToArray();
    }

    /// <summary>
    /// On-demand viewport vote hydration (Astra 3.5 + Opus #437 #6): fetches native Steam vote counts
    /// for a bounded batch of visible Workshop IDs and updates matching candidates in-place without
    /// altering sort order or manual selections. Returns SteamUnavailable=true to halt further retries.
    /// </summary>
    public async Task<(int HydratedCount, bool SteamUnavailable)> HydrateSpecificVoteCountsAsync(
        IReadOnlyCollection<ulong> workshopIds,
        Action<BilibiliHarvestItem>? onItemUpdated,
        CancellationToken ct)
    {
        if (!EnableNativeVoteHydration || ct.IsCancellationRequested || workshopIds.Count == 0)
            return (0, false);
        if (!WorkshopSubscriptions.CanAttemptNativeVoteHydration)
            return (0, true);

        ulong[] batch = workshopIds.Where(id => id != 0).Distinct().Take(BilibiliVoteHydrationBudget.DefaultBatchLimit).ToArray();
        if (batch.Length == 0)
            return (0, false);

        IReadOnlyDictionary<ulong, WorkshopSubscriptions.WorkshopVoteHydration> hydrated;
        try
        {
            hydrated = await WorkshopSubscriptions.TryHydrateVoteCountsNativeAsync(
                executable: null,
                batch,
                ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Viewport vote hydration stopped cleanly: {ex.GetType().Name}");
            return (0, true);
        }

        if (hydrated.Count == 0)
            return (0, !WorkshopSubscriptions.CanAttemptNativeVoteHydration);

        BilibiliHarvestItem[] snapshot;
        lock (_itemsSync) snapshot = _items.ToArray();

        int patchedCount = 0;
        foreach (var item in snapshot)
        {
            if (item.Candidates.Count == 0) continue;
            bool changed = false;
            var updatedCandidates = new RankedCandidateResult[item.Candidates.Count];
            for (int i = 0; i < item.Candidates.Count; i++)
            {
                var rc = item.Candidates[i];
                if (rc.Item.HasVoteCounts != true && hydrated.TryGetValue(rc.Item.Id, out var votes))
                {
                    var patched = rc.Item with
                    {
                        VotesUp = votes.VotesUp,
                        VotesDown = votes.VotesDown,
                        Score = votes.Score,
                        HasVoteCounts = true
                    };
                    updatedCandidates[i] = rc with { Item = patched };
                    _idCache[patched.Id] = patched;
                    changed = true;
                    patchedCount++;
                }
                else
                {
                    updatedCandidates[i] = rc;
                }
            }

            if (changed)
            {
                item.Candidates = updatedCandidates;
                lock (_callbackSync)
                    onItemUpdated?.Invoke(item);
            }
        }

        return (patchedCount, false);
    }

    /// <summary>
    /// Supplements legacy 3-candidate snapshots up to <see cref="MaxRetainedCandidatesPerVideo"/> (10)
    /// using ONLY Steam Workshop queries built from existing titles/aliases — ZERO Bilibili API calls!
    /// Strictly preserves every existing ManualPick, ManualNone, ManualSoftOverrides, CleanupIntent,
    /// CleanupUserTouched, and ActiveWorkshopId (Astra Section 4.11).
    /// </summary>
    public async Task<(int UpdatedItems, int AddedCandidates)> SupplementCandidatesAsync(
        BilibiliHarvestOptions options,
        IProgress<string>? progress,
        Action<BilibiliHarvestItem>? onItemUpdated,
        CancellationToken ct)
    {
        BilibiliHarvestItem[] targets;
        lock (_itemsSync)
        {
            targets = _items
                .Where(i => i.Bucket is not (BilibiliHarvestBucket.IgnoredNonWallpaper or BilibiliHarvestBucket.SuspectedCompilation)
                    && i.Candidates.Count < MaxRetainedCandidatesPerVideo
                    && (!string.IsNullOrWhiteSpace(i.CleanedTitle.CleanedQuery) || i.AliasQueriesUsed.Length > 0 || !string.IsNullOrWhiteSpace(i.Video.Title)))
                .ToArray();
        }

        int updatedItems = 0;
        int addedCandidates = 0;

        for (int idx = 0; idx < targets.Length; idx++)
        {
            ct.ThrowIfCancellationRequested();
            var item = targets[idx];
            progress?.Report(UiText.Format($"正在补充候选 ({idx + 1}/{targets.Length})：{item.Video.Title}"));

            var savedSelection = CaptureSingleItemSnapshot(item);
            var existingById = new Dictionary<ulong, RankedCandidateResult>(item.Candidates.Count);
            var collected = new List<WorkshopRemoteItem>(item.Candidates.Count + 10);
            var seenIds = new HashSet<ulong>();

            for (int c = 0; c < item.Candidates.Count; c++)
            {
                var rc = item.Candidates[c];
                if (existingById.TryAdd(rc.Item.Id, rc))
                {
                    seenIds.Add(rc.Item.Id);
                    collected.Add(rc.Item);
                }
            }

            var queries = new List<string>(4);
            if (!string.IsNullOrWhiteSpace(item.CleanedTitle.CleanedQuery))
                queries.Add(item.CleanedTitle.CleanedQuery.Trim());
            foreach (string aq in item.AliasQueriesUsed)
            {
                if (!string.IsNullOrWhiteSpace(aq) && !queries.Contains(aq.Trim(), StringComparer.OrdinalIgnoreCase))
                    queries.Add(aq.Trim());
            }
            if (queries.Count == 0 && !string.IsNullOrWhiteSpace(item.Video.Title))
                queries.Add(ScreenshotTitleCleaner.Analyze(item.Video.Title).CleanedQuery);

            foreach (string query in queries.Take(2))
            {
                if (string.IsNullOrWhiteSpace(query)) continue;
                var hits = await SearchWithCacheAsync(query, options.Sort, requiredTypeTag: null, options.RatingFilter, ct);
                foreach (var hit in hits)
                {
                    if (seenIds.Add(hit.Id))
                        collected.Add(hit);
                }
                if (collected.Count >= MaxRetainedCandidatesPerVideo + 6)
                    break;
            }

            int beforeCount = item.Candidates.Count;
            if (collected.Count <= beforeCount)
                continue;

            // Reuse cached Bilibili cover only (ZERO Bilibili API requests during supplement!)
            var sourceFeature = await LoadBiliCoverFeatureAsync(item, allowNetworkFetch: false, ct);

            var analysis = ScreenshotTitleCleaner.Analyze(queries.FirstOrDefault() ?? item.Video.Title ?? "");
            var newOnly = collected.Where(w => !existingById.ContainsKey(w.Id)).Take(MaxRetainedCandidatesPerVideo).ToArray();
            var candFeatures = sourceFeature is not null && newOnly.Length > 0
                ? await LoadCandidateFeaturesParallelAsync(sourceFeature, newOnly, ct)
                : new Dictionary<ulong, CoverFeatureProfile>();

            var exactIds = new HashSet<ulong>(item.DirectIds.ExplicitIds);
            var evidence = ComputeCoverEvidence(sourceFeature, candFeatures);
            var ranking = ScreenshotVisualScorer.RankCandidatesWithEvidence(analysis, collected, evidence, exactIds);

            var merged = new List<RankedCandidateResult>(MaxRetainedCandidatesPerVideo);
            var mergedIds = new HashSet<ulong>();

            // Keep existing candidates (with their previously computed visual scores & exact metadata) first!
            foreach (var old in item.Candidates)
            {
                if (mergedIds.Add(old.Item.Id))
                    merged.Add(old);
            }

            foreach (var ranked in ranking.Candidates)
            {
                if (merged.Count >= MaxRetainedCandidatesPerVideo)
                    break;
                if (mergedIds.Add(ranked.Item.Id))
                {
                    merged.Add(ranked);
                    if (!item.CandidateMatchOrigins.ContainsKey(ranked.Item.Id))
                        item.CandidateMatchOrigins[ranked.Item.Id] = CandidateMatchOrigin.SearchMatch;
                }
            }

            if (merged.Count > beforeCount)
            {
                item.Candidates = merged.ToArray();
                // Restore every user intent/override/active preview verbatim — never clobber manual picks!
                ApplyItemSnapshot(item, savedSelection);
                addedCandidates += merged.Count - beforeCount;
                updatedItems++;
                lock (_callbackSync)
                    onItemUpdated?.Invoke(item);
            }
        }

        return (updatedItems, addedCandidates);
    }

    /// <summary>
    /// Recomputes cover similarity scores and candidate rankings for existing snapshot items using
    /// <see cref="BilibiliCoverMatcher"/> V2 without re-fetching Bilibili watch-later/favorites/detail/replies.
    /// Reuses cached feature profiles and image bytes first, fetching only missing cover images under
    /// the shared <see cref="_previewGate"/> and at most 2 concurrent video workers. Strictly preserves
    /// ManualPick, ManualNone, ManualSoftOverrides, and CleanupIntent, and bumps
    /// <see cref="VisualScorerVersion"/> to V2 upon completion.
    /// </summary>
    public async Task<(int RescoredItems, int UpdatedRankings)> RescoreCoversAsync(
        IProgress<string>? progress,
        Action<BilibiliHarvestItem>? onItemUpdated,
        CancellationToken ct)
    {
        BilibiliHarvestItem[] targets;
        lock (_itemsSync)
        {
            targets = _items
                .Where(i => i.Bucket is not (BilibiliHarvestBucket.IgnoredNonWallpaper or BilibiliHarvestBucket.SuspectedCompilation)
                    && i.Candidates.Count > 0)
                .ToArray();
        }

        int total = targets.Length;
        if (total == 0)
        {
            VisualScorerVersion = BilibiliCoverMatcher.MatcherVersion;
            return (0, 0);
        }

        int processed = 0;
        int rescoredItems = 0;
        int updatedRankings = 0;

        string? ResolveCreatorName(ulong ownerSteamId) =>
            ownerSteamId == 0
                ? null
                : (_workshopGateway.GetCachedAuthorName(ownerSteamId)
                   ?? (SteamWorkshopCatalog.TryGetCachedAuthorName(ownerSteamId, out var cached) ? cached : null));

        await Parallel.ForEachAsync(targets, new ParallelOptions
        {
            MaxDegreeOfParallelism = 2,
            CancellationToken = ct
        }, async (item, token) =>
        {
            token.ThrowIfCancellationRequested();
            int seq = Interlocked.Increment(ref processed);
            progress?.Report(UiText.Format($"正在重算封面 ({seq}/{total})：{item.Video.Title}"));

            var sourceFeature = await LoadBiliCoverFeatureAsync(item, allowNetworkFetch: true, token);
            if (sourceFeature is null)
                return;

            var rawItems = item.Candidates.Select(c => c.Item).ToArray();
            var candFeatures = await LoadCandidateFeaturesParallelAsync(
                sourceFeature,
                rawItems,
                token,
                maxParallelism: 2);
            if (candFeatures.Count == 0)
                return;

            var evidence = ComputeCoverEvidence(sourceFeature, candFeatures);
            if (evidence.Count == 0)
                return;

            var savedSelection = CaptureSingleItemSnapshot(item);
            var oldBucket = item.Bucket;
            ulong[] oldOrder = item.Candidates.Select(c => c.Item.Id).ToArray();

            var exactIds = new HashSet<ulong>(item.DirectIds.ExplicitIds);
            foreach (var old in item.Candidates)
            {
                if (old.IsExactIdMatch)
                    exactIds.Add(old.Item.Id);
            }

            string queryText = !string.IsNullOrWhiteSpace(item.CleanedTitle.CleanedQuery)
                ? item.CleanedTitle.CleanedQuery
                : (item.Video.Title ?? "");
            var analysis = ScreenshotTitleCleaner.Analyze(queryText);
            var creatorHints = BilibiliHarvestMatcher.ExtractCreatorHints(item.Video.Description, item.Video.PinnedComment);

            var ranking = ScreenshotVisualScorer.RankCandidatesWithEvidence(
                analysis,
                rawItems,
                evidence,
                exactIds,
                bilibiliOwnerName: item.Video.OwnerName,
                creatorHints: creatorHints,
                getCreatorName: ResolveCreatorName);

            item.Candidates = ranking.Candidates.ToArray();

            bool hasUserSelection = savedSelection.SelectionIntent is CandidateSelectionIntent.ManualPick or CandidateSelectionIntent.ManualNone
                || savedSelection.ManualSoftOverrides is { Count: > 0 };
            bool hasUserCleanup = savedSelection.CleanupUserTouched
                || savedSelection.CleanupIntent == CleanupIntent.ExplicitRemoval;

            if (hasUserSelection)
            {
                // Preserve ManualPick, ManualNone, ManualSoftOverrides, ActiveWorkshopId, and CleanupIntent verbatim.
                ApplyItemSnapshot(item, savedSelection);
            }
            else
            {
                var directResolved = item.Candidates
                    .Where(c => exactIds.Contains(c.Item.Id) && !c.HasTitleConflict)
                    .Select(c => c.Item)
                    .ToArray();
                item.Bucket = BilibiliHarvestMatcher.ClassifyHarvestBucket(
                    item.SourceClassification,
                    directResolved,
                    item.FakeShare,
                    ranking.Candidates,
                    IsOwned,
                    item.CleanedTitle.CleanedQuery);
                ApplyDefaultSelections(item, directResolved);
                if (hasUserCleanup)
                {
                    item.ShouldCleanup = savedSelection.ShouldCleanup;
                    item.CleanupIntent = savedSelection.CleanupIntent;
                    item.CleanupUserTouched = savedSelection.CleanupUserTouched;
                }
            }

            Interlocked.Increment(ref rescoredItems);
            bool rankingChanged = oldBucket != item.Bucket
                || !oldOrder.SequenceEqual(item.Candidates.Select(c => c.Item.Id));
            if (rankingChanged)
                Interlocked.Increment(ref updatedRankings);

            lock (_callbackSync)
                onItemUpdated?.Invoke(item);
        });

        VisualScorerVersion = BilibiliCoverMatcher.MatcherVersion;
        return (rescoredItems, updatedRankings);
    }

    /// <summary>
    /// Hydrates honest VotesUp/VotesDown/Score for shortlisted Valve SSR items (HighConfidence / NeedsReview / AlreadyOwned)
    /// in ONE single persistent SteamWorkshopClient details batch (<= 50 IDs, <= 3s, 0ms skip when Steam isn't running).
    /// </summary>
    private async Task HydrateShortlistedVoteCountsAsync(
        Action<BilibiliHarvestItem>? onItemUpdated,
        CancellationToken ct)
    {
        if (!EnableNativeVoteHydration || ct.IsCancellationRequested || !WorkshopSubscriptions.CanAttemptNativeVoteHydration)
            return;

        BilibiliHarvestItem[] shortlisted;
        lock (_itemsSync)
        {
            shortlisted = _items
                .Where(i => i.Bucket is BilibiliHarvestBucket.HighConfidence
                    or BilibiliHarvestBucket.NeedsReview
                    or BilibiliHarvestBucket.AlreadyOwned
                    && i.Candidates.Count > 0)
                .ToArray();
        }
        if (shortlisted.Length == 0)
            return;

        var idsToHydrate = CollectRoundRobinVoteHydrationIds(shortlisted, MaxVoteHydrationIds);
        if (idsToHydrate.Length == 0)
            return;

        var hydrated = await WorkshopSubscriptions.TryHydrateVoteCountsNativeAsync(
            executable: null,
            idsToHydrate,
            ct);
        if (hydrated.Count == 0)
            return;

        foreach (var item in shortlisted)
        {
            bool changed = false;
            var updatedCandidates = new RankedCandidateResult[item.Candidates.Count];
            for (int i = 0; i < item.Candidates.Count; i++)
            {
                var rc = item.Candidates[i];
                if (rc.Item.HasVoteCounts != true && hydrated.TryGetValue(rc.Item.Id, out var votes))
                {
                    var patchedItem = rc.Item with
                    {
                        VotesUp = votes.VotesUp,
                        VotesDown = votes.VotesDown,
                        Score = votes.Score,
                        HasVoteCounts = true
                    };
                    updatedCandidates[i] = rc with { Item = patchedItem };
                    _idCache[patchedItem.Id] = patchedItem;
                    changed = true;
                }
                else
                {
                    updatedCandidates[i] = rc;
                }
            }

            if (changed)
            {
                item.Candidates = updatedCandidates;
                lock (_callbackSync)
                    onItemUpdated?.Invoke(item);
            }
        }
    }

    private static bool IsWallpaperEngineItem(WorkshopRemoteItem item) =>
        item.ConsumerAppId == 0 || item.ConsumerAppId == WallpaperEngineAppId;

    private async Task<DecodedImageBuffer?> DownloadAndDecodeBiliCoverAsync(
        BilibiliHarvestItem item,
        CancellationToken ct,
        Action? onTimeout = null)
    {
        if (string.IsNullOrWhiteSpace(item.Video.CoverUrl)) return null;

        string cacheKey = $"bili:{item.Video.CoverUrl}";
        byte[]? bytes;
        if (!_imageByteCache.TryGet(cacheKey, out bytes))
        {
            try
            {
                using var stepCts = CreateStepTimeoutCts(ct);
                bytes = await _biliClient.DownloadCoverBytesAsync(item.Video.CoverUrl, stepCts.Token);
                if (bytes is { Length: > 0 })
                    _imageByteCache.Set(cacheKey, bytes);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
                onTimeout?.Invoke();
                System.Diagnostics.Debug.WriteLine($"Bilibili cover download timed out for {item.Key}");
                return null;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"Bilibili cover download skipped for {item.Key}: {ex.GetType().Name}");
                return null;
            }
        }
        if (bytes is not { Length: > 0 }) return null;
        try
        {
            using var decodeCts = CreateStepTimeoutCts(ct);
            return await _workshopGateway.DecodeImageBytesAsync(bytes, decodeCts.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (ex is OperationCanceledException or TimeoutException) onTimeout?.Invoke();
            System.Diagnostics.Debug.WriteLine($"Bilibili cover decode skipped for {item.Key}: {ex.GetType().Name}");
            return null;
        }
    }

    private async Task<CoverFeatureProfile?> ExtractFeatureProfileFromBytesAsync(
        byte[] bytes,
        CancellationToken ct,
        Action? onTimeout = null)
    {
        if (bytes is not { Length: > 0 and <= BilibiliCoverFeatures.MaxEncodedImageBytes })
            return null;

        CoverFeatureProfile? profile = BilibiliCoverMatcher.ExtractFromImageBytes(bytes);
        if (profile is not null)
            return profile;

        try
        {
            using var decodeCts = CreateStepTimeoutCts(ct);
            var decoded = await _workshopGateway.DecodeImageBytesAsync(bytes, decodeCts.Token);
            if (decoded is not null)
                profile = BilibiliCoverMatcher.Extract(decoded.BgraPixels, decoded.Width, decoded.Height);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            onTimeout?.Invoke();
            System.Diagnostics.Debug.WriteLine("Cover feature fallback decode timed out.");
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Cover feature fallback decode skipped: {ex.GetType().Name}");
            return null;
        }

        return profile;
    }

    private async Task<CoverFeatureProfile?> LoadBiliCoverFeatureAsync(
        BilibiliHarvestItem item,
        bool allowNetworkFetch,
        CancellationToken ct,
        Action? onTimeout = null)
    {
        if (string.IsNullOrWhiteSpace(item.Video.CoverUrl)) return null;

        string cacheKey = $"bili:{item.Video.CoverUrl}";
        if (_coverFeatureCache.TryGet(cacheKey, out var cachedFeature) && cachedFeature is not null)
            return cachedFeature;

        byte[]? bytes;
        if (!_imageByteCache.TryGet(cacheKey, out bytes) || bytes is not { Length: > 0 })
        {
            if (!allowNetworkFetch) return null;
            try
            {
                using var stepCts = CreateStepTimeoutCts(ct);
                bytes = await _biliClient.DownloadCoverBytesAsync(item.Video.CoverUrl, stepCts.Token);
                if (bytes is { Length: > 0 and <= BilibiliCoverFeatures.MaxEncodedImageBytes })
                    _imageByteCache.Set(cacheKey, bytes);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
                onTimeout?.Invoke();
                System.Diagnostics.Debug.WriteLine($"Bilibili cover download timed out for {item.Key}");
                return null;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"Bilibili cover download skipped for {item.Key}: {ex.GetType().Name}");
                return null;
            }
        }
        if (bytes is not { Length: > 0 }) return null;

        var profile = await ExtractFeatureProfileFromBytesAsync(bytes, ct, onTimeout);
        if (profile is not null)
            _coverFeatureCache.Set(cacheKey, profile);
        return profile;
    }

    private static Dictionary<ulong, CoverMatchEvidence> ComputeCoverEvidence(
        CoverFeatureProfile? sourceFeature,
        IReadOnlyDictionary<ulong, CoverFeatureProfile> candidateFeatures)
    {
        if (sourceFeature is null || candidateFeatures.Count == 0)
            return [];

        var evidence = new Dictionary<ulong, CoverMatchEvidence>(candidateFeatures.Count);
        foreach (var (id, candFeature) in candidateFeatures)
            evidence[id] = BilibiliCoverMatcher.Compare(sourceFeature, candFeature);
        return evidence;
    }

    private bool IsExplicitMatchOrCollectionChild(ulong candidateId, IReadOnlyList<ulong> explicitIds)
    {
        for (int i = 0; i < explicitIds.Count; i++)
        {
            ulong eid = explicitIds[i];
            if (eid == candidateId) return true;
            if (_collectionChildrenCache.TryGetValue(eid, out var kids) && kids.Contains(candidateId))
                return true;
        }
        return false;
    }

    private async Task<IReadOnlyList<WorkshopRemoteItem>> QueryIdsWithCacheAsync(
        IReadOnlyList<ulong> ids,
        bool expandCollections,
        CancellationToken ct,
        Action? onTimeout = null)
    {
        var uncached = ids
            .Where(id => id > 0 && !_idCache.ContainsKey(id) && (!expandCollections || !_collectionChildrenCache.ContainsKey(id)))
            .Distinct()
            .ToArray();
        if (uncached.Length > 0)
        {
            try
            {
                using var stepCts = CreateStepTimeoutCts(ct);
                var lookup = await _workshopGateway.QueryByIdsAsync(uncached, expandCollections, progress: null, stepCts.Token);
                var uncachedSet = new HashSet<ulong>(uncached);
                var validReturned = new List<WorkshopRemoteItem>(lookup.Items.Count);
                foreach (var item in lookup.Items)
                {
                    if (IsWallpaperEngineItem(item))
                    {
                        _idCache[item.Id] = item;
                        validReturned.Add(item);
                    }
                    else
                    {
                        _nonWallpaperAppIds[item.Id] = true;
                        _idCache[item.Id] = null;
                    }
                }
                foreach (ulong missing in lookup.UnavailableIds)
                    _idCache.TryAdd(missing, null);

                if (expandCollections)
                {
                    var unresolved = uncached
                        .Where(id => !_idCache.ContainsKey(id) && !_collectionChildrenCache.ContainsKey(id))
                        .ToArray();

                    if (unresolved.Length == 1
                        && (lookup.ExpandedCollections > 0 || validReturned.Any(it => !uncachedSet.Contains(it.Id))))
                    {
                        ulong colId = unresolved[0];
                        ulong[] childIds = validReturned
                            .Where(it => it.Id != colId && (!uncachedSet.Contains(it.Id) || !string.IsNullOrEmpty(it.SourceHint)))
                            .Select(it => it.Id)
                            .Distinct()
                            .ToArray();
                        _collectionChildrenCache[colId] = childIds;
                    }
                    else if (unresolved.Length > 1
                        && (lookup.ExpandedCollections > 0 || validReturned.Any(it => !uncachedSet.Contains(it.Id))))
                    {
                        foreach (ulong colId in unresolved)
                        {
                            using var colCts = CreateStepTimeoutCts(ct);
                            var colLookup = await _workshopGateway.QueryByIdsAsync([colId], expandCollections: true, progress: null, colCts.Token);
                            var childIds = new List<ulong>();
                            foreach (var child in colLookup.Items)
                            {
                                if (IsWallpaperEngineItem(child))
                                {
                                    _idCache[child.Id] = child;
                                    if (child.Id != colId) childIds.Add(child.Id);
                                }
                                else
                                {
                                    _nonWallpaperAppIds[child.Id] = true;
                                    _idCache[child.Id] = null;
                                }
                            }
                            if (childIds.Count > 0)
                                _collectionChildrenCache[colId] = childIds.Distinct().ToArray();
                            else
                                _idCache.TryAdd(colId, null);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
                onTimeout?.Invoke();
                System.Diagnostics.Debug.WriteLine($"Workshop ID query timed out ({uncached.Length} ids)");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"Workshop ID query degraded cleanly: {ex.GetType().Name}");
            }
        }

        var result = new List<WorkshopRemoteItem>();
        var seen = new HashSet<ulong>();
        foreach (ulong id in ids.Distinct())
        {
            if (_idCache.TryGetValue(id, out var found) && found is not null && IsWallpaperEngineItem(found))
            {
                if (seen.Add(found.Id))
                    result.Add(found);
            }
            else if (expandCollections && _collectionChildrenCache.TryGetValue(id, out var childIds))
            {
                foreach (ulong cid in childIds)
                {
                    if (_idCache.TryGetValue(cid, out var child) && child is not null && IsWallpaperEngineItem(child) && seen.Add(child.Id))
                        result.Add(child);
                }
            }
        }
        return result;
    }

    private bool HasCustomBatchSearchGateway()
    {
        try
        {
            var map = _workshopGateway.GetType().GetInterfaceMap(typeof(IWorkshopSearchGateway));
            for (int i = 0; i < map.InterfaceMethods.Length; i++)
            {
                if (map.InterfaceMethods[i].Name == nameof(IWorkshopSearchGateway.BatchSearchGroupedAsync))
                    return map.TargetMethods[i].DeclaringType != typeof(IWorkshopSearchGateway);
            }
        }
        catch
        {
            // Fall back conservatively to per-video SearchAsync
        }
        return false;
    }

    private async Task PreBatchStage1SearchesAsync(
        IReadOnlyList<PreclassifiedVideo> candidates,
        BilibiliHarvestOptions options,
        CancellationToken ct)
    {
        if (candidates.Count < 2 || !HasCustomBatchSearchGateway())
            return;

        const string? requiredTypeTag = null;
        var queriesToBatch = new List<string>(candidates.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryQueue(string? term)
        {
            string t = (term ?? "").Trim();
            if (t.Length < 2) return;
            string cacheKey = $"{options.Sort}|{requiredTypeTag ?? ""}|{(int)options.RatingFilter}|{t}";
            if (_searchCache.ContainsKey(cacheKey)) return;
            if (seen.Add(t))
                queriesToBatch.Add(t);
        }

        foreach (var entry in candidates)
        {
            if (entry.PrelimClass == BilibiliVideoClassification.SuspectedCompilation)
                continue;
            if (entry.InitialDirectIds.HasExplicitId)
                continue;
            // Watch Later descriptions >= 240 chars are hard-truncated and must recover full detail in Stage 0c first
            if (options.FetchDetailsAndPinnedComments
                && entry.Video.SourceKind == BilibiliSourceKind.WatchLater
                && (entry.Video.Description ?? "").Trim().Length >= 240)
            {
                continue;
            }

            var cleaned = BilibiliTitleCleaner.Clean(entry.Video.Title);
            TryQueue(cleaned.CleanedQuery);

            var creatorHints = BilibiliHarvestMatcher.ExtractCreatorHints(entry.Video.Description, entry.Video.PinnedComment);
            if (creatorHints.Length > 0 && !string.IsNullOrWhiteSpace(cleaned.CleanedQuery))
                TryQueue($"{cleaned.FallbackQueries.FirstOrDefault() ?? cleaned.CleanedQuery} {creatorHints[0]}");

            var searchHints = BilibiliHarvestMatcher.ExtractWorkshopSearchHints(entry.Video.Description, entry.Video.PinnedComment);
            if (searchHints.Length > 0)
                TryQueue(searchHints[0]);
        }

        if (queriesToBatch.Count < 2)
            return;

        try
        {
            using var batchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (NetworkStepTimeout > TimeSpan.Zero)
            {
                double batchSecs = Math.Clamp(queriesToBatch.Count * 1.5, Math.Max(15.0, NetworkStepTimeout.TotalSeconds), 45.0);
                batchCts.CancelAfter(TimeSpan.FromSeconds(batchSecs));
            }

            var grouped = await _workshopGateway.BatchSearchGroupedAsync(
                queriesToBatch,
                maxPerQuery: 15,
                options.Sort,
                requiredTypeTag,
                options.RatingFilter,
                progress: null,
                batchCts.Token);

            foreach (var (term, rawItems) in grouped)
            {
                var filtered = rawItems.Where(IsWallpaperEngineItem).Take(15).ToArray();
                string key = $"{options.Sort}|{requiredTypeTag ?? ""}|{(int)options.RatingFilter}|{term}";
                if (_searchCache.Count < MaxCachedSearchEntries)
                    _searchCache[key] = filtered;
                foreach (var it in filtered)
                    _idCache[it.Id] = it;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Stage-1 batch search warmup degraded cleanly: {ex.GetType().Name}");
        }
    }

    private async Task<IReadOnlyList<WorkshopRemoteItem>> SearchWithCacheAsync(
        string term,
        WorkshopSearchSort sort,
        string? requiredTypeTag,
        WallpaperRatingFilter ratingFilter,
        CancellationToken ct,
        Action? onTimeout = null)
    {
        string key = $"{sort}|{requiredTypeTag ?? ""}|{(int)ratingFilter}|{term}";
        if (_searchCache.TryGetValue(key, out var cached))
            return cached;

        try
        {
            using var stepCts = CreateStepTimeoutCts(ct);
            var page = await _workshopGateway.SearchAsync(term, sort, requiredTypeTag, ratingFilter, page: 1, stepCts.Token);
            var items = page.Items.Where(IsWallpaperEngineItem).Take(15).ToArray();
            if (_searchCache.Count < MaxCachedSearchEntries)
                _searchCache[key] = items;
            foreach (var it in items) _idCache[it.Id] = it;
            return items;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            onTimeout?.Invoke();
            System.Diagnostics.Debug.WriteLine($"Workshop search timed out for '{term}'");
            return [];
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Workshop search degraded cleanly for '{term}': {ex.GetType().Name}");
            return [];
        }
    }

    private async Task<Dictionary<ulong, CoverFeatureProfile>> LoadCandidateFeaturesParallelAsync(
        CoverFeatureProfile? sourceFeature,
        IReadOnlyList<WorkshopRemoteItem> candidates,
        CancellationToken ct,
        Action? onTimeout = null,
        int maxParallelism = 4)
    {
        var result = new ConcurrentDictionary<ulong, CoverFeatureProfile>();
        if (sourceFeature is null || candidates.Count == 0)
            return [];

        await Parallel.ForEachAsync(candidates, new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(maxParallelism, 1, 4),
            CancellationToken = ct
        }, async (cand, token) =>
        {
            string featureKey = new CoverFeatureCacheKey(cand.Id, cand.UpdatedUnix).ToCacheString();
            if (_coverFeatureCache.TryGet(featureKey, out var cached) && cached is not null)
            {
                result[cand.Id] = cached;
                return;
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                token.ThrowIfCancellationRequested();
                return;
            }

            bool acquired = false;
            try
            {
                await _previewGate.WaitAsync(token);
                acquired = true;
            }
            catch (ObjectDisposedException)
            {
                token.ThrowIfCancellationRequested();
                return;
            }
            try
            {
                if (_coverFeatureCache.TryGet(featureKey, out var cached2) && cached2 is not null)
                {
                    result[cand.Id] = cached2;
                    return;
                }

                byte[]? bytes;
                if ((!_imageByteCache.TryGet($"ws:{cand.Id}", out bytes) || bytes is not { Length: > 0 })
                    && (!_imageByteCache.TryGet($"card:{cand.Id}", out bytes) || bytes is not { Length: > 0 }))
                {
                    if (string.IsNullOrWhiteSpace(cand.PreviewUrl))
                        return;

                    using var stepCts = CreatePreviewTimeoutCts(token);
                    string resizedUrl = WorkshopSubscriptions.BuildCardPreviewUrl(cand.PreviewUrl, 512);
                    bytes = await _workshopGateway.DownloadPreviewBytesAsync(
                        string.IsNullOrEmpty(resizedUrl) ? cand.PreviewUrl : resizedUrl, stepCts.Token);
                    if (bytes is { Length: > 0 and <= BilibiliCoverFeatures.MaxEncodedImageBytes })
                        _imageByteCache.Set($"ws:{cand.Id}", bytes);
                }

                if (bytes is not { Length: > 0 })
                    return;

                var prof = await ExtractFeatureProfileFromBytesAsync(bytes, token, onTimeout);
                if (prof is not null)
                {
                    _coverFeatureCache.Set(featureKey, prof);
                    result[cand.Id] = prof;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
                onTimeout?.Invoke();
                System.Diagnostics.Debug.WriteLine($"Candidate preview timed out for workshop id {cand.Id}");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"Candidate preview skipped for workshop id {cand.Id}: {ex.GetType().Name}");
            }
            finally
            {
                if (acquired)
                {
                    try { _previewGate.Release(); }
                    catch (ObjectDisposedException) { }
                }
            }
        });

        return new Dictionary<ulong, CoverFeatureProfile>(result);
    }

    private static string TruncateLabel(string? text, int maxLen)
    {
        string s = (text ?? "").Trim();
        return s.Length <= maxLen ? s : s[..maxLen] + "…";
    }
}
