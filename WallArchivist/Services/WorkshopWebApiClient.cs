using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WallArchivist.Classification;

namespace WallArchivist.Services;

/// <summary>
/// Windows DPAPI local vault for an optional user-supplied Steam Web API key.
/// WallArchivist never bundles, hardcodes, or persists plaintext Steam Web API keys.
/// </summary>
internal static class WorkshopApiKeyVault
{
    public const string FileName = "workshop.webapi-key.dpapi";
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("WallArchivist.WorkshopWebApiKey.v1");

    public static string GetVaultPath(string profileDirectory) =>
        Path.Combine(profileDirectory, FileName);

    public static bool HasSavedApiKey(string profileDirectory) =>
        !string.IsNullOrWhiteSpace(profileDirectory) && File.Exists(GetVaultPath(profileDirectory));

    public static byte[] ProtectToBytes(string plainApiKey)
    {
        if (string.IsNullOrWhiteSpace(plainApiKey))
            throw new ArgumentException("API key cannot be empty.", nameof(plainApiKey));

        byte[] plainBytes = Encoding.UTF8.GetBytes(plainApiKey.Trim());
        try
        {
            return WindowsDpapi.ProtectCurrentUser(plainBytes, Entropy);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    public static string UnprotectFromBytes(byte[] encryptedBytes)
    {
        byte[] plainBytes = WindowsDpapi.UnprotectCurrentUser(encryptedBytes, Entropy);
        try
        {
            return Encoding.UTF8.GetString(plainBytes).Trim();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    public static void SaveApiKey(string profileDirectory, string plainApiKey)
    {
        if (string.IsNullOrWhiteSpace(profileDirectory))
            throw new ArgumentException("Profile directory cannot be empty.", nameof(profileDirectory));

        Directory.CreateDirectory(profileDirectory);
        string targetPath = GetVaultPath(profileDirectory);
        string tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        byte[] encrypted = ProtectToBytes(plainApiKey);
        try
        {
            File.WriteAllBytes(tempPath, encrypted);
            File.Move(tempPath, targetPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); }
                catch { /* best-effort temp cleanup */ }
            }
        }
    }

    public static string? LoadApiKey(string profileDirectory)
    {
        if (string.IsNullOrWhiteSpace(profileDirectory))
            return null;

        string targetPath = GetVaultPath(profileDirectory);
        if (!File.Exists(targetPath))
            return null;

        try
        {
            byte[] encrypted = File.ReadAllBytes(targetPath);
            if (encrypted.Length == 0) return null;
            string key = UnprotectFromBytes(encrypted);
            return key.Length > 0 ? key : null;
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static void ClearApiKey(string profileDirectory)
    {
        if (string.IsNullOrWhiteSpace(profileDirectory))
            return;

        string targetPath = GetVaultPath(profileDirectory);
        if (File.Exists(targetPath))
            File.Delete(targetPath);
    }
}

/// <summary>
/// Optional REST adapter for Steam's <c>IPublishedFileService/QueryFiles/v1/</c> using a
/// user-supplied personal API key (disabled by default; never hardcodes any key).
/// Supports <c>cursor="*" -&gt; next_cursor</c> deep pagination and strictly uses
/// <see cref="SteamWebApiQueryType"/> (NEVER native <see cref="SteamUgcQueryType"/>).
/// </summary>
internal static class WorkshopWebApiClient
{
    public const string QueryFilesEndpoint = "https://api.steampowered.com/IPublishedFileService/QueryFiles/v1/";
    public const uint MaxPageSize = 100u;

    // Steamworks REST EPublishedFileInfoMatchingFileType:
    // Items = 0, Collections = 1 (distinct from native EUGCMatchingUGCType::Collections = 3
    // AND distinct from EWorkshopFileType::Collection = 2!).
    internal const int WebApiMatchingFileTypeItems = 0;
    internal const int WebApiMatchingFileTypeCollections = 1;

    public static Uri BuildQueryFilesUri(
        WorkshopSearchQuery query,
        out SteamWebApiQueryType webApiQueryType,
        out uint effectivePageSize,
        out WorkshopDowngradeReason downgradeReasons,
        out string? downgradeNotice)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.ApiKeyOptions is not { IsEnabled: true } apiKeyOptions || string.IsNullOrWhiteSpace(apiKeyOptions.UserApiKey))
            throw new InvalidOperationException("User-supplied Steam Web API key is required when calling QueryFiles/v1/.");

        string searchText = WorkshopSsrParser.BuildCombinedSearchText(query.SearchText, query.ExcludedTerms);
        webApiQueryType = WorkshopQueryTypeMapper.ToWebApiQuery(
            query.Sort,
            searchText.Length > 0,
            query.TrendDays,
            out uint trendDays,
            out string? sortNotice);

        downgradeReasons = WorkshopDowngradeReason.None;
        var notes = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(sortNotice))
        {
            downgradeReasons |= WorkshopDowngradeReason.MostFavoritedUnavailable;
            notes.Add(sortNotice);
        }

        effectivePageSize = query.RequestedPageSize > 0
            ? Math.Clamp(query.RequestedPageSize, 1u, MaxPageSize)
            : WorkshopPagination.WebApiDefaultPageSize;

        string cursor = string.IsNullOrWhiteSpace(query.Cursor) ? "*" : query.Cursor.Trim();
        int matchingFileType = query.Mode == WorkshopBrowseMode.Collections
            ? WebApiMatchingFileTypeCollections
            : WebApiMatchingFileTypeItems;

        var sb = new StringBuilder(512);
        sb.Append(QueryFilesEndpoint)
          .Append("?key=").Append(Uri.EscapeDataString(apiKeyOptions.UserApiKey.Trim()))
          .Append("&appid=").Append(WorkshopSsrParser.AppId)
          .Append("&query_type=").Append((int)webApiQueryType)
          .Append("&filetype=").Append(matchingFileType)
          .Append("&numperpage=").Append(effectivePageSize)
          .Append("&cursor=").Append(cursor == "*" ? "*" : Uri.EscapeDataString(cursor))
          .Append("&return_vote_data=1&return_tags=1&return_metadata=1&match_all_tags=1")
          .Append("&return_short_description=").Append(query.IncludeLongDescription ? '0' : '1')
          .Append("&return_previews=").Append(query.IncludeAdditionalPreviews ? '1' : '0')
          .Append("&return_children=").Append(query.IncludeChildren || query.Mode == WorkshopBrowseMode.Collections ? '1' : '0');

        if (searchText.Length > 0)
            sb.Append("&search_text=").Append(Uri.EscapeDataString(searchText));

        if (webApiQueryType == SteamWebApiQueryType.RankedByTrend && trendDays > 0)
            sb.Append("&days=").Append(trendDays);

        var requiredTags = new List<string>();
        var seenReq = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddRequired(string? raw)
        {
            string tag = (raw ?? "").Trim();
            if (tag.Length > 0 && seenReq.Add(tag))
                requiredTags.Add(tag);
        }

        var types = query.WallpaperTypes.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (types.Length == 1)
            AddRequired(types[0]);
        else if (types.Length > 1)
        {
            downgradeReasons |= WorkshopDowngradeReason.TagGroupsOrUnsupported;
            notes.Add("Multiple wallpaper types are filtered client-side on QueryFiles/v1/.");
        }

        foreach (string req in query.RequiredTags)
            AddRequired(req);
        foreach (string cat in query.Categories)
            AddRequired(cat);

        if (query.Resolution is { IsEmpty: false } resFilter)
        {
            var resTags = resFilter.Tags.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (resTags.Length == 1)
                AddRequired(resTags[0]);
            else if (resTags.Length > 1)
            {
                downgradeReasons |= WorkshopDowngradeReason.TagGroupsOrUnsupported;
                notes.Add("Multiple resolution tags are filtered client-side on QueryFiles/v1/.");
            }
            else if (resFilter.IncludeDynamic && !resFilter.IncludeMultiMonitor && !resFilter.IncludePortrait)
            {
                AddRequired("Dynamic resolution");
            }
        }

        if (query.HasTagGroupFilters)
        {
            bool hasMulti = false;
            foreach (var group in query.RequiredTagGroups)
            {
                string[] normalized = group.GetNormalizedTags();
                if (normalized.Length == 1) AddRequired(normalized[0]);
                else if (normalized.Length > 1) hasMulti = true;
            }
            if (hasMulti)
            {
                downgradeReasons |= WorkshopDowngradeReason.TagGroupsOrUnsupported;
                notes.Add("OR tag groups are applied client-side on QueryFiles/v1/.");
            }
        }

        for (int i = 0; i < requiredTags.Count; i++)
            sb.Append("&requiredtags[").Append(i).Append("]=").Append(Uri.EscapeDataString(requiredTags[i]));

        var excludedTags = new List<string>();
        var seenEx = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddExcluded(string? raw)
        {
            string tag = (raw ?? "").Trim();
            if (tag.Length > 0 && seenEx.Add(tag))
                excludedTags.Add(tag);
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

        for (int i = 0; i < excludedTags.Count; i++)
            sb.Append("&excludedtags[").Append(i).Append("]=").Append(Uri.EscapeDataString(excludedTags[i]));

        if (query.HasDateFilters)
        {
            downgradeReasons |= WorkshopDowngradeReason.DateRangeUnsupported | WorkshopDowngradeReason.ClientSideDateFilter;
            notes.Add("Date range filter is applied client-side on QueryFiles/v1/.");
        }

        if (query.FileSize is { IsRestricted: true })
        {
            downgradeReasons |= WorkshopDowngradeReason.ClientSideFileSizeFilter;
            notes.Add("File-size filter is client-side only.");
        }

        downgradeNotice = notes.Count > 0 ? string.Join(" ", notes) : null;
        return new Uri(sb.ToString());
    }

    public static async Task<WorkshopBrowsePage> QueryFilesAsync(
        WorkshopSearchQuery query,
        Func<Uri, CancellationToken, Task<HttpResponseMessage>> sendAsync,
        CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(sendAsync);

        var uri = BuildQueryFilesUri(query, out _, out uint effectivePageSize, out var reasons, out string? notice);
        using var response = await sendAsync(uri, cancellation).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var retryAfter = WorkshopSsrParser.ParseRetryAfter(response);
            throw new WorkshopHttpRateLimitException(retryAfter);
        }

        if (!response.IsSuccessStatusCode)
        {
            // Never include the request URI (contains user's personal API key) in thrown exception messages.
            throw new HttpRequestException($"Steam Web API QueryFiles/v1 returned HTTP {(int)response.StatusCode}.", null, response.StatusCode);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
        return await ParseQueryFilesResponseAsync(
            stream,
            query,
            effectivePageSize,
            reasons,
            notice,
            cancellation).ConfigureAwait(false);
    }

    internal static async Task<WorkshopBrowsePage> ParseQueryFilesResponseAsync(
        Stream jsonStream,
        WorkshopSearchQuery query,
        uint effectivePageSize,
        WorkshopDowngradeReason downgradeReasons,
        string? downgradeNotice,
        CancellationToken cancellation)
    {
        using var doc = await JsonDocument.ParseAsync(jsonStream, cancellationToken: cancellation).ConfigureAwait(false);
        if (!doc.RootElement.TryGetProperty("response", out var respEl) || respEl.ValueKind != JsonValueKind.Object)
            throw new JsonException("Steam Web API QueryFiles/v1 response is missing 'response' object.");

        uint total = (uint)Math.Min(uint.MaxValue, WorkshopSsrParser.ReadJsonUInt64(respEl, "total"));
        string? rawNextCursor = WorkshopSsrParser.ReadJsonString(respEl, "next_cursor").Trim();
        string requestCursor = string.IsNullOrWhiteSpace(query.Cursor) ? "*" : query.Cursor.Trim();
        string? nextCursor = rawNextCursor.Length > 0
            && !string.Equals(rawNextCursor, requestCursor, StringComparison.Ordinal)
            ? rawNextCursor
            : null;

        bool allowCollections = query.Mode == WorkshopBrowseMode.Collections;
        var items = new List<WorkshopBrowseItem>();
        uint rawCount = 0;
        bool clientFiltered = false;

        var multiTypes = query.WallpaperTypes
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var multiResTags = query.Resolution is { Tags.Count: > 1 }
            ? query.Resolution.Tags.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
            : [];

        if (respEl.TryGetProperty("publishedfiledetails", out var detailsEl) && detailsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in detailsEl.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                int resultCode = WorkshopSsrParser.ReadJsonInt32(entry, "result");
                if (resultCode != 0 && resultCode != 1) continue;

                ulong id = WorkshopSsrParser.ReadJsonUInt64(entry, "publishedfileid");
                if (id == 0) continue;

                int fileType = WorkshopSsrParser.ReadJsonInt32(entry, "file_type");
                bool isCollection = fileType == WorkshopSsrParser.WorkshopFileTypeCollection;
                if (isCollection && !allowCollections) continue;

                uint consumerApp = (uint)WorkshopSsrParser.ReadJsonInt32(entry, "consumer_appid");
                if (consumerApp == 0) consumerApp = (uint)WorkshopSsrParser.ReadJsonInt32(entry, "consumer_app_id");
                if (consumerApp != 0 && consumerApp != WorkshopSsrParser.AppId) continue;
                if (consumerApp == 0) consumerApp = WorkshopSsrParser.AppId;

                string title = WorkshopSsrParser.ReadJsonString(entry, "title").Trim();
                string shortDesc = WorkshopSsrParser.ReadJsonString(entry, "short_description");
                string fullDesc = WorkshopSsrParser.ReadJsonString(entry, "file_description");
                if (string.IsNullOrWhiteSpace(fullDesc))
                    fullDesc = WorkshopSsrParser.ReadJsonString(entry, "description");
                string descRaw = !string.IsNullOrWhiteSpace(shortDesc) ? shortDesc : fullDesc;

                ulong owner = WorkshopSsrParser.ReadJsonUInt64(entry, "creator");
                uint created = (uint)WorkshopSsrParser.ReadJsonUInt64(entry, "time_created");
                uint updated = (uint)WorkshopSsrParser.ReadJsonUInt64(entry, "time_updated");
                long fileSize = WorkshopSsrParser.ReadJsonInt64(entry, "file_size");
                bool hasSubs = WorkshopSsrParser.TryReadJsonUInt64(entry, "subscriptions", out ulong subs);
                bool hasFavs = WorkshopSsrParser.TryReadJsonUInt64(entry, "favorited", out ulong favs);
                string previewUrl = WorkshopSsrParser.ReadJsonString(entry, "preview_url").Trim();

                uint votesUp = 0u, votesDown = 0u;
                float score = 0f;
                bool hasVotes = false;
                if (entry.TryGetProperty("vote_data", out var voteEl) && voteEl.ValueKind == JsonValueKind.Object)
                {
                    bool hasUp = WorkshopSsrParser.TryReadJsonUInt64(voteEl, "votes_up", out ulong rawUp);
                    bool hasDown = WorkshopSsrParser.TryReadJsonUInt64(voteEl, "votes_down", out ulong rawDown);
                    if (hasUp || hasDown)
                    {
                        votesUp = (uint)Math.Min(uint.MaxValue, rawUp);
                        votesDown = (uint)Math.Min(uint.MaxValue, rawDown);
                        hasVotes = true;
                    }
                    if (WorkshopSsrParser.TryReadJsonDouble(voteEl, "score", out double rawScore) && rawScore is >= 0.0 and <= 1.0)
                        score = (float)rawScore;
                }

                var tagList = new List<string>();
                if (entry.TryGetProperty("tags", out var tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var tObj in tagsEl.EnumerateArray())
                    {
                        string tg = WorkshopSsrParser.ReadJsonString(tObj, "tag").Trim();
                        if (tg.Length > 0) tagList.Add(tg);
                    }
                }
                string[] tags = tagList.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var rating = WallpaperContentRatings.FromTags(tags);
                var (wpType, res) = WorkshopSubscriptions.ExtractTypeAndResolution(tags);

                rawCount++;
                if (query.RatingFilter != WallpaperRatingFilter.All && !query.RatingFilter.Allows(rating))
                {
                    clientFiltered = true;
                    continue;
                }
                if (multiTypes.Length > 1 && !multiTypes.Any(t => string.Equals(t, wpType, StringComparison.OrdinalIgnoreCase) || tags.Contains(t, StringComparer.OrdinalIgnoreCase)))
                {
                    clientFiltered = true;
                    continue;
                }
                if (multiResTags.Length > 1 && !multiResTags.Any(t => tags.Contains(t, StringComparer.OrdinalIgnoreCase)))
                {
                    clientFiltered = true;
                    continue;
                }
                if (query.HasTagGroupFilters && !MatchesTagGroups(tags, query.RequiredTagGroups))
                {
                    clientFiltered = true;
                    continue;
                }
                if (query.CreatedRange is { IsRestricted: true } cr && !cr.Matches(created))
                {
                    clientFiltered = true;
                    continue;
                }
                if (query.UpdatedRange is { IsRestricted: true } ur && !ur.Matches(updated))
                {
                    clientFiltered = true;
                    continue;
                }
                if (query.FileSize is { IsRestricted: true } fs && !fs.Matches(fileSize))
                {
                    clientFiltered = true;
                    continue;
                }

                var previews = WorkshopSsrParser.ReadAdditionalPreviews(entry);
                var childIds = ReadChildIds(entry);
                string? creatorName = owner != 0 && SteamWorkshopCatalog.TryGetCachedAuthorName(owner, out var cached)
                    ? cached
                    : null;

                var remote = new WorkshopRemoteItem(
                    Id: id,
                    Title: string.IsNullOrWhiteSpace(title) ? id.ToString(CultureInfo.InvariantCulture) : title,
                    CleanDescription: WorkshopSubscriptions.CleanWorkshopDescription(descRaw),
                    OwnerSteamId: owner,
                    CreatedUnix: created,
                    UpdatedUnix: updated,
                    FileSizeBytes: Math.Max(0L, fileSize),
                    VotesUp: votesUp,
                    VotesDown: votesDown,
                    Score: score,
                    Subscriptions: subs,
                    Favorites: favs,
                    Tags: tags,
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
                    HasVoteCounts = hasVotes
                };

                items.Add(WorkshopBrowseItem.FromRemoteItem(
                    remote,
                    creatorNameOverride: creatorName,
                    additionalPreviews: previews.Length > 0 ? previews : null,
                    longDescription: query.IncludeLongDescription && !string.IsNullOrWhiteSpace(fullDesc) ? fullDesc : null,
                    childIds: childIds.Length > 0 ? childIds : null,
                    isCollection: isCollection,
                    numChildren: childIds.Length > 0 ? (uint)childIds.Length : null));
            }
        }

        // Only expose next_cursor when page had items and API returned a distinct cursor.
        if (rawCount == 0)
            nextCursor = null;
        if (total == 0 && items.Count > 0)
            total = (uint)items.Count;

        return new WorkshopBrowsePage(
            Items: items,
            TotalMatching: total,
            Page: query.NormalizedPage,
            PageSize: effectivePageSize,
            NextCursor: nextCursor,
            BackendSource: WorkshopSearchBackend.UserWebApi,
            DowngradeNotice: downgradeNotice,
            DowngradeReasons: downgradeReasons,
            IsClientFiltered: clientFiltered,
            UnfilteredPageItemCount: rawCount);
    }

    private static ulong[] ReadChildIds(JsonElement entry)
    {
        if (!entry.TryGetProperty("children", out var childrenEl) || childrenEl.ValueKind != JsonValueKind.Array)
            return [];

        var ids = new List<ulong>();
        foreach (var child in childrenEl.EnumerateArray())
        {
            ulong cid = child.ValueKind == JsonValueKind.Object
                ? WorkshopSsrParser.ReadJsonUInt64(child, "publishedfileid")
                : (child.ValueKind == JsonValueKind.Number && child.TryGetUInt64(out ulong nv) ? nv : 0UL);
            if (cid != 0) ids.Add(cid);
            if (ids.Count >= 500) break;
        }
        return ids.Distinct().ToArray();
    }

    private static bool MatchesTagGroups(string[] itemTags, IReadOnlyList<WorkshopTagGroup> groups)
    {
        foreach (var group in groups)
        {
            string[] anyOf = group.GetNormalizedTags();
            if (anyOf.Length == 0) continue;
            if (!anyOf.Any(t => itemTags.Contains(t, StringComparer.OrdinalIgnoreCase)))
                return false;
        }
        return true;
    }
}
