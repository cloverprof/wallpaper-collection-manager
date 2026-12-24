using System.Globalization;
using System.Collections.Concurrent;

namespace WallArchivist.Services;

internal sealed record DecodedImageBuffer(byte[] BgraPixels, int Width, int Height);

internal sealed record WorkshopCandidateFilter(
    IReadOnlySet<string>? AllowedTypes = null,
    long? MaxFileSizeBytes = null)
{
    public static WorkshopCandidateFilter Default { get; } = new(null, null);

    public bool HasRestrictions =>
        (AllowedTypes is { Count: > 0 and < 4 }) || (MaxFileSizeBytes is > 0);

    public bool IsTypeExcluded(WorkshopRemoteItem item)
    {
        if (AllowedTypes is null || AllowedTypes.Count == 0) return false;
        string? t = item.WallpaperType?.Trim();
        if (string.IsNullOrEmpty(t)) return false; // unknown type stays visible rather than silently dropped
        return !AllowedTypes.Contains(t);
    }

    public bool IsOverSizeLimit(WorkshopRemoteItem item) =>
        MaxFileSizeBytes is { } limit && limit > 0 && item.FileSizeBytes > limit;

    public bool Allows(WorkshopRemoteItem item) => !IsTypeExcluded(item) && !IsOverSizeLimit(item);

    public string? SingleRequiredTypeTag =>
        AllowedTypes is { Count: 1 } ? AllowedTypes.First() : null;
}

internal sealed record WorkshopBatchSelectionResult(
    ulong[] EligibleIds,
    int AlreadyOwnedCount,
    int FilteredOutCount);

internal sealed record WorkshopAutoFirstSelectionResult(
    WorkshopRemoteItem? Selected,
    int AlreadyOwnedCount,
    int FilteredOutCount);

internal static class WorkshopCandidateSelection
{
    public static WorkshopAutoFirstSelectionResult SelectFirstCompliant(
        IReadOnlyList<WorkshopRemoteItem> items,
        WorkshopCandidateFilter filter,
        Func<ulong, bool> isLocallyInstalled)
    {
        int owned = 0, filteredOut = 0;
        foreach (var item in items)
        {
            if (isLocallyInstalled(item.Id) || item.IsInstalledOnSteam || item.IsSubscribedOnSteam)
            {
                owned++;
                continue;
            }
            if (!filter.Allows(item))
            {
                filteredOut++;
                continue;
            }
            return new(item, owned, filteredOut);
        }
        return new(null, owned, filteredOut);
    }

    public static WorkshopBatchSelectionResult SelectCompliantBatch(
        IReadOnlyList<WorkshopRemoteItem> items,
        WorkshopCandidateFilter filter,
        Func<ulong, bool> isLocallyInstalled)
    {
        var eligible = new List<ulong>();
        var seen = new HashSet<ulong>();
        int owned = 0, filteredOut = 0;
        foreach (var item in items)
        {
            if (!seen.Add(item.Id)) continue;
            if (isLocallyInstalled(item.Id) || item.IsInstalledOnSteam || item.IsSubscribedOnSteam)
            {
                owned++;
                continue;
            }
            if (!filter.Allows(item))
            {
                filteredOut++;
                continue;
            }
            eligible.Add(item.Id);
        }
        return new(eligible.ToArray(), owned, filteredOut);
    }

    public static WorkshopBatchSelectionResult SelectCompliantFirstPerQuery(
        IReadOnlyDictionary<string, IReadOnlyList<WorkshopRemoteItem>> grouped,
        IReadOnlyList<string> queries,
        WorkshopCandidateFilter filter,
        Func<ulong, bool> isLocallyInstalled,
        out List<WorkshopRemoteItem> chosenItems)
    {
        chosenItems = new List<WorkshopRemoteItem>();
        var eligible = new List<ulong>();
        var seen = new HashSet<ulong>();
        int owned = 0, filteredOut = 0;

        foreach (string query in queries)
        {
            if (!grouped.TryGetValue(query, out var candidates) || candidates.Count == 0) continue;
            var pick = SelectFirstCompliant(candidates, filter, isLocallyInstalled);
            if (pick.Selected is { } item)
            {
                chosenItems.Add(item);
                if (seen.Add(item.Id))
                    eligible.Add(item.Id);
            }
            else
            {
                chosenItems.Add(candidates[0]);
                if (pick.FilteredOutCount > 0) filteredOut++;
                else if (pick.AlreadyOwnedCount > 0) owned++;
            }
        }
        return new(eligible.ToArray(), owned, filteredOut);
    }
}

