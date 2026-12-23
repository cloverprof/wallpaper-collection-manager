using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using WallArchivist.Classification;

namespace WallArchivist.Services;

/// <summary>
/// Raised when Steam returns HTTP 429 Too Many Requests so callers can honor <c>Retry-After</c>
/// backoff instead of retrying blindly.
/// </summary>
internal sealed class WorkshopHttpRateLimitException : HttpRequestException
{
    public WorkshopHttpRateLimitException(TimeSpan retryAfter, string? message = null)
        : base(message ?? $"Steam Workshop rate-limited (HTTP 429); backing off for {(int)Math.Ceiling(retryAfter.TotalSeconds)}s.",
            null, HttpStatusCode.TooManyRequests)
    {
        RetryAfter = retryAfter;
    }

    public TimeSpan RetryAfter { get; }
}

/// <summary>
/// Raised when Steam or an intermediary proxy returns an anti-bot / CAPTCHA challenge page.
/// WallArchivist never attempts to bypass challenges; callers trip the circuit and fall back to
/// native <c>ISteamUGC</c> or surface a browser-open action.
/// </summary>
internal sealed class WorkshopHttpChallengeException : HttpRequestException
{
    public WorkshopHttpChallengeException(string? message = null)
        : base(message ?? "Steam Workshop returned an anti-bot or CAPTCHA challenge page; tripping circuit breaker.")
    {
    }
}

/// <summary>
/// URL builder, Valve React SSR + legacy DOM parser, challenge detector, <c>Retry-After</c>
/// parser, and <c>mostfavorited</c> downgrade evaluator for Wallpaper Engine Workshop HTTP discovery.
/// </summary>
internal static class WorkshopSsrParser
{
    public const uint AppId = 431960u;
    public const int WorkshopFileTypeCollection = 2;
    public static readonly TimeSpan DefaultRateLimitBackoff = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan MaxRateLimitBackoff = TimeSpan.FromSeconds(300);

