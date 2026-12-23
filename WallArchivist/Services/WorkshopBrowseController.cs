using System.Net;
using System.Net.Http;

namespace WallArchivist.Services;

/// <summary>
/// Resolved local/queue ownership state for a Workshop browse item, computed in O(1).
/// </summary>
internal enum WorkshopItemOwnershipState
{
    NotSubscribed,
    InstalledLocally,
    SubscribedPending,
    Queued,
    Downloading,
    Failed
}

/// <summary>
/// Lightweight queue status projected into <see cref="WorkshopBrowseController"/> for O(1) badges.
/// </summary>
internal sealed record WorkshopQueueItemProjection(
    WorkshopItemOwnershipState State,
    double? ProgressPercent = null,
    string? FailureReason = null);

/// <summary>
/// View-ready item state combining Workshop metadata with O(1) ownership and selection flags.
/// </summary>
internal sealed record WorkshopBrowseItemState(
    WorkshopBrowseItem Item,
    WorkshopItemOwnershipState OwnershipState,
    double? DownloadProgressPercent = null,
    string? FailureReason = null,
    bool IsSelected = false);

/// <summary>
/// One navigation level in the Explore &lt;-&gt; AuthorPublished &lt;-&gt; CollectionChildren breadcrumb stack.
/// </summary>
internal sealed record WorkshopBreadcrumbEntry(
    WorkshopBrowseMode Mode,
    string Label,
    WorkshopSearchQuery Query,
    double ScrollOffsetHint = 0d,
    ulong AuthorSteamId = 0,
    ulong CollectionId = 0,
    string? AuthorName = null);

/// <summary>
/// Configuration options for <see cref="WorkshopBrowseController"/>.
/// </summary>
internal sealed record WorkshopBrowseControllerOptions
{
    public TimeSpan DebounceDelay { get; init; } = TimeSpan.FromMilliseconds(300);
    public int MaxCachedPages { get; init; } = 24;
    public TimeSpan PageCacheTtl { get; init; } = TimeSpan.FromMinutes(5);
    public int MaxAutoBackfillPages { get; init; } = 3;
    public bool AutoBackfillWhenClientFiltered { get; init; }
}

/// <summary>
/// Immutable snapshot of the active browse state suitable for WinUI binding or offline verification.
/// </summary>
internal sealed record WorkshopBrowseSnapshot(
    WorkshopSearchQuery CurrentQuery,
    IReadOnlyList<WorkshopBrowseItemState> Items,
    int RawPageCount,
    int VisibleCount,
    uint TotalMatching,
    uint Page,
    uint PageSize,
    uint TotalPages,
    bool HasPreviousPage,
    bool HasNextPage,
    string? NextCursor,
    WorkshopSearchBackend BackendSource,
    string? DowngradeNotice,
    WorkshopDowngradeReason DowngradeReasons,
    bool IsClientFiltered,
    string? ClientFilterNotice,
    int PagesFetchedForBackfill,
    bool IsLoading,
    bool IsFromCache,
    bool IsRateLimited,
    string? ErrorMessage,
    WallpaperRatingFilter ActiveRatingFilter,
    IReadOnlySet<ulong> SelectedIds,
    IReadOnlyList<WorkshopBreadcrumbEntry> Breadcrumbs,
    bool CanGoBack,
    bool CanGoForward,
    double ScrollOffsetHint,
    WorkshopPasteAnalysis? LastPasteAnalysis,
    bool HideLocallyInstalled,
    bool HideSteamSubscribed,
    WorkshopDiagnostic? LastDiagnostic = null);

/// <summary>
/// Pure-.NET Workshop browse controller (zero WinUI dependency, fully testable offline via
/// <see cref="IWorkshopBrowserGateway"/> and <see cref="TimeProvider"/>).
/// </summary>
internal sealed partial class WorkshopBrowseController : IDisposable
{
    private readonly IWorkshopBrowserGateway _gateway;
    private readonly TimeProvider _timeProvider;
    private readonly WorkshopBrowseControllerOptions _options;
    private readonly WorkshopPageLruCache _pageCache;
    private readonly ITimer _debounceTimer;
    private readonly object _gate = new();

