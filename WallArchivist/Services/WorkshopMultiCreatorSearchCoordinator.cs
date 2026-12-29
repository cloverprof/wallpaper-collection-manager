using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using WallArchivist.Classification;

namespace WallArchivist.Services;

/// <summary>
/// Pure-.NET bounded multi-author Steam Workshop search coordinator (§3.5).
/// Enforces DOP &lt;= 2, 300 ms minimum dispatch spacing, 48-entry 10-min backend-aware page cache,
/// partial-result preservation on mid-flight HTTP 429 (zero auto-retry), honest totals,
/// and item-offset LibraryScan round-robin continuation across HTTP(30) &lt;-&gt; Native(50) flips.
/// Never nests <see cref="WorkshopMultiAliasSearchCoordinator"/>.
/// </summary>
internal sealed class WorkshopMultiCreatorSearchCoordinator
{
    public const int PageCacheCapacity = 48;
    public static readonly TimeSpan PageCacheTtl = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan DefaultMinDispatchSpacing = TimeSpan.FromMilliseconds(300);

    private readonly IWorkshopBrowserGateway _gateway;
    private readonly Func<bool> _isHttpRateLimited;
    private readonly Func<bool> _isHttpCircuitOpen;
    private readonly TimeSpan _minDispatchSpacing;
    private readonly TimeProvider _timeProvider;

    private readonly BoundedFifoCache<string, CachedPageEntry> _pageCache =
        new(PageCacheCapacity, StringComparer.Ordinal);
    private readonly Dictionary<ulong, int> _authorCacheVersion = [];
    private readonly object _versionGate = new();
    private readonly object _pacingGate = new();
    private long _lastDispatchTickMs;

    private sealed record CachedPageEntry(WorkshopBrowsePage Page, DateTimeOffset ExpiresUtc);

    private sealed class AuthorMergeBucket
    {
        public readonly ulong AuthorId;
        public readonly string? AuthorName;
        public readonly Dictionary<ulong, (WorkshopBrowseItem Item, double RrfScore)> ItemsById = [];
        public uint MaxTermTotal;
        public int TermSuccessCount;
        public int TermFailureCount;
        public bool WasSkippedExhausted;
        public bool IsPrivateProfile;
        public bool IsRateLimited;
        public TimeSpan? RetryAfter;
        public WorkshopDiagnostic? LastDiagnostic;
        public WorkshopSearchBackend Backend = WorkshopSearchBackend.Unknown;
        public WorkshopDowngradeReason DowngradeReasons = WorkshopDowngradeReason.None;
        public uint EffectivePageSize = WorkshopPagination.HttpSsrPageSize;

        public AuthorMergeBucket(ulong authorId, string? authorName)
        {
            AuthorId = authorId;
            AuthorName = authorName;
        }
    }