internal interface IWorkshopSearchGateway
{
    Task<IReadOnlyDictionary<string, IReadOnlyList<WorkshopRemoteItem>>> BatchSearchGroupedAsync(
        IReadOnlyList<string> queries,
        int maxPerQuery,
        WorkshopSearchSort sort,
        string? requiredTypeTag,
        WallpaperRatingFilter ratingFilter,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        return DefaultBatchSearchAsync(this, queries, maxPerQuery, sort, requiredTypeTag, ratingFilter, progress, ct);

        static async Task<IReadOnlyDictionary<string, IReadOnlyList<WorkshopRemoteItem>>> DefaultBatchSearchAsync(
            IWorkshopSearchGateway self,
            IReadOnlyList<string> terms,
            int limit,
            WorkshopSearchSort s,
            string? tag,
            WallpaperRatingFilter rf,
            IProgress<string>? prog,
            CancellationToken token)
        {
            var map = new Dictionary<string, IReadOnlyList<WorkshopRemoteItem>>(StringComparer.OrdinalIgnoreCase);
            foreach (string q in terms.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                prog?.Report(UiText.Format($"正在搜索：{q}"));
                var page = await self.SearchAsync(q, s, tag, rf, 1, token);
                map[q] = page.Items.Take(limit).ToArray();
            }
            return map;
        }
    }

    Task<WorkshopSearchPage> SearchAsync(
        string query,
        WorkshopSearchSort sort,
        string? requiredTypeTag,
        WallpaperRatingFilter ratingFilter,
        uint page,
        CancellationToken ct);

    /// <summary>
    /// Backward-compatible extended browse entry point. Existing <see cref="IWorkshopSearchGateway"/>
    /// implementations inherit this adapter over <see cref="SearchAsync"/> with truthful downgrade notices;
    /// full browser gateways (<see cref="IWorkshopBrowserGateway"/>) override it directly.
    /// </summary>
    Task<WorkshopBrowsePage> BrowseAsync(WorkshopSearchQuery query, CancellationToken ct)
    {
        return DefaultBrowseAsync(this, query, ct);

        static async Task<WorkshopBrowsePage> DefaultBrowseAsync(
            IWorkshopSearchGateway self,
            WorkshopSearchQuery req,
            CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(req);
            var legacySort = WorkshopQueryTypeMapper.ToLegacySort(req.Sort, out _, out _);
            var reasons = WorkshopQueryTypeMapper.DescribeLegacySearchDowngrades(req, out string? notice);
            var page = await self.SearchAsync(
                req.SearchText,
                legacySort,
                req.BuildLegacySingleTypeTag(),
                req.RatingFilter,
                req.NormalizedPage,
                token).ConfigureAwait(false);
            return WorkshopBrowsePage.FromLegacyPage(
                page,
                backend: WorkshopSearchBackend.LegacyGateway,
                downgradeNotice: notice,
                downgradeReasons: reasons);
        }
    }

    Task<WorkshopDetailsLookupResult> QueryByIdsAsync(
        IReadOnlyList<ulong> ids,
        bool expandCollections,
        IProgress<string>? progress,
        CancellationToken ct);

    Task<byte[]?> DownloadPreviewBytesAsync(string previewUrl, CancellationToken ct);

    Task<DecodedImageBuffer?> DecodeImageBytesAsync(byte[] encodedBytes, CancellationToken ct);

    Task<WorkshopSubscribeResult> SubscribeAsync(
        IReadOnlyList<ulong> ids,
        bool expandCollections,
        bool triggerDownload,
        IProgress<int>? progress,
        CancellationToken ct);

    bool IsLocallyInstalled(ulong workshopId);

    string? GetCachedAuthorName(ulong ownerSteamId);
}

internal enum ScreenshotCardSearchState
{
    Pending,
    Searching,
    Completed,
    Failed
}

internal sealed class ScreenshotSourceCard
{
    public required string Key { get; init; }
    public required int BatchNumber { get; init; }
    public required int CardIndexInBatch { get; init; }
    public required string SourceLabel { get; init; }
    public required PixelRect CoverRect { get; init; }
    public required byte[] CoverBgra { get; init; }
    public required int CoverWidth { get; init; }
    public required int CoverHeight { get; init; }
    public required CoverVisualProfile? CoverProfile { get; init; }
    public required bool IsTruncated { get; init; }
    public required CleanedScreenshotTitle Analysis { get; set; }

    public string EditableQuery { get; set; } = "";
    public bool IsSkipped { get; set; }
    public ScreenshotCardSearchState SearchState { get; set; } = ScreenshotCardSearchState.Pending;
    public string? EffectiveQueryUsed { get; set; }
    public string? ErrorMessage { get; set; }
    public string? ReviewNote { get; set; }
    public ScreenshotMatchConfidence TopConfidence { get; set; } = ScreenshotMatchConfidence.None;
    public IReadOnlyList<RankedCandidateResult> Candidates { get; set; } = [];
    public ulong? SelectedCandidateId { get; set; }
    public int SearchVersion { get; set; }
}

internal sealed record ScreenshotSelectionSummary(
    int ActiveGroups,
    int SkippedGroups,
    int SelectedGroups,
    int UniqueSelectedCount,
    int AlreadyInstalledOrSubscribedCount,
    int NeedsReviewCount,
    ulong[] WillSubscribeIds,
    long EstimatedDownloadBytes,
    IReadOnlyDictionary<ulong, int> SelectionRefCounts)
{
    public int WillSubscribeCount => WillSubscribeIds.Length;
}

