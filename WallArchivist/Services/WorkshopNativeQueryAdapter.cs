using System.Globalization;
using System.Runtime.InteropServices;

namespace WallArchivist.Services;

/// <summary>
/// Pure, offline-testable native <c>ISteamUGC</c> request plan constructed from a
/// <see cref="WorkshopSearchQuery"/> using <see cref="SteamUgcQueryType"/> (NEVER Web API query types).
/// </summary>
internal sealed record WorkshopNativeQueryPlan(
    SteamUgcQueryType QueryType,
    int MatchingUgcType,
    int UserListType,
    int UserListSortOrder,
    uint AccountId32,
    uint TrendDays,
    string SearchText,
    string[] RequiredTags,
    string[][] RequiredTagGroups,
    string[] ExcludedTags,
    uint CreatedAfterUnix,
    uint CreatedBeforeUnix,
    uint UpdatedAfterUnix,
    uint UpdatedBeforeUnix,
    bool ReturnAdditionalPreviews,
    bool ReturnLongDescription,
    bool ReturnChildren,
    bool AllowCollectionsInOutput,
    WorkshopDowngradeReason DowngradeReasons,
    string? DowngradeNotice);

internal static partial class WorkshopSubscriptions
{
    private const ulong SteamId64Base = 76_561_197_960_265_728UL;

    // Steamworks SDK EUGCMatchingUGCType (distinct from EWorkshopFileType::Collection = 2
    // AND distinct from Web API EPublishedFileInfoMatchingFileType::Collections = 1!).
    internal const int NativeMatchingTypeItems = 0;
    internal const int NativeMatchingTypeItemsReadyToUse = 2;
    internal const int NativeMatchingTypeCollections = 3;

    // Steamworks SDK EUserUGCList
    internal const int NativeUserUgcListPublished = 0;

    // Steamworks SDK EUserUGCListSortOrder
    internal const int NativeUserSortCreationOrderDesc = 0;
    internal const int NativeUserSortLastUpdatedDesc = 3;
    internal const int NativeUserSortVoteScoreDesc = 5;

    // Steamworks SDK EItemPreviewType
    internal const int NativePreviewTypeImage = 0;
    internal const int NativePreviewTypeYouTubeVideo = 1;
    internal const int NativePreviewTypeSketchfab = 2;

    /// <summary>
    /// Converts a SteamID64 (or already-32-bit AccountID) into the 32-bit AccountID expected by
    /// <c>ISteamUGC::CreateQueryUserUGCRequest</c>.
    /// </summary>
    internal static uint SteamId64ToAccountId(ulong steamId)
    {
        if (steamId >= SteamId64Base)
            return (uint)(steamId - SteamId64Base);
        if (steamId is > 0 and <= uint.MaxValue)
            return (uint)steamId;
        return 0u;
    }

    internal static int MapUserListSortOrder(WorkshopBrowseSort sort) => sort switch
    {
        WorkshopBrowseSort.LastUpdated => NativeUserSortLastUpdatedDesc,
        WorkshopBrowseSort.TopRated => NativeUserSortVoteScoreDesc,
        _ => NativeUserSortCreationOrderDesc
    };

    /// <summary>
    /// Builds a deterministic native <c>ISteamUGC</c> query plan without touching <c>steam_api64.dll</c>.
    /// </summary>
    internal static WorkshopNativeQueryPlan BuildNativeRequestPlan(WorkshopSearchQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);

        string searchText = WorkshopSsrParser.BuildCombinedSearchText(query.SearchText, query.ExcludedTerms);
        var queryType = WorkshopQueryTypeMapper.ToUgcQuery(
            query.Sort,
            searchText.Length > 0,
            query.TrendDays,
            out uint trendDays,
            out string? sortNotice);

