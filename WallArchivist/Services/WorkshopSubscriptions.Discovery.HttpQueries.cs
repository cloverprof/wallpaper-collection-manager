using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using WallArchivist.Classification;

namespace WallArchivist.Services;

internal static partial class WorkshopSubscriptions
{
    internal static BrowsePageParseResult ParseBrowseHtml(string? html) =>
        WorkshopSsrParser.ParseBrowseHtml(html, allowCollections: false);

    private static string BuildBrowseUrl(
        string searchText,
        WorkshopSearchSort sort,
        string? requiredTypeTag,
        WallpaperRatingFilter ratingFilter,
        uint page) =>
        WorkshopSsrParser.BuildBrowseUrl(searchText, sort, requiredTypeTag, ratingFilter, page);

    internal static Task<WorkshopDetailsLookupResult> QueryItemsByIdsHttpAsync(
        IReadOnlyList<ulong> rawIds,
        bool expandCollections,
        IProgress<string>? progress,
        CancellationToken cancellation,
        IReadOnlyDictionary<ulong, BrowseCardHint>? browseHints = null) =>
        QueryItemsByIdsHttpAsync(rawIds, expandCollections, progress, cancellation, browseHints, handlerOverride: null);

    internal static async Task<WorkshopDetailsLookupResult> QueryItemsByIdsHttpAsync(
        IReadOnlyList<ulong> rawIds,
        bool expandCollections,
        IProgress<string>? progress,
        CancellationToken cancellation,
        IReadOnlyDictionary<ulong, BrowseCardHint>? browseHints,
        HttpMessageHandler? handlerOverride)
    {
        var distinct = rawIds.Where(id => id != 0).Distinct().ToArray();
        if (distinct.Length == 0) return new([], [], 0);

        var itemsById = new Dictionary<ulong, WorkshopRemoteItem>();
        var unavailable = new List<ulong>();
        var maybeCollections = new List<(ulong Id, string Title)>();

        int done = 0;
        foreach (var batch in distinct.Chunk(HttpDetailsBatchSize))
        {
            cancellation.ThrowIfCancellationRequested();
            progress?.Report(UiText.Format($"正在查询工坊详情 {done:N0} / {distinct.Length:N0}"));

            var fields = new List<KeyValuePair<string, string>>(batch.Length + 1)
            {
                new("itemcount", batch.Length.ToString(CultureInfo.InvariantCulture))
            };
            for (int i = 0; i < batch.Length; i++)
                fields.Add(new($"publishedfileids[{i}]", batch[i].ToString(CultureInfo.InvariantCulture)));

            using var resp = await SendWithFallbackAsync(async client =>
            {
                using var form = new FormUrlEncodedContent(fields);
                return await client.PostAsync(PublishedFileDetailsUri, form, cancellation).ConfigureAwait(false);
            }, cancellation, PublishedFileDetailsUri, handlerOverride).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            await using var stream = await resp.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellation).ConfigureAwait(false);

            var batchFound = new HashSet<ulong>();
            if (doc.RootElement.TryGetProperty("response", out var respEl)
                && respEl.TryGetProperty("publishedfiledetails", out var detailsEl)
                && detailsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in detailsEl.EnumerateArray())
                {
                    ulong id = ReadJsonUInt64(entry, "publishedfileid");
                    if (id == 0) continue;
                    int result = ReadJsonInt32(entry, "result");
                    uint consumerApp = (uint)ReadJsonInt32(entry, "consumer_app_id");
                    if (result != 1 || consumerApp != AppId)
                        continue;

                    string title = ReadJsonString(entry, "title");
                    string descRaw = ReadJsonString(entry, "description");
                    string filename = ReadJsonString(entry, "filename");
                    long fileSize = ReadJsonInt64(entry, "file_size");
                    ulong owner = ReadJsonUInt64(entry, "creator");
                    uint created = (uint)ReadJsonUInt64(entry, "time_created");
                    uint updated = (uint)ReadJsonUInt64(entry, "time_updated");
                    bool hasSubs = TryReadJsonUInt64(entry, "subscriptions", out ulong subs);
                    bool hasFavs = TryReadJsonUInt64(entry, "favorited", out ulong favs);
                    string previewUrl = ReadJsonString(entry, "preview_url");

                    var tagList = new List<string>();
                    if (entry.TryGetProperty("tags", out var tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var tObj in tagsEl.EnumerateArray())
                        {
                            string tg = ReadJsonString(tObj, "tag").Trim();
                            if (tg.Length > 0) tagList.Add(tg);
                        }
                    }
                    var tagsArray = tagList.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    var rating = WallpaperContentRatings.FromTags(tagsArray);
                    var (wpType, res) = ExtractTypeAndResolution(tagsArray);

                    BrowseCardHint? hint = null;
                    browseHints?.TryGetValue(id, out hint);

                    string? creatorName = !string.IsNullOrWhiteSpace(hint?.CreatorName)
                        ? hint.CreatorName
                        : (SteamWorkshopCatalog.TryGetCachedAuthorName(owner, out var cachedName) ? cachedName : null);
                    if (owner != 0 && !string.IsNullOrWhiteSpace(creatorName))
                        SteamWorkshopCatalog.RememberAuthorName(owner, creatorName);

                    if (string.IsNullOrWhiteSpace(previewUrl) && !string.IsNullOrWhiteSpace(hint?.PreviewUrl))
                        previewUrl = hint.PreviewUrl;

                    var remote = new WorkshopRemoteItem(
                        Id: id,
                        Title: string.IsNullOrWhiteSpace(title)
                            ? (!string.IsNullOrWhiteSpace(hint?.Title) ? hint.Title : id.ToString(CultureInfo.InvariantCulture))
                            : title,
                        CleanDescription: CleanWorkshopDescription(descRaw),
                        OwnerSteamId: owner,
                        CreatedUnix: created,
                        UpdatedUnix: updated,
                        FileSizeBytes: Math.Max(0L, fileSize),
                        VotesUp: 0u,
                        VotesDown: 0u,
                        Score: 0f,
                        Subscriptions: subs,
                        Favorites: favs,
                        Tags: tagsArray,
                        PreviewUrl: previewUrl,
                        Rating: rating,
                        WallpaperType: wpType,
                        Resolution: res,
                        SourceHint: null,
                        IsSubscribedOnSteam: false,
                        IsInstalledOnSteam: false,
                        ConsumerAppId: consumerApp)
                    {
                        CreatorName = creatorName,
                        HasSubscriptionCount = hasSubs,
                        HasFavoriteCount = hasFavs,
                        HasVoteCounts = false,
                        StarRating = hint?.StarRating
                    };

                    batchFound.Add(id);
                    itemsById[id] = remote;

                    if (expandCollections && fileSize == 0 && string.IsNullOrWhiteSpace(filename))
                        maybeCollections.Add((id, remote.Title));
                }
            }

