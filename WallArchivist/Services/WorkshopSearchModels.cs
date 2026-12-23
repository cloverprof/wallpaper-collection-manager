using System.Globalization;
using System.Text.Json.Serialization;

namespace WallArchivist.Services;

/// <summary>
/// Browse target mode for the built-in Workshop browser.
/// </summary>
internal enum WorkshopBrowseMode
{
    Items,
    Collections,
    AuthorPublished,
    CollectionChildren
}

/// <summary>
/// Full sort options exposed by the Workshop browser (extends legacy <see cref="WorkshopSearchSort"/>
/// with <see cref="MostFavorited"/>).
/// </summary>
internal enum WorkshopBrowseSort
{
    Relevance,
    TrendingDay,
    TrendingWeek,
    TrendingMonth,
    TrendingYear,
    MostSubscribed,
    MostFavorited,
    TopRated,
    MostRecent,
    LastUpdated
}

/// <summary>
/// Identifies which backend produced a <see cref="WorkshopBrowsePage"/> so the UI can show
/// honest source badges and pagination rules without silent downgrades.
/// </summary>
internal enum WorkshopSearchBackend
{
    Unknown,
    HttpSsr,
    HttpDetailsApi,
    NativeSteamUgc,
    UserWebApi,
    SessionCache,
    LegacyGateway
}

/// <summary>
/// Structured downgrade/filtering flags so UI layers can render localized explanations
/// without hardcoding UI strings inside service contracts.
/// </summary>
[Flags]
internal enum WorkshopDowngradeReason
{
    None = 0,
    MostFavoritedUnavailable = 1 << 0,
    ExtendedFiltersUnsupported = 1 << 1,
    TagGroupsOrUnsupported = 1 << 2,
    ExcludedTagsUnsupported = 1 << 3,
    DateRangeUnsupported = 1 << 4,
    CollectionsModeUnsupported = 1 << 5,
    AuthorModeUnsupported = 1 << 6,
    UserApiKeyUnsupported = 1 << 7,
    HttpCircuitFallbackToNative = 1 << 8,
    ClientSideFileSizeFilter = 1 << 9,
    ClientSideDateFilter = 1 << 10,
    LegacyGatewayFallback = 1 << 11
}

/// <summary>
/// Kind of an additional preview attachment returned by Steamworks or Web API details.
/// </summary>
internal enum WorkshopPreviewKind
{
    Image,
    Video,
    YouTubeVideo,
    Sketchfab,
    Other
}

/// <summary>
/// Optional personal Steam Web API key mode. WallArchivist never bundles a developer API key;
/// this channel is strictly opt-in using the user's own locally protected key.
/// </summary>
internal enum WorkshopApiKeyMode
{
    Disabled,
    UserProvidedOptional
}

/// <summary>
/// Native Steamworks <c>ISteamUGC::EUGCQuery</c> integer values used by <c>steam_api64.dll</c>.
/// </summary>
/// <remarks>
/// <para>
/// <strong>ENUM COLLISION WARNING:</strong> Do NOT mix these integer values with
/// <see cref="SteamWebApiQueryType"/> (<c>IPublishedFileService::EPublishedFileQueryType</c>).
/// Critically mismatched values:
/// </para>
/// <list type="bullet">
///   <item><description><c>RankedByTotalUniqueSubscriptions</c>: Native = <b>12</b>, Web API = <b>9</b>.</description></item>
///   <item><description><c>RankedByTotalVotesAsc</c>: Native = <b>9</b>, Web API = <b>10</b>.</description></item>
///   <item><description><c>RankedByVotesUp</c>: Native = <b>10</b>, Web API = <b>11</b>.</description></item>
///   <item><description><c>RankedByTextSearch</c>: Native = <b>11</b>, Web API = <b>12</b>.</description></item>
///   <item><description><c>RankedByLastUpdatedDate</c>: Native = <b>19</b>, Web API = <b>21</b> (Web API 19 is <c>RankedByInappropriateContentRating</c>).</description></item>
/// </list>
/// </remarks>
internal enum SteamUgcQueryType
{
    RankedByVote = 0,
    RankedByPublicationDate = 1,
    AcceptedForGameRankedByAcceptanceDate = 2,
    RankedByTrend = 3,
    FavoritedByFriendsRankedByPublicationDate = 4,
    CreatedByFriendsRankedByPublicationDate = 5,
    RankedByNumTimesReported = 6,
    CreatedByFollowedUsersRankedByPublicationDate = 7,
    NotYetRated = 8,
    RankedByTotalVotesAsc = 9,
    RankedByVotesUp = 10,
    RankedByTextSearch = 11,
    RankedByTotalUniqueSubscriptions = 12,
    RankedByPlaytimeTrend = 13,
    RankedByTotalPlaytime = 14,
    RankedByAveragePlaytimeTrend = 15,
    RankedByLifetimeAveragePlaytime = 16,
    RankedByPlaytimeSessionsTrend = 17,
    RankedByLifetimePlaytimeSessions = 18,
    RankedByLastUpdatedDate = 19
}