internal sealed class ScreenshotImportCoordinator
{
    private readonly IWorkshopSearchGateway _gateway;
    private readonly List<ScreenshotSourceCard> _cards = [];
    private readonly ConcurrentDictionary<string, IReadOnlyList<WorkshopRemoteItem>> _searchCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _searchCacheOrder = new();
    private readonly ConcurrentDictionary<ulong, WorkshopRemoteItem?> _idDetailCache = new();
    private readonly Queue<ulong> _idDetailCacheOrder = new();
    private readonly ConcurrentDictionary<ulong, byte[]?> _previewBytesCache = new();
    private readonly Queue<ulong> _previewBytesCacheOrder = new();
    private readonly ConcurrentDictionary<ulong, CoverVisualProfile?> _previewProfileCache = new();
    private readonly Queue<ulong> _previewProfileCacheOrder = new();
    private readonly object _cacheGate = new();
    private const int MaxSearchCacheEntries = 64;
    private const int MaxIdDetailCacheEntries = 256;
    private const int MaxPreviewBytesCacheEntries = 80;
    private const int MaxPreviewProfileCacheEntries = 256;
    private readonly SemaphoreSlim _previewDownloadGate = new(6);
    private readonly HashSet<ulong> _subscribedThisSession = new();
    private WorkshopCandidateFilter _activeFilter = WorkshopCandidateFilter.Default;
    private int _batchCounter;
    private int _cardCounter;

    public ScreenshotImportCoordinator(IWorkshopSearchGateway gateway)
    {
        _gateway = gateway;
    }

    public IReadOnlyList<ScreenshotSourceCard> Cards => _cards;
    public int BatchCount => _batchCounter;
    public WorkshopCandidateFilter ActiveFilter => _activeFilter;

    public void SetFilter(WorkshopCandidateFilter filter)
    {
        _activeFilter = filter ?? WorkshopCandidateFilter.Default;
        // Automatically deselect any item that violates the tightened type or file-size limit
        foreach (var card in _cards)
        {
            if (card.SelectedCandidateId is not { } selId) continue;
            var chosen = card.Candidates.FirstOrDefault(c => c.Item.Id == selId);
            if (chosen is not null && !_activeFilter.Allows(chosen.Item))
                card.SelectedCandidateId = null;
        }
    }

    public bool TryGetCachedPreviewBytes(ulong workshopId, out byte[]? bytes) =>
        _previewBytesCache.TryGetValue(workshopId, out bytes);

    public IReadOnlyList<ScreenshotSourceCard> AppendRecognizedBatch(
        string sourceLabel,
        IReadOnlyList<(DetectedScreenshotCard Card, byte[] CoverBgra, CleanedScreenshotTitle Analysis)> recognizedCards)
    {
        int batchNum = ++_batchCounter;
        var added = new List<ScreenshotSourceCard>(recognizedCards.Count);
        for (int i = 0; i < recognizedCards.Count; i++)
        {
            var (card, coverBgra, analysis) = recognizedCards[i];
            var profile = coverBgra.Length >= card.CoverRect.Width * card.CoverRect.Height * 4
                ? ScreenshotVisualScorer.CreateProfile(coverBgra, card.CoverRect.Width, card.CoverRect.Height)
                : null;

            string defaultQuery = analysis.DetectedWorkshopIds.Length > 0
                && analysis.IdSource is ScreenshotIdSourceKind.ExplicitWorkshopUrl or ScreenshotIdSourceKind.ExplicitLabeledId
                ? string.Join(" ", analysis.DetectedWorkshopIds.Select(id => id.ToString(CultureInfo.InvariantCulture)))
                : analysis.CleanedQuery;

            var entry = new ScreenshotSourceCard
            {
                Key = $"b{batchNum}-c{++_cardCounter}",
                BatchNumber = batchNum,
                CardIndexInBatch = i + 1,
                SourceLabel = sourceLabel,
                CoverRect = card.CoverRect,
                CoverBgra = coverBgra,
                CoverWidth = card.CoverRect.Width,
                CoverHeight = card.CoverRect.Height,
                CoverProfile = profile,
                IsTruncated = card.IsTruncated,
                Analysis = analysis,
                EditableQuery = defaultQuery,
                IsSkipped = false,
                ReviewNote = analysis.SuitabilityReason
            };
            _cards.Add(entry);
            added.Add(entry);
        }
        return added;
    }

    public void ClearAll()
    {
        _cards.Clear();
        _batchCounter = 0;
        _cardCounter = 0;
        lock (_cacheGate)
        {
            _searchCache.Clear();
            _searchCacheOrder.Clear();
            _idDetailCache.Clear();
            _idDetailCacheOrder.Clear();
            _previewBytesCache.Clear();
            _previewBytesCacheOrder.Clear();
            _previewProfileCache.Clear();
            _previewProfileCacheOrder.Clear();
        }
    }

    private void CacheSearch(string key, IReadOnlyList<WorkshopRemoteItem> value) =>
        SetBounded(_searchCache, _searchCacheOrder, MaxSearchCacheEntries, key, value);

    private void CacheIdDetail(ulong id, WorkshopRemoteItem? value) =>
        SetBounded(_idDetailCache, _idDetailCacheOrder, MaxIdDetailCacheEntries, id, value);