    private readonly List<WorkshopBreadcrumbEntry> _backStack = [];
    private readonly List<WorkshopBreadcrumbEntry> _forwardStack = [];
    private readonly HashSet<ulong> _locallyInstalledIds = [];
    private readonly HashSet<ulong> _steamSubscribedIds = [];
    private readonly Dictionary<ulong, WorkshopQueueItemProjection> _queueStates = [];
    private readonly HashSet<ulong> _selectedIds = [];

    private WorkshopBreadcrumbEntry _currentEntry;
    private List<WorkshopBrowseItem> _rawItems = [];
    private List<WorkshopBrowseItemState> _visibleItems = [];

    private WallpaperRatingFilter _activeRatingFilter = WallpaperRatingFilter.Everyone;
    private WorkshopSearchQuery _currentQuery = new() { RatingFilter = WallpaperRatingFilter.Everyone };
    private WorkshopBrowsePage? _lastPageMeta;
    private int _rawPageCount;
    private int _pagesFetchedForBackfill;
    private bool _isLoading;
    private bool _isFromCache;
    private bool _isRateLimited;
    private bool _hideLocallyInstalled;
    private bool _hideSteamSubscribed;
    private bool _autoBackfillEnabled;
    private string? _errorMessage;
    private WorkshopDiagnostic? _lastDiagnostic;
    private string? _clientFilterNotice;
    private WorkshopPasteAnalysis? _lastPasteAnalysis;

    private string? _pendingDebouncedText;
    private CancellationTokenSource? _inFlightCts;
    private CancellationTokenSource? _prefetchCts;
    private long _requestEpoch;
    private volatile bool _disposed;