/// <summary>
/// Steam Web API <c>IPublishedFileService::EPublishedFileQueryType</c> integer values used by
/// <c>QueryFiles/v1/</c>.
/// </summary>
/// <remarks>
/// <para>
/// <strong>ENUM COLLISION WARNING:</strong> Do NOT mix these integer values with
/// <see cref="SteamUgcQueryType"/> (<c>ISteamUGC::EUGCQuery</c>).
/// Critically mismatched values:
/// </para>
/// <list type="bullet">
///   <item><description><c>9</c>: Web API = <c>RankedByTotalUniqueSubscriptions</c>, Native = <c>RankedByTotalVotesAsc</c>.</description></item>
///   <item><description><c>11</c>: Web API = <c>RankedByVotesUp</c>, Native = <c>RankedByTextSearch</c>.</description></item>
///   <item><description><c>12</c>: Web API = <c>RankedByTextSearch</c>, Native = <c>RankedByTotalUniqueSubscriptions</c>.</description></item>
///   <item><description><c>19</c>: Web API = <c>RankedByInappropriateContentRating</c>, Native = <c>RankedByLastUpdatedDate</c>.</description></item>
///   <item><description><c>21</c>: Web API = <c>RankedByLastUpdatedDate</c> (does not exist in <c>ISteamUGC::EUGCQuery</c>).</description></item>
/// </list>
/// </remarks>
internal enum SteamWebApiQueryType
{
    RankedByVote = 0,
    RankedByPublicationDate = 1,
    AcceptedForGameRankedByAcceptanceDate = 2,
    RankedByTrend = 3,
    FavoritedByFriendsRankedByPublicationDate = 4,
    CreatedByFriendsRankedByPublicationDate = 5,
    RankedByNumTimesReported = 6,
    CreatedByFollowedUsersRankedByPublicationDate = 7,
    NotYetRated = 8,
    RankedByTotalUniqueSubscriptions = 9,
    RankedByTotalVotesAsc = 10,
    RankedByVotesUp = 11,
    RankedByTextSearch = 12,
    RankedByPlaytimeTrend = 13,
    RankedByTotalPlaytime = 14,
    RankedByAveragePlaytimeTrend = 15,
    RankedByLifetimeAveragePlaytime = 16,
    RankedByPlaytimeSessionsTrend = 17,
    RankedByLifetimePlaytimeSessions = 18,
    RankedByInappropriateContentRating = 19,
    RankedByBanContentCheck = 20,
    RankedByLastUpdatedDate = 21
}

/// <summary>
/// A logical OR group of Workshop tags (mapped to <c>AddRequiredTagGroup</c> on native <c>ISteamUGC</c>).
/// Multiple groups are combined with logical AND across groups.
/// </summary>
internal sealed record WorkshopTagGroup(IReadOnlyList<string> AnyOfTags)
{
    public bool IsEmpty => AnyOfTags is null || AnyOfTags.Count == 0 || AnyOfTags.All(string.IsNullOrWhiteSpace);

    public string[] GetNormalizedTags()
    {
        if (AnyOfTags is null || AnyOfTags.Count == 0) return [];
        return AnyOfTags
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }
}

/// <summary>
/// Resolution and aspect-ratio filter constraints for Workshop queries.
/// </summary>
internal sealed record WorkshopResolutionFilter
{
    /// <summary>Exact Steam resolution/layout tags (e.g. "1920 x 1080", "3840 x 2160", "Ultrawide").</summary>
    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>Optional aspect ratio filter codes (e.g. "16:9", "21:9", "32:9", "9:16").</summary>
    public IReadOnlyList<string> AspectRatios { get; init; } = [];

    public int? MinWidth { get; init; }
    public int? MinHeight { get; init; }
    public bool IncludeDynamic { get; init; }
    public bool IncludeMultiMonitor { get; init; }
    public bool IncludePortrait { get; init; }

    public bool IsEmpty =>
        Tags.Count == 0
        && AspectRatios.Count == 0
        && MinWidth is null or <= 0
        && MinHeight is null or <= 0
        && !IncludeDynamic
        && !IncludeMultiMonitor
        && !IncludePortrait;
}

/// <summary>
/// File-size range filter in bytes. Steam SSR and native <c>ISteamUGC</c> expose no server-side
/// file-size filter, so callers must label results as client-side filtered.
/// </summary>
internal sealed record WorkshopFileSizeFilter(long? MinBytes = null, long? MaxBytes = null)
{
    public bool IsRestricted => (MinBytes is > 0) || (MaxBytes is > 0);

