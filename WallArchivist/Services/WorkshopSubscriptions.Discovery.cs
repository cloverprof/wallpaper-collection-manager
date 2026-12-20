using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using WallArchivist.Classification;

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
    public string? CreatorName { get; init; }
    public bool? HasSubscriptionCount { get; init; }
    public bool? HasFavoriteCount { get; init; }
    public bool? HasVoteCounts { get; init; }
    public double? StarRating { get; init; }

    [JsonIgnore]
    public int ApprovalPercent
    {
        get
        {
            ulong total = (ulong)VotesUp + VotesDown;
            if (total > 0) return (int)Math.Round(VotesUp * 100.0 / total);
            return Score > 0 ? Math.Clamp((int)Math.Round(Score * 100.0), 0, 100) : 0;
        }
    }

    [JsonIgnore]
    public ulong VoteCount => (ulong)VotesUp + VotesDown;

    [JsonIgnore]
    public double? UpvoteRatio => VoteCount > 0 ? VotesUp / (double)VoteCount : null;

    [JsonIgnore]
    public string AgeRatingCode => Rating switch
    {
        WallpaperContentRating.Everyone => "G",
        WallpaperContentRating.Questionable => "PG13",
        WallpaperContentRating.Mature => "R18",
        _ => "Unknown"
    };

    [JsonIgnore]
    public long TimeUpdated => UpdatedUnix;

    [JsonIgnore]
    public bool IsCustomizable => HasWorkshopTag("Customizable");

    [JsonIgnore]
    public bool IsAudioResponsive => HasWorkshopTag("Audio Responsive");

    [JsonIgnore]
    public bool IsApproved => HasWorkshopTag("Approved");

    [JsonIgnore]
    public bool HasMediaIntegration => HasWorkshopTag("Media Integration");

    [JsonIgnore]
    public bool IsHdr => HasWorkshopTag("HDR");

    [JsonIgnore]
    public bool HasPuppetWarp => HasWorkshopTag("Puppet Warp");

    [JsonIgnore]
    public bool HasCorsairICue => HasWorkshopTag("Corsair iCUE");

    [JsonIgnore]
    public bool HasRazerChroma => HasWorkshopTag("Razer Chroma");

    public bool HasWorkshopTag(string tagName)
    {
        if (Tags is not { Length: > 0 } || string.IsNullOrWhiteSpace(tagName))
            return false;
        for (int i = 0; i < Tags.Length; i++)
        {
            if (string.Equals((Tags[i] ?? "").Trim(), tagName, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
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

    public static string BuildResizedPreviewUrl(string? previewUrl, int width = 320, int height = 180) =>
        BuildResizedPreviewUrl(previewUrl, width, height, letterbox: true);

    /// <summary>
    /// Builds a crisp UI card preview URL on Steam CDN without forcing <c>impolicy=Letterbox</c>
    /// black sidebars on 1:1 square Wallpaper Engine previews (so WinUI UniformToFill crops cleanly).
    /// </summary>
    public static string BuildCardPreviewUrl(string? previewUrl, int maxDimension = 512)
    {
        int dim = Math.Clamp(maxDimension, 128, 1024);
        return BuildResizedPreviewUrl(previewUrl, dim, dim, letterbox: false);
    }

    public static string BuildResizedPreviewUrl(string? previewUrl, int width, int height, bool letterbox)
    {
        if (string.IsNullOrWhiteSpace(previewUrl)) return "";
        string trimmed = previewUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return "";
        string host = uri.Host;
        bool isSteamCdn = host.Equals("images.steamusercontent.com", StringComparison.OrdinalIgnoreCase)
            || host.Equals("steamusercontent.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".steamusercontent.com", StringComparison.OrdinalIgnoreCase)
            || host.Equals("steamuserimages-a.akamaihd.net", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".akamaihd.net", StringComparison.OrdinalIgnoreCase);
        if (isSteamCdn && !trimmed.Contains("imw=", StringComparison.OrdinalIgnoreCase))
        {
            string sep = trimmed.Contains('?') ? "&" : "?";
            return letterbox
                ? $"{trimmed}{sep}imw={width}&imh={height}&ima=fit&impolicy=Letterbox"
                : $"{trimmed}{sep}imw={width}&imh={height}&ima=fit";
        }
        return trimmed;
    }

    internal static bool IsAppCollection(uint consumerApp, int fileType, uint numChildren) =>
        consumerApp == AppId && fileType == 2 && numChildren > 0;

    private const int HttpDetailsBatchSize = 75;
    private const int HttpMaxSearchConcurrency = 8;
    private const long HttpBrowseCircuitCooldownMs = 60_000;
    private const long HttpBrowseHealthyWindowMs = 300_000;
    private static readonly Uri PublishedFileDetailsUri = new("https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/");
    private static readonly Uri CollectionDetailsUri = new("https://api.steampowered.com/ISteamRemoteStorage/GetCollectionDetails/v1/");
    private static readonly SemaphoreSlim HttpSearchGate = new(HttpMaxSearchConcurrency, HttpMaxSearchConcurrency);
    private static readonly Lazy<HttpClient> SystemWorkshopHttpClient = new(() => CreateWorkshopHttpClient(useProxy: true));
    private static readonly Lazy<HttpClient> DirectWorkshopHttpClient = new(() => CreateWorkshopHttpClient(useProxy: false));
    private static long _httpBrowseCircuitOpenUntilTickMs;
    private static long _httpBrowseHealthyUntilTickMs;
    private static int _httpBrowseConsecutiveFailures;

    internal readonly record struct WorkshopVoteHydration(uint VotesUp, uint VotesDown, float Score);

    private static string? _lastKnownExecutable;

    internal static HttpMessageHandler? HttpTestHandlerOverride { get; set; }
    internal static bool PreferHttpDiscovery { get; set; } = true;
    internal static Func<string, WorkshopSearchSort, string?, WallpaperRatingFilter, uint, CancellationToken, WorkshopSearchPage>? NativeSearchTestOverride { get; set; }
    internal static Func<IReadOnlyList<string>, int, WorkshopSearchSort, string?, WallpaperRatingFilter, IProgress<string>?, CancellationToken, IReadOnlyDictionary<string, IReadOnlyList<WorkshopRemoteItem>>>? NativeBatchSearchTestOverride { get; set; }
    internal static Func<IReadOnlyList<ulong>, CancellationToken, IReadOnlyDictionary<ulong, WorkshopVoteHydration>>? NativeVoteHydrationTestOverride { get; set; }

    internal static bool CanAttemptNativeVoteHydration =>
        NativeVoteHydrationTestOverride is not null
        || !string.IsNullOrWhiteSpace(Volatile.Read(ref _lastKnownExecutable));

    private static void RememberKnownExecutable(string? executable)
    {
        if (!string.IsNullOrWhiteSpace(executable) && Path.IsPathFullyQualified(executable))
            Volatile.Write(ref _lastKnownExecutable, executable.Trim());
    }

    internal static void ResetKnownExecutableForTesting() =>
        Volatile.Write(ref _lastKnownExecutable, null);

    internal static bool IsHttpBrowseCircuitOpen =>
        Volatile.Read(ref _httpBrowseCircuitOpenUntilTickMs) > Environment.TickCount64;

    private static bool IsHttpBrowseVerifiedHealthy =>
        Volatile.Read(ref _httpBrowseHealthyUntilTickMs) > Environment.TickCount64;

    internal static void ResetHttpBrowseCircuitForTesting()
    {
        Interlocked.Exchange(ref _httpBrowseCircuitOpenUntilTickMs, 0);
        Interlocked.Exchange(ref _httpBrowseHealthyUntilTickMs, 0);
        Interlocked.Exchange(ref _httpBrowseConsecutiveFailures, 0);
    }

    private static void RecordHttpBrowseSuccess()
    {
        Interlocked.Exchange(ref _httpBrowseConsecutiveFailures, 0);
        Interlocked.Exchange(ref _httpBrowseCircuitOpenUntilTickMs, 0);
        Interlocked.Exchange(ref _httpBrowseHealthyUntilTickMs, Environment.TickCount64 + HttpBrowseHealthyWindowMs);
    }

    private static void RecordHttpBrowseFailure(bool tripImmediately)
    {
        int failures = Interlocked.Increment(ref _httpBrowseConsecutiveFailures);
        if (tripImmediately || failures >= 2)
        {
            Interlocked.Exchange(ref _httpBrowseHealthyUntilTickMs, 0);
            Interlocked.Exchange(ref _httpBrowseCircuitOpenUntilTickMs, Environment.TickCount64 + HttpBrowseCircuitCooldownMs);
        }
    }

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

    internal sealed record BrowseCardHint(
        ulong Id,
        string? Title,
        string? CreatorName,
        double? StarRating,
        string? PreviewUrl);

    internal sealed record BrowsePageParseResult(
        IReadOnlyList<BrowseCardHint> Cards,
        uint TotalMatching,
        IReadOnlyList<WorkshopRemoteItem>? HydratedItems = null,
        bool IsRecognizedSteamPage = true);

    internal static SocketsHttpHandler CreateWorkshopHttpHandlerForConfig(bool useProxy) =>
        new()
        {
            UseCookies = false,
            UseProxy = useProxy,
            Proxy = useProxy ? HttpClient.DefaultProxy : null,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(15),
            ConnectTimeout = TimeSpan.FromSeconds(6),
            MaxConnectionsPerServer = HttpMaxSearchConcurrency,
            EnableMultipleHttp2Connections = false
        };

    private static HttpClient CreateWorkshopHttpClient(bool useProxy)
    {
        var handler = CreateWorkshopHttpHandlerForConfig(useProxy);
        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(12),
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9,zh-CN;q=0.8");
        return client;
    }

    private static bool ShouldAttemptDirectFallback(Uri? targetUri)
    {
        if (targetUri is null) return true;
        try
        {
            var proxy = HttpClient.DefaultProxy;
            if (proxy is null) return false;
            return !proxy.IsBypassed(targetUri);
        }
        catch
        {
            return true;
        }
    }

    private static async Task<HttpResponseMessage> SendWithFallbackAsync(
        Func<HttpClient, Task<HttpResponseMessage>> sendAsync,
        CancellationToken cancellation,
        Uri? targetUri = null)
    {
        if (HttpTestHandlerOverride is { } testHandler)
        {
            using var testClient = new HttpClient(testHandler, disposeHandler: false)
            {
                Timeout = TimeSpan.FromSeconds(12)
            };
            var resp = await sendAsync(testClient).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode || (int)resp.StatusCode < 500)
                return resp;
            int code = (int)resp.StatusCode;
            resp.Dispose();
            throw new HttpRequestException($"Steam HTTP returned {code}");
        }

        int attempts = ShouldAttemptDirectFallback(targetUri) ? 2 : 1;
        Exception? lastError = null;
        for (int i = 0; i < attempts; i++)
        {
            var client = i == 0 ? SystemWorkshopHttpClient.Value : DirectWorkshopHttpClient.Value;
            try
            {
                var resp = await sendAsync(client).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode || (int)resp.StatusCode < 500)
                    return resp;
                int code = (int)resp.StatusCode;
                resp.Dispose();
                lastError = new HttpRequestException($"Steam HTTP returned {code}");
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
            {
                lastError = ex;
            }
        }
        throw lastError ?? new HttpRequestException("Steam HTTP request failed.");
    }

    internal static BrowsePageParseResult ParseBrowseHtml(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return new([], 0, null, IsRecognizedSteamPage: false);

        // Path 1: Modern Valve React SSR payload (<script type="application/json" id="valve-ssr-data">...)
        if (TryParseValveSsrBrowseHtml(html, out var ssrResult))
            return ssrResult;

        // Path 2: Legacy Steam Workshop browse HTML (kept for backward compatibility & legacy mirrors/tests)
        uint totalMatching = 0;
        var totalMatch = BrowseTotalEntriesRegex.Match(html);
        if (totalMatch.Success)
        {
            string digits = (totalMatch.Groups[1].Success ? totalMatch.Groups[1].Value : totalMatch.Groups[2].Value)
                .Replace(",", "", StringComparison.Ordinal);
            uint.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out totalMatching);
        }

        var cards = new List<BrowseCardHint>();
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

            cards.Add(new BrowseCardHint(id, title, creator, starRating, preview));
        }

        // Fallback if Steam changes container markup: extract data-publishedfileid tokens directly
        if (cards.Count == 0)
        {
            foreach (Match m in BrowsePublishedIdRegex.Matches(html))
            {
                if (ulong.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id)
                    && id > 0 && seen.Add(id))
                {
                    cards.Add(new BrowseCardHint(id, null, null, null, null));
                    if (cards.Count >= 30) break;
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
            || html.Contains("没有找到符合您搜索条件的物品", StringComparison.Ordinal);

        return new(cards, totalMatching, null, IsRecognizedSteamPage: recognizedLegacy);
    }

    private static bool TryParseValveSsrBrowseHtml(string html, out BrowsePageParseResult result)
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
                    if (string.Equals(firstKey, "workshop_browse", StringComparison.Ordinal))
                    {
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
                var cards = new List<BrowseCardHint>();
                var hydrated = new List<WorkshopRemoteItem>();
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
                        if (fileType == 2) continue; // Skip collections in item browse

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
                        var (wpType, res) = ExtractTypeAndResolution(tagsArray);

                        string? creatorName = (owner != 0 && creatorNames.TryGetValue(owner, out var mappedName))
                            ? mappedName
                            : (owner != 0 && SteamWorkshopCatalog.TryGetCachedAuthorName(owner, out var cachedName) ? cachedName : null);

                        string resolvedTitle = string.IsNullOrWhiteSpace(title)
                            ? id.ToString(CultureInfo.InvariantCulture)
                            : title;

                        cards.Add(new BrowseCardHint(id, resolvedTitle, creatorName, starRating, previewUrl));
                        hydrated.Add(new WorkshopRemoteItem(
                            Id: id,
                            Title: resolvedTitle,
                            CleanDescription: CleanWorkshopDescription(descRaw),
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
                        });
                    }
                }

                if (totalCount == 0 && hydrated.Count > 0)
                    totalCount = (uint)hydrated.Count;

                result = new BrowsePageParseResult(cards, totalCount, hydrated, IsRecognizedSteamPage: true);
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

        // Secondary locator if Valve renames the script id while keeping <script type="application/json"> with renderContext + workshop_browse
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
                && body.Contains("workshop_browse", StringComparison.Ordinal))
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

    private static string BuildBrowseUrl(
        string searchText,
        WorkshopSearchSort sort,
        string? requiredTypeTag,
        WallpaperRatingFilter ratingFilter,
        uint page)
    {
        string trimmed = (searchText ?? "").Trim();
        string sortParam;
        int trendDays = 0;
        switch (sort)
        {
            case WorkshopSearchSort.TrendingDay: sortParam = "trend"; trendDays = 1; break;
            case WorkshopSearchSort.TrendingWeek: sortParam = "trend"; trendDays = 7; break;
            case WorkshopSearchSort.TrendingMonth: sortParam = "trend"; trendDays = 30; break;
            case WorkshopSearchSort.TrendingYear: sortParam = "trend"; trendDays = 365; break;
            case WorkshopSearchSort.MostSubscribed: sortParam = "totaluniquesubscribers"; break;
            case WorkshopSearchSort.TopRated: sortParam = "toprated"; break;
            case WorkshopSearchSort.MostRecent: sortParam = "mostrecent"; break;
            case WorkshopSearchSort.LastUpdated: sortParam = "lastupdated"; break;
            default:
                if (trimmed.Length == 0) { sortParam = "trend"; trendDays = 7; }
                else { sortParam = "textsearch"; }
                break;
        }

        uint safePage = Math.Max(1u, page);
        var sb = new StringBuilder(256);
        sb.Append("https://steamcommunity.com/workshop/browse/?appid=").Append(AppId);
        sb.Append("&browsesort=").Append(sortParam);
        sb.Append("&section=readytouseitems&actualsort=").Append(sortParam);
        sb.Append("&p=").Append(safePage).Append("&numperpage=30");
        if (trimmed.Length > 0)
            sb.Append("&searchtext=").Append(Uri.EscapeDataString(trimmed));
        if (trendDays > 0)
            sb.Append("&days=").Append(trendDays);
        if (!string.IsNullOrWhiteSpace(requiredTypeTag))
            sb.Append("&requiredtags[]=").Append(Uri.EscapeDataString(requiredTypeTag.Trim()));
        if (ratingFilter != WallpaperRatingFilter.All)
        {
            if (!ratingFilter.Allows(WallpaperContentRating.Everyone))
                sb.Append("&excludedtags[]=Everyone");
            if (!ratingFilter.Allows(WallpaperContentRating.Questionable))
                sb.Append("&excludedtags[]=Questionable");
            if (!ratingFilter.Allows(WallpaperContentRating.Mature))
                sb.Append("&excludedtags[]=Mature");
        }
        return sb.ToString();
    }

    internal static async Task<WorkshopDetailsLookupResult> QueryItemsByIdsHttpAsync(
        IReadOnlyList<ulong> rawIds,
        bool expandCollections,
        IProgress<string>? progress,
        CancellationToken cancellation,
        IReadOnlyDictionary<ulong, BrowseCardHint>? browseHints = null)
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
            }, cancellation, PublishedFileDetailsUri).ConfigureAwait(false);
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
                    }, cancellation, CollectionDetailsUri).ConfigureAwait(false);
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
                    cancellation).ConfigureAwait(false);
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

        if (!parsed.IsRecognizedSteamPage)
            throw new HttpRequestException("Unrecognized Steam Workshop browse HTML response.");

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
                if (!parsed.IsRecognizedSteamPage)
                    throw new HttpRequestException("Unrecognized Steam Workshop browse HTML response.");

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
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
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

    private static bool CanUseNativeSteamFallback(string? executable) =>
        (!string.IsNullOrWhiteSpace(executable) && Path.IsPathFullyQualified(executable))
        || NativeSearchTestOverride is not null
        || NativeBatchSearchTestOverride is not null;

    private static string ReadJsonString(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String
            ? (el.GetString() ?? "")
            : "";

    private static int ReadJsonInt32(JsonElement obj, string prop)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(prop, out var el)) return 0;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v)) return v;
        if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int sv)) return sv;
        return 0;
    }

    private static long ReadJsonInt64(JsonElement obj, string prop)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(prop, out var el)) return 0;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long v)) return v;
        if (el.ValueKind == JsonValueKind.String && long.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long sv)) return sv;
        return 0;
    }

    private static ulong ReadJsonUInt64(JsonElement obj, string prop) =>
        TryReadJsonUInt64(obj, prop, out ulong v) ? v : 0UL;

    private static bool TryReadJsonUInt64(JsonElement obj, string prop, out ulong value)
    {
        value = 0;
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(prop, out var el)) return false;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetUInt64(out value)) return true;
        if (el.ValueKind == JsonValueKind.String && ulong.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value)) return true;
        return false;
    }

    private static bool TryReadJsonDouble(JsonElement obj, string prop, out double value)
    {
        value = 0;
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(prop, out var el)) return false;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out value)) return true;
        if (el.ValueKind == JsonValueKind.String && double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value)) return true;
        return false;
    }

    public static async Task<WorkshopDetailsLookupResult> QueryItemsByIdsAsync(
        string? executable,
        IReadOnlyList<ulong> ids,
        bool expandCollections,
        IProgress<string>? progress,
        CancellationToken cancellation)
    {
        RememberKnownExecutable(executable);
        if (PreferHttpDiscovery)
        {
            try
            {
                return await QueryItemsByIdsHttpAsync(ids, expandCollections, progress, cancellation).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
            catch (Exception ex) when (CanUseNativeSteamFallback(executable) && ex is HttpRequestException or JsonException or OperationCanceledException or IOException)
            {
                Debug.WriteLine($"HTTP QueryItemsByIds fallback to persistent Steamworks: {ex.GetType().Name}");
            }
        }

        return await Task.Run(() =>
        {
            lock (Gate)
            {
                cancellation.ThrowIfCancellationRequested();
                var steam = AcquireClientLocked(executable);
                return steam.QueryItemsByIds(ids, expandCollections, progress, cancellation);
            }
        }, cancellation).ConfigureAwait(false);
    }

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
                var steam = AcquireClientLocked(executable);
                return steam.Subscribe(ids, expandCollections, triggerDownload, progress, cancellation);
            }
        });

    public static async Task<WorkshopSearchPage> SearchWorkshopAsync(
        string? executable,
        string searchText,
        WorkshopSearchSort sort,
        string? requiredTypeTag,
        WallpaperRatingFilter ratingFilter,
        uint page,
        CancellationToken cancellation)
    {
        RememberKnownExecutable(executable);
        bool canFallback = CanUseNativeSteamFallback(executable);
        if (PreferHttpDiscovery && (!canFallback || !IsHttpBrowseCircuitOpen))
        {
            try
            {
                return await SearchWorkshopHttpAsync(searchText, sort, requiredTypeTag, ratingFilter, page, cancellation).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
            catch (Exception ex) when (canFallback && ex is HttpRequestException or JsonException or OperationCanceledException or IOException)
            {
                RecordHttpBrowseFailure(tripImmediately: true);
                Debug.WriteLine($"HTTP SearchWorkshop tripped circuit -> persistent Steamworks fallback: {ex.GetType().Name}");
            }
        }

        if (NativeSearchTestOverride is { } testSearch)
            return testSearch(searchText, sort, requiredTypeTag, ratingFilter, page, cancellation);

        return await Task.Run(() =>
        {
            lock (Gate)
            {
                cancellation.ThrowIfCancellationRequested();
                var steam = AcquireClientLocked(executable);
                return steam.SearchWorkshop(searchText, sort, requiredTypeTag, ratingFilter, page, cancellation);
            }
        }, cancellation).ConfigureAwait(false);
    }

    public static async Task<IReadOnlyDictionary<string, IReadOnlyList<WorkshopRemoteItem>>> BatchSearchGroupedAsync(
        string? executable,
        IReadOnlyList<string> queries,
        int maxPerQuery,
        WorkshopSearchSort sort,
        string? requiredTypeTag,
        WallpaperRatingFilter ratingFilter,
        IProgress<string>? progress,
        CancellationToken cancellation)
    {
        RememberKnownExecutable(executable);
        bool canFallback = CanUseNativeSteamFallback(executable);
        if (PreferHttpDiscovery && (!canFallback || !IsHttpBrowseCircuitOpen))
        {
            try
            {
                return await BatchSearchGroupedHttpAsync(
                    queries, maxPerQuery, sort, requiredTypeTag, ratingFilter, progress, cancellation, abortOnCircuitTrip: canFallback).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
            catch (Exception ex) when (canFallback && ex is HttpRequestException or JsonException or OperationCanceledException or IOException)
            {
                RecordHttpBrowseFailure(tripImmediately: true);
                Debug.WriteLine($"HTTP BatchSearchGrouped tripped circuit -> persistent Steamworks BatchSearchParallel fallback: {ex.GetType().Name}");
            }
        }

        if (NativeBatchSearchTestOverride is { } testBatch)
            return testBatch(queries, maxPerQuery, sort, requiredTypeTag, ratingFilter, progress, cancellation);

        return await Task.Run<IReadOnlyDictionary<string, IReadOnlyList<WorkshopRemoteItem>>>(() =>
        {
            lock (Gate)
            {
                cancellation.ThrowIfCancellationRequested();
                var steam = AcquireClientLocked(executable);
                return steam.BatchSearchParallel(queries, maxPerQuery, sort, requiredTypeTag, ratingFilter, progress, cancellation, maxInFlight: 8);
            }
        }, cancellation).ConfigureAwait(false);
    }

    public static async Task<IReadOnlyList<WorkshopRemoteItem>> BatchSearchByNamesAsync(
        string? executable,
        IReadOnlyList<string> queries,
        int candidatesPerQuery,
        WorkshopSearchSort sort,
        string? requiredTypeTag,
        WallpaperRatingFilter ratingFilter,
        IProgress<string>? progress,
        CancellationToken cancellation)
    {
        int limit = Math.Clamp(candidatesPerQuery, 1, 10);
        var grouped = await BatchSearchGroupedAsync(
            executable, queries, limit, sort, requiredTypeTag, ratingFilter, progress, cancellation).ConfigureAwait(false);

        var results = new List<WorkshopRemoteItem>();
        var seen = new HashSet<ulong>();
        foreach (string rawTerm in queries)
        {
            string term = (rawTerm ?? "").Trim();
            if (term.Length == 0 || !grouped.TryGetValue(term, out var list)) continue;
            int added = 0;
            foreach (var item in list)
            {
                if (!seen.Add(item.Id)) continue;
                results.Add(item with { SourceHint = term });
                if (++added >= limit) break;
            }
        }
        return results;
    }

    public static Task<IReadOnlyDictionary<ulong, WorkshopDownloadStatus>> GetDownloadStatusesAsync(
        string? executable,
        IReadOnlyList<ulong> ids,
        CancellationToken cancellation) =>
        Task.Run<IReadOnlyDictionary<ulong, WorkshopDownloadStatus>>(() =>
        {
            lock (Gate)
            {
                cancellation.ThrowIfCancellationRequested();
                var steam = AcquireClientLocked(executable);
                return steam.GetDownloadStatuses(ids);
            }
        }, cancellation);

    private static bool IsSteamClientRunning()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam\ActiveProcess");
            if (key is null) return false;
            return key.GetValue("pid") is int pid && pid > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Best-effort single-batch hydration of honest VotesUp/VotesDown/Score via the persistent
    /// SteamWorkshopClient for shortlisted Valve SSR items (capped at 50 IDs = 1 RPC, 3s timeout).
    /// Skips gracefully in 0ms when Steam is not running or Wallpaper Engine path is unavailable.
    /// </summary>
    internal static async Task<IReadOnlyDictionary<ulong, WorkshopVoteHydration>> TryHydrateVoteCountsNativeAsync(
        string? executable,
        IReadOnlyList<ulong> rawIds,
        CancellationToken cancellation)
    {
        const int maxNativeDetailsBatch = 50;
        var distinct = rawIds.Where(id => id != 0).Distinct().Take(maxNativeDetailsBatch).ToArray();
        if (distinct.Length == 0)
            return new Dictionary<ulong, WorkshopVoteHydration>();

        if (NativeVoteHydrationTestOverride is { } testOverride)
            return testOverride(distinct, cancellation);

        string? resolvedExe = !string.IsNullOrWhiteSpace(executable)
            ? executable.Trim()
            : Volatile.Read(ref _lastKnownExecutable);
        if (string.IsNullOrWhiteSpace(resolvedExe)
            || !Path.IsPathFullyQualified(resolvedExe)
            || !File.Exists(resolvedExe)
            || !IsSteamClientRunning())
        {
            return new Dictionary<ulong, WorkshopVoteHydration>();
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));
            var token = timeoutCts.Token;

            return await Task.Run<IReadOnlyDictionary<ulong, WorkshopVoteHydration>>(() =>
            {
                var map = new Dictionary<ulong, WorkshopVoteHydration>(distinct.Length);
                lock (Gate)
                {
                    token.ThrowIfCancellationRequested();
                    var steam = AcquireClientLocked(resolvedExe);
                    var lookup = steam.QueryItemsByIds(distinct, expandCollections: false, progress: null, token);
                    foreach (var it in lookup.Items)
                    {
                        if (it.HasVoteCounts == true)
                            map[it.Id] = new WorkshopVoteHydration(it.VotesUp, it.VotesDown, it.Score);
                    }
                }
                return map;
            }, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Debug.WriteLine($"Native vote-count hydration skipped gracefully: {ex.GetType().Name}");
            return new Dictionary<ulong, WorkshopVoteHydration>();
        }
    }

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

        public Dictionary<string, IReadOnlyList<WorkshopRemoteItem>> BatchSearchParallel(
            IReadOnlyList<string> queries,
            int maxPerQuery,
            WorkshopSearchSort sort,
            string? requiredTypeTag,
            WallpaperRatingFilter ratingFilter,
            IProgress<string>? progress,
            CancellationToken cancellation,
            int maxInFlight = 8)
        {
            var results = new Dictionary<string, IReadOnlyList<WorkshopRemoteItem>>(StringComparer.OrdinalIgnoreCase);
            var distinct = queries
                .Select(q => (q ?? "").Trim())
                .Where(q => q.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (distinct.Length == 0) return results;

            int limit = Math.Clamp(maxPerQuery, 1, 25);
            int waveSize = Math.Clamp(maxInFlight, 1, 8);

            var createAll = Export<ApiCreateAllQuery>("SteamAPI_ISteamUGC_CreateQueryAllUGCRequestPage");
            var setSearch = Export<ApiSetQueryText>("SteamAPI_ISteamUGC_SetSearchText");
            var setTrendDays = Export<ApiSetTrendDays>("SteamAPI_ISteamUGC_SetRankedByTrendDays");
            var addRequiredTag = Export<ApiSetQueryText>("SteamAPI_ISteamUGC_AddRequiredTag");
            var addExcludedTag = Export<ApiSetQueryText>("SteamAPI_ISteamUGC_AddExcludedTag");
            var setLongDesc = Export<ApiSetQueryBool>("SteamAPI_ISteamUGC_SetReturnLongDescription");
            var send = Export<ApiSendSubscriptionQuery>("SteamAPI_ISteamUGC_SendQueryUGCRequest");
            var release = Export<ApiReleaseSubscriptionQuery>("SteamAPI_ISteamUGC_ReleaseQueryUGCRequest");
            var getCompletion = Export<ApiSubscriptionQueryCompletion>("SteamAPI_ISteamUtils_GetAPICallResult");
            var getRaw = Export<ApiGetRawDetails>("SteamAPI_ISteamUGC_GetQueryUGCResult");
            var getPreview = Export<ApiGetPreviewUrl>("SteamAPI_ISteamUGC_GetQueryUGCPreviewURL");
            var getStat = Export<ApiGetStatistic>("SteamAPI_ISteamUGC_GetQueryUGCStatistic");
            var getNumTags = Export<ApiGetNumTags>("SteamAPI_ISteamUGC_GetQueryUGCNumTags");
            var getTag = Export<ApiGetTag>("SteamAPI_ISteamUGC_GetQueryUGCTag");
            var getState = Export<ApiGetItemState>("SteamAPI_ISteamUGC_GetItemState");

            int completedCount = 0;
            nint detailsBuf = Marshal.AllocHGlobal(16_384);
            nint strBuf = Marshal.AllocHGlobal(2048);
            try
            {
                foreach (var wave in distinct.Chunk(waveSize))
                {
                    cancellation.ThrowIfCancellationRequested();
                    var active = new List<(string Term, ulong Query, ulong Call)>(wave.Length);
                    try
                    {
                        foreach (string term in wave)
                        {
                            ResolveNativeSort(sort, term, out int queryType, out uint trendDays);
                            ulong query = createAll(_ugc, queryType, MatchingTypeItems, AppId, AppId, 1u);
                            if (query is 0 or ulong.MaxValue)
                            {
                                results[term] = [];
                                continue;
                            }
                            setLongDesc(_ugc, query, false);
                            CallWithUtf8(term, ptr => setSearch(_ugc, query, ptr));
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

                            ulong call = send(_ugc, query);
                            if (call == 0)
                            {
                                release(_ugc, query);
                                results[term] = [];
                                continue;
                            }
                            active.Add((term, query, call));
                        }

                        var sw = Stopwatch.StartNew();
                        while (active.Count > 0 && sw.Elapsed < TimeSpan.FromSeconds(15))
                        {
                            cancellation.ThrowIfCancellationRequested();
                            _pump();
                            for (int i = active.Count - 1; i >= 0; i--)
                            {
                                var (term, query, call) = active[i];
                                if (!_callComplete(_utils, call, out bool failed)) continue;
                                active.RemoveAt(i);
                                try
                                {
                                    var items = new List<WorkshopRemoteItem>();
                                    if (!failed && getCompletion(_utils, call, out var completed,
                                            Marshal.SizeOf<SubscriptionQueryCompleted>(), QueryCompletedCallbackId, out failed)
                                        && !failed && completed.Query == query && completed.Result == ResultOk)
                                    {
                                        uint count = Math.Min(completed.Count, ResultsPerPage);
                                        for (uint index = 0; index < count && items.Count < limit; index++)
                                        {
                                            if (TryReadQueryEntry(query, index, detailsBuf, strBuf,
                                                    getRaw, getPreview, getStat, getNumTags, getTag, getState, out var parsed))
                                            {
                                                int fileType = Marshal.ReadInt32(detailsBuf, 12);
                                                uint consumerApp = (uint)Marshal.ReadInt32(detailsBuf, 20);
                                                if (parsed.Id == 0 || consumerApp != AppId || fileType == WorkshopFileTypeCollection) continue;
                                                if (ratingFilter != WallpaperRatingFilter.All && !ratingFilter.Allows(parsed.Rating)) continue;
                                                items.Add(parsed);
                                            }
                                        }
                                    }
                                    results[term] = items.ToArray();
                                }
                                finally
                                {
                                    release(_ugc, query);
                                    int step = ++completedCount;
                                    progress?.Report(UiText.Format($"正在搜索 {step:N0} / {distinct.Length:N0}：{term}"));
                                }
                            }
                            if (active.Count > 0) Thread.Sleep(25);
                        }
                    }
                    finally
                    {
                        foreach (var (term, query, _) in active)
                        {
                            results.TryAdd(term, []);
                            release(_ugc, query);
                        }
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(detailsBuf);
                Marshal.FreeHGlobal(strBuf);
            }
            return results;
        }

        private static void ResolveNativeSort(WorkshopSearchSort sort, string trimmedSearch, out int queryType, out uint trendDays)
        {
            trendDays = 0;
            switch (sort)
            {
                case WorkshopSearchSort.TrendingDay: queryType = 3; trendDays = 1; break;
                case WorkshopSearchSort.TrendingWeek: queryType = 3; trendDays = 7; break;
                case WorkshopSearchSort.TrendingMonth: queryType = 3; trendDays = 30; break;
                case WorkshopSearchSort.TrendingYear: queryType = 3; trendDays = 365; break;
                case WorkshopSearchSort.MostSubscribed: queryType = 12; break;
                case WorkshopSearchSort.TopRated: queryType = 0; break;
                case WorkshopSearchSort.MostRecent: queryType = 1; break;
                case WorkshopSearchSort.LastUpdated: queryType = 19; break;
                default:
                    if (trimmedSearch.Length == 0) { queryType = 3; trendDays = 7; }
                    else { queryType = 11; }
                    break;
            }
        }

        private bool TryReadQueryEntry(
            ulong query,
            uint index,
            nint detailsBuf,
            nint strBuf,
            ApiGetRawDetails getRaw,
            ApiGetPreviewUrl getPreview,
            ApiGetStatistic getStat,
            ApiGetNumTags getNumTags,
            ApiGetTag getTag,
            ApiGetItemState getState,
            out WorkshopRemoteItem item)
        {
            item = default!;
            if (!getRaw(_ugc, query, index, detailsBuf)) return false;
            int entryResult = Marshal.ReadInt32(detailsBuf, 8);
            if (entryResult != ResultOk) return false;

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

            bool hasSubs = getStat(_ugc, query, index, 0, out ulong subs);
            bool hasFavs = getStat(_ugc, query, index, 1, out ulong favs);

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
            string? cachedCreator = SteamWorkshopCatalog.TryGetCachedAuthorName(owner, out var nm) ? nm : null;

            item = new WorkshopRemoteItem(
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
                ConsumerAppId: consumerApp)
            {
                CreatorName = cachedCreator,
                HasSubscriptionCount = hasSubs,
                HasFavoriteCount = hasFavs,
                HasVoteCounts = true
            };
            return true;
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
                            if (!TryReadQueryEntry(query, index, detailsBuf, strBuf,
                                    getRaw, getPreview, getStat, getNumTags, getTag, getState, out var item))
                                continue;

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