    public WorkshopBrowseController(
        IWorkshopBrowserGateway gateway,
        TimeProvider? timeProvider = null,
        WorkshopBrowseControllerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        _gateway = gateway;
        _timeProvider = timeProvider ?? TimeProvider.System;
        var baseOptions = options ?? new WorkshopBrowseControllerOptions();

        _options = baseOptions with
        {
            DebounceDelay = TimeSpan.FromMilliseconds(Math.Clamp(baseOptions.DebounceDelay.TotalMilliseconds, 0, 5000)),
            MaxCachedPages = Math.Max(1, baseOptions.MaxCachedPages),
            MaxAutoBackfillPages = Math.Clamp(baseOptions.MaxAutoBackfillPages, 0, 3)
        };
        _autoBackfillEnabled = _options.AutoBackfillWhenClientFiltered;
        _pageCache = new WorkshopPageLruCache(_options.MaxCachedPages, _options.PageCacheTtl, _timeProvider);
        _currentEntry = new WorkshopBreadcrumbEntry(WorkshopBrowseMode.Items, "Explore", _currentQuery);
        _debounceTimer = _timeProvider.CreateTimer(OnDebounceTimerFired, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public event Action<WorkshopBrowseSnapshot>? StateChanged;
    public event Action<IReadOnlyCollection<ulong>>? ItemsHiddenByRating;
    public event Action<WorkshopPasteAnalysis>? PasteRouted;

    public WallpaperRatingFilter ActiveRatingFilter
    {
        get { lock (_gate) return _activeRatingFilter; }
    }

    public int CachedPageCount => _pageCache.Count;

    public WorkshopBrowseSnapshot GetSnapshot()
    {
        lock (_gate) return BuildSnapshotLocked();
    }

    public void SetAutoBackfillEnabled(bool enabled)
    {
        lock (_gate) _autoBackfillEnabled = enabled;
    }

    /// <summary>
    /// Schedules a debounced keyword query (default 300ms) while cancelling any stale request immediately.
    /// </summary>
    public void ScheduleSearchTextChange(string? rawInput)
    {
        ThrowIfDisposed();
        bool wasLoading = CancelActiveRequest();

        lock (_gate)
        {
            _pendingDebouncedText = rawInput ?? "";
            _debounceTimer.Change(_options.DebounceDelay, Timeout.InfiniteTimeSpan);
        }

        if (wasLoading) RaiseStateChanged();
    }

    /// <summary>
    /// Executes an explicit query immediately, cancelling any previous in-flight request and guarding
    /// against out-of-order completions using <c>_requestEpoch</c>.
    /// </summary>
    public Task ExecuteQueryAsync(
        WorkshopSearchQuery query,
        bool pushBreadcrumb = false,
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ThrowIfDisposed();
        StopDebounceTimer();

        WorkshopSearchQuery effectiveQuery;
        lock (_gate)
        {
            effectiveQuery = query with { RatingFilter = _activeRatingFilter, Page = query.NormalizedPage };
            if (pushBreadcrumb)
            {
                PushCurrentEntryLocked();
                _forwardStack.Clear();
            }

            _currentQuery = effectiveQuery;
            _currentEntry = _currentEntry with
            {
                Mode = effectiveQuery.Mode,
                AuthorSteamId = effectiveQuery.AuthorSteamId,
                CollectionId = effectiveQuery.CollectionId,
                Query = effectiveQuery
            };
        }

        return RunQueryCoreAsync(effectiveQuery, forceRefresh, restoreScrollHint: 0d, isNavigationRestore: false, ct);
    }

    /// <summary>
    /// Updates the active rating filter and IMMEDIATELY purges newly disallowed items, cancels
    /// in-flight/prefetch requests carrying broader ratings, and evicts disallowed LRU pages.
    /// </summary>
    public IReadOnlyCollection<ulong> SetRatingFilter(WallpaperRatingFilter newFilter)
    {
        ThrowIfDisposed();
        var clamped = newFilter & WallpaperRatingFilter.All;
        List<ulong> hiddenIds = [];

        lock (_gate)
        {
            var previous = _activeRatingFilter;
            _activeRatingFilter = clamped;
            _currentQuery = _currentQuery with { RatingFilter = clamped };
            _currentEntry = _currentEntry with { Query = _currentQuery };

            bool revokedAny = (previous & ~clamped) != 0;
            if (revokedAny)
            {
                // Cancel any in-flight main/prefetch fetches that might carry revoked ratings.
                Interlocked.Increment(ref _requestEpoch);
                CancelAndDispose(ref _inFlightCts);
                CancelAndDispose(ref _prefetchCts);
                _isLoading = false;

                for (int i = _rawItems.Count - 1; i >= 0; i--)
                {
                    var item = _rawItems[i];
                    if (!clamped.Allows(item.Item.Rating))
                    {
                        hiddenIds.Add(item.Id);
                        _selectedIds.Remove(item.Id);
                        _rawItems.RemoveAt(i);
                    }
                }
                _pageCache.EvictDisallowedRatings(clamped);
            }

            RebuildVisibleItemsLocked();
        }

        if (hiddenIds.Count > 0)
            ItemsHiddenByRating?.Invoke(hiddenIds);

        RaiseStateChanged();
        return hiddenIds;
    }

    /// <summary>
    /// One-click safe reset returning strictly to <see cref="WallpaperRatingFilter.Everyone"/> (G-only).
    /// </summary>
    public IReadOnlyCollection<ulong> ResetToSafeEveryoneOnly() =>
        SetRatingFilter(WallpaperRatingFilter.Everyone);

    public void SetLocallyInstalledIds(IEnumerable<ulong> installedIds)
    {
        ArgumentNullException.ThrowIfNull(installedIds);
        lock (_gate)
        {
            _locallyInstalledIds.Clear();
            foreach (ulong id in installedIds)
                if (id != 0) _locallyInstalledIds.Add(id);
            RebuildVisibleItemsLocked();
        }
        RaiseStateChanged();
    }

    public void SetSteamSubscribedIds(IEnumerable<ulong> subscribedIds)
    {
        ArgumentNullException.ThrowIfNull(subscribedIds);
        lock (_gate)
        {
            _steamSubscribedIds.Clear();
            foreach (ulong id in subscribedIds)
                if (id != 0) _steamSubscribedIds.Add(id);
            RebuildVisibleItemsLocked();
        }
        RaiseStateChanged();
    }

    public void UpdateQueueStates(IReadOnlyDictionary<ulong, WorkshopQueueItemProjection> queueStates)
    {
        ArgumentNullException.ThrowIfNull(queueStates);
        lock (_gate)
        {
            _queueStates.Clear();
            foreach (var (id, proj) in queueStates)
                if (id != 0) _queueStates[id] = proj;
            RebuildVisibleItemsLocked();
        }
        RaiseStateChanged();
    }

    public void SetHideFilters(bool hideLocallyInstalled, bool hideSteamSubscribed)
    {
        lock (_gate)
        {
            if (_hideLocallyInstalled == hideLocallyInstalled && _hideSteamSubscribed == hideSteamSubscribed)
                return;
            _hideLocallyInstalled = hideLocallyInstalled;
            _hideSteamSubscribed = hideSteamSubscribed;
            RebuildVisibleItemsLocked();
        }
        RaiseStateChanged();
    }

    public void SetFileSizeFilter(WorkshopFileSizeFilter? fileSize)
    {
        lock (_gate)
        {
            _currentQuery = _currentQuery with { FileSize = fileSize };
            _currentEntry = _currentEntry with { Query = _currentQuery };
            RebuildVisibleItemsLocked();
        }
        RaiseStateChanged();
    }

    public void ToggleSelect(ulong workshopId)
    {
        if (workshopId == 0) return;
        lock (_gate)
        {
            if (!_selectedIds.Remove(workshopId) && _visibleItems.Any(v => v.Item.Id == workshopId))
                _selectedIds.Add(workshopId);
            RebuildVisibleItemsLocked();
        }
        RaiseStateChanged();
    }

    public int SelectAllCompliantUnsubscribed()
    {
        int count;
        lock (_gate)
        {
            _selectedIds.Clear();
            foreach (var itemState in _visibleItems)
            {
                if (itemState.OwnershipState == WorkshopItemOwnershipState.NotSubscribed)
                    _selectedIds.Add(itemState.Item.Id);
            }
            count = _selectedIds.Count;
            RebuildVisibleItemsLocked();
        }
        RaiseStateChanged();
        return count;
    }

    public void ClearSelection()
    {
        lock (_gate)
        {
            if (_selectedIds.Count == 0) return;
            _selectedIds.Clear();
            RebuildVisibleItemsLocked();
        }
        RaiseStateChanged();
    }

    public WorkshopItemOwnershipState ResolveOwnershipState(WorkshopBrowseItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        lock (_gate) return ResolveOwnershipLocked(item).State;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _debounceTimer.Dispose();
        lock (_gate)
        {
            Interlocked.Increment(ref _requestEpoch);
            CancelAndDispose(ref _inFlightCts);
            CancelAndDispose(ref _prefetchCts);
            _rawItems.Clear();
            _visibleItems.Clear();
            _selectedIds.Clear();
        }
        _pageCache.Clear();
    }

    private async Task RunQueryCoreAsync(
        WorkshopSearchQuery query,
        bool forceRefresh,
        double restoreScrollHint,
        bool isNavigationRestore,
        CancellationToken externalCt)
    {
        if (_disposed) return;

        if (!forceRefresh && _pageCache.TryGet(query, out var cachedPage))
        {
            long cacheEpoch = StartNewEpoch(externalCt, out var cacheCts);
            try
            {
                if (cacheCts.IsCancellationRequested) return;
                ApplyPageResult(query, cachedPage, fromCache: true, extraPagesFetched: 0, restoreScrollHint, isNavigationRestore, cacheEpoch);
                return;
            }
            finally { ReleaseEpochCts(cacheCts); }
        }

        long epoch = StartNewEpoch(externalCt, out var requestCts);
        lock (_gate)
        {
            _isLoading = true;
            _errorMessage = null;
            _lastDiagnostic = null;
            _isRateLimited = false;
        }
        RaiseStateChanged();

        try
        {
            var page = await FetchPageFromGatewayAsync(query, requestCts.Token).ConfigureAwait(false);
            if (!TryCachePageIfAllowed(query, page, epoch, requestCts.Token))
                return;

            var aggregatedItems = new List<WorkshopBrowseItem>(page.Items);
            var seenIds = new HashSet<ulong>(page.Items.Select(static i => i.Id));
            int extraPagesFetched = 0;

            bool shouldBackfill;
            lock (_gate) shouldBackfill = _autoBackfillEnabled && IsClientFilteringActiveLocked(query);

            if (shouldBackfill && _options.MaxAutoBackfillPages > 0)
            {
                uint targetCount = page.EffectivePageSize;
                var cursorPage = page;
                while (CountPassingClientFilters(aggregatedItems, query) < targetCount
                    && extraPagesFetched < _options.MaxAutoBackfillPages
                    && cursorPage.HasNextPage
                    && !requestCts.IsCancellationRequested
                    && epoch == Volatile.Read(ref _requestEpoch))
                {
                    var nextQuery = !string.IsNullOrEmpty(cursorPage.NextCursor)
                        ? query with { Page = cursorPage.Page + 1u, Cursor = cursorPage.NextCursor }
                        : query with { Page = cursorPage.Page + 1u, Cursor = null };

                    if (!_pageCache.TryGet(nextQuery, out var extraPage))
                    {
                        extraPage = await FetchPageFromGatewayAsync(nextQuery, requestCts.Token).ConfigureAwait(false);
                        if (!TryCachePageIfAllowed(nextQuery, extraPage, epoch, requestCts.Token))
                            return;
                    }

                    extraPagesFetched++;
                    foreach (var extra in extraPage.Items)
                        if (seenIds.Add(extra.Id)) aggregatedItems.Add(extra);
                    cursorPage = extraPage;
                }

                if (extraPagesFetched > 0)
                {
                    page = page with
                    {
                        Items = aggregatedItems,
                        NextCursor = cursorPage.NextCursor,
                        UnfilteredPageItemCount = (uint)aggregatedItems.Count
                    };
                }
            }

            if (_disposed || requestCts.IsCancellationRequested || epoch != Volatile.Read(ref _requestEpoch))
                return;

            ApplyPageResult(query, page, fromCache: false, extraPagesFetched, restoreScrollHint, isNavigationRestore, epoch);
        }
        catch (OperationCanceledException)
        {
            if (epoch == Volatile.Read(ref _requestEpoch) && !_disposed)
            {
                lock (_gate) _isLoading = false;
                RaiseStateChanged();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_disposed || epoch != Volatile.Read(ref _requestEpoch))
                return;

            var diag = WorkshopDiagnostics.Classify(ex, hasUserApiKey: query.ApiKeyOptions is { IsEnabled: true });
            bool isRateLimit = diag.Code == WorkshopErrorCodes.WorkshopRateLimited || IsRateLimitException(ex);
            if (_pageCache.TryGet(query, out var stalePage, allowExpired: true))
            {
                string fallbackNotice = isRateLimit
                    ? "Rate limited (HTTP 429); displaying cached session page."
                    : "Offline or backend error; displaying cached session page.";
                var decorated = stalePage with
                {
                    BackendSource = WorkshopSearchBackend.SessionCache,
                    DowngradeNotice = string.IsNullOrWhiteSpace(stalePage.DowngradeNotice)
                        ? fallbackNotice
                        : $"{stalePage.DowngradeNotice} {fallbackNotice}"
                };
                ApplyPageResult(query, decorated, fromCache: true, extraPagesFetched: 0, restoreScrollHint, isNavigationRestore, epoch, isRateLimit);
                return;
            }

            lock (_gate)
            {
                _isLoading = false;
                _isRateLimited = isRateLimit;
                _lastDiagnostic = diag;
                _errorMessage = diag.FormatCompactLine();
            }
            RaiseStateChanged();
        }
        finally { ReleaseEpochCts(requestCts); }
    }

    private bool TryCachePageIfAllowed(WorkshopSearchQuery query, WorkshopBrowsePage page, long epoch, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_disposed || ct.IsCancellationRequested || epoch != Volatile.Read(ref _requestEpoch))
                return false;
            if ((query.RatingFilter & ~_activeRatingFilter) != 0)
                return false;
            _pageCache.Put(query, page);
            return true;
        }
    }