    public bool Matches(long fileSizeBytes)
    {
        if (MinBytes is { } min && min > 0 && fileSizeBytes < min) return false;
        if (MaxBytes is { } max && max > 0 && fileSizeBytes > max) return false;
        return true;
    }
}

/// <summary>
/// Inclusive UTC date range for filtering Workshop creation or last-update timestamps.
/// Supported natively via <c>SetTimeCreatedDateRange</c> / <c>SetTimeUpdatedDateRange</c> on <c>ISteamUGC</c>.
/// </summary>
internal sealed record WorkshopDateRange(DateTimeOffset? AfterUtc = null, DateTimeOffset? BeforeUtc = null)
{
    public bool IsRestricted => AfterUtc is not null || BeforeUtc is not null;

    public void ToUnixBounds(out uint afterUnix, out uint beforeUnix)
    {
        afterUnix = ToUnixUInt32(AfterUtc);
        beforeUnix = ToUnixUInt32(BeforeUtc);
    }

    public bool Matches(uint unixSeconds)
    {
        if (!IsRestricted) return true;
        if (unixSeconds == 0) return false;
        ToUnixBounds(out uint afterUnix, out uint beforeUnix);
        if (afterUnix > 0 && unixSeconds < afterUnix) return false;
        if (beforeUnix > 0 && unixSeconds > beforeUnix) return false;
        return true;
    }

    private static uint ToUnixUInt32(DateTimeOffset? value)
    {
        if (value is not { } dto) return 0u;
        long unix = dto.ToUnixTimeSeconds();
        if (unix <= 0) return 0u;
        return unix >= uint.MaxValue ? uint.MaxValue : (uint)unix;
    }
}

/// <summary>
/// Optional user-supplied Steam Web API key configuration. <see cref="ToString"/> redacts the secret.
/// </summary>
internal sealed record WorkshopApiKeyOptions(
    WorkshopApiKeyMode Mode,
    [property: JsonIgnore] string? UserApiKey = null)
{
    public static WorkshopApiKeyOptions Disabled { get; } = new(WorkshopApiKeyMode.Disabled);

    [JsonIgnore]
    public bool IsEnabled => Mode == WorkshopApiKeyMode.UserProvidedOptional && !string.IsNullOrWhiteSpace(UserApiKey);

    public override string ToString() =>
        $"WorkshopApiKeyOptions {{ Mode = {Mode}, HasKey = {!string.IsNullOrWhiteSpace(UserApiKey)} }}";
}

/// <summary>
/// Unified search and browse query contract shared across SSR HTTP, native <c>ISteamUGC</c>,
/// optional user-supplied Web API, controller/cache layers, and offline mock gateways.
/// Defaults to <see cref="WallpaperRatingFilter.Everyone"/> (G-only) for cold-start safety.
/// </summary>
internal sealed record WorkshopSearchQuery
{
    public string SearchText { get; init; } = "";
    public IReadOnlyList<string> ExcludedTerms { get; init; } = [];
    public IReadOnlyList<string> RequiredTags { get; init; } = [];
    public IReadOnlyList<WorkshopTagGroup> RequiredTagGroups { get; init; } = [];
    public IReadOnlyList<string> ExcludedTags { get; init; } = [];
    public IReadOnlyList<string> Categories { get; init; } = [];
    public IReadOnlyList<string> WallpaperTypes { get; init; } = [];
    public WorkshopResolutionFilter? Resolution { get; init; }
    public WallpaperRatingFilter RatingFilter { get; init; } = WallpaperRatingFilter.Everyone;
    public WorkshopFileSizeFilter? FileSize { get; init; }
    public WorkshopBrowseSort Sort { get; init; } = WorkshopBrowseSort.TrendingWeek;

    /// <summary>
    /// Optional explicit trend window in days (e.g. 1, 7, 30, 90, 365).
    /// When <c>0</c>, derived from <see cref="Sort"/>.
    /// </summary>
    public uint TrendDays { get; init; }

    public WorkshopDateRange? CreatedRange { get; init; }
    public WorkshopDateRange? UpdatedRange { get; init; }
    public WorkshopBrowseMode Mode { get; init; } = WorkshopBrowseMode.Items;
    public ulong AuthorSteamId { get; init; }
    public ulong CollectionId { get; init; }
    public uint Page { get; init; } = 1;
    public string? Cursor { get; init; }

    /// <summary>
    /// Optional requested page size (<c>0</c> = backend default: 30 for SSR, 50 for native/Web API).
    /// </summary>
    public uint RequestedPageSize { get; init; }