    private void CachePreviewBytes(ulong id, byte[]? value) =>
        SetBounded(_previewBytesCache, _previewBytesCacheOrder, MaxPreviewBytesCacheEntries, id, value);

    private void CachePreviewProfile(ulong id, CoverVisualProfile? value) =>
        SetBounded(_previewProfileCache, _previewProfileCacheOrder, MaxPreviewProfileCacheEntries, id, value);

    private void SetBounded<TKey, TValue>(
        ConcurrentDictionary<TKey, TValue> dict,
        Queue<TKey> order,
        int maxEntries,
        TKey key,
        TValue value) where TKey : notnull
    {
        lock (_cacheGate)
        {
            bool existed = dict.ContainsKey(key);
            dict[key] = value;
            if (!existed)
            {
                order.Enqueue(key);
                while (order.Count > maxEntries)
                {
                    var oldest = order.Dequeue();
                    dict.TryRemove(oldest, out _);
                }
            }
        }
    }

    public void RemoveCard(string cardKey)
    {
        int idx = _cards.FindIndex(c => c.Key == cardKey);
        if (idx >= 0) _cards.RemoveAt(idx);
    }

    public void UpdateEditableQuery(ScreenshotSourceCard card, string newQuery)
    {
        card.EditableQuery = (newQuery ?? "").Trim();
        // Re-analyze user-edited text so newly pasted Workshop URL/IDs or cleaned titles take effect immediately
        var updated = ScreenshotTitleCleaner.Analyze(card.EditableQuery, card.IsTruncated);
        if (updated.DetectedWorkshopIds.Length > 0
            && updated.IdSource is ScreenshotIdSourceKind.ExplicitWorkshopUrl or ScreenshotIdSourceKind.ExplicitLabeledId)
        {
            card.Analysis = updated with { RawText = card.Analysis.RawText };
        }
        else if (card.Analysis.Suitability == ScreenshotCardSuitability.ImageOnlyNoTitle && card.EditableQuery.Length > 0)
        {
            card.Analysis = updated with { RawText = card.Analysis.RawText };
            card.ReviewNote = null;
        }
    }

    public void SelectCandidate(ScreenshotSourceCard card, ulong? candidateId)
    {
        if (candidateId is null)
        {
            card.SelectedCandidateId = null;
            return;
        }
        // Only allow selecting an existing eligible candidate in this source card's group (max 1 per group)
        var chosen = card.Candidates.FirstOrDefault(c => c.Item.Id == candidateId.Value);
        if (chosen is not null && _activeFilter.Allows(chosen.Item))
            card.SelectedCandidateId = candidateId.Value;
    }

    public int SelectAllHighConfidence()
    {
        int selected = 0;
        foreach (var card in _cards)
        {
            if (card.IsSkipped || card.Candidates.Count == 0) continue;
            var best = card.Candidates[0];
            if (best.Confidence != ScreenshotMatchConfidence.High) continue;
            if (IsInstalledOrSubscribed(best.Item)) continue;
            if (!_activeFilter.Allows(best.Item)) continue;
            card.SelectedCandidateId = best.Item.Id;
            selected++;
        }
        return selected;
    }

    public void ClearSelections()
    {
        foreach (var card in _cards)
            card.SelectedCandidateId = null;
    }

    public bool IsInstalledOrSubscribed(WorkshopRemoteItem item) =>
        _gateway.IsLocallyInstalled(item.Id) || item.IsSubscribedOnSteam || item.IsInstalledOnSteam || _subscribedThisSession.Contains(item.Id);

    public ScreenshotSelectionSummary BuildSummary()
    {
        int active = 0;
        int skipped = 0;
        int selectedGroups = 0;
        int needsReview = 0;
        var refCounts = new Dictionary<ulong, int>();
        var selectedItemById = new Dictionary<ulong, WorkshopRemoteItem>();
        var alreadyOwnedIds = new HashSet<ulong>();

        foreach (var card in _cards)
        {
            if (card.IsSkipped)
            {
                skipped++;
                continue;
            }
            active++;

            if (card.SelectedCandidateId is { } selId)
            {
                var chosen = card.Candidates.FirstOrDefault(c => c.Item.Id == selId);
                if (chosen is not null)
                {
                    selectedGroups++;
                    refCounts[selId] = refCounts.GetValueOrDefault(selId) + 1;
                    selectedItemById[selId] = chosen.Item;
                    if (IsInstalledOrSubscribed(chosen.Item))
                        alreadyOwnedIds.Add(selId);
                    continue;
                }
            }

            // Not selected: count as already owned if top high-confidence item is already installed/subscribed; otherwise needs review
            if (card.Candidates.Count > 0 && card.Candidates[0].Confidence == ScreenshotMatchConfidence.High
                && IsInstalledOrSubscribed(card.Candidates[0].Item))
            {
                alreadyOwnedIds.Add(card.Candidates[0].Item.Id);
            }
            else if (card.SearchState != ScreenshotCardSearchState.Pending
                     || card.Analysis.Suitability is ScreenshotCardSuitability.ReviewShowcaseOrCollection
                         or ScreenshotCardSuitability.TruncatedOrIncomplete
                         or ScreenshotCardSuitability.ImageOnlyNoTitle)
            {
                needsReview++;
            }
        }

        var willSubscribe = new List<ulong>();
        long totalBytes = 0;
        foreach (var (id, item) in selectedItemById)
        {
            if (IsInstalledOrSubscribed(item) || !_activeFilter.Allows(item)) continue;
            willSubscribe.Add(id);
            totalBytes += Math.Max(0L, item.FileSizeBytes);
        }

        return new ScreenshotSelectionSummary(
            ActiveGroups: active,
            SkippedGroups: skipped,
            SelectedGroups: selectedGroups,
            UniqueSelectedCount: selectedItemById.Count,
            AlreadyInstalledOrSubscribedCount: alreadyOwnedIds.Count,
            NeedsReviewCount: needsReview,
            WillSubscribeIds: willSubscribe.ToArray(),
            EstimatedDownloadBytes: totalBytes,
            SelectionRefCounts: refCounts);
    }