    public WorkshopMultiCreatorSearchCoordinator(
        IWorkshopBrowserGateway gateway,
        Func<bool>? isHttpRateLimited = null,
        Func<bool>? isHttpCircuitOpen = null,
        TimeSpan? minDispatchSpacing = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        _gateway = gateway;
        _isHttpRateLimited = isHttpRateLimited ?? (static () => WorkshopSubscriptions.IsHttpRateLimited);
        _isHttpCircuitOpen = isHttpCircuitOpen ?? (static () => WorkshopSubscriptions.IsHttpBrowseCircuitOpen);
        _minDispatchSpacing = minDispatchSpacing ?? DefaultMinDispatchSpacing;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public void ClearCache() => _pageCache.Clear();

    /// <summary>
    /// Invalidates cached pages for a single author so retrying one failed/rate-limited shelf
    /// never refetches the other healthy authors.
    /// </summary>
    public void InvalidateAuthor(ulong authorSteamId)
    {
        if (authorSteamId == 0) return;
        lock (_versionGate)
        {
            _authorCacheVersion.TryGetValue(authorSteamId, out int ver);
            _authorCacheVersion[authorSteamId] = ver + 1;
        }
    }

    private int GetAuthorCacheVersion(ulong authorSteamId)
    {
        lock (_versionGate)
            return _authorCacheVersion.TryGetValue(authorSteamId, out int ver) ? ver : 0;
    }

    public Task<WorkshopMultiCreatorPage> SearchAsync(
        IReadOnlyList<WorkshopCreatorRef> authors,
        WorkshopSearchQuery baseQuery,
        IReadOnlyList<string>? multiAliasTerms = null,
        bool useMultiAlias = false,
        bool workScope = false,
        IReadOnlyList<string>? workScopeTerms = null,
        IReadOnlyDictionary<ulong, uint>? knownAuthorMaxPages = null,
        IReadOnlyDictionary<ulong, uint>? knownAuthorTotals = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(authors);
        ArgumentNullException.ThrowIfNull(baseQuery);
        ct.ThrowIfCancellationRequested();

        bool nativeOnly = _isHttpRateLimited() || _isHttpCircuitOpen();
        var plan = WorkshopCreatorQueryPlanner.BuildPlan(
            authors,
            baseQuery,
            multiAliasTerms,
            useMultiAlias,
            workScope,
            workScopeTerms,
            nativeOnly,
            knownAuthorMaxPages);

        if (plan.Authors.Count == 0)
        {
            var emptyPage = new WorkshopBrowsePage([], 0u, baseQuery.NormalizedPage, WorkshopPagination.HttpSsrPageSize);
            return Task.FromResult(new WorkshopMultiCreatorPage(emptyPage, [], plan, TotalIsExact: true, RequestsIssued: 0));
        }

        return plan.Strategy == WorkshopCreatorFetchStrategy.LibraryScan
            ? ExecuteLibraryScanAsync(plan, baseQuery, previous: null, ct)
            : ExecuteServerTextAsync(plan, baseQuery, knownAuthorTotals, ct);
    }

    public Task<WorkshopMultiCreatorPage> ContinueLibraryScanAsync(
        WorkshopMultiCreatorPage previous,
        WorkshopSearchQuery baseQuery,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(baseQuery);
        ct.ThrowIfCancellationRequested();

        // Re-evaluate live circuit state on continuation so HTTP <-> Native flips adjust page size & DOP honestly.
        bool nativeNow = _isHttpRateLimited() || _isHttpCircuitOpen();
        var activePlan = previous.Plan with
        {
            IsNativeOnly = nativeNow,
            MaxDegreeOfParallelism = nativeNow ? 1 : WorkshopCreatorQueryPlanner.ServerTextMaxDop
        };
        return ExecuteLibraryScanAsync(activePlan, baseQuery, previous, ct);
    }

    private async Task<WorkshopMultiCreatorPage> ExecuteServerTextAsync(
        WorkshopCreatorFetchPlan plan,
        WorkshopSearchQuery baseQuery,
        IReadOnlyDictionary<ulong, uint>? knownAuthorTotals,
        CancellationToken ct)
    {
        var buckets = new Dictionary<ulong, AuthorMergeBucket>(plan.Authors.Count);
        var scheduledAuthors = new HashSet<ulong>(plan.Authors.Count);
        for (int i = 0; i < plan.SubQueries.Count; i++)
            scheduledAuthors.Add(plan.SubQueries[i].AuthorSteamId);

        for (int i = 0; i < plan.Authors.Count; i++)
        {
            var a = plan.Authors[i];
            var bucket = new AuthorMergeBucket(a.SteamId64, a.SafeDisplayName);
            if (!scheduledAuthors.Contains(a.SteamId64))
            {
                bucket.WasSkippedExhausted = true;
                if (knownAuthorTotals is not null && knownAuthorTotals.TryGetValue(a.SteamId64, out uint knownTotal))
                    bucket.MaxTermTotal = knownTotal;
            }
            buckets[a.SteamId64] = bucket;
        }

        string filterSig = BuildFilterSignature(baseQuery);
        var clientFilter = WorkshopCreatorClientFilter.Compile(baseQuery, clientMatchTerms: null, verifyMatchTerms: false);
        int requestsIssued = 0;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var gate = new SemaphoreSlim(Math.Max(1, plan.MaxDegreeOfParallelism));
        int rateLimitedTripped = 0;
        TimeSpan? rateLimitRetryAfter = null;
        object mergeLock = new();

        var tasks = new Task[plan.SubQueries.Count];
        for (int i = 0; i < plan.SubQueries.Count; i++)
        {
            var sub = plan.SubQueries[i];
            tasks[i] = RunServerTextSubQueryAsync(
                sub,
                plan,
                baseQuery,
                filterSig,
                clientFilter,
                buckets[sub.AuthorSteamId],
                gate,
                mergeLock,
                linkedCts,
                () => Interlocked.Increment(ref requestsIssued),
                () => Volatile.Read(ref rateLimitedTripped) != 0,
                retryAfter =>
                {
                    lock (mergeLock)
                    {
                        if (rateLimitRetryAfter is null || retryAfter > rateLimitRetryAfter.Value)
                            rateLimitRetryAfter = retryAfter;
                    }
                    Interlocked.Exchange(ref rateLimitedTripped, 1);
                    try { linkedCts.Cancel(); } catch (ObjectDisposedException) { }
                },
                ct);
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        // Mark ONLY scheduled (non-exhausted) untouched authors as RateLimited when a sibling tripped 429 mid-flight (§3.5).
        if (Volatile.Read(ref rateLimitedTripped) != 0)
        {
            TimeSpan retry = rateLimitRetryAfter ?? TimeSpan.FromSeconds(30);
            foreach (var bucket in buckets.Values)
            {
                if (!bucket.WasSkippedExhausted && bucket.TermSuccessCount == 0 && !bucket.IsPrivateProfile)
                {
                    bucket.IsRateLimited = true;
                    bucket.RetryAfter ??= retry;
                }
            }
        }

        return BuildServerTextResult(plan, baseQuery, buckets, Volatile.Read(ref requestsIssued));
    }

    private async Task RunServerTextSubQueryAsync(
        WorkshopCreatorSubQuery sub,
        WorkshopCreatorFetchPlan plan,
        WorkshopSearchQuery baseQuery,
        string filterSig,
        WorkshopCreatorClientFilter.CompiledFilter clientFilter,
        AuthorMergeBucket bucket,
        SemaphoreSlim gate,
        object mergeLock,
        CancellationTokenSource linkedCts,
        Action onNetworkRequestIssued,
        Func<bool> isRateLimitTripped,
        Action<TimeSpan> onRateLimited,
        CancellationToken outerCt)
    {
        var token = linkedCts.Token;
        if (isRateLimitTripped())
        {
            lock (mergeLock) bucket.IsRateLimited = true;
            return;
        }

        int ver = GetAuthorCacheVersion(sub.AuthorSteamId);
        string backendKey = plan.IsNativeOnly ? "nat" : "web";
        string cacheKey = BuildCacheKey(sub.AuthorSteamId, ver, sub.SearchTerm, filterSig, plan.EffectiveSort, backendKey, sub.Page);
        if (TryGetCachedPage(cacheKey, out var cachedPage))
        {
            AcceptServerTextPage(bucket, sub, cachedPage, clientFilter, mergeLock);
            return;
        }

        try
        {
            await gate.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!outerCt.IsCancellationRequested && isRateLimitTripped())
        {
            lock (mergeLock) bucket.IsRateLimited = true;
            return;
        }

        try
        {
            if (isRateLimitTripped())
            {
                lock (mergeLock) bucket.IsRateLimited = true;
                return;
            }

            if (TryGetCachedPage(cacheKey, out cachedPage))
            {
                AcceptServerTextPage(bucket, sub, cachedPage, clientFilter, mergeLock);
                return;
            }

            await PaceDispatchAsync(token).ConfigureAwait(false);
            if (isRateLimitTripped())
            {
                lock (mergeLock) bucket.IsRateLimited = true;
                return;
            }

            var subQuery = baseQuery with
            {
                Mode = WorkshopBrowseMode.AuthorPublished,
                AuthorSteamId = sub.AuthorSteamId,
                AuthorSteamIds = [],
                SearchText = sub.SearchTerm,
                Sort = plan.EffectiveSort,
                Page = sub.Page,
                Cursor = null
            };

            onNetworkRequestIssued();
            var page = await _gateway.GetAuthorPublishedAsync(sub.AuthorSteamId, subQuery, token).ConfigureAwait(false);

            if ((page.DowngradeReasons & WorkshopDowngradeReason.AuthorPrivateProfile) != 0)
            {
                lock (mergeLock) bucket.IsPrivateProfile = true;
                return;
            }

            string actualBackendKey = page.BackendSource == WorkshopSearchBackend.NativeSteamUgc ? "nat" : "web";
            string storeKey = string.Equals(actualBackendKey, backendKey, StringComparison.Ordinal)
                ? cacheKey
                : BuildCacheKey(sub.AuthorSteamId, ver, sub.SearchTerm, filterSig, plan.EffectiveSort, actualBackendKey, sub.Page);
            SetCachedPage(storeKey, page);
            AcceptServerTextPage(bucket, sub, page, clientFilter, mergeLock);
        }
        catch (WorkshopHttpRateLimitException rateEx)
        {
            TimeSpan retry = rateEx.RetryAfter > TimeSpan.Zero ? rateEx.RetryAfter : TimeSpan.FromSeconds(30);
            lock (mergeLock)
            {
                bucket.IsRateLimited = true;
                bucket.RetryAfter = retry;
            }
            onRateLimited(retry);
        }
        catch (HttpRequestException httpEx) when (httpEx.StatusCode == HttpStatusCode.TooManyRequests)
        {
            TimeSpan retry = TimeSpan.FromSeconds(30);
            lock (mergeLock)
            {
                bucket.IsRateLimited = true;
                bucket.RetryAfter = retry;
            }
            onRateLimited(retry);
        }
        catch (OperationCanceledException) when (!outerCt.IsCancellationRequested && isRateLimitTripped())
        {
            lock (mergeLock) bucket.IsRateLimited = true;
        }
        catch (OperationCanceledException) when (outerCt.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var diag = WorkshopDiagnostics.Classify(ex);
            lock (mergeLock)
            {
                bucket.TermFailureCount++;
                bucket.LastDiagnostic ??= diag;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private static void AcceptServerTextPage(
        AuthorMergeBucket bucket,
        WorkshopCreatorSubQuery sub,
        WorkshopBrowsePage page,
        WorkshopCreatorClientFilter.CompiledFilter clientFilter,
        object mergeLock)
    {
        var filtered = WorkshopCreatorClientFilter.FilterPage(page.Items, clientFilter);
        double weight = sub.TermIndex == 0
            ? WorkshopResultMerge.PrimaryQueryWeight
            : WorkshopResultMerge.SecondaryQueryWeight;

        lock (mergeLock)
        {
            bucket.TermSuccessCount++;
            if (page.TotalMatching > bucket.MaxTermTotal) bucket.MaxTermTotal = page.TotalMatching;
            if (bucket.Backend == WorkshopSearchBackend.Unknown && page.BackendSource != WorkshopSearchBackend.Unknown)
                bucket.Backend = page.BackendSource;
            bucket.DowngradeReasons |= page.DowngradeReasons;
            if (page.EffectivePageSize > 0) bucket.EffectivePageSize = page.EffectivePageSize;

            for (int r = 0; r < filtered.Count; r++)
            {
                var item = AttachCreatorName(filtered[r], bucket.AuthorName);
                double contrib = WorkshopResultMerge.ComputeRrfContribution(r, weight);
                if (bucket.ItemsById.TryGetValue(item.Id, out var existing))
                {
                    var richer = WorkshopResultMerge.IsRicherRecord(item, existing.Item) ? item : existing.Item;
                    bucket.ItemsById[item.Id] = (richer, existing.RrfScore + contrib);
                }
                else
                {
                    bucket.ItemsById[item.Id] = (item, contrib);
                }
            }
        }
    }

    private static WorkshopMultiCreatorPage BuildServerTextResult(
        WorkshopCreatorFetchPlan plan,
        WorkshopSearchQuery baseQuery,
        Dictionary<ulong, AuthorMergeBucket> buckets,
        int requestsIssued)
    {
        bool multiTerm = plan.EffectiveServerTerms.Count > 1;
        bool useMetricSort = WorkshopResultMerge.UsesMetricSort(plan.EffectiveSort);

        var slices = new List<WorkshopCreatorSlice>(plan.Authors.Count);
        var perAuthorRanked = new List<IReadOnlyList<WorkshopBrowseItem>>(plan.Authors.Count);
        var allCandidates = new List<(WorkshopBrowseItem Item, double RrfScore)>();

        ulong totalMatchingSum = 0;
        uint effectivePageSize = WorkshopPagination.HttpSsrPageSize;
        WorkshopSearchBackend backend = WorkshopSearchBackend.Unknown;
        WorkshopDowngradeReason combinedReasons = WorkshopDowngradeReason.None;

        for (int i = 0; i < plan.Authors.Count; i++)
        {
            var author = plan.Authors[i];
            var bucket = buckets[author.SteamId64];

            var list = new List<(WorkshopBrowseItem Item, double RrfScore)>(bucket.ItemsById.Count);
            foreach (var entry in bucket.ItemsById.Values)
                list.Add(entry);

            list.Sort((a, b) => WorkshopResultMerge.CompareWithRrfTieBreak(
                a.Item, a.RrfScore, b.Item, b.RrfScore, plan.EffectiveSort));

            var orderedItems = new WorkshopBrowseItem[list.Count];
            for (int k = 0; k < list.Count; k++)
            {
                orderedItems[k] = list[k].Item;
                allCandidates.Add(list[k]);
            }

            perAuthorRanked.Add(orderedItems);

            uint authorTotal = bucket.MaxTermTotal;
            totalMatchingSum += authorTotal;
            uint authorPages = WorkshopPagination.ComputeTotalPages(authorTotal, bucket.EffectivePageSize);
            if (bucket.EffectivePageSize > effectivePageSize) effectivePageSize = bucket.EffectivePageSize;
            if (backend == WorkshopSearchBackend.Unknown && bucket.Backend != WorkshopSearchBackend.Unknown)
                backend = bucket.Backend;
            combinedReasons |= bucket.DowngradeReasons;

            WorkshopCreatorSliceState state =
                bucket.IsPrivateProfile ? WorkshopCreatorSliceState.PrivateProfile
                : bucket.WasSkippedExhausted ? WorkshopCreatorSliceState.Empty
                : bucket.IsRateLimited && orderedItems.Length == 0 ? WorkshopCreatorSliceState.RateLimited
                : bucket.TermSuccessCount == 0 && bucket.TermFailureCount > 0 ? WorkshopCreatorSliceState.Failed
                : orderedItems.Length == 0 ? WorkshopCreatorSliceState.Empty
                : WorkshopCreatorSliceState.Ok;

            slices.Add(new WorkshopCreatorSlice(
                AuthorId: author.SteamId64,
                Name: author.SafeDisplayName,
                Items: orderedItems,
                AuthorTotal: authorTotal,
                Scanned: (uint)orderedItems.Length,
                HasMore: baseQuery.NormalizedPage < authorPages,
                State: state,
                RetryAfter: bucket.RetryAfter,
                Diagnostic: bucket.LastDiagnostic,
                PagesScanned: bucket.TermSuccessCount > 0 ? baseQuery.NormalizedPage : 0u,
                LastPageSize: bucket.EffectivePageSize));
        }

        List<WorkshopBrowseItem> combinedItems;
        if (useMetricSort)
        {
            allCandidates.Sort((a, b) => WorkshopResultMerge.CompareWithRrfTieBreak(
                a.Item, a.RrfScore, b.Item, b.RrfScore, plan.EffectiveSort));
            combinedItems = new List<WorkshopBrowseItem>(allCandidates.Count);
            var seen = new HashSet<ulong>(allCandidates.Count);
            for (int i = 0; i < allCandidates.Count; i++)
            {
                if (seen.Add(allCandidates[i].Item.Id))
                    combinedItems.Add(allCandidates[i].Item);
            }
        }
        else
        {
            combinedItems = WorkshopResultMerge.RoundRobinInterleave(perAuthorRanked);
        }

        uint clampedTotal = totalMatchingSum > uint.MaxValue ? uint.MaxValue : (uint)totalMatchingSum;
        var combinedPage = new WorkshopBrowsePage(
            Items: combinedItems.ToArray(),
            TotalMatching: clampedTotal,
            Page: baseQuery.NormalizedPage,
            PageSize: effectivePageSize,
            BackendSource: backend == WorkshopSearchBackend.Unknown ? WorkshopSearchBackend.HttpSsr : backend,
            DowngradeReasons: combinedReasons,
            IsClientFiltered: false);

        return new WorkshopMultiCreatorPage(
            Combined: combinedPage,
            Slices: slices,
            Plan: plan,
            TotalIsExact: !multiTerm,
            RequestsIssued: requestsIssued);
    }

    private async Task<WorkshopMultiCreatorPage> ExecuteLibraryScanAsync(
        WorkshopCreatorFetchPlan plan,
        WorkshopSearchQuery baseQuery,
        WorkshopMultiCreatorPage? previous,
        CancellationToken ct)
    {
        var filter = WorkshopCreatorClientFilter.Compile(
            baseQuery,
            plan.ClientMatchTerms,
            verifyMatchTerms: plan.ClientMatchTerms.Count > 0);
        string unfilteredSig = BuildUnfilteredScanSignature(baseQuery);

        int n = plan.Authors.Count;
        var itemsByAuthor = new List<WorkshopBrowseItem>[n];
        var seenByAuthor = new HashSet<ulong>[n];
        var nextOffset = new uint[n];
        var pagesScanned = new uint[n];
        var scannedCount = new uint[n];
        var authorTotal = new uint[n];
        var lastPageSize = new uint[n];
        var hasMore = new bool[n];
        var sliceState = new WorkshopCreatorSliceState[n];
        var retryAfter = new TimeSpan?[n];
        var diagnostics = new WorkshopDiagnostic?[n];
        int totalMatched = 0;

        for (int i = 0; i < n; i++)
        {
            itemsByAuthor[i] = [];
            seenByAuthor[i] = [];
            if (previous is not null && i < previous.Slices.Count && previous.Slices[i].AuthorId == plan.Authors[i].SteamId64)
            {
                var prev = previous.Slices[i];
                itemsByAuthor[i].AddRange(prev.Items);
                for (int k = 0; k < prev.Items.Count; k++) seenByAuthor[i].Add(prev.Items[k].Id);
                totalMatched += prev.Items.Count;
                pagesScanned[i] = prev.PagesScanned;
                uint prevSize = prev.LastPageSize > 0 ? prev.LastPageSize : WorkshopPagination.HttpSsrPageSize;
                nextOffset[i] = prev.NextScanOffset > 0 ? prev.NextScanOffset : prev.PagesScanned * prevSize;
                scannedCount[i] = prev.Scanned;
                authorTotal[i] = prev.AuthorTotal;
                lastPageSize[i] = prev.LastPageSize;
                hasMore[i] = prev.HasMore && prev.State != WorkshopCreatorSliceState.PrivateProfile;
                sliceState[i] = prev.State == WorkshopCreatorSliceState.RateLimited
                    ? WorkshopCreatorSliceState.Ok
                    : prev.State;
                retryAfter[i] = prev.State == WorkshopCreatorSliceState.RateLimited ? null : prev.RetryAfter;
                diagnostics[i] = prev.Diagnostic;
            }
            else
            {
                nextOffset[i] = 0u;
                hasMore[i] = true;
                sliceState[i] = WorkshopCreatorSliceState.Ok;
            }
        }

        int requestsIssued = 0;
        bool isContinue = previous is not null;
        int maxPagesCap = isContinue ? int.MaxValue : WorkshopCreatorQueryPlanner.LibraryScanMaxAutoPagesPerAuthor;
        int targetMatches = isContinue
            ? totalMatched + WorkshopCreatorQueryPlanner.LibraryScanTargetMatches
            : WorkshopCreatorQueryPlanner.LibraryScanTargetMatches;
        WorkshopSearchBackend backend = previous?.Combined.BackendSource ?? WorkshopSearchBackend.Unknown;
        WorkshopDowngradeReason combinedReasons = previous?.Combined.DowngradeReasons ?? WorkshopDowngradeReason.None;
        bool rateLimited = false;

        while (requestsIssued < plan.RequestBudget && !rateLimited)
        {
            if (totalMatched >= targetMatches)
                break;

            bool madeProgress = false;
            for (int i = 0; i < n && requestsIssued < plan.RequestBudget && !rateLimited; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (!hasMore[i] || pagesScanned[i] >= maxPagesCap) continue;
                if (totalMatched >= targetMatches) break;

                var author = plan.Authors[i];
                bool isNativeNow = plan.IsNativeOnly || _isHttpRateLimited() || _isHttpCircuitOpen();
                uint expectedPageSize = isNativeNow
                    ? WorkshopPagination.NativeSteamPageSize
                    : WorkshopPagination.HttpSsrPageSize;
                string backendKey = isNativeNow ? "nat" : "web";
                // Resume by item offset so HTTP(30) <-> Native(50) backend flips never skip items.
                uint p = (nextOffset[i] / expectedPageSize) + 1u;
                int ver = GetAuthorCacheVersion(author.SteamId64);
                string cacheKey = BuildCacheKey(author.SteamId64, ver, "", unfilteredSig, WorkshopBrowseSort.MostRecent, backendKey, p);

                WorkshopBrowsePage? page;
                if (TryGetCachedPage(cacheKey, out var cached))
                {
                    page = cached;
                }
                else
                {
                    await PaceDispatchAsync(ct).ConfigureAwait(false);
                    var scanQuery = new WorkshopSearchQuery
                    {
                        Mode = WorkshopBrowseMode.AuthorPublished,
                        AuthorSteamId = author.SteamId64,
                        Sort = WorkshopBrowseSort.MostRecent,
                        RatingFilter = baseQuery.RatingFilter,
                        RequiredTags = baseQuery.RequiredTags,
                        RequiredTagGroups = baseQuery.RequiredTagGroups,
                        ExcludedTags = baseQuery.ExcludedTags,
                        Categories = baseQuery.Categories,
                        Page = p
                    };

                    requestsIssued++;
                    try
                    {
                        page = await _gateway.GetAuthorPublishedAsync(author.SteamId64, scanQuery, ct).ConfigureAwait(false);
                        if ((page.DowngradeReasons & WorkshopDowngradeReason.AuthorPrivateProfile) != 0)
                        {
                            sliceState[i] = WorkshopCreatorSliceState.PrivateProfile;
                            hasMore[i] = false;
                            continue;
                        }
                        string actualBackend = page.BackendSource == WorkshopSearchBackend.NativeSteamUgc ? "nat" : "web";
                        string storeKey = string.Equals(actualBackend, backendKey, StringComparison.Ordinal)
                            ? cacheKey
                            : BuildCacheKey(author.SteamId64, ver, "", unfilteredSig, WorkshopBrowseSort.MostRecent, actualBackend, p);
                        SetCachedPage(storeKey, page);
                    }
                    catch (WorkshopHttpRateLimitException rateEx)
                    {
                        TimeSpan wait = rateEx.RetryAfter > TimeSpan.Zero ? rateEx.RetryAfter : TimeSpan.FromSeconds(30);
                        sliceState[i] = WorkshopCreatorSliceState.RateLimited;
                        retryAfter[i] = wait;
                        rateLimited = true;
                        break;
                    }
                    catch (HttpRequestException httpEx) when (httpEx.StatusCode == HttpStatusCode.TooManyRequests)
                    {
                        sliceState[i] = WorkshopCreatorSliceState.RateLimited;
                        retryAfter[i] = TimeSpan.FromSeconds(30);
                        rateLimited = true;
                        break;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        sliceState[i] = WorkshopCreatorSliceState.Failed;
                        diagnostics[i] = WorkshopDiagnostics.Classify(ex);
                        hasMore[i] = false;
                        continue;
                    }
                }

                madeProgress = true;
                uint actualPageSize = page.EffectivePageSize > 0 ? page.EffectivePageSize : expectedPageSize;
                lastPageSize[i] = actualPageSize;
                pagesScanned[i]++;
                uint pageStartOffset = (p - 1u) * actualPageSize;
                uint overlap = nextOffset[i] > pageStartOffset ? nextOffset[i] - pageStartOffset : 0u;
                uint newlyScanned = (uint)page.Items.Count > overlap ? (uint)page.Items.Count - overlap : 0u;
                scannedCount[i] += newlyScanned;
                // Advance cursor to the end of the fetched page slot so sparse pages advance cleanly
                // while HTTP(30) <-> Native(50) backend flips resume at exact item offset without skipping items.
                uint slotEndOffset = p * actualPageSize;
                if (page.TotalMatching > authorTotal[i]) authorTotal[i] = page.TotalMatching;
                nextOffset[i] = authorTotal[i] > 0 ? Math.Min(authorTotal[i], slotEndOffset) : slotEndOffset;
                if (backend == WorkshopSearchBackend.Unknown && page.BackendSource != WorkshopSearchBackend.Unknown)
                    backend = page.BackendSource;
                combinedReasons |= page.DowngradeReasons;
                sliceState[i] = WorkshopCreatorSliceState.Ok;
                retryAfter[i] = null;

                var matched = WorkshopCreatorClientFilter.FilterPage(page.Items, filter);
                for (int m = 0; m < matched.Count; m++)
                {
                    var item = AttachCreatorName(matched[m], author.SafeDisplayName);
                    if (seenByAuthor[i].Add(item.Id))
                    {
                        itemsByAuthor[i].Add(item);
                        totalMatched++;
                    }
                }

                hasMore[i] = page.HasNextPage && page.Items.Count > 0
                    && (authorTotal[i] == 0 || nextOffset[i] < authorTotal[i]);
            }

            if (!madeProgress) break;
        }

        if (rateLimited)
        {
            for (int i = 0; i < n; i++)
            {
                if (pagesScanned[i] == 0 && sliceState[i] != WorkshopCreatorSliceState.PrivateProfile)
                {
                    sliceState[i] = WorkshopCreatorSliceState.RateLimited;
                    retryAfter[i] ??= TimeSpan.FromSeconds(30);
                }
            }
        }

        var slices = new List<WorkshopCreatorSlice>(n);
        var buckets = new List<IReadOnlyList<WorkshopBrowseItem>>(n);
        for (int i = 0; i < n; i++)
        {
            var author = plan.Authors[i];
            if (WorkshopResultMerge.UsesMetricSort(plan.EffectiveSort))
                itemsByAuthor[i].Sort((a, b) => WorkshopResultMerge.CompareWithRrfTieBreak(a, 0, b, 0, plan.EffectiveSort));
            var arr = itemsByAuthor[i].ToArray();
            buckets.Add(arr);

            var state = sliceState[i];
            if (state == WorkshopCreatorSliceState.Ok && arr.Length == 0)
                state = WorkshopCreatorSliceState.Empty;

            slices.Add(new WorkshopCreatorSlice(
                AuthorId: author.SteamId64,
                Name: author.SafeDisplayName,
                Items: arr,
                AuthorTotal: authorTotal[i],
                Scanned: scannedCount[i],
                HasMore: hasMore[i],
                State: state,
                RetryAfter: retryAfter[i],
                Diagnostic: diagnostics[i],
                PagesScanned: pagesScanned[i],
                NextScanOffset: nextOffset[i],
                LastPageSize: lastPageSize[i]));
        }

        List<WorkshopBrowseItem> combinedItems = WorkshopResultMerge.UsesMetricSort(plan.EffectiveSort)
            ? MergeMetricGlobal(buckets, plan.EffectiveSort)
            : WorkshopResultMerge.RoundRobinInterleave(buckets);

        var combinedPage = new WorkshopBrowsePage(
            Items: combinedItems.ToArray(),
            TotalMatching: (uint)combinedItems.Count,
            Page: 1u,
            PageSize: (uint)Math.Max(combinedItems.Count, 1),
            BackendSource: backend == WorkshopSearchBackend.Unknown ? WorkshopSearchBackend.NativeSteamUgc : backend,
            DowngradeReasons: combinedReasons,
            IsClientFiltered: true);

        return new WorkshopMultiCreatorPage(
            Combined: combinedPage,
            Slices: slices,
            Plan: plan,
            TotalIsExact: false,
            RequestsIssued: (previous?.RequestsIssued ?? 0) + requestsIssued);
    }

    private static List<WorkshopBrowseItem> MergeMetricGlobal(
        List<IReadOnlyList<WorkshopBrowseItem>> buckets,
        WorkshopBrowseSort sort)
    {
        var all = new List<WorkshopBrowseItem>();
        var seen = new HashSet<ulong>();
        for (int b = 0; b < buckets.Count; b++)
        {
            var list = buckets[b];
            for (int i = 0; i < list.Count; i++)
            {
                if (seen.Add(list[i].Id)) all.Add(list[i]);
            }
        }
        all.Sort((a, b) => WorkshopResultMerge.CompareWithRrfTieBreak(a, 0, b, 0, sort));
        return all;
    }

    private async Task PaceDispatchAsync(CancellationToken ct)
    {
        long spacingMs = (long)_minDispatchSpacing.TotalMilliseconds;
        if (spacingMs <= 0) return;

        long waitMs;
        lock (_pacingGate)
        {
            long now = Environment.TickCount64;
            long earliest = _lastDispatchTickMs + spacingMs;
            if (now >= earliest)
            {
                _lastDispatchTickMs = now;
                waitMs = 0;
            }
            else
            {
                waitMs = earliest - now;
                _lastDispatchTickMs = earliest;
            }
        }

        if (waitMs > 0)
            await Task.Delay(TimeSpan.FromMilliseconds(waitMs), ct).ConfigureAwait(false);
    }

    private bool TryGetCachedPage(string key, out WorkshopBrowsePage page)
    {
        if (_pageCache.TryGetValue(key, out var entry) && entry.ExpiresUtc > _timeProvider.GetUtcNow())
        {
            page = entry.Page;
            return true;
        }
        page = default!;
        return false;
    }

    private void SetCachedPage(string key, WorkshopBrowsePage page) =>
        _pageCache.Set(key, new CachedPageEntry(page, _timeProvider.GetUtcNow() + PageCacheTtl));

    private static WorkshopBrowseItem AttachCreatorName(WorkshopBrowseItem item, string? fallbackName)
    {
        if (string.IsNullOrWhiteSpace(fallbackName)) return item;
        if (!string.IsNullOrWhiteSpace(item.CreatorName)) return item;
        return item with { CreatorNameOverride = fallbackName };
    }

    internal static string BuildCacheKey(
        ulong authorId,
        int authorVersion,
        string searchTerm,
        string filterSig,
        WorkshopBrowseSort sort,
        string backendKey,
        uint page)
    {
        string termNorm = TextKey.Normalize(searchTerm);
        return $"{authorId}v{authorVersion}|{backendKey}|{termNorm}|{filterSig}|{(int)sort}|{page}";
    }

    private static string BuildFilterSignature(WorkshopSearchQuery q)
    {
        string tagGroups = q.RequiredTagGroups.Count == 0
            ? ""
            : string.Join("/", Array.ConvertAll(
                q.RequiredTagGroups is WorkshopTagGroup[] arr ? arr : [.. q.RequiredTagGroups],
                static g => string.Join(",", g.GetNormalizedTags())));

        return string.Join(";",
            (int)q.RatingFilter,
            string.Join(",", q.ExcludedTerms),
            string.Join(",", q.RequiredTags),
            tagGroups,
            string.Join(",", q.ExcludedTags),
            string.Join(",", q.Categories),
            string.Join(",", q.WallpaperTypes),
            string.Join(",", q.Resolution?.Tags ?? []),
            q.Resolution?.IncludeDynamic == true ? "D" : "",
            q.Resolution?.IncludeMultiMonitor == true ? "M" : "",
            q.Resolution?.IncludePortrait == true ? "P" : "");
    }

    private static string BuildUnfilteredScanSignature(WorkshopSearchQuery q) => string.Join(";",
        "scan",
        (int)q.RatingFilter,
        string.Join(",", q.RequiredTags),
        string.Join(",", q.ExcludedTags),
        string.Join(",", q.Categories));

    public static uint ComputeMaxAuthorPages(WorkshopMultiCreatorPage page)
    {
        uint maxPages = 0;
        uint fallbackSize = page.Combined.EffectivePageSize;
        for (int i = 0; i < page.Slices.Count; i++)
        {
            uint sz = page.Slices[i].LastPageSize > 0 ? page.Slices[i].LastPageSize : fallbackSize;
            uint p = WorkshopPagination.ComputeTotalPages(page.Slices[i].AuthorTotal, sz);
            if (p > maxPages) maxPages = p;
        }
        return maxPages;
    }
}