    public bool HideLocallyInstalled { get; init; }
    public bool IncludeAdditionalPreviews { get; init; }
    public bool IncludeLongDescription { get; init; }
    public bool IncludeChildren { get; init; }
    public WorkshopApiKeyOptions? ApiKeyOptions { get; init; }

    public uint NormalizedPage => Math.Max(1u, Page);

    public bool HasSearchText => !string.IsNullOrWhiteSpace(SearchText);

    public bool HasDateFilters =>
        (CreatedRange is { IsRestricted: true }) || (UpdatedRange is { IsRestricted: true });

    public bool HasTagGroupFilters =>
        RequiredTagGroups.Any(g => !g.IsEmpty);

    public bool HasExtendedFilters =>
        ExcludedTerms.Any(t => !string.IsNullOrWhiteSpace(t))
        || RequiredTags.Any(t => !string.IsNullOrWhiteSpace(t))
        || HasTagGroupFilters
        || ExcludedTags.Any(t => !string.IsNullOrWhiteSpace(t))
        || Categories.Any(t => !string.IsNullOrWhiteSpace(t))
        || WallpaperTypes.Count > 1
        || (Resolution is { IsEmpty: false })
        || HasDateFilters
        || Sort == WorkshopBrowseSort.MostFavorited
        || TrendDays > 0
        || Mode != WorkshopBrowseMode.Items
        || (ApiKeyOptions is { IsEnabled: true });

    public string? BuildLegacySingleTypeTag()
    {
        if (WallpaperTypes.Count != 1) return null;
        string single = (WallpaperTypes[0] ?? "").Trim();
        return single.Length > 0 ? single : null;
    }

    public uint ResolveEffectiveTrendDays() =>
        WorkshopQueryTypeMapper.ResolveEffectiveTrendDays(Sort, HasSearchText, TrendDays);
}

/// <summary>
/// Additional preview image or video attachment associated with a Workshop item.
/// </summary>
internal sealed record WorkshopAdditionalPreview(
    string Url,
    string? VideoId = null,
    WorkshopPreviewKind Kind = WorkshopPreviewKind.Image);

/// <summary>
/// Extended Workshop browse item wrapping the existing <see cref="WorkshopRemoteItem"/>
/// without duplicating its 20 core fields, while adding rich browser/detail metadata.
/// </summary>
internal sealed record WorkshopBrowseItem(
    WorkshopRemoteItem Item,
    string? CreatorNameOverride = null,
    IReadOnlyList<WorkshopAdditionalPreview>? AdditionalPreviews = null,
    string? LongDescription = null,
    IReadOnlyList<ulong>? ChildIds = null,
    bool IsCollection = false,
    uint? NumChildren = null,
    DateTimeOffset? CreatedUtcOverride = null,
    DateTimeOffset? UpdatedUtcOverride = null)
{
    public ulong Id => Item.Id;
    public string Title => Item.Title;
    public ulong OwnerSteamId => Item.OwnerSteamId;

    public string? CreatorName =>
        !string.IsNullOrWhiteSpace(CreatorNameOverride) ? CreatorNameOverride : Item.CreatorName;

    public IReadOnlyList<WorkshopAdditionalPreview> Previews => AdditionalPreviews ?? [];

    public IReadOnlyList<string> AdditionalPreviewUrls =>
        AdditionalPreviews is { Count: > 0 } list
            ? list.Where(p => !string.IsNullOrWhiteSpace(p.Url)).Select(p => p.Url).ToArray()
            : [];

    public IReadOnlyList<ulong> Children => ChildIds ?? [];

    public DateTimeOffset? CreatedUtc =>
        CreatedUtcOverride ?? (Item.CreatedUnix > 0 ? DateTimeOffset.FromUnixTimeSeconds(Item.CreatedUnix) : null);

    public DateTimeOffset? UpdatedUtc =>
        UpdatedUtcOverride ?? (Item.UpdatedUnix > 0 ? DateTimeOffset.FromUnixTimeSeconds(Item.UpdatedUnix) : null);

    public static WorkshopBrowseItem FromRemoteItem(
        WorkshopRemoteItem item,
        string? creatorNameOverride = null,
        IReadOnlyList<WorkshopAdditionalPreview>? additionalPreviews = null,
        string? longDescription = null,
        IReadOnlyList<ulong>? childIds = null,
        bool isCollection = false,
        uint? numChildren = null) =>
        new(
            Item: item,
            CreatorNameOverride: creatorNameOverride,
            AdditionalPreviews: additionalPreviews,
            LongDescription: longDescription,
            ChildIds: childIds,
            IsCollection: isCollection,
            NumChildren: numChildren);
}

