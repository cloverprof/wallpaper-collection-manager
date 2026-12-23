using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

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
/// Classification result of pasting text or typing into the single unified Workshop search box.
/// </summary>
internal enum WorkshopPasteKind
{
    Empty,
    KeywordSearch,
    SingleWorkshopItem,
    CollectionUrl,
    BatchList
}

/// <summary>
/// Parsed routing decision for one-box Workshop input.
/// </summary>
internal sealed record WorkshopPasteAnalysis(
    WorkshopPasteKind Kind,
    string NormalizedSearchText,
    string[] ExcludedTerms,
    ulong? WorkshopId = null,
    ulong? CollectionId = null,
    ulong[]? BatchIds = null,
    string[]? BatchQueries = null);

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
    bool HideSteamSubscribed);

/// <summary>
/// Parses unified Workshop search-box inputs: keywords, negative exclusions (<c>-word</c>),
/// single item URLs/IDs, collection URLs, and multi-line batch pastes.
/// </summary>
internal static class WorkshopInputParser
{
    private static readonly Regex ExplicitCollectionPattern = new(
        @"(?:collection(?:id)?[:=](\d{6,15})|steamcommunity\.com/(?:sharedfiles|workshop)/filedetails/\?[^\s""'<>]*?\bid=(\d{6,15})[^\s""'<>]*?\b(?:collection|section=collections)\b|steamcommunity\.com/workshop/browse/\?[^\s""'<>]*?\bsection=collections\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SearchTokenPattern = new(
        @"(?<excluded>-(?:""(?<exquoted>[^""]+)""|(?<exword>\S+)))|(?<pos>""[^""]+""|\S+)",
        RegexOptions.Compiled);

    public static WorkshopPasteAnalysis Analyze(string? rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
            return new(WorkshopPasteKind.Empty, "", []);

        string trimmed = rawInput.Trim();
        bool hasMultipleLines = trimmed.IndexOfAny(['\r', '\n']) >= 0;

        // 1. Check explicit collection URL or collection:<id> prefix on single-line input.
        if (!hasMultipleLines)
        {
            var colMatch = ExplicitCollectionPattern.Match(trimmed);
            if (colMatch.Success)
            {
                string idText = colMatch.Groups[1].Success ? colMatch.Groups[1].Value : colMatch.Groups[2].Value;
                if (ulong.TryParse(idText, NumberStyles.None, CultureInfo.InvariantCulture, out ulong colId) && colId != 0)
                    return new(WorkshopPasteKind.CollectionUrl, "", [], CollectionId: colId);
            }

            if (trimmed.Contains("section=collections", StringComparison.OrdinalIgnoreCase)
                && Uri.TryCreate(trimmed, UriKind.Absolute, out _))
            {
                var idsInUrl = WorkshopSubscriptions.ParseWorkshopIds(trimmed);
                return new(
                    WorkshopPasteKind.CollectionUrl,
                    "",
                    [],
                    CollectionId: idsInUrl.Ids.Length > 0 ? idsInUrl.Ids[0] : null);
            }

            // 2. Single Workshop URL / steam:// / workshop: / bare Workshop ID.
            var parsedIds = WorkshopSubscriptions.ParseWorkshopIds(trimmed);
            if (parsedIds.Ids.Length == 1 && IsSingleIdOrUrlToken(trimmed))
                return new(WorkshopPasteKind.SingleWorkshopItem, "", [], WorkshopId: parsedIds.Ids[0]);

            if (parsedIds.Ids.Length > 1)
                return new(WorkshopPasteKind.BatchList, "", [], BatchIds: parsedIds.Ids);

            // 3. Regular search keywords + negative terms (-word / -"phrase").
            var (positive, excluded) = ParseSearchTerms(trimmed);
            return new(WorkshopPasteKind.KeywordSearch, positive, excluded);
        }

        // 4. Multi-line batch input (either Workshop IDs or search terms).
        var batchIds = WorkshopSubscriptions.ParseWorkshopIds(trimmed);
        var batchQueries = WorkshopSubscriptions.ParseBatchSearchQueries(trimmed);
        if (batchIds.Ids.Length == 1 && batchQueries.Length == 0)
            return new(WorkshopPasteKind.SingleWorkshopItem, "", [], WorkshopId: batchIds.Ids[0]);

        return new(
            WorkshopPasteKind.BatchList,
            "",
            [],
            BatchIds: batchIds.Ids.Length > 0 ? batchIds.Ids : null,
            BatchQueries: batchQueries.Length > 0 ? batchQueries : null);
    }

