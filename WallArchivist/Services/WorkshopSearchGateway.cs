namespace WallArchivist.Services;

/// <summary>
/// Full pure-.NET Workshop browser gateway contract (zero WinUI dependency, fully mockable offline).
/// Extends <see cref="IWorkshopSearchGateway"/> so existing search consumers (Bilibili Harvest,
/// Screenshot Import, Author Resolver) continue working unchanged while the Workshop browser,
/// controller, cache, and download queue talk through a single unified interface.
/// </summary>
internal interface IWorkshopBrowserGateway : IWorkshopSearchGateway
{
    WorkshopGatewayCapabilities Capabilities { get; }

    Task<WorkshopBrowsePage> BrowseCollectionsAsync(
        WorkshopSearchQuery query,
        CancellationToken ct);

    Task<WorkshopBrowsePage> GetCollectionChildrenAsync(
        ulong collectionId,
        uint page,
        WallpaperRatingFilter ratingFilter,
        CancellationToken ct);

    Task<WorkshopBrowsePage> GetAuthorPublishedAsync(
        ulong authorSteamId,
        WorkshopSearchQuery query,
        CancellationToken ct);

    Task<WorkshopBrowseItem?> GetItemDetailAsync(
        ulong workshopId,
        bool includeAdditionalPreviews,
        bool includeLongDescription,
        bool includeChildren,
        CancellationToken ct);

    Task<IReadOnlyDictionary<ulong, WorkshopDownloadStatus>> GetDownloadStatusesAsync(
        IReadOnlyList<ulong> ids,
        CancellationToken ct);

    /// <summary>
    /// Subscribes in bounded chunks (releasing native Steam lock between chunks so progress polling
    /// and cancellation remain responsive).
    /// </summary>
    Task<WorkshopSubscribeResult> SubscribeChunkedAsync(
        IReadOnlyList<ulong> ids,
        bool expandCollections,
        bool triggerDownload,
        int chunkSize,
        IProgress<int>? progress,
        CancellationToken ct);

    Task<WorkshopUnsubscribeResult> UnsubscribeAsync(
        IReadOnlyList<ulong> ids,
        IProgress<int>? progress,
        CancellationToken ct);
}

/// <summary>
/// Optional extension callbacks injected by Wave 1A backend adapters (enhanced HTTP SSR,
/// native <c>ISteamUGC</c> date ranges/collections/author queries, or opt-in user Web API)
/// without modifying <see cref="LiveWorkshopBrowserGateway"/> or breaking offline mocks.
/// </summary>
internal sealed record WorkshopBrowserBackendHandlers
{
    public Func<WorkshopSearchQuery, CancellationToken, Task<WorkshopBrowsePage>>? ExtendedBrowseAsync { get; init; }
    public Func<WorkshopSearchQuery, CancellationToken, Task<WorkshopBrowsePage>>? CollectionsBrowseAsync { get; init; }
    public Func<ulong, uint, WallpaperRatingFilter, CancellationToken, Task<WorkshopBrowsePage>>? CollectionChildrenAsync { get; init; }
    public Func<ulong, WorkshopSearchQuery, CancellationToken, Task<WorkshopBrowsePage>>? AuthorPublishedAsync { get; init; }
    public Func<ulong, bool, bool, bool, CancellationToken, Task<WorkshopBrowseItem?>>? ItemDetailAsync { get; init; }
    public WorkshopGatewayCapabilities? CapabilityOverrides { get; init; }
}

/// <summary>
/// Default adapter bridging <see cref="IWorkshopBrowserGateway"/> to existing
/// <see cref="WorkshopSubscriptions"/> methods while leaving clean plug-in seams for Wave 1A
/// backend protocols and Wave 1B controller/cache/queue consumers.
/// </summary>
internal sealed class LiveWorkshopBrowserGateway : IWorkshopBrowserGateway
{
    public const int DefaultSubscribeChunkSize = 8;
    public const int MaxSubscribeChunkSize = 8;

    private readonly Func<string?> _engineExecutableProvider;
    private readonly Func<ulong, bool> _isLocallyInstalled;
    private readonly Func<ulong, string?> _getCachedAuthorName;
    private readonly Func<string, CancellationToken, Task<byte[]?>>? _downloadPreviewBytesAsync;
    private readonly Func<byte[], CancellationToken, Task<DecodedImageBuffer?>>? _decodeImageBytesAsync;
    private readonly WorkshopBrowserBackendHandlers _handlers;

