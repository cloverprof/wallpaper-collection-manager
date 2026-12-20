using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace WallArchivist.Services;

internal enum WorkshopSearchSort
{
    Relevance,
    TrendingDay,
    TrendingWeek,
    TrendingMonth,
    TrendingYear,
    MostSubscribed,
    TopRated,
    MostRecent,
    LastUpdated
}

internal sealed record WorkshopLinkParseResult(ulong[] Ids, int IgnoredTokens);

internal sealed record WorkshopSubscribeResult(
    IReadOnlySet<ulong> Succeeded,
    IReadOnlySet<ulong> AlreadySubscribed,
    IReadOnlySet<ulong> DownloadTriggered,
    IReadOnlySet<ulong> Unconfirmed,
    IReadOnlySet<ulong> NotAttempted,
    int ExpandedCollections = 0);

internal sealed record WorkshopDownloadStatus(
    ulong Id,
    bool IsSubscribed,
    bool IsInstalled,
    bool IsDownloading,
    bool IsDownloadPending,
    ulong BytesDownloaded,
    ulong BytesTotal,
    string? InstalledFolder);

internal sealed record WorkshopRemoteItem(
    ulong Id,
    string Title,
    string CleanDescription,
    ulong OwnerSteamId,
    uint CreatedUnix,
    uint UpdatedUnix,
    long FileSizeBytes,
    uint VotesUp,
    uint VotesDown,
    float Score,
    ulong Subscriptions,
    ulong Favorites,
    string[] Tags,
    string PreviewUrl,
    WallpaperContentRating Rating,
    string? WallpaperType,
    string? Resolution,
    string? SourceHint,
    bool IsSubscribedOnSteam,
    bool IsInstalledOnSteam,
    uint ConsumerAppId = 431960u)
{
    public int ApprovalPercent
    {
        get
        {
            ulong total = (ulong)VotesUp + VotesDown;
            if (total > 0) return (int)Math.Round(VotesUp * 100.0 / total);
            return Score > 0 ? Math.Clamp((int)Math.Round(Score * 100.0), 0, 100) : 0;
        }
    }
}

internal sealed record WorkshopSearchPage(IReadOnlyList<WorkshopRemoteItem> Items, uint TotalMatching, uint Page);

internal sealed record WorkshopDetailsLookupResult(
    IReadOnlyList<WorkshopRemoteItem> Items,
    ulong[] UnavailableIds,
    int ExpandedCollections);

internal static partial class WorkshopSubscriptions
{
    private const ulong MinBareWorkshopId = 700_000_000UL;
    private const ulong MaxBareWorkshopId = 99_999_999_999UL;
    private const ulong MinSteamId64 = 76_561_190_000_000_000UL;

    private static readonly Regex ExplicitWorkshopIdPattern = new(
        @"(?:steamcommunity\.com/(?:sharedfiles|workshop)/filedetails/\?[^\s""'<>]*?\bid=|steam://url/CommunityFilePage/|workshop:)(\d{6,15})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AnyUrlPattern = new(
        @"(?:https?://|steam://|workshop:)\S+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BareNumberTokenPattern = new(
        @"(?<![\dA-Za-z_xX×])(\d{4,18})(?![\dA-Za-z_xX×])",
        RegexOptions.Compiled);

    private static readonly Regex BatchListPrefixPattern = new(
        @"^\s*(?:\d+[\.\)、]|[-*•])\s*",
        RegexOptions.Compiled);

    private static readonly Regex BbCodeBlockStripPattern = new(
        @"\[(?:img|previewyoutube=[^\]]*)\][\s\S]*?\[/(?:img|previewyoutube)\]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BbCodeTagPattern = new(
        @"\[/?[a-zA-Z0-9_*=:#""'\s./?-]+\]",
        RegexOptions.Compiled);

    private static readonly Regex ResolutionTagPattern = new(
        @"^\d{3,5}\s*[xX×]\s*\d{3,5}$",
        RegexOptions.Compiled);

    public static WorkshopLinkParseResult ParseWorkshopIds(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return new([], 0);

        var ids = new List<ulong>();
        var seen = new HashSet<ulong>();
        int ignored = 0;

        foreach (Match match in ExplicitWorkshopIdPattern.Matches(rawText))
        {
            if (ulong.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id)
                && id > 0 && id != AppId && id < MinSteamId64)
            {
                if (seen.Add(id)) ids.Add(id);
            }
            else
            {
                ignored++;
            }
        }