    public static (string PositiveQuery, string[] ExcludedTerms) ParseSearchTerms(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return ("", []);

        var positives = new List<string>();
        var excluded = new List<string>();
        var seenExcluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match match in SearchTokenPattern.Matches(rawText))
        {
            if (match.Groups["excluded"].Success)
            {
                string rawNeg = match.Groups["exquoted"].Success
                    ? match.Groups["exquoted"].Value
                    : match.Groups["exword"].Value;
                string cleaned = rawNeg.Trim();
                // Ignore bare '-' or '--' flags so users typing punctuation don't emit empty exclusions.
                if (cleaned.Length > 0 && !cleaned.StartsWith('-'))
                {
                    if (seenExcluded.Add(cleaned))
                        excluded.Add(cleaned);
                }
                else if (match.Groups["excluded"].Value.Length > 0)
                {
                    positives.Add(match.Groups["excluded"].Value);
                }
                continue;
            }

            string pos = match.Groups["pos"].Value.Trim();
            if (pos.Length > 0)
                positives.Add(pos);
        }

        return (string.Join(' ', positives), excluded.ToArray());
    }

    private static bool IsSingleIdOrUrlToken(string text)
    {
        if (text.IndexOfAny([' ', '\t']) < 0)
            return true;

        // Allow leading/trailing punctuation or a URL without extra search words.
        string[] tokens = text.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        return tokens.Length == 1;
    }
}

/// <summary>
/// Thread-safe bounded LRU page cache with TTL expiration keyed by canonicalized query parameters.
/// </summary>
internal sealed class WorkshopPageLruCache
{
    private sealed record CacheEntry(
        string Key,
        WallpaperRatingFilter QueryRatingFilter,
        WorkshopBrowsePage Page,
        DateTimeOffset StoredUtc);

    private readonly int _capacity;
    private readonly TimeSpan _ttl;
    private readonly TimeProvider _timeProvider;
    private readonly object _gate = new();
    private readonly Dictionary<string, LinkedListNode<CacheEntry>> _map = new(StringComparer.Ordinal);
    private readonly LinkedList<CacheEntry> _lru = new();

    public WorkshopPageLruCache(int capacity = 24, TimeSpan? ttl = null, TimeProvider? timeProvider = null)
    {
        _capacity = Math.Max(1, capacity);
        _ttl = ttl is { TotalMilliseconds: > 0 } validTtl ? validTtl : TimeSpan.FromMinutes(5);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public int Count
    {
        get
        {
            lock (_gate) return _map.Count;
        }
    }

    public int Capacity => _capacity;

    public bool TryGet(WorkshopSearchQuery query, out WorkshopBrowsePage page, bool allowExpired = false)
    {
        string key = BuildCanonicalKey(query);
        DateTimeOffset now = _timeProvider.GetUtcNow();
        lock (_gate)
        {
            if (!_map.TryGetValue(key, out var node))
            {
                page = null!;
                return false;
            }

            if (!allowExpired && now - node.Value.StoredUtc >= _ttl)
            {
                // Keep expired entries until LRU eviction or rating revocation so 429/offline fallback can reuse them.
                page = null!;
                return false;
            }

            _lru.Remove(node);
            _lru.AddLast(node);
            page = node.Value.Page;
            return true;
        }
    }

    public void Put(WorkshopSearchQuery query, WorkshopBrowsePage page)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(page);

        string key = BuildCanonicalKey(query);
        DateTimeOffset now = _timeProvider.GetUtcNow();
        lock (_gate)
        {
            if (_map.TryGetValue(key, out var existing))
            {
                _lru.Remove(existing);
                _map.Remove(key);
            }

            while (_map.Count >= _capacity && _lru.First is { } oldest)
            {
                _lru.RemoveFirst();
                _map.Remove(oldest.Value.Key);
            }

            var node = _lru.AddLast(new CacheEntry(key, query.RatingFilter, page, now));
            _map[key] = node;
        }
    }