            foreach (ulong id in batch)
            {
                if (!batchFound.Contains(id))
                    unavailable.Add(id);
            }
            done += batch.Length;
        }

        int expandedCollections = 0;
        var expandedChildItems = new List<WorkshopRemoteItem>();
        var removedCollectionIds = new HashSet<ulong>();

        if (expandCollections && maybeCollections.Count > 0)
        {
            var childRequests = new List<(ulong ChildId, string CollectionTitle)>();
            foreach (var colBatch in maybeCollections.Chunk(HttpDetailsBatchSize))
            {
                cancellation.ThrowIfCancellationRequested();
                var colFields = new List<KeyValuePair<string, string>>(colBatch.Length + 1)
                {
                    new("collectioncount", colBatch.Length.ToString(CultureInfo.InvariantCulture))
                };
                for (int i = 0; i < colBatch.Length; i++)
                    colFields.Add(new($"publishedfileids[{i}]", colBatch[i].Id.ToString(CultureInfo.InvariantCulture)));

                try
                {
                    using var colResp = await SendWithFallbackAsync(async client =>
                    {
                        using var form = new FormUrlEncodedContent(colFields);
                        return await client.PostAsync(CollectionDetailsUri, form, cancellation).ConfigureAwait(false);
                    }, cancellation, CollectionDetailsUri, handlerOverride).ConfigureAwait(false);
                    if (!colResp.IsSuccessStatusCode) continue;

                    await using var colStream = await colResp.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
                    using var colDoc = await JsonDocument.ParseAsync(colStream, cancellationToken: cancellation).ConfigureAwait(false);

                    var titleByCol = colBatch.ToDictionary(c => c.Id, c => c.Title);
                    if (colDoc.RootElement.TryGetProperty("response", out var cr)
                        && cr.TryGetProperty("collectiondetails", out var colArr)
                        && colArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var colObj in colArr.EnumerateArray())
                        {
                            ulong colId = ReadJsonUInt64(colObj, "publishedfileid");
                            if (colId == 0 || ReadJsonInt32(colObj, "result") != 1) continue;
                            if (!colObj.TryGetProperty("children", out var kidsEl) || kidsEl.ValueKind != JsonValueKind.Array)
                                continue;

                            var kidIds = new List<ulong>();
                            foreach (var k in kidsEl.EnumerateArray())
                            {
                                ulong kid = ReadJsonUInt64(k, "publishedfileid");
                                if (kid != 0) kidIds.Add(kid);
                                if (kidIds.Count >= 500) break;
                            }

                            if (kidIds.Count > 0)
                            {
                                expandedCollections++;
                                removedCollectionIds.Add(colId);
                                string colName = titleByCol.GetValueOrDefault(colId) ?? colId.ToString(CultureInfo.InvariantCulture);
                                foreach (ulong kid in kidIds)
                                    childRequests.Add((kid, colName));
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException or IOException)
                {
                    Debug.WriteLine($"Collection expansion HTTP skipped: {ex.GetType().Name}");
                }
            }

            if (childRequests.Count > 0)
            {
                var dedupChildren = childRequests
                    .Where(c => !itemsById.ContainsKey(c.ChildId))
                    .DistinctBy(c => c.ChildId)
                    .ToArray();
                var sourceByChild = dedupChildren.ToDictionary(c => c.ChildId, c => c.CollectionTitle);
                var childLookup = await QueryItemsByIdsHttpAsync(
                    dedupChildren.Select(c => c.ChildId).ToArray(),
                    expandCollections: false,
                    progress: null,
                    cancellation,
                    browseHints: null,
                    handlerOverride).ConfigureAwait(false);
                foreach (var child in childLookup.Items)
                {
                    string? hint = sourceByChild.GetValueOrDefault(child.Id);
                    expandedChildItems.Add(hint is null ? child : child with { SourceHint = hint });
                }
            }
        }

        // Preserve input order cleanly, omitting expanded parent collection IDs and appending expanded children
        var ordered = new List<WorkshopRemoteItem>(itemsById.Count + expandedChildItems.Count);
        var seenOut = new HashSet<ulong>();
        foreach (ulong id in distinct)
        {
            if (removedCollectionIds.Contains(id)) continue;
            if (itemsById.TryGetValue(id, out var found) && seenOut.Add(found.Id))
                ordered.Add(found);
        }
        foreach (var child in expandedChildItems)
        {
            if (seenOut.Add(child.Id))
                ordered.Add(child);
        }

        return new(ordered, unavailable.Distinct().ToArray(), expandedCollections);
    }

    private static List<WorkshopRemoteItem> FilterBrowseItems(
        IEnumerable<WorkshopRemoteItem> items,
        string? requiredTypeTag,
        WallpaperRatingFilter ratingFilter,
        int maxCount = int.MaxValue)
    {
        var filtered = new List<WorkshopRemoteItem>();
        foreach (var item in items)
        {
            if (item.ConsumerAppId != AppId) continue;
            if (ratingFilter != WallpaperRatingFilter.All && !ratingFilter.Allows(item.Rating)) continue;
            if (!string.IsNullOrWhiteSpace(requiredTypeTag)
                && !item.HasWorkshopTag(requiredTypeTag)
                && !string.Equals(item.WallpaperType, requiredTypeTag.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            filtered.Add(item);
            if (filtered.Count >= maxCount) break;
        }
        return filtered;
    }

    internal static async Task<WorkshopSearchPage> SearchWorkshopHttpAsync(
        string searchText,
        WorkshopSearchSort sort,
        string? requiredTypeTag,
        WallpaperRatingFilter ratingFilter,
        uint page,
        CancellationToken cancellation)
    {
        uint safePage = Math.Max(1u, page);
        string url = BuildBrowseUrl(searchText, sort, requiredTypeTag, ratingFilter, safePage);
        var targetUri = new Uri(url);

        BrowsePageParseResult parsed;
        await HttpSearchGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            using var resp = await SendWithFallbackAsync(
                client => client.GetAsync(targetUri, cancellation),
                cancellation,
                targetUri).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            string html = await resp.Content.ReadAsStringAsync(cancellation).ConfigureAwait(false);
            parsed = ParseBrowseHtml(html);
        }
        finally
        {
            HttpSearchGate.Release();
        }

        if (parsed.IsChallengePage)
        {
            RecordHttpBrowseFailure(tripImmediately: true);
            throw new WorkshopHttpChallengeException();
        }
        if (!parsed.IsRecognizedSteamPage)
            throw new WorkshopHttpParseException("Unrecognized Steam Workshop browse HTML response.");

        RecordHttpBrowseSuccess();

        if (parsed.HydratedItems is not null)
        {
            var ssrFiltered = FilterBrowseItems(parsed.HydratedItems, requiredTypeTag, ratingFilter);
            return new(ssrFiltered, parsed.TotalMatching, safePage);
        }

        if (parsed.Cards.Count == 0)
            return new([], parsed.TotalMatching, safePage);

        var hintById = parsed.Cards.ToDictionary(c => c.Id);
        var ids = parsed.Cards.Select(c => c.Id).ToArray();
        var details = await QueryItemsByIdsHttpAsync(ids, expandCollections: false, progress: null, cancellation, hintById)
            .ConfigureAwait(false);

        var filtered = FilterBrowseItems(details.Items, requiredTypeTag, ratingFilter);
        return new(filtered, parsed.TotalMatching, safePage);
    }

    internal static async Task<WorkshopBrowsePage> BrowseWorkshopHttpAsync(
        WorkshopSearchQuery query,
        CancellationToken cancellation,
        HttpMessageHandler? handlerOverride = null)
    {
        ArgumentNullException.ThrowIfNull(query);
        uint safePage = query.NormalizedPage;

        if (query.Mode == WorkshopBrowseMode.CollectionChildren)
        {
            if (query.CollectionId == 0)
                return new WorkshopBrowsePage([], 0u, safePage, WorkshopPagination.HttpSsrPageSize, BackendSource: WorkshopSearchBackend.HttpDetailsApi);

            var lookup = await QueryItemsByIdsHttpAsync(
                [query.CollectionId], expandCollections: true, progress: null, cancellation, browseHints: null, handlerOverride).ConfigureAwait(false);
            var rawChildren = lookup.Items.Where(i => i.Id != query.CollectionId).ToArray();
            var filteredChildren = query.RatingFilter == WallpaperRatingFilter.All
                ? rawChildren
                : rawChildren.Where(i => query.RatingFilter.Allows(i.Rating)).ToArray();

            bool childrenClientFiltered = query.RatingFilter != WallpaperRatingFilter.All && filteredChildren.Length != rawChildren.Length;
            uint childPageSize = (uint)Math.Max(filteredChildren.Length, 1);
            return new WorkshopBrowsePage(
                Items: filteredChildren.Select(static i => WorkshopBrowseItem.FromRemoteItem(i)).ToArray(),
                TotalMatching: (uint)filteredChildren.Length,
                Page: 1u,
                PageSize: childPageSize,
                BackendSource: WorkshopSearchBackend.HttpDetailsApi,
                IsClientFiltered: childrenClientFiltered,
                UnfilteredPageItemCount: (uint)rawChildren.Length);
        }

        bool allowCollections = query.Mode == WorkshopBrowseMode.Collections;
        string url = WorkshopSsrParser.BuildBrowseUrl(query, out var reasons, out string? notice);
        var targetUri = new Uri(url);

        BrowsePageParseResult parsed;
        await HttpSearchGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            using var resp = await SendWithFallbackAsync(
                client => client.GetAsync(targetUri, cancellation),
                cancellation,
                targetUri,
                handlerOverride).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            string html = await resp.Content.ReadAsStringAsync(cancellation).ConfigureAwait(false);
            parsed = WorkshopSsrParser.ParseBrowseHtml(html, allowCollections);
        }
        finally
        {
            HttpSearchGate.Release();
        }

        if (parsed.IsChallengePage)
        {
            RecordHttpBrowseFailure(tripImmediately: true);
            throw new WorkshopHttpChallengeException();
        }
        if (!parsed.IsRecognizedSteamPage)
            throw new WorkshopHttpParseException("Unrecognized Steam Workshop browse HTML response.");

        RecordHttpBrowseSuccess();

        IReadOnlyList<WorkshopBrowseItem> rawItems;
        if (parsed.HydratedBrowseItems is not null)
        {
            rawItems = parsed.HydratedBrowseItems;
        }
        else if (parsed.Cards.Count == 0)
        {
            rawItems = [];
        }
        else
        {
            var hintById = parsed.Cards.ToDictionary(c => c.Id);
            var ids = parsed.Cards.Select(c => c.Id).ToArray();
            var details = await QueryItemsByIdsHttpAsync(
                ids, expandCollections: false, progress: null, cancellation, hintById, handlerOverride).ConfigureAwait(false);
            rawItems = details.Items
                .Select(i => WorkshopBrowseItem.FromRemoteItem(i, isCollection: allowCollections && i.FileSizeBytes == 0))
                .ToArray();
        }

        var filtered = ApplyClientSideBrowseFilters(rawItems, query, out bool isClientFiltered);
        filtered = WorkshopSsrParser.ApplyMostFavoritedVerification(
            query.Sort, parsed.EchoedBrowseSort, filtered, ref reasons, ref notice);

        return new WorkshopBrowsePage(
            Items: filtered,
            TotalMatching: parsed.TotalMatching,
            Page: safePage,
            PageSize: WorkshopPagination.HttpSsrPageSize,
            BackendSource: WorkshopSearchBackend.HttpSsr,
            DowngradeNotice: notice,
            DowngradeReasons: reasons,
            IsClientFiltered: isClientFiltered,
            UnfilteredPageItemCount: (uint)rawItems.Count);
    }

    private static IReadOnlyList<WorkshopBrowseItem> ApplyClientSideBrowseFilters(
        IReadOnlyList<WorkshopBrowseItem> items,
        WorkshopSearchQuery query,
        out bool clientFiltered)
    {
        clientFiltered = false;
        if (items.Count == 0) return items;

        var multiTypes = query.WallpaperTypes
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var multiResTags = query.Resolution is { Tags.Count: > 1 }
            ? query.Resolution.Tags.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
            : [];

        bool hasMultiOrGroups = query.RequiredTagGroups.Any(g => g.GetNormalizedTags().Length > 1);
        bool hasCreatedFilter = query.CreatedRange is { IsRestricted: true };
        bool hasUpdatedFilter = query.UpdatedRange is { IsRestricted: true };
        bool hasSizeFilter = query.FileSize is { IsRestricted: true };

        var output = new List<WorkshopBrowseItem>(items.Count);
        foreach (var entry in items)
        {
            var item = entry.Item;
            if (item.ConsumerAppId != AppId && item.ConsumerAppId != 0)
            {
                clientFiltered = true;
                continue;
            }
            if (query.RatingFilter != WallpaperRatingFilter.All && !query.RatingFilter.Allows(item.Rating))
            {
                clientFiltered = true;
                continue;
            }
            if (multiTypes.Length > 0
                && !multiTypes.Any(t => string.Equals(item.WallpaperType, t, StringComparison.OrdinalIgnoreCase) || item.HasWorkshopTag(t)))
            {
                clientFiltered = true;
                continue;
            }
            if (multiResTags.Length > 0 && !multiResTags.Any(item.HasWorkshopTag))
            {
                clientFiltered = true;
                continue;
            }
            if (hasMultiOrGroups && !MatchesRequiredTagGroups(item, query.RequiredTagGroups))
            {
                clientFiltered = true;
                continue;
            }
            if (hasCreatedFilter && !query.CreatedRange!.Matches(item.CreatedUnix))
            {
                clientFiltered = true;
                continue;
            }
            if (hasUpdatedFilter && !query.UpdatedRange!.Matches(item.UpdatedUnix))
            {
                clientFiltered = true;
                continue;
            }
            if (hasSizeFilter && !query.FileSize!.Matches(item.FileSizeBytes))
            {
                clientFiltered = true;
                continue;
            }
            output.Add(entry);
        }

        return output;
    }

    private static bool MatchesRequiredTagGroups(WorkshopRemoteItem item, IReadOnlyList<WorkshopTagGroup> groups)
    {
        foreach (var group in groups)
        {
            string[] anyOf = group.GetNormalizedTags();
            if (anyOf.Length == 0) continue;
            if (!anyOf.Any(item.HasWorkshopTag))
                return false;
        }
        return true;
    }

    internal static Task<IReadOnlyDictionary<string, IReadOnlyList<WorkshopRemoteItem>>> BatchSearchGroupedHttpAsync(
        IReadOnlyList<string> queries,
        int maxPerQuery,
        WorkshopSearchSort sort,
        string? requiredTypeTag,
        WallpaperRatingFilter ratingFilter,
        IProgress<string>? progress,
        CancellationToken cancellation) =>
        BatchSearchGroupedHttpAsync(queries, maxPerQuery, sort, requiredTypeTag, ratingFilter, progress, cancellation, abortOnCircuitTrip: false);

    private static async Task<IReadOnlyDictionary<string, IReadOnlyList<WorkshopRemoteItem>>> BatchSearchGroupedHttpAsync(
        IReadOnlyList<string> queries,
        int maxPerQuery,
        WorkshopSearchSort sort,
        string? requiredTypeTag,
        WallpaperRatingFilter ratingFilter,
        IProgress<string>? progress,
        CancellationToken cancellation,
        bool abortOnCircuitTrip)
    {
        var distinct = queries
            .Select(q => (q ?? "").Trim())
            .Where(q => q.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var results = new Dictionary<string, IReadOnlyList<WorkshopRemoteItem>>(StringComparer.OrdinalIgnoreCase);
        if (distinct.Length == 0) return results;

        int limit = Math.Clamp(maxPerQuery, 1, 25);
        var browseByQuery = new ConcurrentDictionary<string, BrowsePageParseResult>(StringComparer.OrdinalIgnoreCase);
        var legacyHintsToHydrate = new ConcurrentDictionary<ulong, BrowseCardHint>();
        int failedCount = 0;
        int completedBrowse = 0;

        async Task FetchSingleBrowseAsync(string term, CancellationToken ct, CancellationTokenSource? failFastCts)
        {
            string url = BuildBrowseUrl(term, sort, requiredTypeTag, ratingFilter, page: 1);
            var targetUri = new Uri(url);
            await HttpSearchGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                using var resp = await SendWithFallbackAsync(
                    client => client.GetAsync(targetUri, ct), ct, targetUri).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                string html = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var parsed = ParseBrowseHtml(html);
                if (parsed.IsChallengePage)
                    throw new WorkshopHttpChallengeException();
                if (!parsed.IsRecognizedSteamPage)
                    throw new WorkshopHttpParseException("Unrecognized Steam Workshop browse HTML response.");

                RecordHttpBrowseSuccess();
                browseByQuery[term] = parsed;
                if (parsed.HydratedItems is null && parsed.Cards.Count > 0)
                {
                    int hydrateTake = Math.Min(parsed.Cards.Count, Math.Max(limit * 2, 15));
                    foreach (var card in parsed.Cards.Take(hydrateTake))
                        legacyHintsToHydrate.TryAdd(card.Id, card);
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
            catch (OperationCanceledException) when (failFastCts is { IsCancellationRequested: true })
            {
                // Aborted by circuit-breaker fail-fast after an earlier query failed
            }
            catch (WorkshopHttpRateLimitException ex)
            {
                Interlocked.Increment(ref failedCount);
                RecordHttpRateLimit(ex.RetryAfter);
                browseByQuery[term] = new([], 0, null, IsRecognizedSteamPage: false);
                Debug.WriteLine($"HTTP grouped search rate-limited for '{term}'");
                if (abortOnCircuitTrip && failFastCts is not null)
                {
                    try { failFastCts.Cancel(); }
                    catch (ObjectDisposedException) { }
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or WorkshopHttpParseException or OperationCanceledException or IOException)
            {
                Interlocked.Increment(ref failedCount);
                RecordHttpBrowseFailure(tripImmediately: abortOnCircuitTrip);
                browseByQuery[term] = new([], 0, null, IsRecognizedSteamPage: false);
                Debug.WriteLine($"HTTP grouped search failed for '{term}': {ex.GetType().Name}");
                if (abortOnCircuitTrip && IsHttpBrowseCircuitOpen && failFastCts is not null)
                {
                    try { failFastCts.Cancel(); }
                    catch (ObjectDisposedException) { }
                }
            }
            finally
            {
                HttpSearchGate.Release();
                int done = Interlocked.Increment(ref completedBrowse);
                progress?.Report(UiText.Format($"正在搜索 {done:N0} / {distinct.Length:N0}：{term}"));
            }
        }

        // Cold-start single-socket probe when native fallback is available:
        // avoids launching 8 parallel timeouts if steamcommunity.com is blocked/blackholed!
        int startIndex = 0;
        if (abortOnCircuitTrip && distinct.Length > 1 && !IsHttpBrowseVerifiedHealthy)
        {
            await FetchSingleBrowseAsync(distinct[0], cancellation, failFastCts: null).ConfigureAwait(false);
            if (IsHttpBrowseCircuitOpen)
                throw new HttpRequestException("Steam Workshop HTTP browse probe failed; tripping circuit breaker.");
            startIndex = 1;
        }

        // Wave 1: Concurrent browse HTML fetches (up to 8-way parallel!)
        if (startIndex < distinct.Length)
        {
            using var waveCts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            var remaining = startIndex == 0 ? distinct : distinct[startIndex..];
            try
            {
                await Parallel.ForEachAsync(remaining, new ParallelOptions
                {
                    MaxDegreeOfParallelism = HttpMaxSearchConcurrency,
                    CancellationToken = waveCts.Token
                }, async (term, ct) =>
                {
                    await FetchSingleBrowseAsync(term, ct, abortOnCircuitTrip ? waveCts : null).ConfigureAwait(false);
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested && abortOnCircuitTrip && IsHttpBrowseCircuitOpen)
            {
                throw new HttpRequestException("Steam Workshop HTTP browse circuit tripped mid-batch.");
            }
        }

        if (failedCount == distinct.Length || (abortOnCircuitTrip && IsHttpBrowseCircuitOpen && failedCount > 0))
            throw new HttpRequestException("HTTP Steam Workshop browse search failed.");

        // Wave 2: Legacy HTML only — ONE batched GetPublishedFileDetails/v1/ hydration (skipped when SSR hydrated!)
        var uniqueIds = legacyHintsToHydrate.Keys.ToArray();
        var hydratedById = new Dictionary<ulong, WorkshopRemoteItem>();
        if (uniqueIds.Length > 0)
        {
            var lookup = await QueryItemsByIdsHttpAsync(uniqueIds, expandCollections: false, progress: null, cancellation, legacyHintsToHydrate)
                .ConfigureAwait(false);
            foreach (var it in lookup.Items)
                hydratedById[it.Id] = it;
        }

        foreach (string term in distinct)
        {
            if (!browseByQuery.TryGetValue(term, out var parsed))
            {
                results[term] = [];
                continue;
            }
            if (parsed.HydratedItems is not null)
            {
                results[term] = FilterBrowseItems(parsed.HydratedItems, requiredTypeTag, ratingFilter, limit).ToArray();
                continue;
            }
            if (parsed.Cards.Count == 0)
            {
                results[term] = [];
                continue;
            }
            var list = new List<WorkshopRemoteItem>(Math.Min(limit, parsed.Cards.Count));
            foreach (var card in parsed.Cards)
            {
                if (!hydratedById.TryGetValue(card.Id, out var it)) continue;
                if (ratingFilter != WallpaperRatingFilter.All && !ratingFilter.Allows(it.Rating)) continue;
                if (!string.IsNullOrWhiteSpace(requiredTypeTag)
                    && !it.HasWorkshopTag(requiredTypeTag)
                    && !string.Equals(it.WallpaperType, requiredTypeTag.Trim(), StringComparison.OrdinalIgnoreCase))
                    continue;
                list.Add(it);
                if (list.Count >= limit) break;
            }
            results[term] = list.ToArray();
        }

        return results;
    }
}