        string stripped = AnyUrlPattern.Replace(rawText, " ");
        foreach (Match match in BareNumberTokenPattern.Matches(stripped))
        {
            string digits = match.Groups[1].Value;
            if (digits.Length is >= 9 and <= 12
                && ulong.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id)
                && id >= MinBareWorkshopId && id <= MaxBareWorkshopId && id != AppId)
            {
                if (seen.Add(id)) ids.Add(id);
            }
            else
            {
                ignored++;
            }
        }

        return new(ids.ToArray(), ignored);
    }

    public static string[] ParseBatchSearchQueries(string? rawText, int maxQueries = 50)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return [];
        var queries = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string rawLine in rawText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = BatchListPrefixPattern.Replace(rawLine, "").Trim();
            if (line.Length == 0) continue;
            if (AnyUrlPattern.IsMatch(line) && AnyUrlPattern.Replace(line, "").Trim().Length == 0) continue;
            if (seen.Add(line))
            {
                queries.Add(line);
                if (queries.Count >= maxQueries) break;
            }
        }
        return queries.ToArray();
    }

    public static string CleanWorkshopDescription(string? raw, int maxLength = 260)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string text = BbCodeBlockStripPattern.Replace(raw, " ");
        text = BbCodeTagPattern.Replace(text, "");
        text = text.Replace("&amp;", "&").Replace("&lt;", "<").Replace("&gt;", ">").Replace("&quot;", "\"");

        var lines = text.Split(['\r', '\n'])
            .Select(line => Regex.Replace(line.Trim(), @"\s{2,}", " "))
            .Where(line => line.Length > 0);
        string joined = string.Join("\n", lines);
        if (joined.Length <= maxLength) return joined;
        return joined[..Math.Max(1, maxLength - 1)].TrimEnd() + "…";
    }

    public static (string? Type, string? Resolution) ExtractTypeAndResolution(IEnumerable<string> tags)
    {
        string? type = null;
        string? resolution = null;
        foreach (string rawTag in tags)
        {
            string tag = (rawTag ?? "").Trim();
            if (tag.Length == 0) continue;
            if (type is null)
            {
                string lower = tag.ToLowerInvariant();
                if (lower is "scene" or "video" or "web" or "application" or "preset")
                {
                    type = lower;
                    continue;
                }
            }
            if (resolution is null)
            {
                if (ResolutionTagPattern.IsMatch(tag)
                    || tag.Equals("Dual Monitor", StringComparison.OrdinalIgnoreCase)
                    || tag.Equals("Triple Monitor", StringComparison.OrdinalIgnoreCase)
                    || tag.Equals("Portrait", StringComparison.OrdinalIgnoreCase)
                    || tag.Equals("Ultrawide", StringComparison.OrdinalIgnoreCase)
                    || tag.Equals("4K", StringComparison.OrdinalIgnoreCase)
                    || tag.Equals("2K", StringComparison.OrdinalIgnoreCase)
                    || tag.Equals("1080p", StringComparison.OrdinalIgnoreCase))
                {
                    resolution = tag.Replace(" ", "");
                    if (resolution.Contains('x', StringComparison.OrdinalIgnoreCase) && !tag.Contains("Monitor", StringComparison.OrdinalIgnoreCase))
                        resolution = tag;
                }
            }
        }
        return (type, resolution);
    }

    public static string BuildResizedPreviewUrl(string? previewUrl, int width = 320, int height = 200)
    {
        if (string.IsNullOrWhiteSpace(previewUrl)) return "";
        string trimmed = previewUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return "";
        string host = uri.Host.ToLowerInvariant();
        if ((host.Contains("steamusercontent.com") || host.Contains("akamaihd.net"))
            && !trimmed.Contains("imw=", StringComparison.OrdinalIgnoreCase))
        {
            string sep = trimmed.Contains('?') ? "&" : "?";
            return $"{trimmed}{sep}imw={width}&imh={height}&ima=fit&impolicy=Letterbox";
        }
        return trimmed;
    }

    internal static bool IsAppCollection(uint consumerApp, int fileType, uint numChildren) =>
        consumerApp == AppId && fileType == 2 && numChildren > 0;

    public static Task<WorkshopDetailsLookupResult> QueryItemsByIdsAsync(
        string? executable,
        IReadOnlyList<ulong> ids,
        bool expandCollections,
        IProgress<string>? progress,
        CancellationToken cancellation) =>
        Task.Run(() =>
        {
            lock (Gate)
            {
                cancellation.ThrowIfCancellationRequested();
                using var steam = new SteamWorkshopClient(executable);
                return steam.QueryItemsByIds(ids, expandCollections, progress, cancellation);
            }
        }, cancellation);

    public static Task<WorkshopSubscribeResult> SubscribeAsync(
        string? executable,
        IReadOnlyList<ulong> ids,
        bool expandCollections,
        bool triggerDownload,
        IProgress<int>? progress,
        CancellationToken cancellation) =>
        Task.Run(() =>
        {
            lock (Gate)
            {
                using var steam = new SteamWorkshopClient(executable);
                return steam.Subscribe(ids, expandCollections, triggerDownload, progress, cancellation);
            }
        });

    public static Task<WorkshopSearchPage> SearchWorkshopAsync(
        string? executable,
        string searchText,
        WorkshopSearchSort sort,
        string? requiredTypeTag,
        WallpaperRatingFilter ratingFilter,
        uint page,
        CancellationToken cancellation) =>
        Task.Run(() =>
        {
            lock (Gate)
            {
                cancellation.ThrowIfCancellationRequested();
                using var steam = new SteamWorkshopClient(executable);
                return steam.SearchWorkshop(searchText, sort, requiredTypeTag, ratingFilter, page, cancellation);
            }
        }, cancellation);

    public static Task<IReadOnlyDictionary<string, IReadOnlyList<WorkshopRemoteItem>>> BatchSearchGroupedAsync(
        string? executable,
        IReadOnlyList<string> queries,
        int maxPerQuery,
        WorkshopSearchSort sort,
        string? requiredTypeTag,
        WallpaperRatingFilter ratingFilter,
        IProgress<string>? progress,
        CancellationToken cancellation) =>
        Task.Run<IReadOnlyDictionary<string, IReadOnlyList<WorkshopRemoteItem>>>(() =>
        {
            lock (Gate)
            {
                cancellation.ThrowIfCancellationRequested();
                using var steam = new SteamWorkshopClient(executable);
                return steam.BatchSearchGrouped(queries, maxPerQuery, sort, requiredTypeTag, ratingFilter, progress, cancellation);
            }
        }, cancellation);

    public static Task<IReadOnlyList<WorkshopRemoteItem>> BatchSearchByNamesAsync(
        string? executable,
        IReadOnlyList<string> queries,
        int candidatesPerQuery,
        WorkshopSearchSort sort,
        string? requiredTypeTag,
        WallpaperRatingFilter ratingFilter,
        IProgress<string>? progress,
        CancellationToken cancellation) =>
        Task.Run<IReadOnlyList<WorkshopRemoteItem>>(() =>
        {
            lock (Gate)
            {
                cancellation.ThrowIfCancellationRequested();
                using var steam = new SteamWorkshopClient(executable);
                return steam.BatchSearchByNames(queries, candidatesPerQuery, sort, requiredTypeTag, ratingFilter, progress, cancellation);
            }
        }, cancellation);

    public static Task<IReadOnlyDictionary<ulong, WorkshopDownloadStatus>> GetDownloadStatusesAsync(
        string? executable,
        IReadOnlyList<ulong> ids,
        CancellationToken cancellation) =>
        Task.Run<IReadOnlyDictionary<ulong, WorkshopDownloadStatus>>(() =>
        {
            lock (Gate)
            {
                cancellation.ThrowIfCancellationRequested();
                using var steam = new SteamWorkshopClient(executable);
                return steam.GetDownloadStatuses(ids);
            }
        }, cancellation);

    private sealed partial class SteamWorkshopClient
    {
        private const int SubscribeCallbackId = 1313;
        private const int WorkshopFileTypeCollection = 2;
        private const int MatchingTypeItems = 0;
        private const uint ItemStateSubscribed = 1u;
        private const uint ItemStateInstalled = 4u;
        private const uint ItemStateDownloading = 16u;
        private const uint ItemStateDownloadPending = 32u;

        // Steamworks RemoteStorageSubscribePublishedFileResult_t (Windows Pack = 8).
        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        private struct SubscribeCallback
        {
            public int Result;
            public ulong PublishedFileId;
        }

        public WorkshopSubscribeResult Subscribe(
            IReadOnlyList<ulong> rawIds,
            bool expandCollections,
            bool triggerDownload,
            IProgress<int>? progress,
            CancellationToken cancellation)
        {
            var distinct = rawIds.Where(id => id != 0).Distinct().ToArray();
            var succeeded = new HashSet<ulong>();
            var alreadySubscribed = new HashSet<ulong>();
            var triggered = new HashSet<ulong>();
            var unconfirmed = new HashSet<ulong>();
            if (distinct.Length == 0 || cancellation.IsCancellationRequested)
                return new(succeeded, alreadySubscribed, triggered, unconfirmed, distinct.ToHashSet());

            int expandedCollections = 0;
            ulong[] targets = distinct;
            if (expandCollections)
            {
                var resolved = ResolveCollectionTargets(distinct, cancellation);
                targets = resolved.Ids;
                expandedCollections = resolved.ExpandedCollections;
            }

            var notAttempted = targets.ToHashSet();
            if (notAttempted.Count == 0 || cancellation.IsCancellationRequested)
                return new(succeeded, alreadySubscribed, triggered, unconfirmed, notAttempted, expandedCollections);

            var subscribeFn = Export<ApiSubscribe>("SteamAPI_ISteamUGC_SubscribeItem");
            var downloadFn = Export<ApiDownloadItem>("SteamAPI_ISteamUGC_DownloadItem");
            var getStateFn = Export<ApiGetItemState>("SteamAPI_ISteamUGC_GetItemState");
            var getSubResult = Export<ApiSubscribeCallResult>("SteamAPI_ISteamUtils_GetAPICallResult");
            int callbackSize = Marshal.SizeOf<SubscribeCallback>();

            var subscribedNow = Subscribed();
            foreach (ulong id in targets)
            {
                if (!subscribedNow.Contains(id)) continue;
                alreadySubscribed.Add(id);
                notAttempted.Remove(id);
                if (triggerDownload)
                {
                    uint state = getStateFn(_ugc, id);
                    if ((state & ItemStateInstalled) == 0 && downloadFn(_ugc, id, true))
                        triggered.Add(id);
                }
            }
            progress?.Report(alreadySubscribed.Count);

            foreach (var chunk in targets.Where(id => !alreadySubscribed.Contains(id)).Chunk(8))
            {
                if (cancellation.IsCancellationRequested) break;
                var chunkSucceeded = new HashSet<ulong>();
                var chunkUnconfirmed = new HashSet<ulong>();
                RunItemCalls(chunk, id => subscribeFn(_ugc, id), ConfirmSubscribe, chunkSucceeded, chunkUnconfirmed);
                succeeded.UnionWith(chunkSucceeded);
                unconfirmed.UnionWith(chunkUnconfirmed);
                notAttempted.ExceptWith(chunk);

                if (triggerDownload)
                {
                    foreach (ulong id in chunkSucceeded)
                    {
                        if (downloadFn(_ugc, id, true))
                            triggered.Add(id);
                    }
                }
                progress?.Report(targets.Length - notAttempted.Count);
                if (chunk.All(chunkUnconfirmed.Contains)) break;
            }

            return new(succeeded, alreadySubscribed, triggered, unconfirmed, notAttempted, expandedCollections);

            bool ConfirmSubscribe(ulong id, ulong call) =>
                getSubResult(_utils, call, out var result, callbackSize, SubscribeCallbackId, out bool failed)
                && !failed && result.PublishedFileId == id && result.Result == ResultOk;
        }

        public WorkshopDetailsLookupResult QueryItemsByIds(
            IReadOnlyList<ulong> rawIds,
            bool expandCollections,
            IProgress<string>? progress,
            CancellationToken cancellation)
        {
            var distinct = rawIds.Where(id => id != 0).Distinct().ToArray();
            if (distinct.Length == 0) return new([], [], 0);

            var createDetails = Export<ApiCreateDetailsQuery>("SteamAPI_ISteamUGC_CreateQueryUGCDetailsRequest");
            var setChildren = Export<ApiSetQueryBool>("SteamAPI_ISteamUGC_SetReturnChildren");
            var setLongDesc = Export<ApiSetQueryBool>("SteamAPI_ISteamUGC_SetReturnLongDescription");
            var getChildren = Export<ApiGetQueryChildren>("SteamAPI_ISteamUGC_GetQueryUGCChildren");

            var results = new List<WorkshopRemoteItem>();
            var resultSeen = new HashSet<ulong>();
            var unavailable = new List<ulong>();
            var childRequests = new List<(ulong ChildId, string CollectionTitle)>();
            int expandedCollections = 0;

            int done = 0;
            foreach (var chunk in distinct.Chunk((int)ResultsPerPage))
            {
                cancellation.ThrowIfCancellationRequested();
                progress?.Report(UiText.Format($"正在查询工坊详情 {done:N0} / {distinct.Length:N0}"));
                ulong query = createDetails(_ugc, chunk, (uint)chunk.Length);
                if (query is 0 or ulong.MaxValue)
                    throw new InvalidOperationException(UiText.Get("Steam 无法创建工坊详情查询。"));

                var batchFound = new HashSet<ulong>();
                ExecuteQuery(query, setup: () =>
                {
                    setLongDesc(_ugc, query, false);
                    setChildren(_ugc, query, expandCollections);
                }, onEntry: (index, detailsBuf, parsed) =>
                {
                    int fileType = Marshal.ReadInt32(detailsBuf, 12);
                    uint consumerApp = (uint)Marshal.ReadInt32(detailsBuf, 20);
                    uint numChildren = (uint)Marshal.ReadInt32(detailsBuf, 9768);
                    if (parsed.Id == 0) return;

                    if (expandCollections && IsAppCollection(consumerApp, fileType, numChildren))
                    {
                        batchFound.Add(parsed.Id);
                        uint max = Math.Min(numChildren, 500u);
                        var kids = new ulong[max];
                        if (getChildren(_ugc, query, index, kids, max))
                        {
                            expandedCollections++;
                            string colName = string.IsNullOrWhiteSpace(parsed.Title) ? parsed.Id.ToString(CultureInfo.InvariantCulture) : parsed.Title;
                            foreach (ulong kid in kids)
                            {
                                if (kid != 0) childRequests.Add((kid, colName));
                            }
                        }
                        return;
                    }

                    if (consumerApp == AppId && fileType != WorkshopFileTypeCollection)
                    {
                        batchFound.Add(parsed.Id);
                        if (resultSeen.Add(parsed.Id))
                            results.Add(parsed);
                    }
                }, cancellation);

                foreach (ulong id in chunk)
                {
                    if (!batchFound.Contains(id)) unavailable.Add(id);
                }
                done += chunk.Length;
            }

            if (childRequests.Count > 0)
            {
                var dedupChildren = childRequests
                    .Where(c => !resultSeen.Contains(c.ChildId))
                    .DistinctBy(c => c.ChildId)
                    .ToArray();
                var sourceByChild = dedupChildren.ToDictionary(c => c.ChildId, c => c.CollectionTitle);

                int childDone = 0;
                foreach (var chunk in dedupChildren.Select(c => c.ChildId).Chunk((int)ResultsPerPage))
                {
                    cancellation.ThrowIfCancellationRequested();
                    progress?.Report(UiText.Format($"正在展开合集条目 {childDone:N0} / {dedupChildren.Length:N0}"));
                    ulong query = createDetails(_ugc, chunk, (uint)chunk.Length);
                    if (query is 0 or ulong.MaxValue) continue;
                    ExecuteQuery(query, setup: () =>
                    {
                        setLongDesc(_ugc, query, false);
                        setChildren(_ugc, query, false);
                    }, onEntry: (_, detailsBuf, parsed) =>
                    {
                        int fileType = Marshal.ReadInt32(detailsBuf, 12);
                        uint consumerApp = (uint)Marshal.ReadInt32(detailsBuf, 20);
                        if (parsed.Id != 0 && consumerApp == AppId && fileType != WorkshopFileTypeCollection && resultSeen.Add(parsed.Id))
                        {
                            string? hint = sourceByChild.GetValueOrDefault(parsed.Id);
                            results.Add(hint is null ? parsed : parsed with { SourceHint = hint });
                        }
                    }, cancellation);
                    childDone += chunk.Length;
                }
            }

            return new(results, unavailable.Distinct().ToArray(), expandedCollections);
        }

        private (ulong[] Ids, int ExpandedCollections) ResolveCollectionTargets(ulong[] distinct, CancellationToken cancellation)
        {
            var createDetails = Export<ApiCreateDetailsQuery>("SteamAPI_ISteamUGC_CreateQueryUGCDetailsRequest");
            var setChildren = Export<ApiSetQueryBool>("SteamAPI_ISteamUGC_SetReturnChildren");
            var getChildren = Export<ApiGetQueryChildren>("SteamAPI_ISteamUGC_GetQueryUGCChildren");

            var resolved = new List<ulong>();
            var seen = new HashSet<ulong>();
            var pendingChildren = new List<ulong>();
            int expandedCollections = 0;

            foreach (var chunk in distinct.Chunk((int)ResultsPerPage))
            {
                cancellation.ThrowIfCancellationRequested();
                ulong query = createDetails(_ugc, chunk, (uint)chunk.Length);
                if (query is 0 or ulong.MaxValue)
                {
                    foreach (ulong id in chunk)
                        if (seen.Add(id)) resolved.Add(id);
                    continue;
                }
                var handled = new HashSet<ulong>();
                ExecuteQuery(query, setup: () => setChildren(_ugc, query, true), onEntry: (index, detailsBuf, parsed) =>
                {
                    int fileType = Marshal.ReadInt32(detailsBuf, 12);
                    uint consumerApp = (uint)Marshal.ReadInt32(detailsBuf, 20);
                    uint numChildren = (uint)Marshal.ReadInt32(detailsBuf, 9768);
                    if (parsed.Id == 0) return;
                    handled.Add(parsed.Id);

                    if (IsAppCollection(consumerApp, fileType, numChildren))
                    {
                        uint max = Math.Min(numChildren, 500u);
                        var kids = new ulong[max];
                        if (getChildren(_ugc, query, index, kids, max))
                        {
                            expandedCollections++;
                            foreach (ulong kid in kids)
                                if (kid != 0) pendingChildren.Add(kid);
                        }
                    }
                    else if (consumerApp == AppId && fileType != WorkshopFileTypeCollection && seen.Add(parsed.Id))
                    {
                        resolved.Add(parsed.Id);
                    }
                }, cancellation);

                foreach (ulong id in chunk)
                {
                    if (!handled.Contains(id) && seen.Add(id))
                        resolved.Add(id);
                }
            }

            if (pendingChildren.Count > 0)
            {
                var dedupKids = pendingChildren.Where(id => !seen.Contains(id)).Distinct().ToArray();
                foreach (var chunk in dedupKids.Chunk((int)ResultsPerPage))
                {
                    cancellation.ThrowIfCancellationRequested();
                    ulong query = createDetails(_ugc, chunk, (uint)chunk.Length);
                    if (query is 0 or ulong.MaxValue) continue;
                    ExecuteQuery(query, setup: () => setChildren(_ugc, query, false), onEntry: (_, detailsBuf, parsed) =>
                    {
                        int fileType = Marshal.ReadInt32(detailsBuf, 12);
                        uint consumerApp = (uint)Marshal.ReadInt32(detailsBuf, 20);
                        if (parsed.Id != 0 && consumerApp == AppId && fileType != WorkshopFileTypeCollection && seen.Add(parsed.Id))
                            resolved.Add(parsed.Id);
                    }, cancellation);
                }
            }

            return (resolved.ToArray(), expandedCollections);
        }

        public WorkshopSearchPage SearchWorkshop(
            string searchText,
            WorkshopSearchSort sort,
            string? requiredTypeTag,
            WallpaperRatingFilter ratingFilter,
            uint page,
            CancellationToken cancellation)
        {
            var createAll = Export<ApiCreateAllQuery>("SteamAPI_ISteamUGC_CreateQueryAllUGCRequestPage");
            var setSearch = Export<ApiSetQueryText>("SteamAPI_ISteamUGC_SetSearchText");
            var setTrendDays = Export<ApiSetTrendDays>("SteamAPI_ISteamUGC_SetRankedByTrendDays");
            var addRequiredTag = Export<ApiSetQueryText>("SteamAPI_ISteamUGC_AddRequiredTag");
            var addExcludedTag = Export<ApiSetQueryText>("SteamAPI_ISteamUGC_AddExcludedTag");
            var setLongDesc = Export<ApiSetQueryBool>("SteamAPI_ISteamUGC_SetReturnLongDescription");

            string trimmed = (searchText ?? "").Trim();
            int queryType;
            uint trendDays = 0;
            switch (sort)
            {
                case WorkshopSearchSort.TrendingDay:
                    queryType = 3; trendDays = 1; break;
                case WorkshopSearchSort.TrendingWeek:
                    queryType = 3; trendDays = 7; break;
                case WorkshopSearchSort.TrendingMonth:
                    queryType = 3; trendDays = 30; break;
                case WorkshopSearchSort.TrendingYear:
                    queryType = 3; trendDays = 365; break;
                case WorkshopSearchSort.MostSubscribed:
                    queryType = 12; break;
                case WorkshopSearchSort.TopRated:
                    queryType = 0; break;
                case WorkshopSearchSort.MostRecent:
                    queryType = 1; break;
                case WorkshopSearchSort.LastUpdated:
                    queryType = 19; break;
                default:
                    if (trimmed.Length == 0) { queryType = 3; trendDays = 7; }
                    else { queryType = 11; }
                    break;
            }
            uint safePage = Math.Max(1u, page);
            ulong query = createAll(_ugc, queryType, MatchingTypeItems, AppId, AppId, safePage);
            if (query is 0 or ulong.MaxValue)
                throw new InvalidOperationException(UiText.Get("Steam 无法创建创意工坊搜索请求。"));

            var items = new List<WorkshopRemoteItem>();
            uint total = ExecuteQuery(query, setup: () =>
            {
                setLongDesc(_ugc, query, false);
                if (trimmed.Length > 0)
                    CallWithUtf8(trimmed, ptr => setSearch(_ugc, query, ptr));
                if (queryType == 3 && trendDays > 0)
                    setTrendDays(_ugc, query, trendDays);
                if (!string.IsNullOrWhiteSpace(requiredTypeTag))
                    CallWithUtf8(requiredTypeTag.Trim(), ptr => addRequiredTag(_ugc, query, ptr));

                if (ratingFilter != WallpaperRatingFilter.All)
                {
                    if (!ratingFilter.Allows(WallpaperContentRating.Everyone))
                        CallWithUtf8("Everyone", ptr => addExcludedTag(_ugc, query, ptr));
                    if (!ratingFilter.Allows(WallpaperContentRating.Questionable))
                        CallWithUtf8("Questionable", ptr => addExcludedTag(_ugc, query, ptr));
                    if (!ratingFilter.Allows(WallpaperContentRating.Mature))
                        CallWithUtf8("Mature", ptr => addExcludedTag(_ugc, query, ptr));
                }
            }, onEntry: (_, detailsBuf, parsed) =>
            {
                int fileType = Marshal.ReadInt32(detailsBuf, 12);
                uint consumerApp = (uint)Marshal.ReadInt32(detailsBuf, 20);
                if (parsed.Id == 0 || consumerApp != AppId || fileType == WorkshopFileTypeCollection) return;
                if (ratingFilter != WallpaperRatingFilter.All && !ratingFilter.Allows(parsed.Rating)) return;
                items.Add(parsed);
            }, cancellation);

            return new(items, total, safePage);
        }

        public Dictionary<string, IReadOnlyList<WorkshopRemoteItem>> BatchSearchGrouped(
            IReadOnlyList<string> queries,
            int maxPerQuery,
            WorkshopSearchSort sort,
            string? requiredTypeTag,
            WallpaperRatingFilter ratingFilter,
            IProgress<string>? progress,
            CancellationToken cancellation)
        {
            var results = new Dictionary<string, IReadOnlyList<WorkshopRemoteItem>>(StringComparer.OrdinalIgnoreCase);
            var distinct = queries
                .Select(q => (q ?? "").Trim())
                .Where(q => q.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            int limit = Math.Clamp(maxPerQuery, 1, 25);

            for (int i = 0; i < distinct.Length; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                string term = distinct[i];
                int step = i + 1;
                int total = distinct.Length;
                progress?.Report(UiText.Format($"正在搜索 {step:N0} / {total:N0}：{term}"));
                try
                {
                    var page = SearchWorkshop(term, sort, requiredTypeTag, ratingFilter, page: 1, cancellation);
                    results[term] = page.Items.Take(limit).ToArray();
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or OperationCanceledException)
                {
                    // Single term failure must not abort the rest of the batch
                    results[term] = [];
                    System.Diagnostics.Debug.WriteLine($"Grouped search term failed (#{step}): {ex.GetType().Name}");
                }
            }
            return results;
        }

        public List<WorkshopRemoteItem> BatchSearchByNames(
            IReadOnlyList<string> queries,
            int candidatesPerQuery,
            WorkshopSearchSort sort,
            string? requiredTypeTag,
            WallpaperRatingFilter ratingFilter,
            IProgress<string>? progress,
            CancellationToken cancellation)
        {
            var results = new List<WorkshopRemoteItem>();
            var seen = new HashSet<ulong>();
            int limit = Math.Clamp(candidatesPerQuery, 1, 10);

            for (int i = 0; i < queries.Count; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                string term = queries[i];
                int step = i + 1;
                int total = queries.Count;
                progress?.Report(UiText.Format($"正在搜索 {step:N0} / {total:N0}：{term}"));
                var page = SearchWorkshop(term, sort, requiredTypeTag, ratingFilter, page: 1, cancellation);
                int added = 0;
                foreach (var item in page.Items)
                {
                    if (!seen.Add(item.Id)) continue;
                    results.Add(item with { SourceHint = term });
                    if (++added >= limit) break;
                }
            }
            return results;
        }

        public Dictionary<ulong, WorkshopDownloadStatus> GetDownloadStatuses(IReadOnlyList<ulong> ids)
        {
            _pump();
            var getState = Export<ApiGetItemState>("SteamAPI_ISteamUGC_GetItemState");
            var getDownload = Export<ApiGetDownloadInfo>("SteamAPI_ISteamUGC_GetItemDownloadInfo");
            var getInstall = Export<ApiGetInstallInfo>("SteamAPI_ISteamUGC_GetItemInstallInfo");

            var map = new Dictionary<ulong, WorkshopDownloadStatus>();
            nint folderBuf = Marshal.AllocHGlobal(1024);
            try
            {
                foreach (ulong id in ids.Where(x => x != 0).Distinct())
                {
                    uint state = getState(_ugc, id);
                    bool subscribed = (state & ItemStateSubscribed) != 0;
                    bool installed = (state & ItemStateInstalled) != 0;
                    bool downloading = (state & ItemStateDownloading) != 0;
                    bool pending = (state & ItemStateDownloadPending) != 0;
                    ulong dl = 0, total = 0;
                    if (downloading || pending)
                        getDownload(_ugc, id, out dl, out total);

                    string? folder = null;
                    if (installed && getInstall(_ugc, id, out _, folderBuf, 1024, out _))
                    {
                        string text = ReadUtf8Z(folderBuf, 1024);
                        if (text.Length > 0) folder = text;
                    }
                    map[id] = new(id, subscribed, installed, downloading, pending, dl, total, folder);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(folderBuf);
            }
            return map;
        }

        private uint ExecuteQuery(
            ulong query,
            Action? setup,
            Action<uint, nint, WorkshopRemoteItem> onEntry,
            CancellationToken cancellation)
        {
            var send = Export<ApiSendSubscriptionQuery>("SteamAPI_ISteamUGC_SendQueryUGCRequest");
            var release = Export<ApiReleaseSubscriptionQuery>("SteamAPI_ISteamUGC_ReleaseQueryUGCRequest");
            var getCompletion = Export<ApiSubscriptionQueryCompletion>("SteamAPI_ISteamUtils_GetAPICallResult");
            var getRaw = Export<ApiGetRawDetails>("SteamAPI_ISteamUGC_GetQueryUGCResult");
            var getPreview = Export<ApiGetPreviewUrl>("SteamAPI_ISteamUGC_GetQueryUGCPreviewURL");
            var getStat = Export<ApiGetStatistic>("SteamAPI_ISteamUGC_GetQueryUGCStatistic");
            var getNumTags = Export<ApiGetNumTags>("SteamAPI_ISteamUGC_GetQueryUGCNumTags");
            var getTag = Export<ApiGetTag>("SteamAPI_ISteamUGC_GetQueryUGCTag");
            var getState = Export<ApiGetItemState>("SteamAPI_ISteamUGC_GetItemState");

            try
            {
                setup?.Invoke();
                ulong call = send(_ugc, query);
                if (call == 0)
                    throw new InvalidOperationException(UiText.Get("Steam 无法提交创意工坊查询请求。"));

                var sw = Stopwatch.StartNew();
                while (sw.Elapsed < TimeSpan.FromSeconds(15))
                {
                    cancellation.ThrowIfCancellationRequested();
                    _pump();
                    if (!_callComplete(_utils, call, out bool failed))
                    {
                        Thread.Sleep(35);
                        continue;
                    }

                    if (failed || !getCompletion(_utils, call, out var completed,
                            Marshal.SizeOf<SubscriptionQueryCompleted>(), QueryCompletedCallbackId, out failed)
                        || failed || completed.Query != query || completed.Result != ResultOk)
                        throw new InvalidOperationException(UiText.Get("Steam 未返回有效的创意工坊查询结果。"));

                    nint detailsBuf = Marshal.AllocHGlobal(16_384);
                    nint strBuf = Marshal.AllocHGlobal(2048);
                    try
                    {
                        uint count = Math.Min(completed.Count, ResultsPerPage);
                        for (uint index = 0; index < count; index++)
                        {
                            cancellation.ThrowIfCancellationRequested();
                            if (!getRaw(_ugc, query, index, detailsBuf)) continue;
                            int entryResult = Marshal.ReadInt32(detailsBuf, 8);
                            if (entryResult != ResultOk) continue;

                            ulong id = (ulong)Marshal.ReadInt64(detailsBuf, 0);
                            uint consumerApp = (uint)Marshal.ReadInt32(detailsBuf, 20);
                            string title = ReadUtf8Z(detailsBuf + 24, 129);
                            string descRaw = ReadUtf8Z(detailsBuf + 153, 8000);
                            ulong owner = (ulong)Marshal.ReadInt64(detailsBuf, 8160);
                            uint created = (uint)Marshal.ReadInt32(detailsBuf, 8168);
                            uint updated = (uint)Marshal.ReadInt32(detailsBuf, 8172);
                            string tagsCsv = ReadUtf8Z(detailsBuf + 8187, 1025);
                            int legacySize = Marshal.ReadInt32(detailsBuf, 9492);
                            uint votesUp = (uint)Marshal.ReadInt32(detailsBuf, 9756);
                            uint votesDown = (uint)Marshal.ReadInt32(detailsBuf, 9760);
                            float score = BitConverter.Int32BitsToSingle(Marshal.ReadInt32(detailsBuf, 9764));
                            ulong totalSize = (ulong)Marshal.ReadInt64(detailsBuf, 9776);

                            long fileSize = totalSize > 0
                                ? (long)Math.Min(totalSize, long.MaxValue)
                                : Math.Max(0L, legacySize);

                            string previewUrl = getPreview(_ugc, query, index, strBuf, 2048)
                                ? ReadUtf8Z(strBuf, 2048) : "";

                            ulong subs = 0, favs = 0;
                            getStat(_ugc, query, index, 0, out subs);
                            getStat(_ugc, query, index, 1, out favs);

                            var tagList = new List<string>();
                            uint tagCount = getNumTags(_ugc, query, index);
                            for (uint t = 0; t < tagCount; t++)
                            {
                                if (getTag(_ugc, query, index, t, strBuf, 256))
                                {
                                    string tg = ReadUtf8Z(strBuf, 256);
                                    if (tg.Length > 0) tagList.Add(tg);
                                }
                            }
                            if (tagList.Count == 0 && tagsCsv.Length > 0)
                            {
                                tagList.AddRange(tagsCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                            }

                            var tagsArray = tagList.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                            var rating = WallpaperContentRatings.FromTags(tagsArray);
                            var (wpType, res) = ExtractTypeAndResolution(tagsArray);
                            uint itemState = getState(_ugc, id);

                            var item = new WorkshopRemoteItem(
                                id,
                                string.IsNullOrWhiteSpace(title) ? id.ToString(CultureInfo.InvariantCulture) : title,
                                CleanWorkshopDescription(descRaw),
                                owner,
                                created,
                                updated,
                                fileSize,
                                votesUp,
                                votesDown,
                                score,
                                subs,
                                favs,
                                tagsArray,
                                previewUrl,
                                rating,
                                wpType,
                                res,
                                SourceHint: null,
                                IsSubscribedOnSteam: (itemState & ItemStateSubscribed) != 0,
                                IsInstalledOnSteam: (itemState & ItemStateInstalled) != 0,
                                ConsumerAppId: consumerApp);

                            onEntry(index, detailsBuf, item);
                        }
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(detailsBuf);
                        Marshal.FreeHGlobal(strBuf);
                    }
                    return completed.Total;
                }
                throw new TimeoutException(UiText.Get("Steam 创意工坊查询超时，请确认 Steam 网络连接正常。"));
            }
            finally
            {
                release(_ugc, query);
            }
        }

        private static void CallWithUtf8(string value, Func<nint, bool> action)
        {
            nint ptr = Marshal.StringToCoTaskMemUTF8(value);
            try { action(ptr); }
            finally { Marshal.FreeCoTaskMem(ptr); }
        }

        private static string ReadUtf8Z(nint ptr, int maxBytes)
        {
            int len = 0;
            while (len < maxBytes && Marshal.ReadByte(ptr, len) != 0) len++;
            if (len == 0) return "";
            byte[] bytes = new byte[len];
            Marshal.Copy(ptr, bytes, 0, len);
            return Encoding.UTF8.GetString(bytes);
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate ulong ApiSubscribe(nint self, ulong id);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        private delegate bool ApiSubscribeCallResult(nint self, ulong call, out SubscribeCallback callback, int size,
            int expected, [MarshalAs(UnmanagedType.I1)] out bool failed);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        private delegate bool ApiDownloadItem(nint self, ulong id, [MarshalAs(UnmanagedType.I1)] bool highPriority);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate uint ApiGetItemState(nint self, ulong id);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        private delegate bool ApiGetDownloadInfo(nint self, ulong id, out ulong downloaded, out ulong total);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        private delegate bool ApiGetInstallInfo(nint self, ulong id, out ulong sizeOnDisk, nint folderBuf, uint folderBufSize, out uint timeStamp);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate ulong ApiCreateAllQuery(nint self, int queryType, int matchingType, uint creatorApp, uint consumerApp, uint page);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate ulong ApiCreateDetailsQuery(nint self, [In] ulong[] ids, uint count);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        private delegate bool ApiSetQueryText(nint self, ulong query, nint utf8Text);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        private delegate bool ApiSetQueryBool(nint self, ulong query, [MarshalAs(UnmanagedType.I1)] bool value);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        private delegate bool ApiSetTrendDays(nint self, ulong query, uint days);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        private delegate bool ApiGetRawDetails(nint self, ulong query, uint index, nint detailsBuffer);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        private delegate bool ApiGetPreviewUrl(nint self, ulong query, uint index, nint urlBuf, uint bufSize);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        private delegate bool ApiGetStatistic(nint self, ulong query, uint index, int statType, out ulong value);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate uint ApiGetNumTags(nint self, ulong query, uint index);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        private delegate bool ApiGetTag(nint self, ulong query, uint index, uint tagIndex, nint tagBuf, uint bufSize);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        private delegate bool ApiGetQueryChildren(nint self, ulong query, uint index, [Out] ulong[] children, uint maxChildren);
    }
}