        var reasons = WorkshopDowngradeReason.None;
        var notes = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(sortNotice))
        {
            reasons |= WorkshopDowngradeReason.MostFavoritedUnavailable;
            notes.Add(sortNotice);
        }

        var required = new List<string>();
        var seenReq = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddRequired(string? raw)
        {
            string tag = (raw ?? "").Trim();
            if (tag.Length > 0 && seenReq.Add(tag))
                required.Add(tag);
        }

        var tagGroups = new List<string[]>();

        var types = query.WallpaperTypes
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (types.Length == 1)
            AddRequired(types[0]);
        else if (types.Length > 1)
            tagGroups.Add(types);

        foreach (string t in query.RequiredTags)
            AddRequired(t);
        foreach (string c in query.Categories)
            AddRequired(c);

        if (query.Resolution is { IsEmpty: false } resFilter)
        {
            var resTags = resFilter.Tags
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Select(t => t.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (resFilter.IncludeDynamic && !resTags.Contains("Dynamic resolution", StringComparer.OrdinalIgnoreCase) && resTags.Count > 0)
                resTags.Add("Dynamic resolution");

            if (resTags.Count == 1)
                AddRequired(resTags[0]);
            else if (resTags.Count > 1)
                tagGroups.Add(resTags.ToArray());
            else if (resFilter.IncludeDynamic && !resFilter.IncludeMultiMonitor && !resFilter.IncludePortrait)
                AddRequired("Dynamic resolution");
        }

        foreach (var group in query.RequiredTagGroups)
        {
            string[] normalized = group.GetNormalizedTags();
            if (normalized.Length == 1)
                AddRequired(normalized[0]);
            else if (normalized.Length > 1)
                tagGroups.Add(normalized);
        }

        var excluded = new List<string>();
        var seenEx = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddExcluded(string? raw)
        {
            string tag = (raw ?? "").Trim();
            if (tag.Length > 0 && seenEx.Add(tag))
                excluded.Add(tag);
        }

        foreach (string ex in query.ExcludedTags)
            AddExcluded(ex);

        if (query.RatingFilter != WallpaperRatingFilter.All)
        {
            if (!query.RatingFilter.Allows(WallpaperContentRating.Everyone))
                AddExcluded("Everyone");
            if (!query.RatingFilter.Allows(WallpaperContentRating.Questionable))
                AddExcluded("Questionable");
            if (!query.RatingFilter.Allows(WallpaperContentRating.Mature))
                AddExcluded("Mature");
        }

        uint createdAfter = 0, createdBefore = 0;
        if (query.CreatedRange is { IsRestricted: true } cr)
            cr.ToUnixBounds(out createdAfter, out createdBefore);

        uint updatedAfter = 0, updatedBefore = 0;
        if (query.UpdatedRange is { IsRestricted: true } ur)
            ur.ToUnixBounds(out updatedAfter, out updatedBefore);

        if (query.FileSize is { IsRestricted: true })
        {
            reasons |= WorkshopDowngradeReason.ClientSideFileSizeFilter;
            notes.Add("File-size filter is client-side only.");
        }

        bool isCollections = query.Mode == WorkshopBrowseMode.Collections;
        int matchingType = isCollections ? NativeMatchingTypeCollections : NativeMatchingTypeItems;
        uint accountId = query.Mode == WorkshopBrowseMode.AuthorPublished
            ? SteamId64ToAccountId(query.AuthorSteamId)
            : 0u;
        int userSort = MapUserListSortOrder(query.Sort);

        if (query.Mode == WorkshopBrowseMode.AuthorPublished
            && query.Sort is not (WorkshopBrowseSort.MostRecent or WorkshopBrowseSort.LastUpdated or WorkshopBrowseSort.TopRated))
        {
            notes.Add("Author published queries on native ISteamUGC map sort to CreationOrderDesc.");
        }

        return new WorkshopNativeQueryPlan(
            QueryType: queryType,
            MatchingUgcType: matchingType,
            UserListType: NativeUserUgcListPublished,
            UserListSortOrder: userSort,
            AccountId32: accountId,
            TrendDays: queryType == SteamUgcQueryType.RankedByTrend ? trendDays : 0u,
            SearchText: searchText,
            RequiredTags: required.ToArray(),
            RequiredTagGroups: tagGroups.ToArray(),
            ExcludedTags: excluded.ToArray(),
            CreatedAfterUnix: createdAfter,
            CreatedBeforeUnix: createdBefore,
            UpdatedAfterUnix: updatedAfter,
            UpdatedBeforeUnix: updatedBefore,
            ReturnAdditionalPreviews: query.IncludeAdditionalPreviews,
            ReturnLongDescription: query.IncludeLongDescription,
            ReturnChildren: query.IncludeChildren || isCollections || query.Mode == WorkshopBrowseMode.CollectionChildren,
            AllowCollectionsInOutput: isCollections,
            DowngradeReasons: reasons,
            DowngradeNotice: notes.Count > 0 ? string.Join(" ", notes) : null);
    }

    private sealed partial class SteamWorkshopClient
    {
        // Steamworks SDK SteamParamStringArray_t (Windows x64 layout: pointer + int32 + 4 bytes padding).
        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        private struct SteamParamStringArray
        {
            public nint Strings;
            public int NumStrings;
        }

        public WorkshopBrowsePage BrowseWorkshopExtended(WorkshopSearchQuery query, CancellationToken cancellation)
        {
            System.Diagnostics.Debug.Assert(query.Mode != WorkshopBrowseMode.MultiAuthor, "MultiAuthor mode must be fanned out by WorkshopMultiCreatorSearchCoordinator.");
            var plan = BuildNativeRequestPlan(query);
            uint safePage = query.NormalizedPage;

            if (query.Mode == WorkshopBrowseMode.CollectionChildren)
                return GetCollectionChildrenNative(query.CollectionId, query.RatingFilter, cancellation);

            ulong handle;
            if (query.Mode == WorkshopBrowseMode.AuthorPublished)
            {
                if (plan.AccountId32 == 0)
                    return new WorkshopBrowsePage([], 0u, safePage, WorkshopPagination.NativeSteamPageSize, BackendSource: WorkshopSearchBackend.NativeSteamUgc);

                var createUser = TryExport<ApiCreateUserQuery>("SteamAPI_ISteamUGC_CreateQueryUserUGCRequest");
                if (createUser is null)
                {
                    return new WorkshopBrowsePage(
                        [],
                        0u,
                        safePage,
                        WorkshopPagination.NativeSteamPageSize,
                        BackendSource: WorkshopSearchBackend.NativeSteamUgc,
                        DowngradeNotice: "Loaded steam_api64.dll does not export CreateQueryUserUGCRequest.",
                        DowngradeReasons: WorkshopDowngradeReason.AuthorModeUnsupported);
                }

                handle = createUser(
                    _ugc,
                    plan.AccountId32,
                    plan.UserListType,
                    plan.MatchingUgcType,
                    plan.UserListSortOrder,
                    AppId,
                    AppId,
                    safePage);
            }
            else
            {
                var createAll = Export<ApiCreateAllQuery>("SteamAPI_ISteamUGC_CreateQueryAllUGCRequestPage");
                // Uses SteamUgcQueryType (EUGCQuery) integer values exclusively.
                handle = createAll(_ugc, (int)plan.QueryType, plan.MatchingUgcType, AppId, AppId, safePage);
            }

            if (handle is 0 or ulong.MaxValue)
                throw new WorkshopDiagnosticException(WorkshopDiagnostics.SteamInitFailed("CreateQueryAllUGCRequestPage"));

            var setSearch = Export<ApiSetQueryText>("SteamAPI_ISteamUGC_SetSearchText");
            var setTrendDays = Export<ApiSetTrendDays>("SteamAPI_ISteamUGC_SetRankedByTrendDays");
            var addRequiredTag = Export<ApiSetQueryText>("SteamAPI_ISteamUGC_AddRequiredTag");
            var addExcludedTag = Export<ApiSetQueryText>("SteamAPI_ISteamUGC_AddExcludedTag");
            var addTagGroup = TryExport<ApiAddTagGroup>("SteamAPI_ISteamUGC_AddRequiredTagGroup");
            var setCreatedRange = TryExport<ApiSetDateRange>("SteamAPI_ISteamUGC_SetTimeCreatedDateRange");
            var setUpdatedRange = TryExport<ApiSetDateRange>("SteamAPI_ISteamUGC_SetTimeUpdatedDateRange");
            var setLongDesc = Export<ApiSetQueryBool>("SteamAPI_ISteamUGC_SetReturnLongDescription");
            var setAdditionalPreviews = TryExport<ApiSetQueryBool>("SteamAPI_ISteamUGC_SetReturnAdditionalPreviews");
            var setChildren = Export<ApiSetQueryBool>("SteamAPI_ISteamUGC_SetReturnChildren");
            var getNumPreviews = plan.ReturnAdditionalPreviews ? TryExport<ApiGetNumAdditionalPreviews>("SteamAPI_ISteamUGC_GetQueryUGCNumAdditionalPreviews") : null;
            var getPreview = plan.ReturnAdditionalPreviews ? TryExport<ApiGetAdditionalPreview>("SteamAPI_ISteamUGC_GetQueryUGCAdditionalPreview") : null;
            var getChildren = plan.ReturnChildren ? TryExport<ApiGetQueryChildren>("SteamAPI_ISteamUGC_GetQueryUGCChildren") : null;

            var reasons = plan.DowngradeReasons;
            var notes = new List<string>();
            if (!string.IsNullOrWhiteSpace(plan.DowngradeNotice))
                notes.Add(plan.DowngradeNotice);

            var browseItems = new List<WorkshopBrowseItem>();
            bool clientFiltered = false;
            uint rawEntries = 0;

            uint total = ExecuteQuery(handle, setup: () =>
            {
                setLongDesc(_ugc, handle, plan.ReturnLongDescription);
                setAdditionalPreviews?.Invoke(_ugc, handle, plan.ReturnAdditionalPreviews);
                setChildren(_ugc, handle, plan.ReturnChildren);

                if (query.Mode != WorkshopBrowseMode.AuthorPublished && plan.SearchText.Length > 0)
                    CallWithUtf8(plan.SearchText, ptr => setSearch(_ugc, handle, ptr));

                if (query.Mode != WorkshopBrowseMode.AuthorPublished
                    && plan.QueryType == SteamUgcQueryType.RankedByTrend
                    && plan.TrendDays > 0)
                {
                    setTrendDays(_ugc, handle, plan.TrendDays);
                }

                foreach (string req in plan.RequiredTags)
                    CallWithUtf8(req, ptr => addRequiredTag(_ugc, handle, ptr));

                if (plan.RequiredTagGroups.Length > 0)
                {
                    if (addTagGroup is not null)
                    {
                        foreach (string[] group in plan.RequiredTagGroups)
                            CallWithTagGroup(group, ptr => addTagGroup(_ugc, handle, ptr));
                    }
                    else
                    {
                        reasons |= WorkshopDowngradeReason.TagGroupsOrUnsupported;
                        notes.Add("Loaded steam_api64.dll does not export AddRequiredTagGroup; OR groups applied client-side.");
                    }
                }

                foreach (string ex in plan.ExcludedTags)
                    CallWithUtf8(ex, ptr => addExcludedTag(_ugc, handle, ptr));

                if (plan.CreatedAfterUnix > 0 || plan.CreatedBeforeUnix > 0)
                {
                    if (setCreatedRange is not null)
                        setCreatedRange(_ugc, handle, plan.CreatedAfterUnix, plan.CreatedBeforeUnix);
                    else
                    {
                        reasons |= WorkshopDowngradeReason.DateRangeUnsupported | WorkshopDowngradeReason.ClientSideDateFilter;
                        notes.Add("Loaded steam_api64.dll does not export SetTimeCreatedDateRange; created date range applied client-side.");
                    }
                }

                if (plan.UpdatedAfterUnix > 0 || plan.UpdatedBeforeUnix > 0)
                {
                    if (setUpdatedRange is not null)
                        setUpdatedRange(_ugc, handle, plan.UpdatedAfterUnix, plan.UpdatedBeforeUnix);
                    else
                    {
                        reasons |= WorkshopDowngradeReason.DateRangeUnsupported | WorkshopDowngradeReason.ClientSideDateFilter;
                        notes.Add("Loaded steam_api64.dll does not export SetTimeUpdatedDateRange; updated date range applied client-side.");
                    }
                }
            }, onEntry: (index, detailsBuf, parsed) =>
            {
                int fileType = Marshal.ReadInt32(detailsBuf, 12);
                uint consumerApp = (uint)Marshal.ReadInt32(detailsBuf, 20);
                uint numChildren = (uint)Marshal.ReadInt32(detailsBuf, 9768);
                bool isCollection = fileType == WorkshopFileTypeCollection;
                if (parsed.Id == 0 || consumerApp != AppId) return;
                if (isCollection && !plan.AllowCollectionsInOutput) return;

                rawEntries++;
                if (query.RatingFilter != WallpaperRatingFilter.All && !query.RatingFilter.Allows(parsed.Rating))
                {
                    clientFiltered = true;
                    return;
                }
                if (addTagGroup is null && plan.RequiredTagGroups.Length > 0
                    && !MatchesTagGroupsClientSide(parsed.Tags, plan.RequiredTagGroups))
                {
                    clientFiltered = true;
                    return;
                }
                if (setCreatedRange is null && query.CreatedRange is { IsRestricted: true } cr && !cr.Matches(parsed.CreatedUnix))
                {
                    clientFiltered = true;
                    return;
                }
                if (setUpdatedRange is null && query.UpdatedRange is { IsRestricted: true } ur && !ur.Matches(parsed.UpdatedUnix))
                {
                    clientFiltered = true;
                    return;
                }
                if (query.FileSize is { IsRestricted: true } fs && !fs.Matches(parsed.FileSizeBytes))
                {
                    clientFiltered = true;
                    return;
                }

                WorkshopAdditionalPreview[]? previews = ReadNativeAdditionalPreviews(handle, index, getNumPreviews, getPreview);
                ulong[]? childIds = ReadNativeChildIds(handle, index, numChildren, getChildren);
                string? longDesc = plan.ReturnLongDescription ? ReadUtf8Z(detailsBuf + 153, 8000) : null;
                if (string.IsNullOrWhiteSpace(longDesc)) longDesc = null;

                browseItems.Add(WorkshopBrowseItem.FromRemoteItem(
                    parsed,
                    additionalPreviews: previews,
                    longDescription: longDesc,
                    childIds: childIds,
                    isCollection: isCollection,
                    numChildren: numChildren > 0 ? numChildren : (childIds is { Length: > 0 } ? (uint)childIds.Length : null)));
            }, cancellation);

            return new WorkshopBrowsePage(
                Items: browseItems,
                TotalMatching: total,
                Page: safePage,
                PageSize: WorkshopPagination.NativeSteamPageSize,
                BackendSource: WorkshopSearchBackend.NativeSteamUgc,
                DowngradeNotice: notes.Count > 0 ? string.Join(" ", notes) : null,
                DowngradeReasons: reasons,
                IsClientFiltered: clientFiltered,
                UnfilteredPageItemCount: rawEntries);
        }

        public WorkshopBrowsePage GetCollectionChildrenNative(
            ulong collectionId,
            WallpaperRatingFilter ratingFilter,
            CancellationToken cancellation)
        {
            if (collectionId == 0)
                return new WorkshopBrowsePage([], 0u, 1u, WorkshopPagination.NativeSteamPageSize, BackendSource: WorkshopSearchBackend.NativeSteamUgc);

            var lookup = QueryItemsByIds([collectionId], expandCollections: true, progress: null, cancellation);
            var rawChildren = lookup.Items.Where(i => i.Id != collectionId).ToArray();
            var filtered = ratingFilter == WallpaperRatingFilter.All
                ? rawChildren
                : rawChildren.Where(i => ratingFilter.Allows(i.Rating)).ToArray();

            return new WorkshopBrowsePage(
                Items: filtered.Select(static i => WorkshopBrowseItem.FromRemoteItem(i)).ToArray(),
                TotalMatching: (uint)filtered.Length,
                Page: 1u,
                PageSize: WorkshopPagination.NativeSteamPageSize,
                BackendSource: WorkshopSearchBackend.NativeSteamUgc,
                IsClientFiltered: ratingFilter != WallpaperRatingFilter.All && filtered.Length != rawChildren.Length,
                UnfilteredPageItemCount: (uint)rawChildren.Length);
        }

        public WorkshopBrowseItem? GetItemDetailNative(
            ulong workshopId,
            bool includeAdditionalPreviews,
            bool includeLongDescription,
            bool includeChildren,
            CancellationToken cancellation)
        {
            if (workshopId == 0) return null;

            var createDetails = Export<ApiCreateDetailsQuery>("SteamAPI_ISteamUGC_CreateQueryUGCDetailsRequest");
            var setChildren = Export<ApiSetQueryBool>("SteamAPI_ISteamUGC_SetReturnChildren");
            var setLongDesc = Export<ApiSetQueryBool>("SteamAPI_ISteamUGC_SetReturnLongDescription");
            var setAdditionalPreviews = includeAdditionalPreviews ? TryExport<ApiSetQueryBool>("SteamAPI_ISteamUGC_SetReturnAdditionalPreviews") : null;
            var getNumPreviews = includeAdditionalPreviews ? TryExport<ApiGetNumAdditionalPreviews>("SteamAPI_ISteamUGC_GetQueryUGCNumAdditionalPreviews") : null;
            var getPreview = includeAdditionalPreviews ? TryExport<ApiGetAdditionalPreview>("SteamAPI_ISteamUGC_GetQueryUGCAdditionalPreview") : null;
            var getChildren = includeChildren ? TryExport<ApiGetQueryChildren>("SteamAPI_ISteamUGC_GetQueryUGCChildren") : null;

            ulong query = createDetails(_ugc, [workshopId], 1u);
            if (query is 0 or ulong.MaxValue)
                return null;

            WorkshopBrowseItem? found = null;
            ExecuteQuery(query, setup: () =>
            {
                setLongDesc(_ugc, query, includeLongDescription);
                setAdditionalPreviews?.Invoke(_ugc, query, includeAdditionalPreviews);
                setChildren(_ugc, query, includeChildren);
            }, onEntry: (index, detailsBuf, parsed) =>
            {
                if (parsed.Id != workshopId) return;
                int fileType = Marshal.ReadInt32(detailsBuf, 12);
                uint consumerApp = (uint)Marshal.ReadInt32(detailsBuf, 20);
                uint numChildren = (uint)Marshal.ReadInt32(detailsBuf, 9768);
                if (consumerApp != AppId) return;

                var previews = ReadNativeAdditionalPreviews(query, index, getNumPreviews, getPreview);
                var childIds = ReadNativeChildIds(query, index, numChildren, getChildren);
                string? longDesc = includeLongDescription ? ReadUtf8Z(detailsBuf + 153, 8000) : null;
                if (string.IsNullOrWhiteSpace(longDesc)) longDesc = null;

                bool isCollection = fileType == WorkshopFileTypeCollection;
                found = WorkshopBrowseItem.FromRemoteItem(
                    parsed,
                    additionalPreviews: previews,
                    longDescription: longDesc,
                    childIds: childIds,
                    isCollection: isCollection,
                    numChildren: numChildren > 0 ? numChildren : (childIds is { Length: > 0 } ? (uint)childIds.Length : null));
            }, cancellation);

            return found;
        }

        private WorkshopAdditionalPreview[]? ReadNativeAdditionalPreviews(
            ulong query,
            uint index,
            ApiGetNumAdditionalPreviews? getNumPreviews,
            ApiGetAdditionalPreview? getPreview)
        {
            if (getNumPreviews is null || getPreview is null)
                return null;

            uint count = Math.Min(getNumPreviews(_ugc, query, index), 32u);
            if (count == 0) return null;

            var list = new List<WorkshopAdditionalPreview>((int)count);
            nint urlBuf = Marshal.AllocHGlobal(2048);
            nint nameBuf = Marshal.AllocHGlobal(512);
            try
            {
                for (uint i = 0; i < count; i++)
                {
                    if (!getPreview(_ugc, query, index, i, urlBuf, 2048u, nameBuf, 512u, out int previewType))
                        continue;

                    string raw = ReadUtf8Z(urlBuf, 2048).Trim();
                    if (raw.Length == 0) continue;

                    var kind = previewType switch
                    {
                        NativePreviewTypeImage => WorkshopPreviewKind.Image,
                        NativePreviewTypeYouTubeVideo => WorkshopPreviewKind.YouTubeVideo,
                        NativePreviewTypeSketchfab => WorkshopPreviewKind.Sketchfab,
                        _ => WorkshopPreviewKind.Other
                    };

                    string url = kind == WorkshopPreviewKind.YouTubeVideo && !raw.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                        ? $"https://www.youtube.com/watch?v={raw}"
                        : raw;
                    string? videoId = kind == WorkshopPreviewKind.YouTubeVideo ? raw : null;
                    list.Add(new WorkshopAdditionalPreview(url, videoId, kind));
                }
            }
            finally
            {
                Marshal.FreeHGlobal(urlBuf);
                Marshal.FreeHGlobal(nameBuf);
            }

            return list.Count > 0 ? list.ToArray() : null;
        }

        private ulong[]? ReadNativeChildIds(
            ulong query,
            uint index,
            uint numChildren,
            ApiGetQueryChildren? getChildren)
        {
            if (getChildren is null || numChildren == 0)
                return null;

            uint max = Math.Min(numChildren, 500u);
            var kids = new ulong[max];
            if (!getChildren(_ugc, query, index, kids, max))
                return null;

            var filtered = kids.Where(id => id != 0).Distinct().ToArray();
            return filtered.Length > 0 ? filtered : null;
        }

        private static bool MatchesTagGroupsClientSide(string[] itemTags, string[][] groups)
        {
            if (groups.Length == 0) return true;
            foreach (string[] group in groups)
            {
                bool matchedAny = false;
                foreach (string candidate in group)
                {
                    if (itemTags.Any(t => string.Equals(t.Trim(), candidate, StringComparison.OrdinalIgnoreCase)))
                    {
                        matchedAny = true;
                        break;
                    }
                }
                if (!matchedAny) return false;
            }
            return true;
        }

        private static void CallWithTagGroup(string[] tags, Func<nint, bool> action)
        {
            if (tags.Length == 0) return;

            var strPtrs = new nint[tags.Length];
            nint arrayPtr = 0;
            nint structPtr = 0;
            try
            {
                for (int i = 0; i < tags.Length; i++)
                    strPtrs[i] = Marshal.StringToCoTaskMemUTF8(tags[i]);

                arrayPtr = Marshal.AllocHGlobal(nint.Size * strPtrs.Length);
                Marshal.Copy(strPtrs, 0, arrayPtr, strPtrs.Length);

                var param = new SteamParamStringArray
                {
                    Strings = arrayPtr,
                    NumStrings = strPtrs.Length
                };
                structPtr = Marshal.AllocHGlobal(Marshal.SizeOf<SteamParamStringArray>());
                Marshal.StructureToPtr(param, structPtr, false);
                action(structPtr);
            }
            finally
            {
                if (structPtr != 0) Marshal.FreeHGlobal(structPtr);
                if (arrayPtr != 0) Marshal.FreeHGlobal(arrayPtr);
                foreach (nint ptr in strPtrs)
                {
                    if (ptr != 0) Marshal.FreeCoTaskMem(ptr);
                }
            }
        }

        private T? TryExport<T>(string name) where T : Delegate =>
            NativeLibrary.TryGetExport(_library, name, out nint ptr)
                ? Marshal.GetDelegateForFunctionPointer<T>(ptr)
                : null;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate ulong ApiCreateUserQuery(
            nint self,
            uint accountId,
            int listType,
            int matchingType,
            int sortOrder,
            uint creatorApp,
            uint consumerApp,
            uint page);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        private delegate bool ApiAddTagGroup(nint self, ulong query, nint tagGroupArrayPtr);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        private delegate bool ApiSetDateRange(nint self, ulong query, uint startUnix, uint endUnix);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate uint ApiGetNumAdditionalPreviews(nint self, ulong query, uint index);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        private delegate bool ApiGetAdditionalPreview(
            nint self,
            ulong query,
            uint index,
            uint previewIndex,
            nint urlOrVideoIdBuf,
            uint urlBufSize,
            nint originalFileNameBuf,
            uint originalFileNameBufSize,
            out int previewType);
    }
}