/// <summary>
/// Pagination constants and overflow-safe helpers. Fixes the historical 30 (SSR) vs 50 (Native)
/// mismatch that disabled the Next Page button when 31..50 items matched.
/// </summary>
internal static class WorkshopPagination
{
    public const uint HttpSsrPageSize = 30u;
    public const uint NativeSteamPageSize = 50u;
    public const uint WebApiDefaultPageSize = 50u;
    public const uint MaxPageNumber = 1000u;

    public static uint DefaultPageSizeFor(WorkshopSearchBackend backend) => backend switch
    {
        WorkshopSearchBackend.NativeSteamUgc => NativeSteamPageSize,
        WorkshopSearchBackend.UserWebApi => WebApiDefaultPageSize,
        WorkshopSearchBackend.HttpSsr or WorkshopSearchBackend.LegacyGateway or WorkshopSearchBackend.Unknown => HttpSsrPageSize,
        _ => HttpSsrPageSize
    };

    public static uint ComputeTotalPages(uint totalMatching, uint pageSize)
    {
        if (totalMatching == 0) return 0u;
        uint safeSize = Math.Max(1u, pageSize);
        ulong pages = ((ulong)totalMatching + safeSize - 1UL) / safeSize;
        return pages > uint.MaxValue ? uint.MaxValue : (uint)pages;
    }

    public static bool CanGoNext(uint page, uint pageSize, uint totalMatching, string? nextCursor = null)
    {
        if (!string.IsNullOrEmpty(nextCursor)) return true;
        if (totalMatching == 0) return false;
        uint safePage = Math.Max(1u, page);
        uint safeSize = Math.Max(1u, pageSize);
        return (ulong)safePage * safeSize < totalMatching;
    }
}

/// <summary>
/// Extended paged browse response carrying real backend <see cref="PageSize"/>, optional
/// Web API <see cref="NextCursor"/>, truthful <see cref="BackendSource"/>, and downgrade diagnostics.
/// </summary>
internal sealed record WorkshopBrowsePage(
    IReadOnlyList<WorkshopBrowseItem> Items,
    uint TotalMatching,
    uint Page,
    uint PageSize,
    string? NextCursor = null,
    WorkshopSearchBackend BackendSource = WorkshopSearchBackend.Unknown,
    string? DowngradeNotice = null,
    WorkshopDowngradeReason DowngradeReasons = WorkshopDowngradeReason.None,
    bool IsClientFiltered = false,
    uint? UnfilteredPageItemCount = null)
{
    public uint EffectivePageSize =>
        PageSize > 0 ? PageSize : WorkshopPagination.DefaultPageSizeFor(BackendSource);

    public uint TotalPages =>
        WorkshopPagination.ComputeTotalPages(TotalMatching, EffectivePageSize);

    public bool HasPreviousPage => Page > 1u;

    public bool HasNextPage =>
        WorkshopPagination.CanGoNext(Page, EffectivePageSize, TotalMatching, NextCursor);

    public static WorkshopBrowsePage FromLegacyPage(
        WorkshopSearchPage legacy,
        WorkshopSearchBackend backend = WorkshopSearchBackend.HttpSsr,
        uint pageSize = 0,
        string? downgradeNotice = null,
        WorkshopDowngradeReason downgradeReasons = WorkshopDowngradeReason.None,
        string? nextCursor = null,
        bool isClientFiltered = false,
        uint? unfilteredPageItemCount = null)
    {
        uint resolvedPageSize = pageSize > 0 ? pageSize : WorkshopPagination.DefaultPageSizeFor(backend);
        var wrapped = legacy.Items.Count == 0
            ? []
            : legacy.Items.Select(static i => WorkshopBrowseItem.FromRemoteItem(i)).ToArray();
        return new WorkshopBrowsePage(
            Items: wrapped,
            TotalMatching: legacy.TotalMatching,
            Page: Math.Max(1u, legacy.Page),
            PageSize: resolvedPageSize,
            NextCursor: nextCursor,
            BackendSource: backend,
            DowngradeNotice: downgradeNotice,
            DowngradeReasons: downgradeReasons,
            IsClientFiltered: isClientFiltered,
            UnfilteredPageItemCount: unfilteredPageItemCount);
    }

    public WorkshopSearchPage ToLegacyPage() =>
        new(
            Items: Items.Count == 0 ? [] : Items.Select(static i => i.Item).ToArray(),
            TotalMatching: TotalMatching,
            Page: Math.Max(1u, Page));
}

/// <summary>
/// Capabilities exposed by a <see cref="IWorkshopBrowserGateway"/> implementation.
/// </summary>
internal sealed record WorkshopGatewayCapabilities(
    bool SupportsCollections = false,
    bool SupportsCollectionChildren = false,
    bool SupportsAuthorPublished = false,
    bool SupportsTagGroupsOr = false,
    bool SupportsDateRanges = false,
    bool SupportsAdditionalPreviews = false,
    bool SupportsLongDescription = false,
    bool SupportsCursorPagination = false,
    bool SupportsMostFavoritedNative = false,
    bool SupportsUnsubscribe = false,
    bool SupportsDownloadStatus = false,
    bool SupportsNativeSubscription = false);

