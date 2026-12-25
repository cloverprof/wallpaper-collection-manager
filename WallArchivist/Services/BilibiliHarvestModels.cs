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
    public IReadOnlyList<CompilationEntry>? CompilationEntries { get; set; }
    public int? CoverScorerVersion { get; set; }
    public int? CoverCalibrationRevision { get; set; }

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
    Dictionary<ulong, CandidateExclusionReasonKind[]>? ManualSoftOverrides = null,
    CompilationEntrySnapshot[]? CompilationEntries = null);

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
/// Guarantees bounded RAM (default 32 MB / 160 entries; 12 MB low-memory) while keeping visible rows fast on scroll.
/// </summary>
internal sealed class BilibiliImageByteLruCache
{
    public const int DefaultMaxBytes = 32 * 1024 * 1024;
    public const int DefaultMaxEntries = 160;
    public const int LowMemoryMaxBytes = 12 * 1024 * 1024;
    public const int LowMemoryMaxEntries = 64;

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