    public LiveWorkshopBrowserGateway(
        string? engineExecutable,
        Func<ulong, bool> isLocallyInstalled,
        Func<ulong, string?> getCachedAuthorName,
        Func<string, CancellationToken, Task<byte[]?>>? downloadPreviewBytesAsync = null,
        Func<byte[], CancellationToken, Task<DecodedImageBuffer?>>? decodeImageBytesAsync = null,
        WorkshopBrowserBackendHandlers? backendHandlers = null)
        : this(
            () => engineExecutable,
            isLocallyInstalled,
            getCachedAuthorName,
            downloadPreviewBytesAsync,
            decodeImageBytesAsync,
            backendHandlers)
    {
    }

    public LiveWorkshopBrowserGateway(
        Func<string?> engineExecutableProvider,
        Func<ulong, bool> isLocallyInstalled,
        Func<ulong, string?> getCachedAuthorName,
        Func<string, CancellationToken, Task<byte[]?>>? downloadPreviewBytesAsync = null,
        Func<byte[], CancellationToken, Task<DecodedImageBuffer?>>? decodeImageBytesAsync = null,
        WorkshopBrowserBackendHandlers? backendHandlers = null)
    {
        ArgumentNullException.ThrowIfNull(engineExecutableProvider);
        ArgumentNullException.ThrowIfNull(isLocallyInstalled);
        ArgumentNullException.ThrowIfNull(getCachedAuthorName);

        _engineExecutableProvider = engineExecutableProvider;
        _isLocallyInstalled = isLocallyInstalled;
        _getCachedAuthorName = getCachedAuthorName;
        _downloadPreviewBytesAsync = downloadPreviewBytesAsync;
        _decodeImageBytesAsync = decodeImageBytesAsync;
        _handlers = backendHandlers ?? new WorkshopBrowserBackendHandlers();
        Capabilities = _handlers.CapabilityOverrides ?? new WorkshopGatewayCapabilities(
            SupportsCollections: _handlers.CollectionsBrowseAsync is not null,
            SupportsCollectionChildren: true,
            SupportsAuthorPublished: _handlers.AuthorPublishedAsync is not null,
            SupportsTagGroupsOr: _handlers.ExtendedBrowseAsync is not null,
            SupportsDateRanges: _handlers.ExtendedBrowseAsync is not null,
            SupportsAdditionalPreviews: _handlers.ItemDetailAsync is not null,
            SupportsLongDescription: _handlers.ItemDetailAsync is not null,
            SupportsCursorPagination: false,
            SupportsMostFavoritedNative: false,
            SupportsUnsubscribe: true,
            SupportsDownloadStatus: true,
            SupportsNativeSubscription: true);
    }

    public WorkshopGatewayCapabilities Capabilities { get; }

    public Task<IReadOnlyDictionary<string, IReadOnlyList<WorkshopRemoteItem>>> BatchSearchGroupedAsync(
        IReadOnlyList<string> queries,
        int maxPerQuery,
        WorkshopSearchSort sort,
        string? requiredTypeTag,
        WallpaperRatingFilter ratingFilter,
        IProgress<string>? progress,
        CancellationToken ct) =>
        WorkshopSubscriptions.BatchSearchGroupedAsync(
            _engineExecutableProvider(), queries, maxPerQuery, sort, requiredTypeTag, ratingFilter, progress, ct);

    public Task<WorkshopSearchPage> SearchAsync(
        string query,
        WorkshopSearchSort sort,
        string? requiredTypeTag,
        WallpaperRatingFilter ratingFilter,
        uint page,
        CancellationToken ct) =>
        WorkshopSubscriptions.SearchWorkshopAsync(
            _engineExecutableProvider(), query, sort, requiredTypeTag, ratingFilter, page, ct);