/// <summary>
/// Explicit, isolated mappers between <see cref="WorkshopBrowseSort"/>, legacy
/// <see cref="WorkshopSearchSort"/>, Valve SSR HTTP query strings, native
/// <see cref="SteamUgcQueryType"/> (<c>ISteamUGC::EUGCQuery</c>), and REST
/// <see cref="SteamWebApiQueryType"/> (<c>IPublishedFileService::EPublishedFileQueryType</c>).
/// </summary>
internal static class WorkshopQueryTypeMapper
{
    public static WorkshopBrowseSort FromLegacySort(WorkshopSearchSort sort) => sort switch
    {
        WorkshopSearchSort.Relevance => WorkshopBrowseSort.Relevance,
        WorkshopSearchSort.TrendingDay => WorkshopBrowseSort.TrendingDay,
        WorkshopSearchSort.TrendingWeek => WorkshopBrowseSort.TrendingWeek,
        WorkshopSearchSort.TrendingMonth => WorkshopBrowseSort.TrendingMonth,
        WorkshopSearchSort.TrendingYear => WorkshopBrowseSort.TrendingYear,
        WorkshopSearchSort.MostSubscribed => WorkshopBrowseSort.MostSubscribed,
        WorkshopSearchSort.TopRated => WorkshopBrowseSort.TopRated,
        WorkshopSearchSort.MostRecent => WorkshopBrowseSort.MostRecent,
        WorkshopSearchSort.LastUpdated => WorkshopBrowseSort.LastUpdated,
        _ => WorkshopBrowseSort.TrendingWeek
    };

    public static WorkshopSearchSort ToLegacySort(
        WorkshopBrowseSort sort,
        out string? downgradeNotice,
        out WorkshopDowngradeReason downgradeReasons)
    {
        if (sort == WorkshopBrowseSort.MostFavorited)
        {
            downgradeNotice = "MostFavorited sort is unavailable on the legacy gateway; fell back to MostSubscribed.";
            downgradeReasons = WorkshopDowngradeReason.MostFavoritedUnavailable;
            return WorkshopSearchSort.MostSubscribed;
        }

        downgradeNotice = null;
        downgradeReasons = WorkshopDowngradeReason.None;
        return sort switch
        {
            WorkshopBrowseSort.Relevance => WorkshopSearchSort.Relevance,
            WorkshopBrowseSort.TrendingDay => WorkshopSearchSort.TrendingDay,
            WorkshopBrowseSort.TrendingWeek => WorkshopSearchSort.TrendingWeek,
            WorkshopBrowseSort.TrendingMonth => WorkshopSearchSort.TrendingMonth,
            WorkshopBrowseSort.TrendingYear => WorkshopSearchSort.TrendingYear,
            WorkshopBrowseSort.MostSubscribed => WorkshopSearchSort.MostSubscribed,
            WorkshopBrowseSort.TopRated => WorkshopSearchSort.TopRated,
            WorkshopBrowseSort.MostRecent => WorkshopSearchSort.MostRecent,
            WorkshopBrowseSort.LastUpdated => WorkshopSearchSort.LastUpdated,
            _ => WorkshopSearchSort.TrendingWeek
        };
    }

    public static uint ResolveEffectiveTrendDays(WorkshopBrowseSort sort, bool hasSearchText, uint explicitTrendDays)
    {
        uint defaultDays = sort switch
        {
            WorkshopBrowseSort.TrendingDay => 1u,
            WorkshopBrowseSort.TrendingWeek => 7u,
            WorkshopBrowseSort.TrendingMonth => 30u,
            WorkshopBrowseSort.TrendingYear => 365u,
            WorkshopBrowseSort.Relevance when !hasSearchText => 7u,
            _ => 0u
        };
        if (explicitTrendDays > 0 && defaultDays > 0) return explicitTrendDays;
        return defaultDays;
    }