    /// <summary>
    /// Drops any cached pages whose rating mask permits a rating that was just revoked
    /// so back-navigation or offline fallback can never resurface hidden sensitive items.
    /// </summary>
    public int EvictDisallowedRatings(WallpaperRatingFilter allowedMask)
    {
        WallpaperRatingFilter disallowed = ~allowedMask & WallpaperRatingFilter.All;
        if (disallowed == WallpaperRatingFilter.None) return 0;

        int removed = 0;
        lock (_gate)
        {
            var node = _lru.First;
            while (node is not null)
            {
                var next = node.Next;
                if ((node.Value.QueryRatingFilter & disallowed) != 0)
                {
                    _lru.Remove(node);
                    _map.Remove(node.Value.Key);
                    removed++;
                }
                node = next;
            }
        }
        return removed;
    }

    public void Clear()
    {
        lock (_gate)
        {
            _map.Clear();
            _lru.Clear();
        }
    }

    public static string BuildCanonicalKey(WorkshopSearchQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var sb = new StringBuilder(256);
        sb.Append("m=").Append((int)query.Mode);
        sb.Append("|a=").Append(query.AuthorSteamId.ToString(CultureInfo.InvariantCulture));
        sb.Append("|c=").Append(query.CollectionId.ToString(CultureInfo.InvariantCulture));
        sb.Append("|p=").Append(query.NormalizedPage.ToString(CultureInfo.InvariantCulture));
        sb.Append("|cur=").Append(query.Cursor ?? "");
        sb.Append("|rps=").Append(query.RequestedPageSize.ToString(CultureInfo.InvariantCulture));
        sb.Append("|s=").Append((int)query.Sort);
        sb.Append("|td=").Append(query.ResolveEffectiveTrendDays().ToString(CultureInfo.InvariantCulture));
        sb.Append("|r=").Append(((int)query.RatingFilter).ToString(CultureInfo.InvariantCulture));
        sb.Append("|q=").Append((query.SearchText ?? "").Trim().ToLowerInvariant());
        AppendSortedList(sb, "|exw=", query.ExcludedTerms);
        AppendSortedList(sb, "|rt=", query.RequiredTags);
        AppendSortedTagGroups(sb, query.RequiredTagGroups);
        AppendSortedList(sb, "|et=", query.ExcludedTags);
        AppendSortedList(sb, "|cat=", query.Categories);
        AppendSortedList(sb, "|wt=", query.WallpaperTypes);

        if (query.Resolution is { IsEmpty: false } res)
        {
            AppendSortedList(sb, "|res=", res.Tags);
            AppendSortedList(sb, "|ar=", res.AspectRatios);
            sb.Append("|mw=").Append(res.MinWidth?.ToString(CultureInfo.InvariantCulture) ?? "");
            sb.Append("|mh=").Append(res.MinHeight?.ToString(CultureInfo.InvariantCulture) ?? "");
            sb.Append("|dyn=").Append(res.IncludeDynamic ? '1' : '0');
            sb.Append("|mm=").Append(res.IncludeMultiMonitor ? '1' : '0');
            sb.Append("|pt=").Append(res.IncludePortrait ? '1' : '0');
        }

        if (query.FileSize is { IsRestricted: true } fs)
        {
            sb.Append("|fmin=").Append(fs.MinBytes?.ToString(CultureInfo.InvariantCulture) ?? "");
            sb.Append("|fmax=").Append(fs.MaxBytes?.ToString(CultureInfo.InvariantCulture) ?? "");
        }

        if (query.CreatedRange is { IsRestricted: true } cr)
        {
            cr.ToUnixBounds(out uint ca, out uint cb);
            sb.Append("|ca=").Append(ca.ToString(CultureInfo.InvariantCulture));
            sb.Append("|cb=").Append(cb.ToString(CultureInfo.InvariantCulture));
        }

        if (query.UpdatedRange is { IsRestricted: true } ur)
        {
            ur.ToUnixBounds(out uint ua, out uint ub);
            sb.Append("|ua=").Append(ua.ToString(CultureInfo.InvariantCulture));
            sb.Append("|ub=").Append(ub.ToString(CultureInfo.InvariantCulture));
        }

        // Never store raw UserApiKey in cache keys; hash to isolate keys without leaking secrets.
        if (query.ApiKeyOptions is { IsEnabled: true } apiOpts)
        {
            byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(apiOpts.UserApiKey ?? ""));
            sb.Append("|key=").Append(Convert.ToHexString(digest.AsSpan(0, 8)));
        }