    public async Task<WorkshopBrowsePage> BrowseAsync(WorkshopSearchQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        ct.ThrowIfCancellationRequested();

        switch (query.Mode)
        {
            case WorkshopBrowseMode.Collections:
                return await BrowseCollectionsAsync(query, ct).ConfigureAwait(false);
            case WorkshopBrowseMode.CollectionChildren when query.CollectionId != 0:
                return await GetCollectionChildrenAsync(query.CollectionId, query.NormalizedPage, query.RatingFilter, ct).ConfigureAwait(false);
            case WorkshopBrowseMode.AuthorPublished when query.AuthorSteamId != 0:
                return await GetAuthorPublishedAsync(query.AuthorSteamId, query, ct).ConfigureAwait(false);
        }

        if (_handlers.ExtendedBrowseAsync is { } extendedHandler)
            return await extendedHandler(query, ct).ConfigureAwait(false);

        bool triedHttp = WorkshopSubscriptions.PreferHttpDiscovery && !WorkshopSubscriptions.IsHttpBrowseCircuitOpen;
        var legacySort = WorkshopQueryTypeMapper.ToLegacySort(query.Sort, out _, out _);
        var reasons = WorkshopQueryTypeMapper.DescribeLegacySearchDowngrades(query, out string? notice);
        var legacyPage = await SearchAsync(
            query.SearchText,
            legacySort,
            query.BuildLegacySingleTypeTag(),
            query.RatingFilter,
            query.NormalizedPage,
            ct).ConfigureAwait(false);

        // Note: Wave 1A should return actual BackendSource from the underlying search call to avoid
        // inferring HTTP->Native fallback via the global IsHttpBrowseCircuitOpen flag under concurrency.
        bool fellBackToNative = triedHttp && WorkshopSubscriptions.IsHttpBrowseCircuitOpen;
        WorkshopSearchBackend backend = triedHttp && !fellBackToNative
            ? WorkshopSearchBackend.HttpSsr
            : WorkshopSearchBackend.NativeSteamUgc;
        if (fellBackToNative)
        {
            reasons |= WorkshopDowngradeReason.HttpCircuitFallbackToNative;
            notice = string.IsNullOrWhiteSpace(notice)
                ? "HTTP SSR circuit opened; fell back to native ISteamUGC."
                : $"{notice} HTTP SSR circuit opened; fell back to native ISteamUGC.";
        }

        return WorkshopBrowsePage.FromLegacyPage(
            legacyPage,
            backend: backend,
            downgradeNotice: notice,
            downgradeReasons: reasons);
    }

    public async Task<WorkshopBrowsePage> BrowseCollectionsAsync(WorkshopSearchQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        ct.ThrowIfCancellationRequested();

        if (_handlers.CollectionsBrowseAsync is { } handler)
            return await handler(query with { Mode = WorkshopBrowseMode.Collections }, ct).ConfigureAwait(false);

        return new WorkshopBrowsePage(
            Items: [],
            TotalMatching: 0u,
            Page: query.NormalizedPage,
            PageSize: WorkshopPagination.HttpSsrPageSize,
            BackendSource: WorkshopSearchBackend.LegacyGateway,
            DowngradeNotice: "Collections browsing requires a Wave 1A backend handler.",
            DowngradeReasons: WorkshopDowngradeReason.CollectionsModeUnsupported | WorkshopDowngradeReason.LegacyGatewayFallback);
    }

    public async Task<WorkshopBrowsePage> GetCollectionChildrenAsync(
        ulong collectionId,
        uint page,
        WallpaperRatingFilter ratingFilter,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        uint safePage = Math.Max(1u, page);
        if (collectionId == 0)
        {
            return new WorkshopBrowsePage([], 0u, safePage, WorkshopPagination.HttpSsrPageSize, BackendSource: WorkshopSearchBackend.Unknown);
        }

        if (_handlers.CollectionChildrenAsync is { } handler)
            return await handler(collectionId, safePage, ratingFilter, ct).ConfigureAwait(false);

        var lookup = await WorkshopSubscriptions.QueryItemsByIdsAsync(
            _engineExecutableProvider(), [collectionId], expandCollections: true, progress: null, ct).ConfigureAwait(false);

        var rawChildren = lookup.Items.Where(i => i.Id != collectionId).ToArray();
        var filtered = ratingFilter == WallpaperRatingFilter.All
            ? rawChildren
            : rawChildren.Where(i => ratingFilter.Allows(i.Rating)).ToArray();

        bool clientFiltered = ratingFilter != WallpaperRatingFilter.All && filtered.Length != rawChildren.Length;
        return new WorkshopBrowsePage(
            Items: filtered.Select(static i => WorkshopBrowseItem.FromRemoteItem(i)).ToArray(),
            TotalMatching: (uint)filtered.Length,
            Page: 1u,
            PageSize: (uint)Math.Max(filtered.Length, 1),
            BackendSource: WorkshopSearchBackend.HttpDetailsApi,
            IsClientFiltered: clientFiltered,
            UnfilteredPageItemCount: (uint)rawChildren.Length);
    }