    /// <summary>
    /// Maps <see cref="WorkshopBrowseSort"/> to native <c>ISteamUGC::EUGCQuery</c>.
    /// Never pass the returned integer to <c>IPublishedFileService::QueryFiles/v1/</c>.
    /// </summary>
    public static SteamUgcQueryType ToUgcQuery(
        WorkshopBrowseSort sort,
        bool hasSearchText,
        uint explicitTrendDays,
        out uint trendDays,
        out string? downgradeNotice)
    {
        downgradeNotice = null;
        trendDays = 0u;
        switch (sort)
        {
            case WorkshopBrowseSort.TrendingDay:
                trendDays = explicitTrendDays > 0 ? explicitTrendDays : 1u;
                return SteamUgcQueryType.RankedByTrend;
            case WorkshopBrowseSort.TrendingWeek:
                trendDays = explicitTrendDays > 0 ? explicitTrendDays : 7u;
                return SteamUgcQueryType.RankedByTrend;
            case WorkshopBrowseSort.TrendingMonth:
                trendDays = explicitTrendDays > 0 ? explicitTrendDays : 30u;
                return SteamUgcQueryType.RankedByTrend;
            case WorkshopBrowseSort.TrendingYear:
                trendDays = explicitTrendDays > 0 ? explicitTrendDays : 365u;
                return SteamUgcQueryType.RankedByTrend;
            case WorkshopBrowseSort.MostSubscribed:
                return SteamUgcQueryType.RankedByTotalUniqueSubscriptions; // 12 (NOT Web API 9)
            case WorkshopBrowseSort.MostFavorited:
                downgradeNotice = "MostFavorited sort is unavailable on native ISteamUGC; fell back to RankedByTotalUniqueSubscriptions.";
                return SteamUgcQueryType.RankedByTotalUniqueSubscriptions; // 12 (no global favorited sort in ISteamUGC)
            case WorkshopBrowseSort.TopRated:
                return SteamUgcQueryType.RankedByVote; // 0
            case WorkshopBrowseSort.MostRecent:
                return SteamUgcQueryType.RankedByPublicationDate; // 1
            case WorkshopBrowseSort.LastUpdated:
                return SteamUgcQueryType.RankedByLastUpdatedDate; // 19 (NOT Web API 21)
            default:
                if (!hasSearchText)
                {
                    trendDays = explicitTrendDays > 0 ? explicitTrendDays : 7u;
                    return SteamUgcQueryType.RankedByTrend; // 3
                }
                return SteamUgcQueryType.RankedByTextSearch; // 11 (NOT Web API 12)
        }
    }

    /// <summary>
    /// Maps <see cref="WorkshopBrowseSort"/> to REST <c>IPublishedFileService::EPublishedFileQueryType</c>.
    /// Never pass the returned integer to native <c>ISteamUGC::CreateQueryAllUGCRequestPage</c>.
    /// </summary>
    public static SteamWebApiQueryType ToWebApiQuery(
        WorkshopBrowseSort sort,
        bool hasSearchText,
        uint explicitTrendDays,
        out uint trendDays,
        out string? downgradeNotice)
    {
        downgradeNotice = null;
        trendDays = 0u;
        switch (sort)
        {
            case WorkshopBrowseSort.TrendingDay:
                trendDays = explicitTrendDays > 0 ? explicitTrendDays : 1u;
                return SteamWebApiQueryType.RankedByTrend;
            case WorkshopBrowseSort.TrendingWeek:
                trendDays = explicitTrendDays > 0 ? explicitTrendDays : 7u;
                return SteamWebApiQueryType.RankedByTrend;
            case WorkshopBrowseSort.TrendingMonth:
                trendDays = explicitTrendDays > 0 ? explicitTrendDays : 30u;
                return SteamWebApiQueryType.RankedByTrend;
            case WorkshopBrowseSort.TrendingYear:
                trendDays = explicitTrendDays > 0 ? explicitTrendDays : 365u;
                return SteamWebApiQueryType.RankedByTrend;
            case WorkshopBrowseSort.MostSubscribed:
                return SteamWebApiQueryType.RankedByTotalUniqueSubscriptions; // 9 (NOT Native 12)
            case WorkshopBrowseSort.MostFavorited:
                downgradeNotice = "MostFavorited sort is unavailable on IPublishedFileService; fell back to RankedByTotalUniqueSubscriptions.";
                return SteamWebApiQueryType.RankedByTotalUniqueSubscriptions; // 9 (no global favorited sort in Web API)
            case WorkshopBrowseSort.TopRated:
                return SteamWebApiQueryType.RankedByVote; // 0
            case WorkshopBrowseSort.MostRecent:
                return SteamWebApiQueryType.RankedByPublicationDate; // 1
            case WorkshopBrowseSort.LastUpdated:
                return SteamWebApiQueryType.RankedByLastUpdatedDate; // 21 (NOT Native 19)
            default:
                if (!hasSearchText)
                {
                    trendDays = explicitTrendDays > 0 ? explicitTrendDays : 7u;
                    return SteamWebApiQueryType.RankedByTrend; // 3
                }
                return SteamWebApiQueryType.RankedByTextSearch; // 12 (NOT Native 11)
        }
    }

