using System.Globalization;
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
            .Select(line => MultiWhitespacePattern.Replace(line.Trim(), " "))
            .Where(line => line.Length > 0);
        string joined = string.Join("\n", lines);
        if (joined.Length <= maxLength) return joined;
        return joined[..Math.Max(1, maxLength - 1)].TrimEnd() + "…";
    }

    private static readonly Regex MultiWhitespacePattern = new(@"\s{2,}", RegexOptions.Compiled);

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
    /// Builds a crisp UI card preview URL on Steam CDN without <c>impolicy=Letterbox</c>
    /// black bars, preserving the original aspect ratio for uncropped Uniform display.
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

    /// <summary>
    /// Strips Steam CDN dynamic resize query parameters (imw/imh/ima/impolicy) while preserving
    /// any unrelated signature/auth parameters, so failed 512/256 requests can cleanly fall back to original PreviewUrl.
    /// </summary>
    public static string StripResizeQueryParams(string? previewUrl)
    {
        if (string.IsNullOrWhiteSpace(previewUrl)) return "";
        string trimmed = previewUrl.Trim();
        int qIdx = trimmed.IndexOf('?');
        if (qIdx < 0) return trimmed;

        string baseUrl = trimmed[..qIdx];
        string query = trimmed[(qIdx + 1)..];
        if (query.Length == 0) return baseUrl;

        string[] parts = query.Split('&', StringSplitOptions.RemoveEmptyEntries);
        var kept = new List<string>(parts.Length);
        foreach (string part in parts)
        {
            int eq = part.IndexOf('=');
            string key = eq >= 0 ? part[..eq] : part;
            if (key.Equals("imw", StringComparison.OrdinalIgnoreCase)
                || key.Equals("imh", StringComparison.OrdinalIgnoreCase)
                || key.Equals("ima", StringComparison.OrdinalIgnoreCase)
                || key.Equals("impolicy", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            kept.Add(part);
        }

        return kept.Count == 0 ? baseUrl : $"{baseUrl}?{string.Join("&", kept)}";
    }

    internal static bool IsAppCollection(uint consumerApp, int fileType, uint numChildren) =>
        consumerApp == AppId && fileType == 2 && numChildren > 0;
}