    public async Task<WorkshopBrowsePage> GetAuthorPublishedAsync(
        ulong authorSteamId,
        WorkshopSearchQuery query,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        ct.ThrowIfCancellationRequested();

        if (authorSteamId == 0)
        {
            return new WorkshopBrowsePage([], 0u, query.NormalizedPage, WorkshopPagination.HttpSsrPageSize, BackendSource: WorkshopSearchBackend.Unknown);
        }

        if (_handlers.AuthorPublishedAsync is { } handler)
            return await handler(authorSteamId, query with { Mode = WorkshopBrowseMode.AuthorPublished, AuthorSteamId = authorSteamId }, ct).ConfigureAwait(false);

        return new WorkshopBrowsePage(
            Items: [],
            TotalMatching: 0u,
            Page: query.NormalizedPage,
            PageSize: WorkshopPagination.HttpSsrPageSize,
            BackendSource: WorkshopSearchBackend.LegacyGateway,
            DowngradeNotice: "Author published listing requires a Wave 1A backend handler.",
            DowngradeReasons: WorkshopDowngradeReason.AuthorModeUnsupported | WorkshopDowngradeReason.LegacyGatewayFallback);
    }

    public async Task<WorkshopBrowseItem?> GetItemDetailAsync(
        ulong workshopId,
        bool includeAdditionalPreviews,
        bool includeLongDescription,
        bool includeChildren,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (workshopId == 0) return null;

        if (_handlers.ItemDetailAsync is { } handler)
            return await handler(workshopId, includeAdditionalPreviews, includeLongDescription, includeChildren, ct).ConfigureAwait(false);

        string? exe = _engineExecutableProvider();
        var parentLookup = await WorkshopSubscriptions.QueryItemsByIdsAsync(
            exe, [workshopId], expandCollections: false, progress: null, ct).ConfigureAwait(false);
        var parent = parentLookup.Items.FirstOrDefault(i => i.Id == workshopId);
        if (parent is null) return null;

        ulong[] childIds = [];
        bool isCollection = false;
        if (includeChildren && parent.FileSizeBytes == 0)
        {
            var expanded = await WorkshopSubscriptions.QueryItemsByIdsAsync(
                exe, [workshopId], expandCollections: true, progress: null, ct).ConfigureAwait(false);
            childIds = expanded.Items
                .Select(static i => i.Id)
                .Where(id => id != 0 && id != workshopId)
                .Distinct()
                .ToArray();
            isCollection = childIds.Length > 0;
        }

        return WorkshopBrowseItem.FromRemoteItem(
            parent,
            childIds: childIds,
            isCollection: isCollection,
            numChildren: isCollection ? (uint)childIds.Length : null);
    }

    public Task<WorkshopDetailsLookupResult> QueryByIdsAsync(
        IReadOnlyList<ulong> ids,
        bool expandCollections,
        IProgress<string>? progress,
        CancellationToken ct) =>
        WorkshopSubscriptions.QueryItemsByIdsAsync(_engineExecutableProvider(), ids, expandCollections, progress, ct);

    public Task<byte[]?> DownloadPreviewBytesAsync(string previewUrl, CancellationToken ct) =>
        _downloadPreviewBytesAsync is not null
            ? _downloadPreviewBytesAsync(previewUrl, ct)
            : Task.FromResult<byte[]?>(null);

    public Task<DecodedImageBuffer?> DecodeImageBytesAsync(byte[] encodedBytes, CancellationToken ct) =>
        _decodeImageBytesAsync is not null
            ? _decodeImageBytesAsync(encodedBytes, ct)
            : Task.FromResult<DecodedImageBuffer?>(null);