    private Task<WorkshopBrowsePage> FetchPageFromGatewayAsync(WorkshopSearchQuery query, CancellationToken ct) =>
        query.Mode switch
        {
            WorkshopBrowseMode.Collections => _gateway.BrowseCollectionsAsync(query, ct),
            WorkshopBrowseMode.CollectionChildren when query.CollectionId != 0 =>
                _gateway.GetCollectionChildrenAsync(query.CollectionId, query.NormalizedPage, query.RatingFilter, ct),
            WorkshopBrowseMode.AuthorPublished when query.AuthorSteamId != 0 =>
                _gateway.GetAuthorPublishedAsync(query.AuthorSteamId, query, ct),
            _ => _gateway.BrowseAsync(query, ct)
        };

    private void ApplyPageResult(
        WorkshopSearchQuery query,
        WorkshopBrowsePage page,
        bool fromCache,
        int extraPagesFetched,
        double restoreScrollHint,
        bool isNavigationRestore,
        long epoch,
        bool isRateLimited = false)
    {
        lock (_gate)
        {
            if (_disposed || epoch != Volatile.Read(ref _requestEpoch))
                return;

            var safeItems = page.Items.Where(i => _activeRatingFilter.Allows(i.Item.Rating)).ToList();
            _currentQuery = query with { RatingFilter = _activeRatingFilter };
            _currentEntry = _currentEntry with
            {
                Query = _currentQuery,
                ScrollOffsetHint = isNavigationRestore ? restoreScrollHint : 0d
            };
            _rawItems = safeItems;
            _rawPageCount = (int)(page.UnfilteredPageItemCount ?? (uint)page.Items.Count);
            _lastPageMeta = page;
            _pagesFetchedForBackfill = extraPagesFetched;
            _isLoading = false;
            _isFromCache = fromCache;
            _isRateLimited = isRateLimited;
            _errorMessage = null;
            _lastDiagnostic = null;
            _selectedIds.Clear();

            RebuildVisibleItemsLocked();
        }
        RaiseStateChanged();
    }