    /// <summary>
    /// Maps <see cref="WorkshopBrowseSort"/> to Valve SSR <c>browsesort</c> HTTP parameter.
    /// Note: Wave 1A verifies live SSR support for <c>mostfavorited</c>.
    /// </summary>
    public static string ToBrowseSortParam(
        WorkshopBrowseSort sort,
        bool hasSearchText,
        uint explicitTrendDays,
        out uint trendDays)
    {
        trendDays = 0u;
        switch (sort)
        {
            case WorkshopBrowseSort.TrendingDay:
                trendDays = explicitTrendDays > 0 ? explicitTrendDays : 1u;
                return "trend";
            case WorkshopBrowseSort.TrendingWeek:
                trendDays = explicitTrendDays > 0 ? explicitTrendDays : 7u;
                return "trend";
            case WorkshopBrowseSort.TrendingMonth:
                trendDays = explicitTrendDays > 0 ? explicitTrendDays : 30u;
                return "trend";
            case WorkshopBrowseSort.TrendingYear:
                trendDays = explicitTrendDays > 0 ? explicitTrendDays : 365u;
                return "trend";
            case WorkshopBrowseSort.MostSubscribed:
                return "totaluniquesubscribers";
            case WorkshopBrowseSort.MostFavorited:
                return "mostfavorited";
            case WorkshopBrowseSort.TopRated:
                return "toprated";
            case WorkshopBrowseSort.MostRecent:
                return "mostrecent";
            case WorkshopBrowseSort.LastUpdated:
                return "lastupdated";
            default:
                if (!hasSearchText)
                {
                    trendDays = explicitTrendDays > 0 ? explicitTrendDays : 7u;
                    return "trend";
                }
                return "textsearch";
        }
    }

    /// <summary>
    /// Evaluates which extended query constraints cannot be represented by the legacy 5-argument
    /// <see cref="IWorkshopSearchGateway.SearchAsync"/> signature.
    /// </summary>
    public static WorkshopDowngradeReason DescribeLegacySearchDowngrades(WorkshopSearchQuery query, out string? notice)
    {
        var reasons = WorkshopDowngradeReason.None;
        var notes = new List<string>(4);

        if (query.Sort == WorkshopBrowseSort.MostFavorited)
        {
            reasons |= WorkshopDowngradeReason.MostFavoritedUnavailable;
            notes.Add("MostFavorited fell back to MostSubscribed");
        }
        if (query.Mode == WorkshopBrowseMode.Collections)
        {
            reasons |= WorkshopDowngradeReason.CollectionsModeUnsupported;
            notes.Add("Collections mode unavailable on legacy search");
        }
        else if (query.Mode == WorkshopBrowseMode.AuthorPublished)
        {
            reasons |= WorkshopDowngradeReason.AuthorModeUnsupported;
            notes.Add("Author published listing unavailable on legacy search");
        }
        if (query.HasTagGroupFilters)
        {
            reasons |= WorkshopDowngradeReason.TagGroupsOrUnsupported;
            notes.Add("OR tag groups not forwarded");
        }
        if (query.ExcludedTags.Any(t => !string.IsNullOrWhiteSpace(t)))
        {
            reasons |= WorkshopDowngradeReason.ExcludedTagsUnsupported;
            notes.Add("Excluded tags not forwarded");
        }
        if (query.HasDateFilters)
        {
            reasons |= WorkshopDowngradeReason.DateRangeUnsupported;
            notes.Add("Date range not forwarded");
        }
        if (query.ApiKeyOptions is { IsEnabled: true })
        {
            reasons |= WorkshopDowngradeReason.UserApiKeyUnsupported;
            notes.Add("User Web API channel unavailable");
        }
        if (query.FileSize is { IsRestricted: true })
        {
            reasons |= WorkshopDowngradeReason.ClientSideFileSizeFilter;
            notes.Add("File-size filter is client-side only");
        }
        if (query.RequiredTags.Any(t => !string.IsNullOrWhiteSpace(t))
            || query.Categories.Any(t => !string.IsNullOrWhiteSpace(t))
            || query.ExcludedTerms.Any(t => !string.IsNullOrWhiteSpace(t))
            || query.WallpaperTypes.Count > 1
            || (query.Resolution is { IsEmpty: false })
            || query.TrendDays > 0)
        {
            reasons |= WorkshopDowngradeReason.ExtendedFiltersUnsupported;
            notes.Add("Extended filters not forwarded");
        }

        if (reasons != WorkshopDowngradeReason.None)
        {
            reasons |= WorkshopDowngradeReason.LegacyGatewayFallback;
            notice = string.Join("; ", notes) + ".";
        }
        else
        {
            notice = null;
        }
        return reasons;
    }

    public static string FormatShortWorkshopId(ulong workshopId) =>
        workshopId.ToString(CultureInfo.InvariantCulture);
}