    public Task<WorkshopSubscribeResult> SubscribeAsync(
        IReadOnlyList<ulong> ids,
        bool expandCollections,
        bool triggerDownload,
        IProgress<int>? progress,
        CancellationToken ct) =>
        WorkshopSubscriptions.SubscribeAsync(_engineExecutableProvider(), ids, expandCollections, triggerDownload, progress, ct);

    public Task<IReadOnlyDictionary<ulong, WorkshopDownloadStatus>> GetDownloadStatusesAsync(
        IReadOnlyList<ulong> ids,
        CancellationToken ct) =>
        WorkshopSubscriptions.GetDownloadStatusesAsync(_engineExecutableProvider(), ids, ct);

    public async Task<WorkshopSubscribeResult> SubscribeChunkedAsync(
        IReadOnlyList<ulong> ids,
        bool expandCollections,
        bool triggerDownload,
        int chunkSize,
        IProgress<int>? progress,
        CancellationToken ct)
    {
        var distinct = ids.Where(id => id != 0).Distinct().ToArray();
        var succeeded = new HashSet<ulong>();
        var alreadySubscribed = new HashSet<ulong>();
        var downloadTriggered = new HashSet<ulong>();
        var unconfirmed = new HashSet<ulong>();
        var notAttempted = distinct.ToHashSet();
        int expandedCollections = 0;

        if (distinct.Length == 0 || ct.IsCancellationRequested)
            return new(succeeded, alreadySubscribed, downloadTriggered, unconfirmed, notAttempted, expandedCollections);

        int safeChunkSize = Math.Clamp(chunkSize, 1, MaxSubscribeChunkSize);
        string? exe = _engineExecutableProvider();
        int reportedCompleted = 0;

        foreach (ulong[] chunk in distinct.Chunk(safeChunkSize))
        {
            if (ct.IsCancellationRequested) break;

            // Only expand collections on chunk calls that can carry collection IDs; progress reports cumulative items.
            var chunkResult = await WorkshopSubscriptions.SubscribeAsync(
                exe, chunk, expandCollections, triggerDownload, progress: null, ct).ConfigureAwait(false);

            succeeded.UnionWith(chunkResult.Succeeded);
            alreadySubscribed.UnionWith(chunkResult.AlreadySubscribed);
            downloadTriggered.UnionWith(chunkResult.DownloadTriggered);
            unconfirmed.UnionWith(chunkResult.Unconfirmed);
            notAttempted.ExceptWith(chunk);
            notAttempted.UnionWith(chunkResult.NotAttempted);
            expandedCollections += chunkResult.ExpandedCollections;

            int attemptedInChunk = chunk.Count(id => !chunkResult.NotAttempted.Contains(id));
            bool chunkDidWork = attemptedInChunk > 0
                || chunkResult.ExpandedCollections > 0
                || chunkResult.Succeeded.Count > 0
                || chunkResult.AlreadySubscribed.Count > 0
                || chunkResult.Unconfirmed.Count > 0;
            if (chunkDidWork)
            {
                reportedCompleted += expandCollections ? chunk.Length : attemptedInChunk;
                progress?.Report(Math.Min(reportedCompleted, distinct.Length));
            }

            // Stop early if an entire chunk failed to receive acknowledgement from Steam.
            if (chunkResult.Succeeded.Count == 0 && chunkResult.AlreadySubscribed.Count == 0 && chunkResult.Unconfirmed.Count > 0)
                break;
        }

        return new(succeeded, alreadySubscribed, downloadTriggered, unconfirmed, notAttempted, expandedCollections);
    }

    public Task<WorkshopUnsubscribeResult> UnsubscribeAsync(
        IReadOnlyList<ulong> ids,
        IProgress<int>? progress,
        CancellationToken ct) =>
        WorkshopSubscriptions.UnsubscribeAsync(_engineExecutableProvider(), ids, progress, ct);

    public bool IsLocallyInstalled(ulong workshopId) => _isLocallyInstalled(workshopId);

    public string? GetCachedAuthorName(ulong ownerSteamId) => _getCachedAuthorName(ownerSteamId);
}