    private static readonly Regex BrowsePublishedIdRegex = new(
        @"data-publishedfileid\s*=\s*""(\d{6,15})""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BrowseTitleRegex = new(
        @"class=""workshopItemTitle[^""]*""[^>]*>([^<]+)<",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BrowseAuthorLinkRegex = new(
        @"class=""workshopItemAuthorName[^""]*""[\s\S]{0,400}?<a[^>]*>([^<]+)<",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BrowseAuthorPlainRegex = new(
        @"class=""workshopItemAuthorName[^""]*""[^>]*>\s*(?:by\s+)?([^<]+)<",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BrowseStarRatingRegex = new(
        @"fileRating""[^>]*src=""[^""]*/([1-5])-star\.png""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BrowsePreviewImageRegex = new(
        @"class=""workshopItemPreviewImage[^""]*""[^>]*src=""([^""]+)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BrowseTotalEntriesRegex = new(
        @"(?:of\s+([\d,]+)\s+entries|共\s*([\d,]+)\s*项)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] ChallengeIndicators =
    [
        "cf-browser-verification",
        "cf_chl_opt",
        "challenges.cloudflare.com",
        "attention required! | cloudflare",
        "just a moment...",
        "verify you are human",
        "g-recaptcha",
        "h-captcha",
        "hcaptcha.com/1/api.js",
        "recaptcha/api.js",
        "id=\"captcha\"",
        "class=\"captcha_text\"",
        "id=\"captcha_entry\"",
        "steam-captcha",
        "security check required"
    ];

    /// <summary>
    /// Parses an HTTP <c>Retry-After</c> header (delta-seconds or HTTP-date), falling back to
    /// <paramref name="defaultDelay"/> when absent or invalid and clamping to [1s, 300s].
    /// </summary>
    public static TimeSpan ParseRetryAfter(HttpResponseMessage response, TimeSpan? defaultDelay = null, DateTimeOffset? utcNow = null)
    {
        TimeSpan fallback = defaultDelay ?? DefaultRateLimitBackoff;
        var header = response.Headers.RetryAfter;
        if (header is null)
            return ClampBackoff(fallback);

        if (header.Delta is { } delta && delta > TimeSpan.Zero)
            return ClampBackoff(delta);

        if (header.Date is { } date)
        {
            TimeSpan remaining = date - (utcNow ?? DateTimeOffset.UtcNow);
            if (remaining > TimeSpan.Zero)
                return ClampBackoff(remaining);
        }

        if (response.Headers.TryGetValues("Retry-After", out var rawValues))
        {
            string? raw = rawValues.FirstOrDefault()?.Trim();
            if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int seconds) && seconds > 0)
                return ClampBackoff(TimeSpan.FromSeconds(seconds));
        }

        return ClampBackoff(fallback);
    }

    private static TimeSpan ClampBackoff(TimeSpan value)
    {
        if (value < TimeSpan.FromSeconds(1)) return TimeSpan.FromSeconds(1);
        if (value > MaxRateLimitBackoff) return MaxRateLimitBackoff;
        return value;
    }

    /// <summary>
    /// Detects anti-bot/CAPTCHA/proxy-block challenge shells (without ever attempting to solve or
    /// bypass them).
    /// </summary>
    public static bool IsChallengeHtml(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return false;

        foreach (string indicator in ChallengeIndicators)
        {
            if (html.Contains(indicator, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        // Plain proxy "Access Denied" / 403 block HTML with no Steam markup.
        if (html.Contains("<title>Access Denied</title>", StringComparison.OrdinalIgnoreCase)
            && !html.Contains("workshop", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    public static string BuildBrowseUrl(
        string searchText,
        WorkshopSearchSort sort,
        string? requiredTypeTag,
        WallpaperRatingFilter ratingFilter,
        uint page)
    {
        var query = new WorkshopSearchQuery
        {
            SearchText = searchText ?? "",
            Sort = WorkshopQueryTypeMapper.FromLegacySort(sort),
            WallpaperTypes = string.IsNullOrWhiteSpace(requiredTypeTag) ? [] : [requiredTypeTag.Trim()],
            RatingFilter = ratingFilter,
            Page = Math.Max(1u, page),
            Mode = WorkshopBrowseMode.Items
        };
        return BuildBrowseUrl(query, out _, out _);
    }

    public static string BuildBrowseUrl(
        WorkshopSearchQuery query,
        out WorkshopDowngradeReason downgradeReasons,
        out string? downgradeNotice)
    {
        ArgumentNullException.ThrowIfNull(query);
        downgradeReasons = WorkshopDowngradeReason.None;
        var notes = new List<string>(3);

        string searchText = BuildCombinedSearchText(query.SearchText, query.ExcludedTerms);
        string sortParam = WorkshopQueryTypeMapper.ToBrowseSortParam(
            query.Sort,
            searchText.Length > 0,
            query.TrendDays,
            out uint trendDays);

        if (query.TrendDays > 0 && trendDays == 0)
            trendDays = query.TrendDays;

        uint safePage = query.NormalizedPage;
        var sb = new StringBuilder(320);

        if (query.Mode == WorkshopBrowseMode.AuthorPublished && query.AuthorSteamId != 0)
        {
            sb.Append("https://steamcommunity.com/profiles/")
              .Append(query.AuthorSteamId.ToString(CultureInfo.InvariantCulture))
              .Append("/myworkshopfiles/?appid=").Append(AppId)
              .Append("&browsefilter=myfiles")
              .Append("&browsesort=").Append(sortParam)
              .Append("&actualsort=").Append(sortParam)
              .Append("&p=").Append(safePage)
              .Append("&numperpage=").Append(WorkshopPagination.HttpSsrPageSize);
        }
        else
        {
            string section = query.Mode == WorkshopBrowseMode.Collections ? "collections" : "readytouseitems";
            sb.Append("https://steamcommunity.com/workshop/browse/?appid=").Append(AppId)
              .Append("&browsesort=").Append(sortParam)
              .Append("&section=").Append(section)
              .Append("&actualsort=").Append(sortParam)
              .Append("&p=").Append(safePage)
              .Append("&numperpage=").Append(WorkshopPagination.HttpSsrPageSize);
        }

        if (searchText.Length > 0)
            sb.Append("&searchtext=").Append(Uri.EscapeDataString(searchText));

        if (trendDays > 0)
            sb.Append("&days=").Append(trendDays.ToString(CultureInfo.InvariantCulture));

        var requiredTags = new List<string>();
        var seenReq = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddRequired(string? raw)
        {
            string tag = (raw ?? "").Trim();
            if (tag.Length > 0 && seenReq.Add(tag))
                requiredTags.Add(tag);
        }

        // Single type / resolution can be sent as requiredtags[]; multi-select represents OR which SSR cannot express.
        var types = query.WallpaperTypes.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (types.Length == 1)
        {
            AddRequired(types[0]);
        }
        else if (types.Length > 1)
        {
            downgradeReasons |= WorkshopDowngradeReason.TagGroupsOrUnsupported;
            notes.Add("Multiple wallpaper types are filtered client-side on HTTP SSR (OR groups unsupported).");
        }

        foreach (string tag in query.RequiredTags)
            AddRequired(tag);
        foreach (string category in query.Categories)
            AddRequired(category);

        if (query.Resolution is { IsEmpty: false } resFilter)
        {
            var resTags = resFilter.Tags.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (resTags.Length == 1)
            {
                AddRequired(resTags[0]);
            }
            else if (resTags.Length > 1)
            {
                downgradeReasons |= WorkshopDowngradeReason.TagGroupsOrUnsupported;
                notes.Add("Multiple resolution tags are filtered client-side on HTTP SSR (OR groups unsupported).");
            }
            else if (resFilter.IncludeDynamic && !resFilter.IncludeMultiMonitor && !resFilter.IncludePortrait)
            {
                AddRequired("Dynamic resolution");
            }
        }

        if (query.HasTagGroupFilters)
        {
            // Single-item groups are safe AND requirements; multi-item OR groups must stay client-side on SSR.
            bool hasMultiOr = false;
            foreach (var group in query.RequiredTagGroups)
            {
                var normalized = group.GetNormalizedTags();
                if (normalized.Length == 1)
                    AddRequired(normalized[0]);
                else if (normalized.Length > 1)
                    hasMultiOr = true;
            }
            if (hasMultiOr)
            {
                downgradeReasons |= WorkshopDowngradeReason.TagGroupsOrUnsupported;
                notes.Add("OR tag groups are applied client-side on HTTP SSR.");
            }
        }

        foreach (string req in requiredTags)
            sb.Append("&requiredtags[]=").Append(Uri.EscapeDataString(req));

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

        foreach (string ex in excludedTags)
            sb.Append("&excludedtags[]=").Append(Uri.EscapeDataString(ex));

        if (query.HasDateFilters)
        {
            downgradeReasons |= WorkshopDowngradeReason.DateRangeUnsupported | WorkshopDowngradeReason.ClientSideDateFilter;
            notes.Add("Date range filter is applied client-side on HTTP SSR (use native Steam UGC for server-side date ranges).");
        }

        if (query.FileSize is { IsRestricted: true })
        {
            downgradeReasons |= WorkshopDowngradeReason.ClientSideFileSizeFilter;
            notes.Add("File-size filter is client-side only.");
        }

        downgradeNotice = notes.Count > 0 ? string.Join(" ", notes) : null;
        return sb.ToString();
    }

    internal static string BuildCombinedSearchText(string? baseText, IReadOnlyList<string>? excludedTerms)
    {
        string trimmed = (baseText ?? "").Trim();
        if (excludedTerms is null || excludedTerms.Count == 0)
            return trimmed;

        var sb = new StringBuilder(trimmed);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in excludedTerms)
        {
            string term = (raw ?? "").Trim().TrimStart('-').Trim();
            if (term.Length == 0 || !seen.Add(term)) continue;
            string token = term.Contains(' ') ? $"-\"{term}\"" : $"-{term}";
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(token);
        }
        return sb.ToString();
    }

    internal static WorkshopSubscriptions.BrowsePageParseResult ParseBrowseHtml(string? html, bool allowCollections = false)
    {
        if (string.IsNullOrWhiteSpace(html))
            return new([], 0, null, IsRecognizedSteamPage: false);

        // Path 1: Modern Valve React SSR payload (<script type="application/json" id="valve-ssr-data">...)
        if (TryParseValveSsrBrowseHtml(html, allowCollections, out var ssrResult))
            return ssrResult;

        // Path 2: Legacy Steam Workshop browse / myworkshopfiles HTML
        uint totalMatching = 0;
        var totalMatch = BrowseTotalEntriesRegex.Match(html);
        if (totalMatch.Success)
        {
            string digits = (totalMatch.Groups[1].Success ? totalMatch.Groups[1].Value : totalMatch.Groups[2].Value)
                .Replace(",", "", StringComparison.Ordinal);
            uint.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out totalMatching);
        }

        var cards = new List<WorkshopSubscriptions.BrowseCardHint>();
        var seen = new HashSet<ulong>();

        const string marker = "class=\"workshopItem\"";
        int searchFrom = 0;
        while (searchFrom < html.Length)
        {
            int start = html.IndexOf(marker, searchFrom, StringComparison.OrdinalIgnoreCase);
            if (start < 0) break;
            int next = html.IndexOf(marker, start + marker.Length, StringComparison.OrdinalIgnoreCase);
            int end = next > start ? Math.Min(next, start + 4096) : Math.Min(html.Length, start + 4096);
            string block = html[start..end];
            searchFrom = next > start ? next : html.Length;

            var idMatch = BrowsePublishedIdRegex.Match(block);
            if (!idMatch.Success || !ulong.TryParse(idMatch.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) || id == 0)
                continue;
            if (!seen.Add(id)) continue;

            string? title = null;
            var titleMatch = BrowseTitleRegex.Match(block);
            if (titleMatch.Success)
                title = WebUtility.HtmlDecode(titleMatch.Groups[1].Value).Trim();

            string? creator = null;
            var authorMatch = BrowseAuthorLinkRegex.Match(block);
            if (!authorMatch.Success)
                authorMatch = BrowseAuthorPlainRegex.Match(block);
            if (authorMatch.Success)
                creator = WebUtility.HtmlDecode(authorMatch.Groups[1].Value).Trim();

            double? starRating = null;
            var starMatch = BrowseStarRatingRegex.Match(block);
            if (starMatch.Success && double.TryParse(starMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out double stars))
                starRating = Math.Clamp(stars, 1.0, 5.0);

            string? preview = null;
            var prevMatch = BrowsePreviewImageRegex.Match(block);
            if (prevMatch.Success)
                preview = WebUtility.HtmlDecode(prevMatch.Groups[1].Value).Trim();

            cards.Add(new WorkshopSubscriptions.BrowseCardHint(id, title, creator, starRating, preview));
        }

        if (cards.Count == 0)
        {
            foreach (Match m in BrowsePublishedIdRegex.Matches(html))
            {
                if (ulong.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id)
                    && id > 0 && seen.Add(id))
                {
                    cards.Add(new WorkshopSubscriptions.BrowseCardHint(id, null, null, null, null));
                    if (cards.Count >= (int)WorkshopPagination.HttpSsrPageSize) break;
                }
            }
        }

        if (totalMatching == 0 && cards.Count > 0)
            totalMatching = (uint)cards.Count;

        bool recognizedLegacy = cards.Count > 0
            || totalMatch.Success
            || html.Contains("workshopBrowsePagingInfo", StringComparison.OrdinalIgnoreCase)
            || html.Contains("workshop_browse_empty", StringComparison.OrdinalIgnoreCase)
            || html.Contains("No items matching your search criteria", StringComparison.OrdinalIgnoreCase)
            || html.Contains("没有找到符合您搜索条件的物品", StringComparison.Ordinal)
            || html.Contains("This user has not uploaded any files", StringComparison.OrdinalIgnoreCase);

        bool isChallenge = !recognizedLegacy && IsChallengeHtml(html);

        return new(
            cards,
            totalMatching,
            HydratedItems: null,
            IsRecognizedSteamPage: recognizedLegacy,
            IsChallengePage: isChallenge);
    }

    private static bool TryParseValveSsrBrowseHtml(
        string html,
        bool allowCollections,
        out WorkshopSubscriptions.BrowsePageParseResult result)
    {
        result = default!;
        string? ssrJson = ExtractValveSsrJsonBlock(html);
        if (string.IsNullOrEmpty(ssrJson))
            return false;

        try
        {
            using var outerDoc = JsonDocument.Parse(ssrJson);
            if (!outerDoc.RootElement.TryGetProperty("renderContext", out var renderCtx)
                || renderCtx.ValueKind != JsonValueKind.Object
                || !renderCtx.TryGetProperty("queryData", out var queryDataEl))
            {
                return false;
            }

            JsonDocument? innerDoc = null;
            try
            {
                JsonElement queryDataRoot;
                if (queryDataEl.ValueKind == JsonValueKind.String)
                {
                    string? rawQueryData = queryDataEl.GetString();
                    if (string.IsNullOrWhiteSpace(rawQueryData)) return false;
                    innerDoc = JsonDocument.Parse(rawQueryData);
                    queryDataRoot = innerDoc.RootElement;
                }
                else if (queryDataEl.ValueKind == JsonValueKind.Object)
                {
                    queryDataRoot = queryDataEl;
                }
                else
                {
                    return false;
                }

                if (!queryDataRoot.TryGetProperty("queries", out var queriesEl)
                    || queriesEl.ValueKind != JsonValueKind.Array)
                {
                    return false;
                }

                JsonElement? browseData = null;
                string? echoedSort = null;
                var creatorNames = new Dictionary<ulong, string>();

                foreach (var qObj in queriesEl.EnumerateArray())
                {
                    if (qObj.ValueKind != JsonValueKind.Object
                        || !qObj.TryGetProperty("queryKey", out var qKey)
                        || qKey.ValueKind != JsonValueKind.Array
                        || qKey.GetArrayLength() == 0)
                    {
                        continue;
                    }

                    string firstKey = qKey[0].ValueKind == JsonValueKind.String ? (qKey[0].GetString() ?? "") : "";
                    if (firstKey is "workshop_browse" or "myworkshopfiles" or "user_published_files")
                    {
                        if (qKey.GetArrayLength() > 1 && qKey[1].ValueKind == JsonValueKind.Object)
                        {
                            echoedSort = ReadFirstNonEmpty(qKey[1], "actualsort", "browse_sort", "browsesort");
                        }

                        if (qObj.TryGetProperty("state", out var stateEl)
                            && stateEl.ValueKind == JsonValueKind.Object
                            && stateEl.TryGetProperty("data", out var dataEl)
                            && dataEl.ValueKind == JsonValueKind.Object)
                        {
                            browseData = dataEl;
                        }
                    }
                    else if (string.Equals(firstKey, "PlayerLinkDetails", StringComparison.Ordinal))
                    {
                        if (qObj.TryGetProperty("state", out var stateEl)
                            && stateEl.ValueKind == JsonValueKind.Object
                            && stateEl.TryGetProperty("data", out var playerData)
                            && playerData.ValueKind == JsonValueKind.Object)
                        {
                            TryCollectPlayerLinkCreator(playerData, creatorNames);
                        }
                    }
                }

                if (browseData is not { } data)
                    return false;

                echoedSort ??= ReadFirstNonEmpty(data, "actualsort", "browse_sort", "browsesort");

                int eresult = ReadJsonInt32(data, "eresult");
                bool hasResultsArray = data.TryGetProperty("results", out var resultsEl) && resultsEl.ValueKind == JsonValueKind.Array;
                if (eresult != 1 && !hasResultsArray)
                    return false;

                if (data.TryGetProperty("creator_player_link_details", out var creatorsEl)
                    && creatorsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var entry in creatorsEl.EnumerateArray())
                        TryCollectPlayerLinkCreator(entry, creatorNames);
                }

                foreach (var (steamId, persona) in creatorNames)
                    SteamWorkshopCatalog.RememberAuthorName(steamId, persona);

                uint totalCount = (uint)Math.Min(uint.MaxValue, ReadJsonUInt64(data, "total_count"));
                var cards = new List<WorkshopSubscriptions.BrowseCardHint>();
                var hydrated = new List<WorkshopRemoteItem>();
                var hydratedBrowse = new List<WorkshopBrowseItem>();
                var seen = new HashSet<ulong>();

                if (hasResultsArray)
                {
                    foreach (var entry in resultsEl.EnumerateArray())
                    {
                        if (entry.ValueKind != JsonValueKind.Object) continue;
                        if (entry.TryGetProperty("banned", out var bannedEl) && bannedEl.ValueKind == JsonValueKind.True)
                            continue;

                        ulong id = ReadJsonUInt64(entry, "publishedfileid");
                        if (id == 0 || !seen.Add(id)) continue;

                        int fileType = ReadJsonInt32(entry, "file_type");
                        bool isCollection = fileType == WorkshopFileTypeCollection;
                        if (isCollection && !allowCollections)
                            continue;

                        uint consumerApp = (uint)ReadJsonInt32(entry, "consumer_appid");
                        if (consumerApp == 0)
                            consumerApp = (uint)ReadJsonInt32(entry, "consumer_app_id");
                        if (consumerApp != 0 && consumerApp != AppId)
                            continue;
                        if (consumerApp == 0)
                            consumerApp = AppId;

                        string title = ReadJsonString(entry, "title").Trim();
                        string descRaw = ReadJsonString(entry, "short_description");
                        if (string.IsNullOrWhiteSpace(descRaw))
                            descRaw = ReadJsonString(entry, "description");
                        ulong owner = ReadJsonUInt64(entry, "creator");
                        uint created = (uint)ReadJsonUInt64(entry, "time_created");
                        uint updated = (uint)ReadJsonUInt64(entry, "time_updated");
                        long fileSize = ReadJsonInt64(entry, "file_size");
                        bool hasSubs = TryReadJsonUInt64(entry, "subscriptions", out ulong subs);
                        bool hasFavs = TryReadJsonUInt64(entry, "favorited", out ulong favs);
                        string previewUrl = ReadJsonString(entry, "preview_url").Trim();

                        double? starRating = null;
                        if (TryReadJsonDouble(entry, "star_rating", out double rawStar) && rawStar is >= 1.0 and <= 5.0)
                            starRating = rawStar;

                        uint votesUp = 0u;
                        uint votesDown = 0u;
                        float voteScore = 0f;
                        bool hasVoteCounts = false;
                        if (entry.TryGetProperty("vote_data", out var voteEl) && voteEl.ValueKind == JsonValueKind.Object)
                        {
                            bool hasUp = TryReadJsonUInt64(voteEl, "votes_up", out ulong rawUp);
                            bool hasDown = TryReadJsonUInt64(voteEl, "votes_down", out ulong rawDown);
                            if (hasUp || hasDown)
                            {
                                votesUp = (uint)Math.Min(uint.MaxValue, rawUp);
                                votesDown = (uint)Math.Min(uint.MaxValue, rawDown);
                                hasVoteCounts = true;
                            }
                            if (TryReadJsonDouble(voteEl, "score", out double rawScore) && rawScore is >= 0.0 and <= 1.0)
                                voteScore = (float)rawScore;
                        }
                        else
                        {
                            bool hasUp = TryReadJsonUInt64(entry, "votes_up", out ulong rawUp);
                            bool hasDown = TryReadJsonUInt64(entry, "votes_down", out ulong rawDown);
                            if (hasUp || hasDown)
                            {
                                votesUp = (uint)Math.Min(uint.MaxValue, rawUp);
                                votesDown = (uint)Math.Min(uint.MaxValue, rawDown);
                                hasVoteCounts = true;
                            }
                            if (TryReadJsonDouble(entry, "score", out double rawScore) && rawScore is >= 0.0 and <= 1.0)
                                voteScore = (float)rawScore;
                        }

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
                        var (wpType, res) = WorkshopSubscriptions.ExtractTypeAndResolution(tagsArray);

                        string entryCreatorName = ReadFirstNonEmpty(entry, "creator_name", "persona_name") ?? "";
                        string? creatorName = !string.IsNullOrWhiteSpace(entryCreatorName)
                            ? entryCreatorName.Trim()
                            : (owner != 0 && creatorNames.TryGetValue(owner, out var mappedName))
                                ? mappedName
                                : (owner != 0 && SteamWorkshopCatalog.TryGetCachedAuthorName(owner, out var cachedName) ? cachedName : null);
                        if (owner != 0 && !string.IsNullOrWhiteSpace(creatorName))
                            SteamWorkshopCatalog.RememberAuthorName(owner, creatorName);

                        ulong[] childIds = ReadChildIds(entry);
                        uint? numChildren = null;
                        if (TryReadJsonUInt64(entry, "num_children", out ulong rawNumChildren) && rawNumChildren > 0)
                            numChildren = (uint)Math.Min(uint.MaxValue, rawNumChildren);
                        else if (childIds.Length > 0)
                            numChildren = (uint)childIds.Length;
                        if (!isCollection && fileType == WorkshopFileTypeCollection)
                            isCollection = true;

                        var additionalPreviews = ReadAdditionalPreviews(entry);

                        string resolvedTitle = string.IsNullOrWhiteSpace(title)
                            ? id.ToString(CultureInfo.InvariantCulture)
                            : title;

                        var remote = new WorkshopRemoteItem(
                            Id: id,
                            Title: resolvedTitle,
                            CleanDescription: WorkshopSubscriptions.CleanWorkshopDescription(descRaw),
                            OwnerSteamId: owner,
                            CreatedUnix: created,
                            UpdatedUnix: updated,
                            FileSizeBytes: Math.Max(0L, fileSize),
                            VotesUp: votesUp,
                            VotesDown: votesDown,
                            Score: voteScore,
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
                            HasVoteCounts = hasVoteCounts,
                            StarRating = starRating
                        };

                        cards.Add(new WorkshopSubscriptions.BrowseCardHint(id, resolvedTitle, creatorName, starRating, previewUrl));
                        hydrated.Add(remote);
                        hydratedBrowse.Add(WorkshopBrowseItem.FromRemoteItem(
                            remote,
                            creatorNameOverride: creatorName,
                            additionalPreviews: additionalPreviews.Length > 0 ? additionalPreviews : null,
                            childIds: childIds.Length > 0 ? childIds : null,
                            isCollection: isCollection,
                            numChildren: numChildren));
                    }
                }

                if (totalCount == 0 && hydrated.Count > 0)
                    totalCount = (uint)hydrated.Count;

                result = new WorkshopSubscriptions.BrowsePageParseResult(
                    cards,
                    totalCount,
                    hydrated,
                    IsRecognizedSteamPage: true,
                    IsChallengePage: false,
                    EchoedBrowseSort: echoedSort,
                    HydratedBrowseItems: hydratedBrowse);
                return true;
            }
            finally
            {
                innerDoc?.Dispose();
            }
        }
        catch (JsonException ex)
        {
            Debug.WriteLine($"Steam SSR browse JSON parse failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Verifies whether Steam SSR honored <see cref="WorkshopBrowseSort.MostFavorited"/>.
    /// If not confirmed, sorts the returned page descending by Favorites and emits an honest
    /// downgrade flag and message.
    /// </summary>
    public static IReadOnlyList<WorkshopBrowseItem> ApplyMostFavoritedVerification(
        WorkshopBrowseSort requestedSort,
        string? echoedBrowseSort,
        IReadOnlyList<WorkshopBrowseItem> items,
        ref WorkshopDowngradeReason reasons,
        ref string? notice)
    {
        if (requestedSort != WorkshopBrowseSort.MostFavorited)
            return items;

        if (string.Equals(echoedBrowseSort?.Trim(), "mostfavorited", StringComparison.OrdinalIgnoreCase))
            return items;

        reasons |= WorkshopDowngradeReason.MostFavoritedUnavailable;
        const string msg = "Steam Workshop SSR did not confirm MostFavorited sort; sorted current page by Favorites descending.";
        notice = string.IsNullOrWhiteSpace(notice) ? msg : $"{notice} {msg}";

        if (items.Count <= 1)
            return items;

        return items
            .OrderByDescending(static i => i.Item.HasFavoriteCount == true)
            .ThenByDescending(static i => i.Item.Favorites)
            .ThenByDescending(static i => i.Item.Subscriptions)
            .ToArray();
    }

    private static string? ExtractValveSsrJsonBlock(string html)
    {
        int markerIdx = html.IndexOf("id=\"valve-ssr-data\"", StringComparison.OrdinalIgnoreCase);
        if (markerIdx < 0)
            markerIdx = html.IndexOf("id='valve-ssr-data'", StringComparison.OrdinalIgnoreCase);

        if (markerIdx >= 0)
        {
            int contentStart = html.IndexOf('>', markerIdx);
            if (contentStart > markerIdx)
            {
                int contentEnd = html.IndexOf("</script>", contentStart + 1, StringComparison.OrdinalIgnoreCase);
                if (contentEnd > contentStart + 1)
                    return html[(contentStart + 1)..contentEnd].Trim();
            }
        }

        int searchFrom = 0;
        while (searchFrom < html.Length)
        {
            int scriptStart = html.IndexOf("<script", searchFrom, StringComparison.OrdinalIgnoreCase);
            if (scriptStart < 0) break;
            int tagEnd = html.IndexOf('>', scriptStart);
            if (tagEnd < 0) break;
            int scriptEnd = html.IndexOf("</script>", tagEnd + 1, StringComparison.OrdinalIgnoreCase);
            if (scriptEnd < 0) break;
            searchFrom = scriptEnd + 9;

            string openTag = html[scriptStart..tagEnd];
            if (!openTag.Contains("application/json", StringComparison.OrdinalIgnoreCase))
                continue;
            int contentLen = scriptEnd - (tagEnd + 1);
            if (contentLen < 64) continue;

            string body = html[(tagEnd + 1)..scriptEnd];
            if (body.Contains("renderContext", StringComparison.Ordinal)
                && (body.Contains("workshop_browse", StringComparison.Ordinal)
                    || body.Contains("myworkshopfiles", StringComparison.Ordinal)
                    || body.Contains("user_published_files", StringComparison.Ordinal)))
            {
                return body.Trim();
            }
        }

        return null;
    }

    private static void TryCollectPlayerLinkCreator(JsonElement playerObj, Dictionary<ulong, string> target)
    {
        if (playerObj.ValueKind != JsonValueKind.Object) return;
        if (!playerObj.TryGetProperty("public_data", out var pub) || pub.ValueKind != JsonValueKind.Object)
            return;
        ulong steamId = ReadJsonUInt64(pub, "steamid");
        string persona = ReadJsonString(pub, "persona_name").Trim();
        if (steamId != 0 && persona.Length > 0)
            target[steamId] = persona;
    }

    private static ulong[] ReadChildIds(JsonElement entry)
    {
        if (!entry.TryGetProperty("children", out var childrenEl) || childrenEl.ValueKind != JsonValueKind.Array)
            return [];

        var list = new List<ulong>();
        foreach (var child in childrenEl.EnumerateArray())
        {
            ulong cid = child.ValueKind == JsonValueKind.Object
                ? ReadJsonUInt64(child, "publishedfileid")
                : (child.ValueKind == JsonValueKind.Number && child.TryGetUInt64(out ulong nv) ? nv : 0UL);
            if (cid != 0) list.Add(cid);
            if (list.Count >= 500) break;
        }
        return list.Distinct().ToArray();
    }

    internal static WorkshopAdditionalPreview[] ReadAdditionalPreviews(JsonElement entry)
    {
        if (!entry.TryGetProperty("previews", out var previewsEl) || previewsEl.ValueKind != JsonValueKind.Array)
        {
            if (!entry.TryGetProperty("additional_previews", out previewsEl) || previewsEl.ValueKind != JsonValueKind.Array)
                return [];
        }

        var list = new List<WorkshopAdditionalPreview>();
        foreach (var prev in previewsEl.EnumerateArray())
        {
            if (prev.ValueKind != JsonValueKind.Object) continue;
            string url = ReadJsonString(prev, "url").Trim();
            string videoId = ReadJsonString(prev, "youtubevideoid").Trim();
            int type = ReadJsonInt32(prev, "preview_type");
            var kind = type switch
            {
                0 => WorkshopPreviewKind.Image,
                1 => WorkshopPreviewKind.YouTubeVideo,
                2 => WorkshopPreviewKind.Sketchfab,
                _ => WorkshopPreviewKind.Other
            };
            if (kind == WorkshopPreviewKind.YouTubeVideo && string.IsNullOrEmpty(url) && videoId.Length > 0)
                url = $"https://www.youtube.com/watch?v={videoId}";
            if (url.Length > 0 || videoId.Length > 0)
                list.Add(new WorkshopAdditionalPreview(url, videoId.Length > 0 ? videoId : null, kind));
        }
        return list.ToArray();
    }

    private static string? ReadFirstNonEmpty(JsonElement obj, params string[] names)
    {
        foreach (string name in names)
        {
            string val = ReadJsonString(obj, name).Trim();
            if (val.Length > 0) return val;
        }
        return null;
    }

    internal static string ReadJsonString(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String
            ? (el.GetString() ?? "")
            : "";

    internal static int ReadJsonInt32(JsonElement obj, string prop)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(prop, out var el)) return 0;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v)) return v;
        if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int sv)) return sv;
        return 0;
    }

    internal static long ReadJsonInt64(JsonElement obj, string prop)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(prop, out var el)) return 0;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long v)) return v;
        if (el.ValueKind == JsonValueKind.String && long.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long sv)) return sv;
        return 0;
    }

    internal static ulong ReadJsonUInt64(JsonElement obj, string prop) =>
        TryReadJsonUInt64(obj, prop, out ulong v) ? v : 0UL;

    internal static bool TryReadJsonUInt64(JsonElement obj, string prop, out ulong value)
    {
        value = 0;
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(prop, out var el)) return false;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetUInt64(out value)) return true;
        if (el.ValueKind == JsonValueKind.String && ulong.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value)) return true;
        return false;
    }

    internal static bool TryReadJsonDouble(JsonElement obj, string prop, out double value)
    {
        value = 0;
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(prop, out var el)) return false;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out value)) return true;
        if (el.ValueKind == JsonValueKind.String && double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value)) return true;
        return false;
    }
}