    public async Task SearchCardsAsync(
        IReadOnlyList<ScreenshotSourceCard> targetCards,
        WorkshopSearchSort sort,
        string? requiredTypeTag,
        WallpaperRatingFilter ratingFilter,
        int maxCandidatesPerCard,
        IProgress<string>? progress,
        Action<ScreenshotSourceCard>? onCardUpdated,
        CancellationToken ct)
    {
        var activeTargets = targetCards.Where(c => !c.IsSkipped).ToArray();
        if (activeTargets.Length == 0) return;

        // Pre-warm all unique primary title queries in a single Steam session to avoid repeated SteamAPI init/shutdown overhead
        int fetchLimit = Math.Clamp(Math.Max(maxCandidatesPerCard * 2, 10), 6, 15);
        var uncachedTerms = new List<string>();
        var uncachedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var card in activeTargets)
        {
            string q = (card.EditableQuery ?? "").Trim();
            if (q.Length == 0) continue;
            var eff = ScreenshotTitleCleaner.Analyze(q, card.IsTruncated);
            if (eff.DetectedWorkshopIds.Length > 0
                && eff.IdSource is ScreenshotIdSourceKind.ExplicitWorkshopUrl or ScreenshotIdSourceKind.ExplicitLabeledId)
                continue;
            string cacheKey = BuildSearchCacheKey(q, sort, requiredTypeTag, ratingFilter);
            if (!_searchCache.ContainsKey(cacheKey) && uncachedSet.Add(q))
                uncachedTerms.Add(q);
        }

        if (uncachedTerms.Count > 1)
        {
            progress?.Report(UiText.Format($"正在批量向 Steam 查询 {uncachedTerms.Count} 个不重复标题…"));
            var batchMap = await _gateway.BatchSearchGroupedAsync(
                uncachedTerms, fetchLimit, sort, requiredTypeTag, ratingFilter, progress, ct);
            foreach (var (term, items) in batchMap)
            {
                string cacheKey = BuildSearchCacheKey(term, sort, requiredTypeTag, ratingFilter);
                CacheSearch(cacheKey, items);
                foreach (var item in items) CacheIdDetail(item.Id, item);
            }
        }