    private int CountPassingClientFilters(IReadOnlyList<WorkshopBrowseItem> items, WorkshopSearchQuery query)
    {
        lock (_gate)
        {
            int count = 0;
            foreach (var item in items)
                if (PassesClientFiltersLocked(item, query)) count++;
            return count;
        }
    }

    private bool PassesClientFiltersLocked(WorkshopBrowseItem item, WorkshopSearchQuery query)
    {
        if (!_activeRatingFilter.Allows(item.Item.Rating)) return false;
        if (query.FileSize is { IsRestricted: true } fs && !fs.Matches(item.Item.FileSizeBytes)) return false;

        if (_hideLocallyInstalled || _hideSteamSubscribed)
        {
            var ownership = ResolveOwnershipLocked(item).State;
            if (_hideLocallyInstalled && ownership == WorkshopItemOwnershipState.InstalledLocally) return false;
            if (_hideSteamSubscribed && ownership is WorkshopItemOwnershipState.SubscribedPending or WorkshopItemOwnershipState.InstalledLocally) return false;
        }
        return true;
    }

    private bool IsClientFilteringActiveLocked(WorkshopSearchQuery query) =>
        (query.FileSize is { IsRestricted: true }) || _hideLocallyInstalled || _hideSteamSubscribed;

    private void RebuildVisibleItemsLocked()
    {
        var visible = new List<WorkshopBrowseItemState>(_rawItems.Count);
        foreach (var item in _rawItems)
        {
            if (!PassesClientFiltersLocked(item, _currentQuery))
            {
                _selectedIds.Remove(item.Id);
                continue;
            }

            var proj = ResolveOwnershipLocked(item);
            visible.Add(new WorkshopBrowseItemState(
                Item: item,
                OwnershipState: proj.State,
                DownloadProgressPercent: proj.ProgressPercent,
                FailureReason: proj.FailureReason,
                IsSelected: _selectedIds.Contains(item.Id)));
        }

        _visibleItems = visible;

        bool sizeFiltered = _currentQuery.FileSize is { IsRestricted: true };
        bool ownershipFiltered = _hideLocallyInstalled || _hideSteamSubscribed;
        if (sizeFiltered || ownershipFiltered || (_lastPageMeta?.IsClientFiltered == true))
        {
            uint totalMatching = _lastPageMeta?.TotalMatching ?? (uint)_rawPageCount;
            _clientFilterNotice = _pagesFetchedForBackfill > 0
                ? $"Client-side filter: {visible.Count} / {_rawPageCount} loaded (+{_pagesFetchedForBackfill} extra page(s); {totalMatching:N0} total matching on Workshop)."
                : $"Client-side filter: {visible.Count} / {_rawPageCount} on page ({totalMatching:N0} total matching on Workshop).";
        }
        else
        {
            _clientFilterNotice = null;
        }
    }

