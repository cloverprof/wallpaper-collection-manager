using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using WallArchivist.Classification;

namespace WallArchivist.Services;

internal sealed partial class BilibiliHarvestCoordinator : IDisposable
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
    private const int MaxVisualCandidatesPerPass = 6;
    private const int MaxVisualCandidatesPerVideo = 10;
    internal const int MaxTotalVisualDownloadsPerVideo = 20;
    private const int MaxVoteHydrationIds = 50;
    private const int MaxUndoHistoryEntries = 32;
    internal const int MaxCompilationItemsPerVideo = 12;
    internal const float FakeShareVisualSkipTitleThreshold = 0.30f;
    private const float Tier2EarlyStopVisualThreshold = 0.75f;
    private const float Tier3SkipVisualThreshold = 0.72f;
    private const float Tier4OcrTriggerMaxVisual = 0.50f;
    private const float ContextualBareIdPromotionThreshold = 0.45f;

    private readonly record struct PreclassifiedVideo(
        int Index,
        BilibiliVideoItem Video,
        BilibiliVideoClassification PrelimClass,
        DirectWorkshopIdExtraction InitialDirectIds,
        BilibiliFakeShareAssessment InitialFake);

    private readonly record struct UndoEntry(
        long OperationId,
        WorkbenchUndoKind Kind,
        BucketSelectionItemSnapshot? SingleSnapshot,
        BucketSelectionUndoSnapshot? BatchSnapshot);

    private readonly IBilibiliApiClient _biliClient;
    private readonly IWorkshopSearchGateway _workshopGateway;
    private readonly ClassificationRules? _rules;
    private readonly Func<DecodedImageBuffer, CancellationToken, Task<string?>>? _coverOcrAsync;
    private readonly BilibiliHarvestHistoryStore _historyStore;

    private readonly object _itemsSync = new();
    private readonly object _callbackSync = new();
    private readonly object _undoSync = new();
    private readonly List<BilibiliHarvestItem> _items = [];
    private readonly List<UndoEntry> _undoStack = [];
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
    private readonly BoundedLruCache<RankedCandidateResult[]> _compilationAltCache = new(BilibiliCompilationAlternatives.MaxCachedEntries);
    private readonly SemaphoreSlim _previewGate = new(PreviewDownloadConcurrency);
    private readonly SemaphoreSlim _ocrGate = new(CoverOcrConcurrency, CoverOcrConcurrency);
    private readonly ConcurrentDictionary<ulong, byte> _subscribedThisSession = new();
    private long _nextUndoOperationId;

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
    internal TimeSpan PreviewDownloadTimeout { get; set; } = TimeSpan.FromSeconds(15);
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
    public int VisualCalibrationRevision { get; private set; } = BilibiliCoverMatcher.CalibrationRevision;
    internal int CoverFeatureCacheCount => _coverFeatureCache.Count;
    internal long CoverFeatureCacheBytes => _coverFeatureCache.TotalBytes;
    public int CurrentScanTotal => _currentScanTotal;
    public int CurrentScanCompleted => _currentScanCompleted;
    public int CurrentWallpaperTotal => _currentWallpaperTotal;
    public int CurrentWallpaperCompleted => _currentWallpaperCompleted;
    public int CurrentIgnoredCount => _currentIgnoredCount;

    public bool CanUndo
    {
        get { lock (_undoSync) return _undoStack.Count > 0; }
    }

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
        if (TryGetExactDisplayCoverBytes(coverUrl, targetWidth, out bytes))
            return true;
        if (string.IsNullOrWhiteSpace(coverUrl))
        {
            bytes = null;
            return false;
        }
        // Only return scan 320x180 bytes as fallback when targetWidth <= 320;
        // callers wanting a temporary preview for HD/Inspector MUST call TryGetPreviewFallbackCoverBytes explicitly!
        if (targetWidth <= 320)
            return _imageByteCache.TryGet($"bili:{coverUrl}", out bytes);
        bytes = null;
        return false;
    }

    public bool TryGetExactDisplayCoverBytes(string? coverUrl, int targetWidth, out byte[]? bytes)
    {
        if (string.IsNullOrWhiteSpace(coverUrl))
        {
            bytes = null;
            return false;
        }
        // Full-res original satisfies every display width cleanly!
        if (_imageByteCache.TryGet($"bili-orig:{coverUrl}", out bytes) && bytes is { Length: > 0 })
            return true;
        if (targetWidth > 320 && _imageByteCache.TryGet($"bili-d{targetWidth}:{coverUrl}", out bytes) && bytes is { Length: > 0 })
            return true;
        if (targetWidth <= 320 && _imageByteCache.TryGet($"bili:{coverUrl}", out bytes) && bytes is { Length: > 0 })
            return true;
        bytes = null;
        return false;
    }

    public bool TryGetPreviewFallbackCoverBytes(string? coverUrl, out byte[]? bytes)
    {
        if (string.IsNullOrWhiteSpace(coverUrl))
        {
            bytes = null;
            return false;
        }
        if (_imageByteCache.TryGet($"bili-orig:{coverUrl}", out bytes) && bytes is { Length: > 0 })
            return true;
        if (_imageByteCache.TryGet($"bili-d960:{coverUrl}", out bytes) && bytes is { Length: > 0 })
            return true;
        if (_imageByteCache.TryGet($"bili-d640:{coverUrl}", out bytes) && bytes is { Length: > 0 })
            return true;
        return _imageByteCache.TryGet($"bili:{coverUrl}", out bytes) && bytes is { Length: > 0 };
    }

    public void CacheDisplayCoverBytes(string? coverUrl, int targetWidth, byte[]? bytes)
    {
        if (string.IsNullOrWhiteSpace(coverUrl) || bytes is not { Length: > 0 })
            return;
        string prefix = targetWidth > 320 ? $"bili-d{targetWidth}:" : "bili:";
        _imageByteCache.Set(prefix + coverUrl, bytes);
    }

    public void CacheFullResBiliCoverBytes(string? coverUrl, byte[]? bytes)
    {
        if (string.IsNullOrWhiteSpace(coverUrl) || bytes is not { Length: > 0 })
            return;
        _imageByteCache.Set($"bili-orig:{coverUrl}", bytes);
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

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _coverFeatureCache.Clear();
        _compilationAltCache.Clear();
        _previewGate.Dispose();
        _ocrGate.Dispose();
    }

    /// <summary>
    /// Resets scan results, pending queue, undo history, and progress totals immediately when a fresh
    /// scan starts, while preserving reusable search/cover caches so rescans stay fast.
    /// </summary>
    public void ResetScanStateForNewScan()
    {
        lock (_itemsSync)
        {
            _items.Clear();
            _pendingVideoQueue = [];
        }
        lock (_undoSync) _undoStack.Clear();
        _currentScanTotal = 0;
        _currentScanCompleted = 0;
        _currentWallpaperTotal = 0;
        _currentWallpaperCompleted = 0;
        _currentIgnoredCount = 0;
    }

    public void Clear()
    {
        lock (_itemsSync)
        {
            _items.Clear();
            _pendingVideoQueue = [];
        }
        lock (_undoSync) _undoStack.Clear();
        _imageByteCache.Clear();
        _coverFeatureCache.Clear();
        _compilationAltCache.Clear();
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
        VisualCalibrationRevision = BilibiliCoverMatcher.CalibrationRevision;
    }

    public void SetCandidatePreferences(BilibiliCandidatePreferences? preferences) =>
        _activePreferences = (preferences ?? BilibiliCandidatePreferences.Default).Normalize();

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

    public string ExportAnalysisReportJson(bool? isDryRunOverride = null) =>
        BilibiliAiBridge.ExportAnalysisReportJson(BuildSummary(isDryRunOverride), Items);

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
                && item.Bucket != BilibiliHarvestBucket.IgnoredNonWallpaper)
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

    private long PushSingleUndo(BucketSelectionItemSnapshot snapshot)
    {
        long id = Interlocked.Increment(ref _nextUndoOperationId);
        lock (_undoSync)
        {
            _undoStack.Add(new UndoEntry(id, WorkbenchUndoKind.SingleItem, snapshot, null));
            if (_undoStack.Count > MaxUndoHistoryEntries)
                _undoStack.RemoveAt(0);
        }
        return id;
    }

    private long PushBatchUndo(BucketSelectionUndoSnapshot snapshot)
    {
        long id = Interlocked.Increment(ref _nextUndoOperationId);
        lock (_undoSync)
        {
            _undoStack.Add(new UndoEntry(id, WorkbenchUndoKind.BucketBatch, null, snapshot));
            if (_undoStack.Count > MaxUndoHistoryEntries)
                _undoStack.RemoveAt(0);
        }
        return id;
    }

    private long PushCompoundUndo(BucketSelectionUndoSnapshot snapshot)
    {
        long id = Interlocked.Increment(ref _nextUndoOperationId);
        lock (_undoSync)
        {
            _undoStack.Add(new UndoEntry(id, WorkbenchUndoKind.CompoundBatch, null, snapshot));
            if (_undoStack.Count > MaxUndoHistoryEntries)
                _undoStack.RemoveAt(0);
        }
        return id;
    }

    internal void ClearUndoHistory()
    {
        lock (_undoSync) _undoStack.Clear();
    }

    internal bool IsOwned(WorkshopRemoteItem item) =>
        _workshopGateway.IsLocallyInstalled(item.Id)
        || item.IsInstalledOnSteam
        || item.IsSubscribedOnSteam
        || _subscribedThisSession.ContainsKey(item.Id);

    private static bool IsWallpaperEngineItem(WorkshopRemoteItem item) =>
        item.ConsumerAppId == 0 || item.ConsumerAppId == WallpaperEngineAppId;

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
        TimeSpan timeout = PreviewDownloadTimeout > TimeSpan.Zero ? PreviewDownloadTimeout : NetworkStepTimeout;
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
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or InvalidOperationException)
        {
            System.Diagnostics.Debug.WriteLine($"HasCustomBatchSearchGateway probe skipped: {ex.Message}");
        }
        return false;
    }

    private static string TruncateLabel(string? text, int maxLen)
    {
        string s = (text ?? "").Trim();
        return s.Length <= maxLen ? s : s[..maxLen] + "…";
    }
}
