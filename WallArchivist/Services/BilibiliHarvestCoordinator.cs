using System.Collections.Concurrent;
using System.Globalization;
using WallArchivist.Classification;

namespace WallArchivist.Services;

internal sealed record BilibiliHarvestOptions(
    bool IsDryRun = false,
    bool FetchDetailsAndPinnedComments = true,
    bool EnableCoverOcrFallback = true,
    int MaxCandidatesPerVideo = 3,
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
    public byte[]? CoverImageBytes { get; set; }
    public IReadOnlyList<RankedCandidateResult> Candidates { get; set; } = [];
    public List<ulong> SelectedWorkshopIds { get; } = [];
    public ulong[] AlreadyOwnedWorkshopIds { get; set; } = [];
    public bool ShouldSubscribe { get; set; }
    public bool ShouldCleanup { get; set; }
    public string StatusNote { get; set; } = "";
    public string? ErrorMessage { get; set; }
    public bool SubscribedInSession { get; set; }
    public bool CleanedInSession { get; set; }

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

internal sealed class BilibiliHarvestCoordinator
{
    private const uint WallpaperEngineAppId = 431960u;

    private readonly IBilibiliApiClient _biliClient;
    private readonly IWorkshopSearchGateway _workshopGateway;
    private readonly ClassificationRules? _rules;
    private readonly Func<DecodedImageBuffer, CancellationToken, Task<string?>>? _coverOcrAsync;
    private readonly BilibiliHarvestHistoryStore _historyStore;

    private readonly object _itemsSync = new();
    private readonly List<BilibiliHarvestItem> _items = [];
    private readonly ConcurrentDictionary<string, IReadOnlyList<WorkshopRemoteItem>> _searchCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<ulong, WorkshopRemoteItem?> _idCache = new();
    private readonly ConcurrentDictionary<ulong, bool> _nonWallpaperAppIds = new();
    private readonly ConcurrentDictionary<string, byte[]?> _coverBytesCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<ulong, CoverVisualProfile?> _previewProfileCache = new();
    private readonly ConcurrentDictionary<ulong, byte[]?> _previewBytesCache = new();
    private readonly SemaphoreSlim _previewGate = new(6);
    private readonly HashSet<ulong> _subscribedThisSession = [];

    private WorkshopCandidateFilter _activeFilter = WorkshopCandidateFilter.Default;
    private bool _lastScanWasDryRun;
    private volatile int _currentScanTotal;
    private volatile int _currentScanCompleted;

    internal TimeSpan NetworkStepTimeout { get; set; } = TimeSpan.FromSeconds(12);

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

    public IReadOnlyList<BilibiliHarvestItem> Items => _items;
    public WorkshopCandidateFilter ActiveFilter => _activeFilter;
    public BilibiliHarvestHistoryStore HistoryStore => _historyStore;
    public int CurrentScanTotal => _currentScanTotal;
    public int CurrentScanCompleted => _currentScanCompleted;

    public bool TryGetCachedPreviewBytes(ulong workshopId, out byte[]? bytes) =>
        _previewBytesCache.TryGetValue(workshopId, out bytes);

    private const int MaxCachedByteEntries = 256;

    public void Clear()
    {
        lock (_itemsSync) _items.Clear();
        _coverBytesCache.Clear();
        _previewBytesCache.Clear();
        _previewProfileCache.Clear();
        _searchCache.Clear();
        _idCache.Clear();
        _nonWallpaperAppIds.Clear();
        _currentScanTotal = 0;
        _currentScanCompleted = 0;
    }

    public void SetCandidateFilter(WorkshopCandidateFilter? filter)
    {
        _activeFilter = filter ?? WorkshopCandidateFilter.Default;
        foreach (var item in _items)
        {
            if (item.SelectedWorkshopIds.Count == 0) continue;
            item.SelectedWorkshopIds.RemoveAll(id =>
            {
                var cand = item.Candidates.FirstOrDefault(c => c.Item.Id == id);
                return cand is not null && !_activeFilter.Allows(cand.Item);
            });
            if (item.SelectedWorkshopIds.Count == 0)
                item.ShouldSubscribe = false;
        }
    }

    public void SelectCandidate(BilibiliHarvestItem item, ulong? workshopId)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper)
            return;

        item.SelectedWorkshopIds.Clear();
        if (workshopId is null)
        {
            item.ShouldSubscribe = false;
            return;
        }

        var chosen = item.Candidates.FirstOrDefault(c => c.Item.Id == workshopId.Value);
        if (chosen is null || !_activeFilter.Allows(chosen.Item))
            return;

        item.SelectedWorkshopIds.Add(chosen.Item.Id);
        item.ShouldSubscribe = !IsOwned(chosen.Item);
    }

    public void SetItemCleanup(BilibiliHarvestItem item, bool enabled)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper || !item.CanCleanOnBilibili)
        {
            item.ShouldCleanup = false;
            return;
        }
        item.ShouldCleanup = enabled;
    }

    public int SetCleanupForBucket(BilibiliHarvestBucket bucket, bool enabled)
    {
        if (bucket == BilibiliHarvestBucket.IgnoredNonWallpaper)
            return 0;

        int updated = 0;
        foreach (var item in _items)
        {
            if (item.Bucket != bucket || !item.CanCleanOnBilibili) continue;
            item.ShouldCleanup = enabled;
            updated++;
        }
        return updated;
    }

    public async Task<BilibiliHarvestAnalysisSummary> ScanWatchLaterAsync(
        BilibiliHarvestOptions options,
        IProgress<string>? progress,
        Action<BilibiliHarvestItem>? onItemUpdated,
        CancellationToken ct)
    {
        progress?.Report("正在读取稍后再看…");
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

        while (collected.Count < limit)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report($"正在读取收藏夹「{folderName ?? mediaId.ToString(CultureInfo.InvariantCulture)}」第 {page} 页…");
            var batch = await _biliClient.GetFavoriteFolderItemsAsync(mediaId, page, pageSize: 20, ct);
            if (batch.Items.Count == 0) break;

            foreach (var v in batch.Items)
            {
                var normalized = string.IsNullOrWhiteSpace(folderName)
                    ? v
                    : v with { SourceName = folderName, FavoriteMediaId = mediaId };
                collected.Add(normalized);
                if (collected.Count >= limit) break;
            }

            if (!batch.HasMore) break;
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
        CancellationToken ct)
    {
        options ??= new BilibiliHarvestOptions();
        int limit = options.MaxVideosToScan <= 0 ? int.MaxValue : options.MaxVideosToScan;
        var collected = new List<BilibiliVideoItem>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(BilibiliVideoItem v)
        {
            string key = !string.IsNullOrWhiteSpace(v.Bvid) ? v.Bvid : $"av{v.Aid}";
            if (collected.Count < limit && seenKeys.Add(key))
                collected.Add(v);
        }

        if (includeWatchLater && collected.Count < limit)
        {
            progress?.Report("正在读取 B 站「稍后再看」列表…");
            var wl = await _biliClient.GetWatchLaterAsync(ct);
            foreach (var v in wl) TryAdd(v);
        }

        if (favoriteFolders is { Count: > 0 })
        {
            foreach (var folder in favoriteFolders)
            {
                if (collected.Count >= limit) break;
                int page = 1;
                while (collected.Count < limit)
                {
                    ct.ThrowIfCancellationRequested();
                    progress?.Report($"正在读取收藏夹「{folder.Title}」第 {page} 页…");
                    var batch = await _biliClient.GetFavoriteFolderItemsAsync(folder.MediaId, page, pageSize: 20, ct);
                    if (batch.Items.Count == 0) break;
                    foreach (var v in batch.Items)
                    {
                        TryAdd(v with { SourceName = folder.Title, FavoriteMediaId = folder.MediaId });
                    }
                    if (!batch.HasMore) break;
                    page++;
                }
            }
        }

        return await AnalyzeVideosAsync(collected, options, progress, onItemUpdated, ct);
    }

    public string ExportAnalysisReportJson(bool? isDryRunOverride = null) =>
        BilibiliAiBridge.ExportAnalysisReportJson(BuildSummary(isDryRunOverride), _items);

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

        lock (_itemsSync) _items.Clear();
        int total = videos.Count;
        _currentScanTotal = total;
        _currentScanCompleted = 0;
        for (int i = 0; i < total; i++)
        {
            ct.ThrowIfCancellationRequested();
            var video = videos[i];
            progress?.Report($"正在分析 ({i + 1}/{total})：{TruncateLabel(video.Title, 28)}");
            var item = await AnalyzeSingleVideoAsync(video, aiHint: null, options, ct);
            lock (_itemsSync) _items.Add(item);
            _currentScanCompleted = i + 1;
            onItemUpdated?.Invoke(item);
        }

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

        var imported = BilibiliAiBridge.ImportAiHarvestJson(rawJsonOrClipboard);
        lock (_itemsSync) _items.Clear();
        _currentScanTotal = imported.Entries.Count;
        _currentScanCompleted = 0;

        for (int i = 0; i < imported.Entries.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var entry = imported.Entries[i];
            progress?.Report($"正在核验 AI 导入条目 ({i + 1}/{imported.Entries.Count})：{TruncateLabel(entry.Title, 28)}");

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

            var item = await AnalyzeSingleVideoAsync(video, aiHint: entry, options, ct);
            lock (_itemsSync) _items.Add(item);
            _currentScanCompleted = i + 1;
            onItemUpdated?.Invoke(item);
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

        var coverProfile = await LoadBiliCoverProfileAsync(item, ct);
        var collected = new List<WorkshopRemoteItem>();
        var collectedIds = new HashSet<ulong>();
        var exactIds = new HashSet<ulong>();

        var extracted = BilibiliHarvestMatcher.ExtractDirectWorkshopIdsFromTexts(q);
        if (extracted.AllIds.Length > 0)
        {
            var foundById = await QueryIdsWithCacheAsync(extracted.AllIds, expandCollections: true, ct);
            foreach (var w in foundById)
            {
                if (collectedIds.Add(w.Id))
                {
                    collected.Add(w);
                    if (extracted.ExplicitIds.Contains(w.Id)) exactIds.Add(w.Id);
                }
            }
        }

        if (collected.Count == 0)
        {
            var hits = await SearchWithCacheAsync(q, options.Sort, _activeFilter.SingleRequiredTypeTag, options.RatingFilter, ct);
            foreach (var w in hits.Take(12))
            {
                if (collectedIds.Add(w.Id))
                    collected.Add(w);
            }
        }

        var candProfiles = await LoadCandidateProfilesParallelAsync(coverProfile, collected, ct);
        var analysis = ScreenshotTitleCleaner.Analyze(q);
        var ranking = ScreenshotVisualScorer.RankCandidates(analysis, coverProfile, collected, candProfiles, exactIds);

        int cap = Math.Clamp(options.MaxCandidatesPerVideo, 3, 6);
        item.Candidates = ranking.Candidates.Take(cap).ToArray();
        var directResolved = exactIds.Count > 0
            ? collected.Where(c => exactIds.Contains(c.Id)).ToArray()
            : Array.Empty<WorkshopRemoteItem>();

        item.Bucket = BilibiliHarvestMatcher.ClassifyHarvestBucket(
            BilibiliVideoClassification.GenuineSingleWallpaper,
            directResolved,
            item.FakeShare,
            ranking.Candidates,
            IsOwned);

        ApplyDefaultSelections(item, directResolved);
    }

    public IReadOnlyList<BilibiliVideoItem> GetPendingVideosForAiExport() =>
        _items
            .Where(i => i.Bucket is BilibiliHarvestBucket.NeedsReview
                or BilibiliHarvestBucket.Unmatched
                or BilibiliHarvestBucket.SuspectedCompilation)
            .Select(i => i.Video)
            .ToArray();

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

            if (item.ShouldSubscribe && item.SelectedWorkshopIds.Count > 0 && item.Bucket != BilibiliHarvestBucket.IgnoredNonWallpaper)
            {
                bool anyEligible = false;
                foreach (ulong id in item.SelectedWorkshopIds)
                {
                    var cand = item.Candidates.FirstOrDefault(c => c.Item.Id == id)?.Item;
                    if (cand is not null && (IsOwned(cand) || !_activeFilter.Allows(cand))) continue;
                    if (_workshopGateway.IsLocallyInstalled(id) || _subscribedThisSession.Contains(id)) continue;
                    uniqueSubIds.Add(id);
                    anyEligible = true;
                }
                if (anyEligible) subVideos++;
            }

            if (item.ShouldCleanup && item.CanCleanOnBilibili)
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
        CancellationToken ct)
    {
        execOptions ??= new BilibiliExecutionOptions();

        var emptySub = new WorkshopSubscribeResult(
            new HashSet<ulong>(),
            new HashSet<ulong>(),
            new HashSet<ulong>(),
            new HashSet<ulong>(),
            new HashSet<ulong>());

        // Hard Dry-Run zero-mutation guarantee: NEVER subscribes on Steam and NEVER deletes on Bilibili!
        if (execOptions.IsDryRun)
        {
            return new BilibiliHarvestExecutionResult(
                WasDryRun: true,
                SubscribeResult: emptySub,
                CleanedWatchLaterCount: 0,
                CleanedFavoriteCount: 0,
                CleanupFailedCount: 0,
                SkippedCleanupCount: _items.Count(i => i.ShouldCleanup),
                RecordedHistory: [],
                Errors: []);
        }

        var errors = new List<string>();

        // 1. Collect deduplicated eligible Workshop IDs for subscription (never IgnoredNonWallpaper or SuspectedFakeCloudOnly)
        var idsToSubscribe = new List<ulong>();
        var idSeen = new HashSet<ulong>();
        foreach (var item in _items)
        {
            if (item.Bucket is BilibiliHarvestBucket.IgnoredNonWallpaper or BilibiliHarvestBucket.SuspectedFakeCloudOnly)
                continue;
            if (!item.ShouldSubscribe || item.SelectedWorkshopIds.Count == 0)
                continue;

            foreach (ulong id in item.SelectedWorkshopIds)
            {
                var cand = item.Candidates.FirstOrDefault(c => c.Item.Id == id)?.Item;
                if (cand is not null && (IsOwned(cand) || !_activeFilter.Allows(cand))) continue;
                if (_workshopGateway.IsLocallyInstalled(id) || _subscribedThisSession.Contains(id)) continue;
                if (idSeen.Add(id))
                    idsToSubscribe.Add(id);
            }
        }

        WorkshopSubscribeResult subResult = emptySub;
        if (idsToSubscribe.Count > 0)
        {
            progress?.Report($"正在向 Steam 订阅 {idsToSubscribe.Count} 个壁纸…");
            subResult = await _workshopGateway.SubscribeAsync(
                idsToSubscribe,
                expandCollections: false,
                triggerDownload: execOptions.TriggerSteamDownload,
                progress: null,
                ct);

            foreach (ulong id in subResult.Succeeded.Concat(subResult.AlreadySubscribed).Concat(subResult.DownloadTriggered))
                _subscribedThisSession.Add(id);
        }

        // Mark items whose selected Workshop IDs are now all subscribed/owned
        foreach (var item in _items)
        {
            if (item.ShouldSubscribe && item.SelectedWorkshopIds.Count > 0
                && item.SelectedWorkshopIds.All(id => _subscribedThisSession.Contains(id) || _workshopGateway.IsLocallyInstalled(id)))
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

        foreach (var item in _items)
        {
            ct.ThrowIfCancellationRequested();
            if (!item.ShouldCleanup) continue;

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

            // For subscribe-backed videos, ONLY clean if the Steam subscription actually succeeded or is already owned!
            if (item.ShouldSubscribe && item.SelectedWorkshopIds.Count > 0 && !item.SubscribedInSession)
            {
                skippedCleanup++;
                errors.Add($"跳过清理「{TruncateLabel(item.Video.Title, 24)}」：Steam 订阅尚未确认成功。");
                continue;
            }

            progress?.Report($"正在安全清理：{TruncateLabel(item.Video.Title, 28)}");

            BilibiliCleanupResult cleanResult;
            string actionLabel;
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

            if (cleanResult.Success)
            {
                item.CleanedInSession = true;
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
                errors.Add($"清理失败「{TruncateLabel(item.Video.Title, 24)}」：{cleanResult.Message}");
            }
        }

        if (historyBatch.Count > 0)
            _historyStore.AppendEntries(historyBatch);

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

    private async Task<BilibiliHarvestItem> AnalyzeSingleVideoAsync(
        BilibiliVideoItem initialVideo,
        BilibiliAiHarvestEntry? aiHint,
        BilibiliHarvestOptions options,
        CancellationToken ct)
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
            // Step 1: Preliminary classification before making extra detail/comment requests
            var prelimClass = aiHint is not null
                ? BilibiliVideoClassification.GenuineSingleWallpaper
                : BilibiliHarvestMatcher.ClassifyVideoSource(initialVideo);

            if (prelimClass == BilibiliVideoClassification.IgnoredNonWallpaper)
            {
                item.SourceClassification = BilibiliVideoClassification.IgnoredNonWallpaper;
                item.Bucket = BilibiliHarvestBucket.IgnoredNonWallpaper;
                item.CleanedTitle = BilibiliTitleCleaner.Clean(initialVideo.Title);
                item.StatusNote = "普通非壁纸视频，已自动忽略且永不清理";
                return item;
            }

            // Step 2: Enrich with full video detail (desc + tags) & best-effort pinned comment
            var enriched = initialVideo;
            if (options.FetchDetailsAndPinnedComments && !string.IsNullOrWhiteSpace(enriched.Bvid))
            {
                try
                {
                    using var detailCts = CreateStepTimeoutCts(ct);
                    var detail = await _biliClient.GetVideoDetailAsync(enriched.Bvid, detailCts.Token);
                    if (detail is not null)
                    {
                        enriched = enriched with
                        {
                            Aid = detail.Aid > 0 ? detail.Aid : enriched.Aid,
                            Title = !string.IsNullOrWhiteSpace(detail.Title) ? detail.Title : enriched.Title,
                            CoverUrl = !string.IsNullOrWhiteSpace(detail.CoverUrl) ? detail.CoverUrl : enriched.CoverUrl,
                            Description = !string.IsNullOrWhiteSpace(detail.Description) ? detail.Description : enriched.Description,
                            CategoryName = !string.IsNullOrWhiteSpace(detail.CategoryName) ? detail.CategoryName : enriched.CategoryName,
                            OwnerName = !string.IsNullOrWhiteSpace(detail.OwnerName) ? detail.OwnerName : enriched.OwnerName,
                            OwnerMid = detail.OwnerMid > 0 ? detail.OwnerMid : enriched.OwnerMid,
                            DurationSeconds = detail.DurationSeconds > 0 ? detail.DurationSeconds : enriched.DurationSeconds,
                            Tags = detail.Tags.Length > 0 ? detail.Tags : enriched.Tags
                        };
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

                if (enriched.Aid > 0 && string.IsNullOrWhiteSpace(enriched.PinnedComment))
                {
                    try
                    {
                        using var pinnedCts = CreateStepTimeoutCts(ct);
                        string? pinned = await _biliClient.GetPinnedCommentTextAsync(enriched.Aid, pinnedCts.Token);
                        if (!string.IsNullOrWhiteSpace(pinned))
                            enriched = enriched with { PinnedComment = pinned };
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
            }

            item.Video = enriched;

            // Step 3: Re-run classification, direct ID extraction, fake/cloud-share detection, and title cleaning on enriched data
            var directIds = BilibiliHarvestMatcher.ExtractDirectWorkshopIds(enriched);
            if (aiHint is { WorkshopIds.Length: > 0 })
            {
                var mergedExplicit = directIds.ExplicitIds.Concat(aiHint.WorkshopIds).Distinct().ToArray();
                directIds = new DirectWorkshopIdExtraction(mergedExplicit, directIds.ContextualBareIds, HasExplicitId: true);
            }
            item.DirectIds = directIds;

            var fakeAssessment = BilibiliHarvestMatcher.DetectFakeOrCloudShare(enriched);
            if (aiHint is not null && (aiHint.IsFakeShare || aiHint.CloudLinks.Length > 0))
            {
                var mergedLinks = fakeAssessment.CloudLinks.Concat(aiHint.CloudLinks).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var mergedKws = fakeAssessment.MatchedKeywords.ToList();
                if (aiHint.IsFakeShare && mergedKws.Count == 0 && mergedLinks.Length == 0)
                    mergedKws.Add("AI 标记为非工坊来源");
                fakeAssessment = new BilibiliFakeShareAssessment(
                    HasCloudBait: true,
                    CloudLinks: mergedLinks,
                    MatchedKeywords: mergedKws.ToArray(),
                    Reason: fakeAssessment.Reason ?? "AI 检测到网盘引流或非创意工坊分享");
            }
            item.FakeShare = fakeAssessment;

            var finalClass = aiHint is not null
                ? (BilibiliHarvestMatcher.ClassifyVideoSource(enriched) == BilibiliVideoClassification.SuspectedCompilation && directIds.ExplicitIds.Length < 2
                    ? BilibiliVideoClassification.SuspectedCompilation
                    : BilibiliVideoClassification.GenuineSingleWallpaper)
                : BilibiliHarvestMatcher.ClassifyVideoSource(enriched);
            item.SourceClassification = finalClass;

            var cleaned = BilibiliTitleCleaner.Clean(enriched.Title);
            item.CleanedTitle = cleaned;

            if (finalClass == BilibiliVideoClassification.IgnoredNonWallpaper)
            {
                item.Bucket = BilibiliHarvestBucket.IgnoredNonWallpaper;
                item.StatusNote = "普通非壁纸视频，已自动忽略且永不清理";
                return item;
            }

            // Step 4: Download & decode Bilibili cover image once (used for visual rerank + optional Tier 4 OCR)
            DecodedImageBuffer? decodedCover = await DownloadAndDecodeBiliCoverAsync(item, ct, RecordStepTimeout);
            CoverVisualProfile? coverProfile = decodedCover is not null
                ? ScreenshotVisualScorer.CreateProfile(decodedCover.BgraPixels, decodedCover.Width, decodedCover.Height)
                : null;

            // Step 5: Multi-tier recall & visual reranking
            var collected = new List<WorkshopRemoteItem>();
            var collectedIds = new HashSet<ulong>();
            var explicitResolvedIds = new HashSet<ulong>();
            var directResolvedExplicitItems = new List<WorkshopRemoteItem>();
            var triedQueries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // --- TIER 1: Direct Workshop IDs ---
            bool tier1TimedOut = false;
            if (directIds.AllIds.Length > 0)
            {
                var foundById = await QueryIdsWithCacheAsync(
                    directIds.AllIds,
                    expandCollections: true,
                    ct,
                    onTimeout: () => { tier1TimedOut = true; RecordStepTimeout(); });
                foreach (var w in foundById)
                {
                    if (collectedIds.Add(w.Id))
                        collected.Add(w);
                    if (directIds.ExplicitIds.Contains(w.Id))
                    {
                        explicitResolvedIds.Add(w.Id);
                        if (!directResolvedExplicitItems.Any(x => x.Id == w.Id))
                            directResolvedExplicitItems.Add(w);
                    }
                }
                if (directResolvedExplicitItems.Count > 0)
                {
                    item.MatchedTier = aiHint is { WorkshopIds.Length: > 0 }
                        ? BilibiliMatchTier.AiHint
                        : BilibiliMatchTier.Tier1DirectId;
                }
                else if (aiHint is null
                    && !tier1TimedOut
                    && directIds.ExplicitIds.Length > 0
                    && !BilibiliHarvestMatcher.HasWallpaperKeywordContext(enriched)
                    && directIds.ExplicitIds.All(id => _nonWallpaperAppIds.ContainsKey(id) || (_idCache.TryGetValue(id, out var cachedItem) && cachedItem is null)))
                {
                    // Explicit Steam Workshop link/ID resolved to non-Wallpaper-Engine (consumer_app_id != 431960)
                    // or unavailable item, and the video has no wallpaper keywords -> ignore cleanly (e.g. game mods).
                    item.SourceClassification = BilibiliVideoClassification.IgnoredNonWallpaper;
                    item.Bucket = BilibiliHarvestBucket.IgnoredNonWallpaper;
                    item.StatusNote = "Steam 创意工坊条目不属于 Wallpaper Engine，已自动忽略";
                    return item;
                }
            }

            CandidateRankingOutcome ranking = new([], null, ScreenshotMatchConfidence.None, null);
            var candProfiles = new Dictionary<ulong, CoverVisualProfile?>();
            var baseTitleAnalysis = ScreenshotTitleCleaner.Analyze(cleaned.CleanedQuery);

            async Task ReRankAsync()
            {
                if (collected.Count == 0) return;
                var missingProfileItems = collected.Where(c => !candProfiles.ContainsKey(c.Id)).ToList();
                if (missingProfileItems.Count > 0)
                {
                    var loaded = await LoadCandidateProfilesParallelAsync(coverProfile, missingProfileItems, ct, RecordStepTimeout);
                    foreach (var (id, prof) in loaded) candProfiles[id] = prof;
                }
                ranking = ScreenshotVisualScorer.RankCandidates(
                    baseTitleAnalysis, coverProfile, collected, candProfiles, explicitResolvedIds);
            }

            if (collected.Count > 0)
                await ReRankAsync();

            float BestVisual() => ranking.Candidates.Count > 0 ? (ranking.Candidates[0].VisualScore ?? 0f) : 0f;

            // --- TIER 2: Cleaned Bilibili Title (and AI candidateTitles) -> Steam Workshop Search ---
            if (directResolvedExplicitItems.Count == 0 && finalClass != BilibiliVideoClassification.SuspectedCompilation)
            {
                var tier2Queries = new List<string>();
                if (aiHint is { CandidateTitles.Length: > 0 })
                    tier2Queries.AddRange(aiHint.CandidateTitles);
                if (!string.IsNullOrWhiteSpace(cleaned.CleanedQuery))
                    tier2Queries.Add(cleaned.CleanedQuery);
                tier2Queries.AddRange(cleaned.FallbackQueries.Take(2));

                foreach (string q in tier2Queries)
                {
                    string term = (q ?? "").Trim();
                    if (term.Length < 2 || !triedQueries.Add(term)) continue;

                    var hits = await SearchWithCacheAsync(
                        term, options.Sort, _activeFilter.SingleRequiredTypeTag, options.RatingFilter, ct, RecordStepTimeout);
                    int added = 0;
                    foreach (var w in hits.Take(10))
                    {
                        if (collectedIds.Add(w.Id))
                        {
                            collected.Add(w);
                            added++;
                        }
                    }

                    if (added > 0)
                    {
                        await ReRankAsync();
                        if (BestVisual() >= BilibiliHarvestMatcher.HighConfidenceVisualThreshold)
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
            }

            // --- TIER 3: Cross-Language & Character/Work Alias Recall (for Renamed Workshop Uploads!) ---
            if (directResolvedExplicitItems.Count == 0
                && finalClass != BilibiliVideoClassification.SuspectedCompilation
                && BestVisual() < BilibiliHarvestMatcher.HighConfidenceVisualThreshold)
            {
                string[] aliasQueries = BilibiliHarvestMatcher.BuildAliasExpandedQueries(
                    enriched.Title,
                    cleaned.CleanedQuery,
                    enriched.Tags,
                    _rules,
                    triedQueries,
                    maxQueries: 4);

                var usedAliases = new List<string>();
                float beforeAliasBest = BestVisual();

                foreach (string aq in aliasQueries)
                {
                    if (!triedQueries.Add(aq)) continue;
                    usedAliases.Add(aq);

                    var hits = await SearchWithCacheAsync(
                        aq, options.Sort, _activeFilter.SingleRequiredTypeTag, options.RatingFilter, ct, RecordStepTimeout);
                    int added = 0;
                    foreach (var w in hits.Take(10))
                    {
                        if (collectedIds.Add(w.Id))
                        {
                            collected.Add(w);
                            added++;
                        }
                    }

                    if (added > 0)
                    {
                        await ReRankAsync();
                        if (BestVisual() > beforeAliasBest + 0.03f)
                            item.MatchedTier = BilibiliMatchTier.Tier3AliasRecall;
                        if (BestVisual() >= BilibiliHarvestMatcher.HighConfidenceVisualThreshold)
                            break;
                    }
                }

                item.AliasQueriesUsed = usedAliases.ToArray();
            }

            // --- TIER 4: Cover OCR Fallback ---
            if (options.EnableCoverOcrFallback
                && _coverOcrAsync is not null
                && decodedCover is not null
                && directResolvedExplicitItems.Count == 0
                && finalClass != BilibiliVideoClassification.SuspectedCompilation
                && BestVisual() < BilibiliHarvestMatcher.FakeCloudVisualBypassThreshold)
            {
                string? ocrText = null;
                try
                {
                    using var ocrCts = CreateStepTimeoutCts(ct);
                    ocrText = await _coverOcrAsync(decodedCover, ocrCts.Token);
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

                if (!string.IsNullOrWhiteSpace(ocrText))
                {
                    item.CoverOcrText = ocrText.Trim();
                    float beforeOcrBest = BestVisual();
                    bool addedAny = false;

                    var ocrIds = BilibiliHarvestMatcher.ExtractDirectWorkshopIdsFromTexts(ocrText);
                    if (ocrIds.AllIds.Length > 0)
                    {
                        var found = await QueryIdsWithCacheAsync(ocrIds.AllIds, expandCollections: true, ct, RecordStepTimeout);
                        foreach (var w in found)
                        {
                            if (collectedIds.Add(w.Id)) { collected.Add(w); addedAny = true; }
                            if (ocrIds.ExplicitIds.Contains(w.Id))
                            {
                                explicitResolvedIds.Add(w.Id);
                                if (!directResolvedExplicitItems.Any(x => x.Id == w.Id))
                                    directResolvedExplicitItems.Add(w);
                            }
                        }
                    }

                    if (directResolvedExplicitItems.Count == 0)
                    {
                        var ocrCleaned = BilibiliTitleCleaner.Clean(ocrText);
                        if (ocrCleaned.CleanedQuery.Length >= 2 && triedQueries.Add(ocrCleaned.CleanedQuery))
                        {
                            var hits = await SearchWithCacheAsync(
                                ocrCleaned.CleanedQuery, options.Sort, _activeFilter.SingleRequiredTypeTag, options.RatingFilter, ct, RecordStepTimeout);
                            foreach (var w in hits.Take(8))
                            {
                                if (collectedIds.Add(w.Id)) { collected.Add(w); addedAny = true; }
                            }
                        }
                    }

                    if (addedAny)
                    {
                        await ReRankAsync();
                        if (directResolvedExplicitItems.Count > 0 || BestVisual() > beforeOcrBest + 0.03f)
                            item.MatchedTier = BilibiliMatchTier.Tier4CoverOcr;
                    }
                }
            }

            // Step 6: Finalize candidate list & assign bucket
            int candidateCap = Math.Max(Math.Clamp(options.MaxCandidatesPerVideo, 3, 6), directResolvedExplicitItems.Count);
            item.Candidates = ranking.Candidates.Take(candidateCap).ToArray();

            item.Bucket = BilibiliHarvestMatcher.ClassifyHarvestBucket(
                finalClass,
                directResolvedExplicitItems,
                fakeAssessment,
                ranking.Candidates,
                IsOwned);

            ApplyDefaultSelections(item, directResolvedExplicitItems);
            if (Volatile.Read(ref timedOutSteps) > 0 && item.Bucket is BilibiliHarvestBucket.Unmatched or BilibiliHarvestBucket.NeedsReview)
            {
                item.StatusNote = string.IsNullOrWhiteSpace(item.StatusNote)
                    ? "部分网络请求超时，已跳过继续扫描"
                    : $"{item.StatusNote}（部分网络请求超时）";
            }
            return item;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException)
        {
            item.ErrorMessage = "网络请求超时";
            item.Bucket = BilibiliHarvestBucket.Unmatched;
            item.StatusNote = "部分网络请求超时，已跳过继续扫描";
            item.ShouldSubscribe = false;
            item.ShouldCleanup = false;
            return item;
        }
        catch (Exception ex)
        {
            item.ErrorMessage = ex.Message;
            item.Bucket = BilibiliHarvestBucket.Unmatched;
            item.StatusNote = $"分析时出错：{ex.Message}";
            item.ShouldSubscribe = false;
            item.ShouldCleanup = false;
            return item;
        }
    }

    private void ApplyDefaultSelections(
        BilibiliHarvestItem item,
        IReadOnlyList<WorkshopRemoteItem> directResolvedExplicitItems)
    {
        item.SelectedWorkshopIds.Clear();
        item.ShouldSubscribe = false;
        item.ShouldCleanup = false;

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
                    item.ShouldCleanup = item.CanCleanOnBilibili;
                    item.StatusNote = directResolvedExplicitItems.Count > 1
                        ? $"直出 {directResolvedExplicitItems.Count} 个工坊 ID（待订阅 {item.SelectedWorkshopIds.Count}，已入库 {ownedIds.Count}）"
                        : "工坊 ID 精确命中（100% 可信）";
                }
                else if (item.Candidates.Count > 0)
                {
                    var top = item.Candidates[0];
                    if (!IsOwned(top.Item) && _activeFilter.Allows(top.Item))
                    {
                        item.SelectedWorkshopIds.Add(top.Item.Id);
                        item.ShouldSubscribe = true;
                        item.ShouldCleanup = item.CanCleanOnBilibili;
                    }
                    int pct = Math.Clamp((int)MathF.Round((top.VisualScore ?? 0f) * 100f), 0, 100);
                    item.StatusNote = item.MatchedTier == BilibiliMatchTier.Tier3AliasRecall
                        ? $"跨语言别名召回 + 封面视觉 {pct}% 命中"
                        : $"封面视觉 {pct}% 高可信命中";
                }
                break;
            }
            case BilibiliHarvestBucket.AlreadyOwned:
            {
                if (directResolvedExplicitItems.Count > 0)
                    item.AlreadyOwnedWorkshopIds = directResolvedExplicitItems.Select(x => x.Id).ToArray();
                else if (item.Candidates.Count > 0)
                    item.AlreadyOwnedWorkshopIds = [item.Candidates[0].Item.Id];
                item.StatusNote = "壁纸已在本地库中，无需重复订阅（可按需勾选清理视频）";
                break;
            }
            case BilibiliHarvestBucket.SuspectedFakeCloudOnly:
            {
                item.StatusNote = item.FakeShare.Reason is not null
                    ? $"仅检测到网盘链接（{item.FakeShare.Reason}），未自动订阅"
                    : "未提供工坊 ID，仅检测到网盘链接，未自动订阅";
                break;
            }
            case BilibiliHarvestBucket.NeedsReview:
            {
                int pct = item.Candidates.Count > 0
                    ? Math.Clamp((int)MathF.Round((item.Candidates[0].VisualScore ?? 0f) * 100f), 0, 100)
                    : 0;
                item.StatusNote = $"封面相似度 {pct}%（待人工确认，可切换前 3 候选）";
                break;
            }
            case BilibiliHarvestBucket.SuspectedCompilation:
            {
                item.StatusNote = "疑似多壁纸合集/盘点且未列出多条工坊 ID，已默认取消自动清理以防误删";
                break;
            }
            case BilibiliHarvestBucket.Unmatched:
            {
                item.StatusNote = item.Candidates.Count > 0
                    ? "候选封面相似度偏低，建议手动改词重搜或导出给 AI 助手"
                    : "创意工坊未找到匹配条目，可手动改词重搜或导出给 AI 助手";
                break;
            }
            case BilibiliHarvestBucket.IgnoredNonWallpaper:
            {
                item.StatusNote = "普通非壁纸视频，已自动忽略且永不清理";
                break;
            }
        }
    }

    private bool IsOwned(WorkshopRemoteItem item) =>
        _workshopGateway.IsLocallyInstalled(item.Id)
        || item.IsInstalledOnSteam
        || item.IsSubscribedOnSteam
        || _subscribedThisSession.Contains(item.Id);

    private CancellationTokenSource CreateStepTimeoutCts(CancellationToken callerCt)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(callerCt);
        if (NetworkStepTimeout > TimeSpan.Zero)
            linked.CancelAfter(NetworkStepTimeout);
        return linked;
    }

    private static bool IsWallpaperEngineItem(WorkshopRemoteItem item) =>
        item.ConsumerAppId == 0 || item.ConsumerAppId == WallpaperEngineAppId;

    private async Task<DecodedImageBuffer?> DownloadAndDecodeBiliCoverAsync(
        BilibiliHarvestItem item,
        CancellationToken ct,
        Action? onTimeout = null)
    {
        if (string.IsNullOrWhiteSpace(item.Video.CoverUrl)) return null;

        byte[]? bytes;
        if (!_coverBytesCache.TryGetValue(item.Video.CoverUrl, out bytes))
        {
            try
            {
                using var stepCts = CreateStepTimeoutCts(ct);
                bytes = await _biliClient.DownloadCoverBytesAsync(item.Video.CoverUrl, stepCts.Token);
                if (_coverBytesCache.Count < MaxCachedByteEntries)
                    _coverBytesCache[item.Video.CoverUrl] = bytes;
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
        item.CoverImageBytes = bytes;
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

    private async Task<CoverVisualProfile?> LoadBiliCoverProfileAsync(BilibiliHarvestItem item, CancellationToken ct)
    {
        var decoded = await DownloadAndDecodeBiliCoverAsync(item, ct);
        return decoded is not null
            ? ScreenshotVisualScorer.CreateProfile(decoded.BgraPixels, decoded.Width, decoded.Height)
            : null;
    }

    private async Task<IReadOnlyList<WorkshopRemoteItem>> QueryIdsWithCacheAsync(
        IReadOnlyList<ulong> ids,
        bool expandCollections,
        CancellationToken ct,
        Action? onTimeout = null)
    {
        var uncached = ids.Where(id => id > 0 && !_idCache.ContainsKey(id)).Distinct().ToArray();
        if (uncached.Length > 0)
        {
            try
            {
                using var stepCts = CreateStepTimeoutCts(ct);
                var lookup = await _workshopGateway.QueryByIdsAsync(uncached, expandCollections, progress: null, stepCts.Token);
                foreach (var item in lookup.Items)
                {
                    if (IsWallpaperEngineItem(item))
                    {
                        _idCache[item.Id] = item;
                    }
                    else
                    {
                        _nonWallpaperAppIds[item.Id] = true;
                        _idCache[item.Id] = null;
                    }
                }
                foreach (ulong missing in lookup.UnavailableIds)
                    _idCache.TryAdd(missing, null);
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
        foreach (ulong id in ids.Distinct())
        {
            if (_idCache.TryGetValue(id, out var found) && found is not null && IsWallpaperEngineItem(found))
                result.Add(found);
        }
        return result;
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

    private async Task<Dictionary<ulong, CoverVisualProfile?>> LoadCandidateProfilesParallelAsync(
        CoverVisualProfile? sourceProfile,
        IReadOnlyList<WorkshopRemoteItem> candidates,
        CancellationToken ct,
        Action? onTimeout = null)
    {
        var result = new ConcurrentDictionary<ulong, CoverVisualProfile?>();
        if (sourceProfile is null || candidates.Count == 0)
            return new Dictionary<ulong, CoverVisualProfile?>();

        var tasks = candidates.Select(async cand =>
        {
            if (_previewProfileCache.TryGetValue(cand.Id, out var cached))
            {
                result[cand.Id] = cached;
                return;
            }
            if (string.IsNullOrWhiteSpace(cand.PreviewUrl))
            {
                _previewProfileCache[cand.Id] = null;
                result[cand.Id] = null;
                return;
            }

            await _previewGate.WaitAsync(ct);
            try
            {
                if (_previewProfileCache.TryGetValue(cand.Id, out var cached2))
                {
                    result[cand.Id] = cached2;
                    return;
                }
                using var stepCts = CreateStepTimeoutCts(ct);
                string resizedUrl = WorkshopSubscriptions.BuildResizedPreviewUrl(cand.PreviewUrl, 256, 160);
                byte[]? bytes = await _workshopGateway.DownloadPreviewBytesAsync(
                    string.IsNullOrEmpty(resizedUrl) ? cand.PreviewUrl : resizedUrl, stepCts.Token);
                if (_previewBytesCache.Count < MaxCachedByteEntries)
                    _previewBytesCache[cand.Id] = bytes;

                CoverVisualProfile? prof = null;
                if (bytes is { Length: > 0 })
                {
                    var decoded = await _workshopGateway.DecodeImageBytesAsync(bytes, stepCts.Token);
                    if (decoded is not null)
                        prof = ScreenshotVisualScorer.CreateProfile(decoded.BgraPixels, decoded.Width, decoded.Height);
                }
                _previewProfileCache[cand.Id] = prof;
                result[cand.Id] = prof;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
                onTimeout?.Invoke();
                System.Diagnostics.Debug.WriteLine($"Candidate preview timed out for workshop id {cand.Id}");
                result[cand.Id] = null;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"Candidate preview skipped for workshop id {cand.Id}: {ex.GetType().Name}");
                result[cand.Id] = null;
            }
            finally
            {
                _previewGate.Release();
            }
        });

        await Task.WhenAll(tasks);
        return new Dictionary<ulong, CoverVisualProfile?>(result);
    }

    private static string TruncateLabel(string? text, int maxLen)
    {
        string s = (text ?? "").Trim();
        return s.Length <= maxLen ? s : s[..maxLen] + "…";
    }
}