    private WorkshopQueueItemProjection ResolveOwnershipLocked(WorkshopBrowseItem item)
    {
        ulong id = item.Id;
        if (_queueStates.TryGetValue(id, out var queued)) return queued;
        if (_locallyInstalledIds.Contains(id) || _gateway.IsLocallyInstalled(id))
            return new(WorkshopItemOwnershipState.InstalledLocally);
        if (_steamSubscribedIds.Contains(id) || item.Item.IsSubscribedOnSteam || item.Item.IsInstalledOnSteam)
            return new(WorkshopItemOwnershipState.SubscribedPending);
        return new(WorkshopItemOwnershipState.NotSubscribed);
    }

    private void PushCurrentEntryLocked() => _backStack.Add(_currentEntry);

    private void UpdateCurrentScrollHintLocked(double offset)
    {
        double clamped = double.IsNaN(offset) || double.IsInfinity(offset) || offset < 0 ? 0d : offset;
        _currentEntry = _currentEntry with { ScrollOffsetHint = clamped };
    }

    private WorkshopBrowseSnapshot BuildSnapshotLocked()
    {
        uint pageSize = _lastPageMeta?.EffectivePageSize ?? WorkshopPagination.DefaultPageSizeFor(WorkshopSearchBackend.HttpSsr);
        uint totalMatching = _lastPageMeta?.TotalMatching ?? 0u;
        uint page = _lastPageMeta?.Page ?? _currentQuery.NormalizedPage;
        uint totalPages = _lastPageMeta?.TotalPages ?? WorkshopPagination.ComputeTotalPages(totalMatching, pageSize);
        bool clientFiltered = IsClientFilteringActiveLocked(_currentQuery) || (_lastPageMeta?.IsClientFiltered == true);

        var breadcrumbs = new List<WorkshopBreadcrumbEntry>(_backStack.Count + 1);
        breadcrumbs.AddRange(_backStack);
        breadcrumbs.Add(_currentEntry);

        return new WorkshopBrowseSnapshot(
            CurrentQuery: _currentQuery,
            Items: _visibleItems.ToArray(),
            RawPageCount: _rawPageCount,
            VisibleCount: _visibleItems.Count,
            TotalMatching: totalMatching,
            Page: page,
            PageSize: pageSize,
            TotalPages: totalPages,
            HasPreviousPage: page > 1u,
            HasNextPage: _lastPageMeta?.HasNextPage ?? false,
            NextCursor: _lastPageMeta?.NextCursor,
            BackendSource: _lastPageMeta?.BackendSource ?? WorkshopSearchBackend.Unknown,
            DowngradeNotice: _lastPageMeta?.DowngradeNotice,
            DowngradeReasons: _lastPageMeta?.DowngradeReasons ?? WorkshopDowngradeReason.None,
            IsClientFiltered: clientFiltered,
            ClientFilterNotice: _clientFilterNotice,
            PagesFetchedForBackfill: _pagesFetchedForBackfill,
            IsLoading: _isLoading,
            IsFromCache: _isFromCache,
            IsRateLimited: _isRateLimited,
            ErrorMessage: _errorMessage,
            ActiveRatingFilter: _activeRatingFilter,
            SelectedIds: _selectedIds.ToHashSet(),
            Breadcrumbs: breadcrumbs,
            CanGoBack: _backStack.Count > 0,
            CanGoForward: _forwardStack.Count > 0,
            ScrollOffsetHint: _currentEntry.ScrollOffsetHint,
            LastPasteAnalysis: _lastPasteAnalysis,
            HideLocallyInstalled: _hideLocallyInstalled,
            HideSteamSubscribed: _hideSteamSubscribed,
            LastDiagnostic: _lastDiagnostic);
    }