        int total = activeTargets.Length;
        for (int i = 0; i < total; i++)
        {
            ct.ThrowIfCancellationRequested();
            var card = activeTargets[i];
            int step = i + 1;
            progress?.Report(UiText.Format($"正在比对封面与排序 {step} / {total}…"));
            await SearchSingleCardAsync(card, sort, requiredTypeTag, ratingFilter, maxCandidatesPerCard, ct);
            onCardUpdated?.Invoke(card);
        }
    }

    public async Task SearchSingleCardAsync(
        ScreenshotSourceCard card,
        WorkshopSearchSort sort,
        string? requiredTypeTag,
        WallpaperRatingFilter ratingFilter,
        int maxCandidatesPerCard,
        CancellationToken ct)
    {
        if (card.IsSkipped) return;
        int version = ++card.SearchVersion;
        card.SearchState = ScreenshotCardSearchState.Searching;
        card.ErrorMessage = null;

        try
        {
            ct.ThrowIfCancellationRequested();
            string manualQuery = (card.EditableQuery ?? "").Trim();
            var effectiveAnalysis = string.Equals(manualQuery, card.Analysis.CleanedQuery, StringComparison.Ordinal)
                ? card.Analysis
                : ScreenshotTitleCleaner.Analyze(manualQuery, card.IsTruncated) with
                {
                    RawText = card.Analysis.RawText,
                    ExtractedSpecs = card.Analysis.ExtractedSpecs
                };

            var collected = new List<WorkshopRemoteItem>();
            var collectedIds = new HashSet<ulong>();
            var exactMatchedIds = new HashSet<ulong>();
            string? usedQuery = null;

            // 1. Exact Workshop IDs first (URL, explicit label, or OCR candidate validated by Steam consumerApp==431960)
            ulong[] idCandidates = effectiveAnalysis.DetectedWorkshopIds.Length > 0
                ? effectiveAnalysis.DetectedWorkshopIds
                : card.Analysis.DetectedWorkshopIds;

            if (idCandidates.Length > 0)
            {
                bool expandCollections = effectiveAnalysis.IdSource == ScreenshotIdSourceKind.ExplicitWorkshopUrl;
                var foundById = await QueryIdsWithCacheAsync(idCandidates, expandCollections, ct);
                foreach (var item in foundById)
                {
                    if (collectedIds.Add(item.Id))
                    {
                        collected.Add(item);
                        exactMatchedIds.Add(item.Id);
                    }
                }
                if (foundById.Count > 0)
                    usedQuery = string.Join(", ", idCandidates.Select(id => id.ToString(CultureInfo.InvariantCulture)));
            }

            // 2. Title search with multi-stage conservative fallback
            int evalCap = Math.Clamp(Math.Max(maxCandidatesPerCard * 2, 10), 6, 12);
            bool hasTitleQuery = !string.IsNullOrWhiteSpace(manualQuery)
                && !(exactMatchedIds.Count > 0 && effectiveAnalysis.IdSource is ScreenshotIdSourceKind.ExplicitWorkshopUrl or ScreenshotIdSourceKind.ExplicitLabeledId);

            var queryPlan = hasTitleQuery ? BuildQueryAttemptPlan(manualQuery, card.Analysis) : [];
            int nextFallbackIndex = 0;

            if (hasTitleQuery && collected.Count == 0 && queryPlan.Count > 0)
            {
                int maxInitialAttempts = Math.Min(3, queryPlan.Count);
                for (int attempt = 0; attempt < maxInitialAttempts; attempt++)
                {
                    ct.ThrowIfCancellationRequested();
                    string term = queryPlan[attempt];
                    nextFallbackIndex = attempt + 1;
                    var items = await SearchWithCacheAsync(term, sort, requiredTypeTag, ratingFilter, ct);
                    if (items.Count > 0)
                    {
                        usedQuery = term;
                        foreach (var item in items.Take(evalCap))
                        {
                            if (collectedIds.Add(item.Id))
                                collected.Add(item);
                        }
                        break;
                    }
                }
            }

            ct.ThrowIfCancellationRequested();
            if (card.SearchVersion != version) return; // Stale search result: never overwrite newer edit/search!

            if (collected.Count == 0)
            {
                card.Candidates = [];
                card.SelectedCandidateId = null;
                card.TopConfidence = ScreenshotMatchConfidence.None;
                card.EffectiveQueryUsed = usedQuery ?? manualQuery;
                card.ReviewNote = string.IsNullOrWhiteSpace(manualQuery) && idCandidates.Length == 0
                    ? UiText.Get("未识别到标题或工坊 ID，可手动输入关键词后点“重搜”或对比本地库预览")
                    : UiText.Get("工坊未返回匹配结果，可精简或修改搜索词后点击“重搜”");
                card.SearchState = ScreenshotCardSearchState.Completed;
                return;
            }

            // 3. Download & profile candidate previews in parallel (cached globally across all source cards!)
            var evalList = collected.Take(evalCap).ToList();
            var candProfiles = await LoadCandidateProfilesParallelAsync(card.CoverProfile, evalList, ct);

            if (card.SearchVersion != version) return;

            var ranking = ScreenshotVisualScorer.RankCandidates(
                effectiveAnalysis,
                card.CoverProfile,
                evalList,
                candProfiles,
                exactMatchedIds);

            // If primary query only yielded weak visual matches (e.g. Steam matched only "22 33" instead of full title),
            // try 1 fallback clause (like the main Chinese title) and merge before final ranking!
            if (hasTitleQuery
                && card.CoverProfile is not null
                && effectiveAnalysis.Suitability == ScreenshotCardSuitability.Normal
                && ranking.TopConfidence != ScreenshotMatchConfidence.High
                && (ranking.Candidates.Count == 0 || (ranking.Candidates[0].VisualScore ?? 0f) < 0.40f)
                && nextFallbackIndex < queryPlan.Count)
            {
                string fallbackTerm = queryPlan[nextFallbackIndex];
                if (!string.Equals(fallbackTerm, effectiveAnalysis.RawText, StringComparison.OrdinalIgnoreCase))
                {
                    ct.ThrowIfCancellationRequested();
                    var fbItems = await SearchWithCacheAsync(fallbackTerm, sort, requiredTypeTag, ratingFilter, ct);
                    var addedFb = new List<WorkshopRemoteItem>();
                    foreach (var item in fbItems.Take(8))
                    {
                        if (collectedIds.Add(item.Id))
                        {
                            collected.Add(item);
                            evalList.Add(item);
                            addedFb.Add(item);
                        }
                    }
                    if (addedFb.Count > 0)
                    {
                        var fbProfiles = await LoadCandidateProfilesParallelAsync(card.CoverProfile, addedFb, ct);
                        foreach (var (id, prof) in fbProfiles) candProfiles[id] = prof;
                        if (card.SearchVersion != version) return;
                        var mergedRanking = ScreenshotVisualScorer.RankCandidates(
                            effectiveAnalysis,
                            card.CoverProfile,
                            evalList,
                            candProfiles,
                            exactMatchedIds);
                        if (mergedRanking.Candidates.Count > 0
                            && (ranking.Candidates.Count == 0 || mergedRanking.Candidates[0].CombinedScore > ranking.Candidates[0].CombinedScore + 0.04f))
                        {
                            ranking = mergedRanking;
                            usedQuery = $"{usedQuery} + {fallbackTerm}";
                        }
                    }
                }
            }

            if (card.SearchVersion != version) return;

            card.Candidates = ranking.Candidates.Take(Math.Clamp(maxCandidatesPerCard, 3, 6)).ToArray();
            card.TopConfidence = ranking.TopConfidence;
            card.ReviewNote = ranking.ReviewNote;
            card.EffectiveQueryUsed = usedQuery ?? manualQuery;
            card.SearchState = ScreenshotCardSearchState.Completed;

            // 5. Preserve an existing user-confirmed selection if still present & allowed by active type/size filter;
            //    otherwise ONLY pre-select a genuinely High-confidence, allowed, non-installed, non-subscribed match (max 1 per group).
            var existingMatch = card.SelectedCandidateId is { } existingSel
                ? card.Candidates.FirstOrDefault(c => c.Item.Id == existingSel)
                : null;
            if (existingMatch is not null && _activeFilter.Allows(existingMatch.Item))
            {
                // Keep user's existing selection intact
            }
            else if (ranking.RecommendedCandidateId is { } recId)
            {
                var recItem = card.Candidates.FirstOrDefault(c => c.Item.Id == recId)?.Item;
                card.SelectedCandidateId = recItem is not null && !IsInstalledOrSubscribed(recItem) && _activeFilter.Allows(recItem)
                    ? recId
                    : null;
            }
            else
            {
                card.SelectedCandidateId = null;
            }
        }
        catch (OperationCanceledException)
        {
            if (card.SearchVersion == version)
                card.SearchState = card.Candidates.Count > 0 ? ScreenshotCardSearchState.Completed : ScreenshotCardSearchState.Pending;
            throw;
        }
        catch (Exception ex)
        {
            if (card.SearchVersion == version)
            {
                card.SearchState = ScreenshotCardSearchState.Failed;
                card.ErrorMessage = SanitizeErrorMessage(ex);
            }
        }
    }

    /// <summary>
    /// Explicit user-confirmed subscription submission. Never called automatically after recognition or search.
    /// Submits only deduplicated, valid, unsubscribed, uninstalled Workshop IDs.
    /// </summary>
    public async Task<WorkshopSubscribeResult> SubmitConfirmedSelectionAsync(
        IProgress<int>? progress,
        CancellationToken ct)
    {
        var summary = BuildSummary();
        if (summary.WillSubscribeIds.Length == 0)
        {
            return new WorkshopSubscribeResult(
                new HashSet<ulong>(),
                new HashSet<ulong>(),
                new HashSet<ulong>(),
                new HashSet<ulong>(),
                new HashSet<ulong>());
        }

        var result = await _gateway.SubscribeAsync(
            summary.WillSubscribeIds,
            expandCollections: false,
            triggerDownload: true,
            progress,
            ct);

        foreach (ulong id in result.Succeeded.Concat(result.AlreadySubscribed).Concat(result.DownloadTriggered))
            _subscribedThisSession.Add(id);

        return result;
    }

    public async Task<IReadOnlyList<(WallpaperInfo Wallpaper, float VisualScore)>> MatchAgainstLocalLibraryAsync(
        ScreenshotSourceCard card,
        IReadOnlyList<WallpaperInfo> localWallpapers,
        Func<string, CancellationToken, Task<DecodedImageBuffer?>> decodeLocalPreviewAsync,
        int maxMatches,
        CancellationToken ct)
    {
        if (card.CoverProfile is null || localWallpapers.Count == 0) return [];
        var matches = new ConcurrentBag<(WallpaperInfo Wallpaper, float VisualScore)>();
        var opts = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct };

        await Parallel.ForEachAsync(localWallpapers, opts, async (wp, token) =>
        {
            if (string.IsNullOrWhiteSpace(wp.PreviewPath)) return;
            var decoded = await decodeLocalPreviewAsync(wp.PreviewPath, token);
            if (decoded is null) return;
            var profile = ScreenshotVisualScorer.CreateProfile(decoded.BgraPixels, decoded.Width, decoded.Height);
            if (profile is null) return;
            var vis = ScreenshotVisualScorer.CompareCovers(card.CoverProfile, profile);
            if (vis.Score >= 0.65f || vis.PassedSimilarMatcher)
                matches.Add((wp, vis.Score));
        });

        return matches
            .OrderByDescending(m => m.VisualScore)
            .Take(Math.Clamp(maxMatches, 1, 10))
            .ToArray();
    }

    private static List<string> BuildQueryAttemptPlan(string manualQuery, CleanedScreenshotTitle originalAnalysis)
    {
        var plan = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? q)
        {
            string t = (q ?? "").Trim();
            if (t.Length > 0 && seen.Add(t)) plan.Add(t);
        }

        Add(manualQuery);
        // Only run automatic fallbacks if the user kept the auto-cleaned query (or if we can derive fallbacks from manual query)
        if (string.Equals(manualQuery, originalAnalysis.CleanedQuery, StringComparison.Ordinal))
        {
            foreach (string fb in originalAnalysis.FallbackQueries) Add(fb);
        }
        else
        {
            var reAnalyzed = ScreenshotTitleCleaner.Analyze(manualQuery);
            Add(reAnalyzed.CleanedQuery);
            foreach (string fb in reAnalyzed.FallbackQueries) Add(fb);
        }
        return plan;
    }

    private static string BuildSearchCacheKey(string term, WorkshopSearchSort sort, string? requiredTypeTag, WallpaperRatingFilter ratingFilter) =>
        $"{term}\n{(int)sort}\n{requiredTypeTag ?? ""}\n{(int)ratingFilter}";

    private async Task<Dictionary<ulong, CoverVisualProfile?>> LoadCandidateProfilesParallelAsync(
        CoverVisualProfile? sourceCover,
        IReadOnlyList<WorkshopRemoteItem> items,
        CancellationToken ct)
    {
        var result = new Dictionary<ulong, CoverVisualProfile?>();
        if (sourceCover is null || items.Count == 0) return result;

        var tasks = items.Select(async item =>
        {
            var prof = await GetCandidateCoverProfileAsync(item, ct);
            return (item.Id, prof);
        }).ToArray();

        var pairs = await Task.WhenAll(tasks);
        foreach (var (id, prof) in pairs)
            result[id] = prof;
        return result;
    }

    private async Task<IReadOnlyList<WorkshopRemoteItem>> SearchWithCacheAsync(
        string term,
        WorkshopSearchSort sort,
        string? requiredTypeTag,
        WallpaperRatingFilter ratingFilter,
        CancellationToken ct)
    {
        string cacheKey = BuildSearchCacheKey(term, sort, requiredTypeTag, ratingFilter);
        if (_searchCache.TryGetValue(cacheKey, out var cached))
            return cached;

        var page = await _gateway.SearchAsync(term, sort, requiredTypeTag, ratingFilter, page: 1, ct);
        CacheSearch(cacheKey, page.Items);
        foreach (var item in page.Items)
            CacheIdDetail(item.Id, item);
        return page.Items;
    }

    private async Task<IReadOnlyList<WorkshopRemoteItem>> QueryIdsWithCacheAsync(
        IReadOnlyList<ulong> ids,
        bool expandCollections,
        CancellationToken ct)
    {
        var missing = ids.Where(id => expandCollections || !_idDetailCache.ContainsKey(id)).Distinct().ToArray();
        if (missing.Length > 0)
        {
            var lookup = await _gateway.QueryByIdsAsync(missing, expandCollections, progress: null, ct);
            var returnedMap = lookup.Items.ToDictionary(i => i.Id);
            foreach (ulong reqId in missing)
            {
                if (returnedMap.TryGetValue(reqId, out var item))
                    CacheIdDetail(reqId, item);
                else if (!expandCollections)
                    CacheIdDetail(reqId, null);
            }
            if (expandCollections)
                return lookup.Items;
        }

        var list = new List<WorkshopRemoteItem>();
        foreach (ulong id in ids.Distinct())
        {
            if (_idDetailCache.TryGetValue(id, out var item) && item is not null)
                list.Add(item);
        }
        return list;
    }

    private async Task<CoverVisualProfile?> GetCandidateCoverProfileAsync(WorkshopRemoteItem item, CancellationToken ct)
    {
        if (_previewProfileCache.TryGetValue(item.Id, out var cachedProfile))
            return cachedProfile;

        if (string.IsNullOrWhiteSpace(item.PreviewUrl))
        {
            CachePreviewProfile(item.Id, null);
            return null;
        }

        string url = WorkshopSubscriptions.BuildCardPreviewUrl(item.PreviewUrl, 512);
        if (!_previewBytesCache.TryGetValue(item.Id, out byte[]? bytes))
        {
            await _previewDownloadGate.WaitAsync(ct);
            try
            {
                if (!_previewBytesCache.TryGetValue(item.Id, out bytes))
                {
                    bytes = await _gateway.DownloadPreviewBytesAsync(url, ct);
                    CachePreviewBytes(item.Id, bytes);
                }
            }
            finally
            {
                _previewDownloadGate.Release();
            }
        }

        if (bytes is null || bytes.Length == 0)
        {
            CachePreviewProfile(item.Id, null);
            return null;
        }

        var decoded = await _gateway.DecodeImageBytesAsync(bytes, ct);
        var profile = decoded is not null
            ? ScreenshotVisualScorer.CreateProfile(decoded.BgraPixels, decoded.Width, decoded.Height)
            : null;
        CachePreviewProfile(item.Id, profile);
        return profile;
    }

    private static string SanitizeErrorMessage(Exception ex)
    {
        var diag = WorkshopDiagnostics.Classify(ex);
        string msg = diag.FormatCompactLine();
        return msg.Length > 140 ? msg[..137] + "…" : msg;
    }
}