        return sb.ToString();
    }

    private static void AppendSortedList(StringBuilder sb, string prefix, IReadOnlyList<string>? values)
    {
        if (values is null || values.Count == 0) return;
        var norm = values
            .Where(static v => !string.IsNullOrWhiteSpace(v))
            .Select(static v => v.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static v => v, StringComparer.Ordinal)
            .ToArray();
        if (norm.Length == 0) return;
        sb.Append(prefix).Append(string.Join(',', norm));
    }

    private static void AppendSortedTagGroups(StringBuilder sb, IReadOnlyList<WorkshopTagGroup>? groups)
    {
        if (groups is null || groups.Count == 0) return;
        var normalizedGroups = groups
            .Where(static g => g is not null && !g.IsEmpty)
            .Select(static g => string.Join('|', g.GetNormalizedTags()
                .Select(static t => t.ToLowerInvariant())
                .OrderBy(static t => t, StringComparer.Ordinal)))
            .Where(static s => s.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static s => s, StringComparer.Ordinal)
            .ToArray();
        if (normalizedGroups.Length == 0) return;
        sb.Append("|tg=").Append(string.Join(';', normalizedGroups));
    }
}

/// <summary>
/// Pure-.NET Workshop browse controller (zero WinUI dependency, fully testable offline via
/// <see cref="IWorkshopBrowserGateway"/> and <see cref="TimeProvider"/>).
/// Manages search debouncing, cancellation/epoch guards, breadcrumb history, 24-page 5-minute LRU cache,
/// strict G-only cold-start safety with instantaneous rating revocation, O(1) local dedup state,
/// client-side file-size filtering with optional auto-backfill, and one-box paste routing.
/// </summary>
internal sealed class WorkshopBrowseController : IDisposable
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
        _options = options ?? new WorkshopBrowseControllerOptions();

        var clampedDebounce = TimeSpan.FromMilliseconds(Math.Clamp(_options.DebounceDelay.TotalMilliseconds, 0, 5000));
        _options = _options with
        {
            DebounceDelay = clampedDebounce,
            MaxCachedPages = Math.Max(1, _options.MaxCachedPages),
            MaxAutoBackfillPages = Math.Clamp(_options.MaxAutoBackfillPages, 0, 3)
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
        lock (_gate)
            return BuildSnapshotLocked();
    }

    public void SetAutoBackfillEnabled(bool enabled)
    {
        lock (_gate)
            _autoBackfillEnabled = enabled;
    }

    /// <summary>
    /// Schedules a debounced keyword query (default 300ms) while cancelling any stale request immediately.
    /// </summary>
    public void ScheduleSearchTextChange(string? rawInput)
    {
        ThrowIfDisposed();
        CancelActiveRequest();

        lock (_gate)
        {
            _pendingDebouncedText = rawInput ?? "";
            _debounceTimer.Change(_options.DebounceDelay, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>
    /// Parses one-box input (URL/ID, collection URL, batch list, or keywords with <c>-word</c> exclusions).
    /// Immediately routes keywords/collection URLs or notifies listeners for single-item/batch actions.
    /// </summary>
    public async Task<WorkshopPasteAnalysis> SubmitSearchBoxAsync(string? rawInput, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        StopDebounceTimer();

        var analysis = WorkshopInputParser.Analyze(rawInput);
        lock (_gate)
            _lastPasteAnalysis = analysis;

        PasteRouted?.Invoke(analysis);

        switch (analysis.Kind)
        {
            case WorkshopPasteKind.Empty:
            {
                WorkshopSearchQuery next;
                lock (_gate)
                {
                    next = _currentQuery with
                    {
                        SearchText = "",
                        ExcludedTerms = [],
                        Page = 1u,
                        Cursor = null,
                        RatingFilter = _activeRatingFilter
                    };
                }
                await ExecuteQueryAsync(next, pushBreadcrumb: false, forceRefresh: false, ct).ConfigureAwait(false);
                break;
            }
            case WorkshopPasteKind.KeywordSearch:
            {
                WorkshopSearchQuery next;
                lock (_gate)
                {
                    next = _currentQuery with
                    {
                        SearchText = analysis.NormalizedSearchText,
                        ExcludedTerms = analysis.ExcludedTerms,
                        Page = 1u,
                        Cursor = null,
                        RatingFilter = _activeRatingFilter
                    };
                }
                await ExecuteQueryAsync(next, pushBreadcrumb: false, forceRefresh: false, ct).ConfigureAwait(false);
                break;
            }
            case WorkshopPasteKind.CollectionUrl when analysis.CollectionId is { } colId && colId != 0:
            {
                await NavigateToCollectionAsync(colId, $"Collection {colId}", currentScrollOffsetHint: 0d, ct).ConfigureAwait(false);
                break;
            }
            default:
                RaiseStateChanged();
                break;
        }

        return analysis;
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
            // Enforce active rating mask so callers cannot accidentally widen past current session policy.
            effectiveQuery = query with { RatingFilter = _activeRatingFilter, Page = query.NormalizedPage };
            if (pushBreadcrumb)
                PushCurrentEntryLocked();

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

    public Task NavigateToAuthorAsync(
        ulong authorSteamId,
        string? authorName = null,
        double currentScrollOffsetHint = 0d,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (authorSteamId == 0) return Task.CompletedTask;
        StopDebounceTimer();

        string label = !string.IsNullOrWhiteSpace(authorName) ? authorName.Trim() : $"Author {authorSteamId}";
        WorkshopSearchQuery authorQuery;
        lock (_gate)
        {
            UpdateCurrentScrollHintLocked(currentScrollOffsetHint);
            PushCurrentEntryLocked();
            _forwardStack.Clear();

            authorQuery = new WorkshopSearchQuery
            {
                Mode = WorkshopBrowseMode.AuthorPublished,
                AuthorSteamId = authorSteamId,
                Sort = WorkshopBrowseSort.MostRecent,
                RatingFilter = _activeRatingFilter,
                Page = 1u
            };
            _currentQuery = authorQuery;
            _currentEntry = new WorkshopBreadcrumbEntry(
                Mode: WorkshopBrowseMode.AuthorPublished,
                Label: label,
                Query: authorQuery,
                ScrollOffsetHint: 0d,
                AuthorSteamId: authorSteamId,
                AuthorName: authorName);
        }

        return RunQueryCoreAsync(authorQuery, forceRefresh: false, restoreScrollHint: 0d, isNavigationRestore: false, ct);
    }

    public Task NavigateToCollectionAsync(
        ulong collectionId,
        string? collectionTitle = null,
        double currentScrollOffsetHint = 0d,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (collectionId == 0) return Task.CompletedTask;
        StopDebounceTimer();

        string label = !string.IsNullOrWhiteSpace(collectionTitle) ? collectionTitle.Trim() : $"Collection {collectionId}";
        WorkshopSearchQuery colQuery;
        lock (_gate)
        {
            UpdateCurrentScrollHintLocked(currentScrollOffsetHint);
            PushCurrentEntryLocked();
            _forwardStack.Clear();

            colQuery = new WorkshopSearchQuery
            {
                Mode = WorkshopBrowseMode.CollectionChildren,
                CollectionId = collectionId,
                RatingFilter = _activeRatingFilter,
                Page = 1u
            };
            _currentQuery = colQuery;
            _currentEntry = new WorkshopBreadcrumbEntry(
                Mode: WorkshopBrowseMode.CollectionChildren,
                Label: label,
                Query: colQuery,
                ScrollOffsetHint: 0d,
                CollectionId: collectionId);
        }

        return RunQueryCoreAsync(colQuery, forceRefresh: false, restoreScrollHint: 0d, isNavigationRestore: false, ct);
    }

    public void UpdateCurrentScrollOffsetHint(double scrollOffsetHint)
    {
        lock (_gate)
            UpdateCurrentScrollHintLocked(scrollOffsetHint);
    }

    public Task GoBackAsync(double currentScrollOffsetHint = 0d, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        StopDebounceTimer();

        WorkshopBreadcrumbEntry target;
        WorkshopSearchQuery safeQuery;
        lock (_gate)
        {
            if (_backStack.Count == 0) return Task.CompletedTask;
            UpdateCurrentScrollHintLocked(currentScrollOffsetHint);
            _forwardStack.Add(_currentEntry);
            int lastIdx = _backStack.Count - 1;
            target = _backStack[lastIdx];
            _backStack.RemoveAt(lastIdx);

            // Never let back navigation silently re-enable a rating bit the user revoked.
            safeQuery = target.Query with { RatingFilter = _activeRatingFilter };
            _currentEntry = target with { Query = safeQuery };
            _currentQuery = safeQuery;
        }

        return RunQueryCoreAsync(safeQuery, forceRefresh: false, target.ScrollOffsetHint, isNavigationRestore: true, ct);
    }

    public Task GoForwardAsync(double currentScrollOffsetHint = 0d, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        StopDebounceTimer();

        WorkshopBreadcrumbEntry target;
        WorkshopSearchQuery safeQuery;
        lock (_gate)
        {
            if (_forwardStack.Count == 0) return Task.CompletedTask;
            UpdateCurrentScrollHintLocked(currentScrollOffsetHint);
            _backStack.Add(_currentEntry);
            int lastIdx = _forwardStack.Count - 1;
            target = _forwardStack[lastIdx];
            _forwardStack.RemoveAt(lastIdx);

            safeQuery = target.Query with { RatingFilter = _activeRatingFilter };
            _currentEntry = target with { Query = safeQuery };
            _currentQuery = safeQuery;
        }

        return RunQueryCoreAsync(safeQuery, forceRefresh: false, target.ScrollOffsetHint, isNavigationRestore: true, ct);
    }

    public Task GoToBreadcrumbAsync(int index, double currentScrollOffsetHint = 0d, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        StopDebounceTimer();

        WorkshopBreadcrumbEntry target;
        WorkshopSearchQuery safeQuery;
        lock (_gate)
        {
            if (index < 0 || index >= _backStack.Count) return Task.CompletedTask;
            UpdateCurrentScrollHintLocked(currentScrollOffsetHint);
            _forwardStack.Clear();
            target = _backStack[index];
            _backStack.RemoveRange(index, _backStack.Count - index);

            safeQuery = target.Query with { RatingFilter = _activeRatingFilter };
            _currentEntry = target with { Query = safeQuery };
            _currentQuery = safeQuery;
        }

        return RunQueryCoreAsync(safeQuery, forceRefresh: false, target.ScrollOffsetHint, isNavigationRestore: true, ct);
    }

    public Task GoToPageAsync(uint page, CancellationToken ct = default)
    {
        WorkshopSearchQuery next;
        lock (_gate)
        {
            next = _currentQuery with { Page = Math.Max(1u, page), Cursor = null, RatingFilter = _activeRatingFilter };
        }
        return ExecuteQueryAsync(next, pushBreadcrumb: false, forceRefresh: false, ct);
    }

    /// <summary>
    /// Updates the active rating filter and IMMEDIATELY purges newly disallowed items from
    /// both rendered results, raw in-memory page data, selected IDs, and LRU cache entries
    /// without waiting for a network request.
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
                // Immediately drop disallowed items from memory and selection so no sensitive frame lingers.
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
            {
                if (id != 0) _locallyInstalledIds.Add(id);
            }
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
            {
                if (id != 0) _steamSubscribedIds.Add(id);
            }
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
            {
                if (id != 0) _queueStates[id] = proj;
            }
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
            if (!_selectedIds.Remove(workshopId))
            {
                if (_visibleItems.Any(v => v.Item.Id == workshopId))
                    _selectedIds.Add(workshopId);
            }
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

    /// <summary>
    /// Silently prefetches the next page into the 24-page LRU cache without disturbing active UI state.
    /// </summary>
    public async Task PrefetchNextPageAsync(CancellationToken ct = default)
    {
        if (_disposed) return;

        WorkshopSearchQuery nextQuery;
        lock (_gate)
        {
            if (_lastPageMeta is null || !_lastPageMeta.HasNextPage)
                return;
            if (_currentQuery.Mode == WorkshopBrowseMode.CollectionChildren && string.IsNullOrEmpty(_lastPageMeta.NextCursor))
                return;

            nextQuery = !string.IsNullOrEmpty(_lastPageMeta.NextCursor)
                ? _currentQuery with { Page = _lastPageMeta.Page + 1u, Cursor = _lastPageMeta.NextCursor, RatingFilter = _activeRatingFilter }
                : _currentQuery with { Page = _lastPageMeta.Page + 1u, Cursor = null, RatingFilter = _activeRatingFilter };
        }

        if (_pageCache.TryGet(nextQuery, out _))
            return;

        CancellationTokenSource linkedCts;
        lock (_gate)
        {
            CancelAndDispose(ref _prefetchCts);
            _prefetchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linkedCts = _prefetchCts;
        }

        try
        {
            var prefetched = await FetchPageFromGatewayAsync(nextQuery, linkedCts.Token).ConfigureAwait(false);
            if (_disposed || linkedCts.IsCancellationRequested)
                return;

            // Only store if the active rating mask still permits the prefetched query's rating.
            lock (_gate)
            {
                if (!_disposed && !linkedCts.IsCancellationRequested && (nextQuery.RatingFilter & ~_activeRatingFilter) == 0)
                    _pageCache.Put(nextQuery, prefetched);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Workshop prefetch skipped: {ex.GetType().Name}: {ex.Message}");
        }
    }

    public WorkshopItemOwnershipState ResolveOwnershipState(WorkshopBrowseItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        lock (_gate)
            return ResolveOwnershipLocked(item).State;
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

        // Instant LRU hit avoids network calls (and survives 429/offline gracefully).
        if (!forceRefresh && _pageCache.TryGet(query, out var cachedPage))
        {
            long cacheEpoch = StartNewEpoch(externalCt, out var cacheCts);
            try
            {
                if (cacheCts.IsCancellationRequested) return;
                ApplyPageResult(query, cachedPage, fromCache: true, extraPagesFetched: 0, restoreScrollHint, isNavigationRestore, cacheEpoch);
                return;
            }
            finally
            {
                ReleaseEpochCts(cacheCts);
            }
        }

        long epoch = StartNewEpoch(externalCt, out var requestCts);
        lock (_gate)
        {
            _isLoading = true;
            _errorMessage = null;
            _isRateLimited = false;
        }
        RaiseStateChanged();

        try
        {
            var page = await FetchPageFromGatewayAsync(query, requestCts.Token).ConfigureAwait(false);
            if (_disposed || requestCts.IsCancellationRequested || epoch != Volatile.Read(ref _requestEpoch))
                return;

            _pageCache.Put(query, page);

            var aggregatedItems = new List<WorkshopBrowseItem>(page.Items);
            var seenIds = new HashSet<ulong>(page.Items.Select(static i => i.Id));
            int extraPagesFetched = 0;

            bool shouldBackfill;
            lock (_gate)
                shouldBackfill = _autoBackfillEnabled && IsClientFilteringActiveLocked(query);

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
                        if (_disposed || requestCts.IsCancellationRequested || epoch != Volatile.Read(ref _requestEpoch))
                            return;
                        _pageCache.Put(nextQuery, extraPage);
                    }

                    extraPagesFetched++;
                    foreach (var extra in extraPage.Items)
                    {
                        if (seenIds.Add(extra.Id))
                            aggregatedItems.Add(extra);
                    }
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
            // Superseded by a newer query or cancelled externally; leave state untouched if epoch moved on.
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

            bool isRateLimit = IsRateLimitException(ex);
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
                _errorMessage = isRateLimit
                    ? "Steam Workshop rate limited the request (HTTP 429). Wait briefly or switch backend."
                    : ex.Message;
            }
            RaiseStateChanged();
        }
        finally
        {
            ReleaseEpochCts(requestCts);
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

            // Defense in depth: filter against the CURRENT active rating mask even if cache/mock returned broader items.
            var safeItems = page.Items
                .Where(i => _activeRatingFilter.Allows(i.Item.Rating))
                .ToList();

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
            {
                if (PassesClientFiltersLocked(item, query))
                    count++;
            }
            return count;
        }
    }

    private bool PassesClientFiltersLocked(WorkshopBrowseItem item, WorkshopSearchQuery query)
    {
        if (!_activeRatingFilter.Allows(item.Item.Rating))
            return false;

        if (query.FileSize is { IsRestricted: true } fs && !fs.Matches(item.Item.FileSizeBytes))
            return false;

        if (_hideLocallyInstalled || _hideSteamSubscribed)
        {
            var ownership = ResolveOwnershipLocked(item).State;
            if (_hideLocallyInstalled && ownership == WorkshopItemOwnershipState.InstalledLocally)
                return false;
            if (_hideSteamSubscribed && ownership is WorkshopItemOwnershipState.SubscribedPending or WorkshopItemOwnershipState.InstalledLocally)
                return false;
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
        if (_queueStates.TryGetValue(id, out var queued))
            return queued;

        if (_locallyInstalledIds.Contains(id) || _gateway.IsLocallyInstalled(id))
            return new(WorkshopItemOwnershipState.InstalledLocally);

        if (_steamSubscribedIds.Contains(id) || item.Item.IsSubscribedOnSteam || item.Item.IsInstalledOnSteam)
            return new(WorkshopItemOwnershipState.SubscribedPending);

        return new(WorkshopItemOwnershipState.NotSubscribed);
    }

    private void PushCurrentEntryLocked()
    {
        _backStack.Add(_currentEntry);
    }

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
        bool hasNext = _lastPageMeta?.HasNextPage ?? false;
        bool hasPrev = page > 1u;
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
            HasPreviousPage: hasPrev,
            HasNextPage: hasNext,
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
            HideSteamSubscribed: _hideSteamSubscribed);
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

    private void CancelActiveRequest()
    {
        lock (_gate)
        {
            Interlocked.Increment(ref _requestEpoch);
            CancelAndDispose(ref _inFlightCts);
            _isLoading = false;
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

        if (text is null) return;
        _ = ExecuteDebouncedTextAsync(text);
    }

    private async Task ExecuteDebouncedTextAsync(string rawText)
    {
        try
        {
            var analysis = WorkshopInputParser.Analyze(rawText);
            lock (_gate)
                _lastPasteAnalysis = analysis;

            WorkshopSearchQuery next;
            if (analysis.Kind == WorkshopPasteKind.KeywordSearch)
            {
                lock (_gate)
                {
                    next = _currentQuery with
                    {
                        SearchText = analysis.NormalizedSearchText,
                        ExcludedTerms = analysis.ExcludedTerms,
                        Page = 1u,
                        Cursor = null,
                        RatingFilter = _activeRatingFilter
                    };
                }
                await RunQueryCoreAsync(next, forceRefresh: false, restoreScrollHint: 0d, isNavigationRestore: false, CancellationToken.None).ConfigureAwait(false);
            }
            else if (analysis.Kind == WorkshopPasteKind.Empty)
            {
                lock (_gate)
                {
                    next = _currentQuery with
                    {
                        SearchText = "",
                        ExcludedTerms = [],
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

    private static bool IsRateLimitException(Exception ex)
    {
        if (ex is HttpRequestException httpEx && httpEx.StatusCode == HttpStatusCode.TooManyRequests)
            return true;
        return ex.Message.Contains("429", StringComparison.Ordinal)
            || ex.Message.Contains("Too Many Requests", StringComparison.OrdinalIgnoreCase);
    }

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
        if (_disposed) return;
        StateChanged?.Invoke(GetSnapshot());
    }

    private void ThrowIfDisposed() =>
        ObjectDisposedException.ThrowIf(_disposed, this);
}