    private long StartNewEpoch(CancellationToken externalCt, out CancellationTokenSource cts)
    {
        lock (_gate)
        {
            long epoch = Interlocked.Increment(ref _requestEpoch);
            CancelAndDispose(ref _inFlightCts);
            cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
            _inFlightCts = cts;
            return epoch;
        }
    }

    private bool CancelActiveRequest()
    {
        lock (_gate)
        {
            bool wasLoading = _isLoading;
            Interlocked.Increment(ref _requestEpoch);
            CancelAndDispose(ref _inFlightCts);
            _isLoading = false;
            return wasLoading;
        }
    }

    private void ReleaseEpochCts(CancellationTokenSource cts)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_inFlightCts, cts))
                _inFlightCts = null;
        }
        try { cts.Dispose(); }
        catch (ObjectDisposedException) { }
    }

    private void StopDebounceTimer()
    {
        lock (_gate)
        {
            _pendingDebouncedText = null;
            if (!_disposed)
                _debounceTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnDebounceTimerFired(object? state)
    {
        if (_disposed) return;

        string? text;
        lock (_gate)
        {
            text = _pendingDebouncedText;
            _pendingDebouncedText = null;
        }

        if (text is not null) _ = ExecuteDebouncedTextAsync(text);
    }

    private async Task ExecuteDebouncedTextAsync(string rawText)
    {
        try
        {
            var analysis = WorkshopInputParser.Analyze(rawText);
            lock (_gate) _lastPasteAnalysis = analysis;

            if (analysis.Kind is WorkshopPasteKind.KeywordSearch or WorkshopPasteKind.Empty)
            {
                WorkshopSearchQuery next;
                lock (_gate)
                {
                    next = _currentQuery with
                    {
                        SearchText = analysis.Kind == WorkshopPasteKind.Empty ? "" : analysis.NormalizedSearchText,
                        ExcludedTerms = analysis.Kind == WorkshopPasteKind.Empty ? [] : analysis.ExcludedTerms,
                        Page = 1u,
                        Cursor = null,
                        RatingFilter = _activeRatingFilter
                    };
                }
                await RunQueryCoreAsync(next, forceRefresh: false, restoreScrollHint: 0d, isNavigationRestore: false, CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                PasteRouted?.Invoke(analysis);
                RaiseStateChanged();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Workshop debounce dispatch skipped: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static bool IsRateLimitException(Exception ex) =>
        (ex is HttpRequestException httpEx && httpEx.StatusCode == HttpStatusCode.TooManyRequests)
        || ex.Message.Contains("429", StringComparison.Ordinal)
        || ex.Message.Contains("Too Many Requests", StringComparison.OrdinalIgnoreCase);

    private static void CancelAndDispose(ref CancellationTokenSource? cts)
    {
        var current = cts;
        cts = null;
        if (current is null) return;
        try { current.Cancel(); }
        catch (ObjectDisposedException) { }
        try { current.Dispose(); }
        catch (ObjectDisposedException) { }
    }

    private void RaiseStateChanged()
    {
        if (!_disposed) StateChanged?.Invoke(GetSnapshot());
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
