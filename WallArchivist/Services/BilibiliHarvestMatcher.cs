using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using WallArchivist.Classification;

namespace WallArchivist.Services;

internal enum BilibiliVideoClassification
{
    GenuineSingleWallpaper,
    SuspectedCompilation,
    IgnoredNonWallpaper
}

internal enum BilibiliHarvestBucket
{
    HighConfidence,
    NeedsReview,
    SuspectedFakeCloudOnly,
    Unmatched,
    SuspectedCompilation,
    AlreadyOwned,
    IgnoredNonWallpaper
}

internal enum BilibiliMatchTier
{
    None,
    Tier1DirectId,
    Tier2CleanedTitle,
    Tier3AliasRecall,
    Tier4CoverOcr,
    AiHint
}

internal sealed record BilibiliFakeShareAssessment(
    bool HasCloudBait,
    string[] CloudLinks,
    string[] MatchedKeywords,
    string? Reason);

internal sealed record DirectWorkshopIdExtraction(
    ulong[] ExplicitIds,
    ulong[] ContextualBareIds,
    bool HasExplicitId)
{
    public ulong[] AllIds =>
        ExplicitIds.Length == 0 ? ContextualBareIds
        : ContextualBareIds.Length == 0 ? ExplicitIds
        : ExplicitIds.Concat(ContextualBareIds).Distinct().ToArray();
}

internal sealed record BilibiliCleanedTitle(
    string RawTitle,
    string CleanedQuery,
    string[] FallbackQueries,
    string[] ExtractedSpecs);

internal static class BilibiliTitleCleaner
{
    private static readonly Regex HashtagPattern = new(
        @"#[^#\s]{1,30}#?",
        RegexOptions.Compiled);

    private static readonly Regex BiliNoisePhrasePattern = new(
        @"(?:Wallpaper\s*Engine|Wallpaper|小红车|壁纸引擎|AI\s*动态壁纸|AI\s*静态壁纸|动态壁纸分享|动态壁纸推荐|静态壁纸分享|动态壁纸|静态壁纸|AI\s*壁纸|AI\s*绘制|AI\s*生成|AI\s*重绘|AI\s*制作|AI\s*修复|AI\s*补帧|AI\s*超分|电脑壁纸|桌面壁纸|超清壁纸|高清壁纸|护眼壁纸|神仙壁纸|绝美壁纸|壁纸分享|壁纸推荐|壁纸自取|壁纸|创意工坊|工坊同名|工坊自取|置顶自取|评论区自取|简介自取|免费自取|免费分享|免费白嫖|可白嫖|白嫖|免费|自制分享|自制|搬运|必看|强烈推荐|求三连|一键三连|无水印|原画质|原画|无损|极清|超高清|超清|高清|蓝光|丝滑|音频响应|可交互|互动壁纸|纯代码音乐律动?|纯代码渲染|代码渲染|[248]K|1080[Pp]|1440[Pp]|2160[Pp]|UHD|HDR|ULTRA\s*HD|Hi-?Res|\d{2,3}\s*kHz|FLAC|\d{2,3}\s*(?:fps|帧|Hz)|Live\s*Wallpaper|Animated\s*Wallpaper|Desktop\s*Wallpaper|(?<![A-Za-z])(?:Krea\s*\d*(?:\.\d+)?|ChatGPT|Codex|Sora\s*\d*|Midjourney|ComfyUI|Runway|Kling|Vidu|PixVerse)(?![A-Za-z])|即梦\s*AI|可灵\s*AI|海螺\s*AI)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BracketSegmentPattern = new(
        @"([【\[（\(])([^】\]）\)]{1,48})([】\]）\)])",
        RegexOptions.Compiled);

    private static readonly Regex LeadingTrailingNoisePattern = new(
        @"^(?:[\s_!！。，,·•\-—~～|｜丨/\\:：]*(?:免费|自制|搬运|必看|小红车|壁纸引擎|AI\s*壁纸|超高清|超清|高清|无水印|4K|2K|8K|60帧|120帧|144帧|240帧|HDR|Hi-?Res|\d{2,3}\s*kHz|Wallpaper\s*Engine|Wallpaper|动态壁纸|静态壁纸|(?<![A-Za-z])(?:Krea\s*\d*|ChatGPT|Codex)(?![A-Za-z]))[\s_!！。，,·•\-—~～|｜丨/\\:：]+)+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TrailingNoisePattern = new(
        @"(?:[\s_!！。，,·•\-—~～|｜丨/\\:：]+(?:免费|自制|搬运|必看|小红车|壁纸引擎|AI\s*壁纸|超高清|超清|高清|无水印|求三连|一键三连|置顶自取|评论区自取|简介自取|工坊自取|工坊同名|免费分享|壁纸分享|壁纸推荐|动态壁纸|静态壁纸|壁纸|4K|2K|8K|60帧|120帧|144帧|240帧|HDR|Hi-?Res|\d{2,3}\s*kHz|Wallpaper\s*Engine|Wallpaper|(?<![A-Za-z])(?:Krea\s*\d*|ChatGPT|Codex)(?![A-Za-z])))+$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static BilibiliCleanedTitle Clean(string? rawTitle)
    {
        string raw = (rawTitle ?? "").Trim();
        if (raw.Length == 0)
            return new BilibiliCleanedTitle("", "", [], []);

        // 1. Strip #hashtags first (Bilibili titles often append #动态壁纸 #WallpaperEngine)
        string working = HashtagPattern.Replace(raw, " ");

        // 2. Drop pure Bilibili clickbait/noise brackets (e.g. 【4K动态壁纸】【小红车】【自制】【免费】)
        working = BracketSegmentPattern.Replace(working, match =>
        {
            string inner = match.Groups[2].Value.Trim();
            if (inner.Length == 0 || IsPureBiliNoise(inner))
                return " ";
            // Remove leading/trailing noise words inside mixed brackets like 【小红车 鸣潮】 -> 鸣潮
            string strippedInner = StripBoundaryBiliNoise(inner);
            if (strippedInner.Length == 0 || IsPureBiliNoise(strippedInner))
                return " ";
            char open = match.Groups[1].Value[0];
            return open is '【' or '[' ? $" {strippedInner} " : match.Value;
        });

        // 3. Strip leading/trailing Bilibili noise phrases outside brackets on each bar-separated clause
        string[] clauses = Regex.Split(working, @"\s*[｜|丨]\s*");
        var kept = new List<string>(clauses.Length);
        foreach (string clause in clauses)
        {
            string c = clause.Trim();
            if (c.Length == 0 || IsPureBiliNoise(c)) continue;
            c = StripBoundaryBiliNoise(c);
            c = c.Trim(' ', '｜', '|', '丨', '!', '！', '·', '•', '/', '\\', '-', '—', '：', ':');
            if (c.Length > 0 && !IsPureBiliNoise(c))
                kept.Add(c);
        }

        string preCleaned = Regex.Replace(string.Join(" ", kept), @"\s{2,}", " ").Trim();
        if (preCleaned.Length == 0)
            preCleaned = raw;

        // 4. Delegate to proven ScreenshotTitleCleaner for consistent normalization, spec extraction & fallbacks
        var rawAnalysis = ScreenshotTitleCleaner.Analyze(raw);
        var cleanAnalysis = ScreenshotTitleCleaner.Analyze(preCleaned);

        string finalQuery = !string.IsNullOrWhiteSpace(cleanAnalysis.CleanedQuery)
            ? cleanAnalysis.CleanedQuery
            : preCleaned;

        var fallbacks = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { finalQuery };
        void AddFallback(string? q)
        {
            string trimmed = Regex.Replace((q ?? "").Trim(), @"\s{2,}", " ");
            if (trimmed.Length >= 2 && !IsPureBiliNoise(trimmed) && seen.Add(trimmed))
                fallbacks.Add(trimmed);
        }

        foreach (string fb in cleanAnalysis.FallbackQueries) AddFallback(fb);
        if (!string.Equals(rawAnalysis.CleanedQuery, finalQuery, StringComparison.OrdinalIgnoreCase))
            AddFallback(rawAnalysis.CleanedQuery);
        foreach (string fb in rawAnalysis.FallbackQueries) AddFallback(fb);

        return new BilibiliCleanedTitle(
            RawTitle: raw,
            CleanedQuery: finalQuery,
            FallbackQueries: fallbacks.Take(5).ToArray(),
            ExtractedSpecs: rawAnalysis.ExtractedSpecs);
    }

    private static string StripBoundaryBiliNoise(string text)
    {
        string s = text.Trim();
        for (int i = 0; i < 3; i++)
        {
            string next = LeadingTrailingNoisePattern.Replace(s, "").Trim();
            next = TrailingNoisePattern.Replace(next, "").Trim();
            if (next.Length == 0 || next == s) break;
            s = next;
        }
        return s;
    }

    internal static bool IsPureBiliNoise(string segment)
    {
        string residual = BiliNoisePhrasePattern.Replace(segment, "");
        residual = Regex.Replace(residual, @"[\s【】\[\]（）\(\)《》〈〉「」『』<>|｜丨\-—_~～!！?？.,，。:：;；/\\·•+＋&＆#]+", "");
        return residual.Length == 0;
    }
}

internal static class BilibiliHarvestMatcher
{
    public const float HighConfidenceVisualThreshold = 0.78f;
    public const float FakeCloudVisualBypassThreshold = 0.65f;
    public const float NeedsReviewVisualThreshold = 0.55f;

    private const ulong WallpaperEngineAppId = 431960UL;
    private const ulong MinWorkshopId = 100_000_000UL;
    private const ulong MaxWorkshopId = 99_999_999_999UL;

    // Positive wallpaper-share indicators (wallpaper-specific; excludes generic Steam game-mod Workshop links)
    private static readonly Regex StrongWallpaperIndicatorPattern = new(
        @"(?:Wallpaper\s*Engine|小红车|壁纸引擎|动态壁纸|静态壁纸|壁纸分享|壁纸推荐|壁纸合集|电脑壁纸|桌面壁纸|超清壁纸|高清壁纸|护眼壁纸|AI\s*壁纸|壁纸\s*ID|壁纸编号|WE\s*ID|Live\s*Wallpaper|Animated\s*Wallpaper|Desktop\s*Wallpaper|Steam\s*壁纸|4K\s*壁纸|2K\s*壁纸)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex WallpaperKeywordPattern = new(
        @"(?:壁纸|Wallpaper|小红车)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Non-Wallpaper-Engine Steam game mod indicators (e.g. Project Zomboid 僵毁模组, RimWorld, L4D2, etc.)
    private static readonly Regex NonWallpaperGameModPattern = new(
        @"(?:模组|(?<![A-Za-z])mods?(?![A-Za-z])|僵毁|僵尸毁灭工程|Project\s*Zomboid|环世界|RimWorld|饥荒|Don'?t\s*Starve|求生之路|Left\s*4\s*Dead|L4D2|都市天际线|Cities\s*Skylines|钢铁雄心|HOI4|文明6|欧陆风云|十字军之王|Garry'?s\s*Mod|GMod|泰拉瑞亚|Terraria|我的世界|Minecraft|上古卷轴|辐射4|博德之门|整合包|汉化补丁|材质包|插件推荐)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Non-wallpaper noise videos (never classify as wallpaper unless StrongWallpaperIndicatorPattern matched)
    private static readonly Regex NonWallpaperNegativePattern = new(
        @"(?:ASMR|助眠|舔耳|掏耳|采耳|音声|耳かき|口腔音|抓挠麦克风|耳部按摩|催眠|探店|开箱|测评|Vlog|鬼畜|相声|小品|脱口秀|刑法|考研|英语听力|教程|教学|全流程攻略|Boss战|无伤通关|解说|番剧杂谈|电影解说|直播录像|切片|AMV|MAD|MMD|手书|翻唱|演奏|电台|播客)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Multi-wallpaper compilation / showcase indicators
    private static readonly Regex CompilationPattern = new(
        @"(?:壁纸合集|动态壁纸合集|推荐合集|精选合集|壁纸推荐合集|壁纸盘点|壁纸汇总|壁纸精选集|壁纸大全|年度壁纸|精选\s*\d+\s*[张款个套期]|推荐\s*\d+\s*[张款个套]|分享\s*\d+\s*[张款个套]|盘点\s*\d*\s*[张款个套]?|\d+\s*[张款个套]\s*(?:超清|高清|4K|2K|神仙|绝美|动态|静态|护眼|热门)?\s*壁纸|Top\s*\d+|个人艺术创作集|个人作品展示集|作品展示集|个人作品集|艺术创作集|合集|合辑|盘点|精选提示词展示|提示词展示)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Tier 1: Direct Workshop ID extraction
    private static readonly Regex BilibiliNoiseUrlPattern = new(
        @"https?://(?:www\.|m\.|space\.|live\.|t\.)?(?:bilibili\.com|b23\.tv)/\S*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PixivNoiseUrlPattern = new(
        @"https?://(?:www\.|touch\.)?pixiv\.net/\S*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex NoiseIdPrefixPattern = new(
        @"(?<![A-Za-z0-9])(?:BV[0-9A-Za-z]{8,12}|av\d{5,12}|(?:UID|uid|QQ群?|企鹅群|交流群|粉丝群|群号|微信|VX|手机|电话|商务|合作)\s*[:：#是为]?\s*\d{5,15})(?![A-Za-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Excludes Pixiv / artwork / artist IDs (e.g. "原画p站坐标：作品id：148521465", "pid: 148521465", "画师id: ...")
    // Uses [ \t] instead of \s so it never crosses line boundaries into a Workshop ID on the next line.
    private static readonly Regex PixivNoiseIdPattern = new(
        @"(?:pixiv|p站|(?<![A-Za-z])pid|画师|原画|作品[ \t]*id|插画[ \t]*id|图源)(?:[ \t]*(?:p站|pixiv|坐标|主页|作品|插画|画师|作者|链接|号|uid|pid|id))*[ \t]*[:：#是为=]?[ \t]*(?:(?:p站|pixiv|坐标|主页|作品|插画|画师|作者|uid|pid|id)[ \t]*[:：#是为=]?[ \t]*)*\d{5,15}(?:[ \t,，、/|+&]+\d{5,15})*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PixivContextIndicatorPattern = new(
        @"(?:p站|pixiv|(?<![A-Za-z])pid(?![A-Za-z])|画师|原画|作品\s*id|插画\s*id)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ExplicitWorkshopUrlPattern = new(
        @"(?:steamcommunity\.com/(?:sharedfiles|workshop)/filedetails/\?[^\s""'<>]*?\bid=|steam://url/CommunityFilePage/|workshop:)(\d{8,11})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Captures one or more 8-11 digit IDs after an explicit Workshop ID label (e.g. "工坊ID：3262683806、3262683807")
    private static readonly Regex ExplicitLabeledIdBlockPattern = new(
        @"(?:工坊\s*ID|创意工坊\s*ID|壁纸\s*ID|WE\s*ID|Workshop\s*ID|Steam\s*ID|小红车\s*ID|工坊编号|壁纸编号|工坊号|搜\s*ID|搜索\s*ID|Steam\s*搜|小红车搜|(?<![A-Za-z0-9]|作品|插画|原画|画师|作者|用户|账号|房间|直播|群|P站|p站|图源)ID)\s*[:：#是为]?\s*((?:\d{8,11})(?:[\s,，、/|+&]+\d{8,11})*)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Bare9To10DigitPattern = new(
        @"(?<![\dA-Za-z_xX×.-])(\d{9,10})(?![\dA-Za-z_xX×.-])",
        RegexOptions.Compiled);

    private static readonly Regex WorkshopContextLinePattern = new(
        @"(?:工坊|小红车|Wallpaper|Steam|WE|壁纸|自取|编号|代码|搜索)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DateLikePattern = new(
        @"\b(?:19|20)\d{2}[-./]?\d{2}[-./]?\d{2}\b",
        RegexOptions.Compiled);

    // Fake / Cloud-only share detection
    private static readonly Regex CloudDriveUrlPattern = new(
        @"(?:https?://)?(?:[A-Za-z0-9-]+\.)*(?:pan\.quark\.cn|pan\.baidu\.com|123pan\.com|123pan\.cn|123684\.com|123865\.com|alipan\.com|aliyundrive\.com|lanzou[a-z]?\.com|lanzoui\.com|lanzoux\.com|lanzouy\.com|pan\.xunlei\.com|cloud\.189\.cn)(?:/[^\s""'<>）\)】\]，。！？；、]*)?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CloudBaitKeywordPattern = new(
        @"(?:夸克网盘|夸克自取|夸克分享|夸克链接|夸夸|百度网盘|百度云|度盘|阿里云盘|蓝奏云|123网盘|123云盘|迅雷云盘|迅雷网盘|迅雷分享|迅雷自取|私信领|私信获取|私信自取|私信发|私信踢|公众号领|公众号自取|公众号回复|关注公众号|搜公众号|VX公众号|微信公众号|群文件|进群领|加群领|粉丝群领|Q群自取|QQ群领|网盘自取|网盘领取|网盘链接|提取码|夸克搜|关注后私信|爱发电自取)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LeadingThePattern = new(
        @"^the\s+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool HasWallpaperKeywordContext(BilibiliVideoItem video)
    {
        ArgumentNullException.ThrowIfNull(video);
        string title = video.Title ?? "";
        string desc = video.Description ?? "";
        string pinned = video.PinnedComment ?? "";
        string tagsJoined = video.Tags is { Length: > 0 } ? string.Join(" ", video.Tags) : "";
        string owner = video.OwnerName ?? "";
        string combinedAll = $"{title}\n{desc}\n{pinned}\n{tagsJoined}\n{owner}";
        return StrongWallpaperIndicatorPattern.IsMatch(combinedAll)
            || WallpaperKeywordPattern.IsMatch(combinedAll);
    }

    /// <summary>
    /// Classifies whether a Bilibili video is a genuine single wallpaper share, a multi-wallpaper compilation,
    /// or an ordinary non-wallpaper video (which must NEVER be subscribed or deleted).
    /// </summary>
    public static BilibiliVideoClassification ClassifyVideoSource(BilibiliVideoItem video)
    {
        ArgumentNullException.ThrowIfNull(video);

        var idExtraction = ExtractDirectWorkshopIds(video);
        string title = video.Title ?? "";
        string desc = video.Description ?? "";
        string pinned = video.PinnedComment ?? "";
        string tagsJoined = video.Tags is { Length: > 0 } ? string.Join(" ", video.Tags) : "";
        string owner = video.OwnerName ?? "";
        string combinedAll = $"{title}\n{desc}\n{pinned}\n{tagsJoined}\n{owner}";

        bool hasStrongWallpaper = StrongWallpaperIndicatorPattern.IsMatch(combinedAll);
        bool hasWallpaperKeyword = hasStrongWallpaper || WallpaperKeywordPattern.IsMatch(combinedAll);

        // Guard 1: Non-Wallpaper-Engine Steam game mods (e.g. Project Zomboid 僵毁模组) without wallpaper keywords
        // must be ignored even if they contain a steamcommunity.com/sharedfiles URL or "创意工坊".
        if (!hasWallpaperKeyword && NonWallpaperGameModPattern.IsMatch(combinedAll))
            return BilibiliVideoClassification.IgnoredNonWallpaper;

        // Guard 2: Non-wallpaper content (ASMR, tutorials, vlogs, etc.) with no strong wallpaper indicator -> IgnoredNonWallpaper
        if (!hasStrongWallpaper)
        {
            if (NonWallpaperNegativePattern.IsMatch(title))
                return BilibiliVideoClassification.IgnoredNonWallpaper;

            if (!hasWallpaperKeyword && !idExtraction.HasExplicitId)
                return BilibiliVideoClassification.IgnoredNonWallpaper;
        }

        // Compilation detection: if title indicates a compilation/collection/ranking AND description+pinned comment
        // do NOT supply multiple explicit Workshop IDs, flag as SuspectedCompilation (auto-cleanup unchecked!).
        bool looksLikeCompilation = CompilationPattern.IsMatch(title);
        if (looksLikeCompilation && idExtraction.ExplicitIds.Length < 2)
            return BilibiliVideoClassification.SuspectedCompilation;

        return BilibiliVideoClassification.GenuineSingleWallpaper;
    }

    /// <summary>
    /// Tier 1: Extracts explicit Steam Workshop URLs, labeled Workshop IDs (including multi-ID lists),
    /// and contextual bare 9-10 digit IDs from description, pinned comment, and title while strictly
    /// ignoring Bilibili BV/av, UID, QQ group numbers, dates, and resolutions.
    /// </summary>
    public static DirectWorkshopIdExtraction ExtractDirectWorkshopIds(BilibiliVideoItem video)
    {
        ArgumentNullException.ThrowIfNull(video);
        return ExtractDirectWorkshopIdsFromTexts(video.Description, video.PinnedComment, video.Title);
    }

    public static DirectWorkshopIdExtraction ExtractDirectWorkshopIdsFromTexts(params string?[] texts)
    {
        var explicitIds = new List<ulong>();
        var explicitSeen = new HashSet<ulong>();
        var contextualIds = new List<ulong>();
        var contextualSeen = new HashSet<ulong>();

        foreach (string? raw in texts)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;

            // 1. Explicit Workshop URLs (highest precision)
            foreach (Match m in ExplicitWorkshopUrlPattern.Matches(raw))
            {
                if (TryParseValidWorkshopId(m.Groups[1].Value, out ulong id) && explicitSeen.Add(id))
                    explicitIds.Add(id);
            }

            // Strip Bilibili/Pixiv URLs, BV/av, UID, QQ groups, Pixiv/artwork IDs, and dates before labeled/contextual extraction
            string sanitized = BilibiliNoiseUrlPattern.Replace(raw, " ");
            sanitized = PixivNoiseUrlPattern.Replace(sanitized, " ");
            sanitized = NoiseIdPrefixPattern.Replace(sanitized, " ");
            sanitized = PixivNoiseIdPattern.Replace(sanitized, " ");
            sanitized = DateLikePattern.Replace(sanitized, " ");

            // 2. Explicitly labeled IDs (supports single and multi-ID lists after one label)
            foreach (Match m in ExplicitLabeledIdBlockPattern.Matches(sanitized))
            {
                foreach (Match dm in Regex.Matches(m.Groups[1].Value, @"\d{8,11}"))
                {
                    if (TryParseValidWorkshopId(dm.Value, out ulong id) && explicitSeen.Add(id))
                        explicitIds.Add(id);
                }
            }

            // 3. Contextual bare 9-10 digit Workshop IDs on lines that mention Workshop/WE/Steam/壁纸
            string noUrls = Regex.Replace(sanitized, @"(?:https?://|steam://)\S+", " ", RegexOptions.IgnoreCase);
            foreach (string line in noUrls.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (!WorkshopContextLinePattern.IsMatch(line)) continue;
                foreach (Match m in Bare9To10DigitPattern.Matches(line))
                {
                    // Skip bare IDs near Pixiv / artwork / artist markers on the same line
                    int winStart = Math.Max(0, m.Index - 32);
                    string prefixWindow = line[winStart..m.Index];
                    if (PixivContextIndicatorPattern.IsMatch(prefixWindow))
                        continue;

                    if (TryParseValidWorkshopId(m.Groups[1].Value, out ulong id)
                        && !explicitSeen.Contains(id)
                        && contextualSeen.Add(id))
                    {
                        contextualIds.Add(id);
                    }
                }
            }
        }

        return new DirectWorkshopIdExtraction(
            ExplicitIds: explicitIds.ToArray(),
            ContextualBareIds: contextualIds.ToArray(),
            HasExplicitId: explicitIds.Count > 0);
    }

    /// <summary>
    /// Detects cloud-drive / off-platform bait links and phrases (Quark, Baidu, 123pan, Alipan, Lanzou,
    /// DM/WeChat Official Account/QQ group file bait) across description, pinned comment, and title.
    /// </summary>
    public static BilibiliFakeShareAssessment DetectFakeOrCloudShare(BilibiliVideoItem video)
    {
        ArgumentNullException.ThrowIfNull(video);
        return DetectFakeOrCloudShareFromTexts(video.Description, video.PinnedComment, video.Title);
    }

    public static BilibiliFakeShareAssessment DetectFakeOrCloudShareFromTexts(params string?[] texts)
    {
        var links = new List<string>();
        var linkSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var keywords = new List<string>();
        var keywordSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string? text in texts)
        {
            if (string.IsNullOrWhiteSpace(text)) continue;

            foreach (Match m in CloudDriveUrlPattern.Matches(text))
            {
                string rawLink = m.Value.Trim().TrimEnd('.', ',', ';', ')', ']', '}', '。', '，', '！', '？', '；', '、');
                if (rawLink.Length == 0) continue;
                string normalizedLink = rawLink.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    || rawLink.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                    ? rawLink
                    : "https://" + rawLink;

                if (Uri.TryCreate(normalizedLink, UriKind.Absolute, out var uri)
                    && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
                    && linkSeen.Add(normalizedLink))
                {
                    links.Add(normalizedLink);
                }
            }

            foreach (Match m in CloudBaitKeywordPattern.Matches(text))
            {
                string kw = m.Value.Trim();
                if (kw.Length > 0 && keywordSeen.Add(kw))
                    keywords.Add(kw);
            }
        }

        bool hasCloudBait = links.Count > 0 || keywords.Count > 0;
        string? reason = null;
        if (hasCloudBait)
        {
            var parts = new List<string>();
            if (links.Count > 0) parts.Add($"检测到 {links.Count} 个网盘链接");
            if (keywords.Count > 0) parts.Add($"命中引流词：{string.Join("、", keywords.Take(3))}");
            reason = string.Join("；", parts);
        }

        return new BilibiliFakeShareAssessment(
            HasCloudBait: hasCloudBait,
            CloudLinks: links.ToArray(),
            MatchedKeywords: keywords.ToArray(),
            Reason: reason);
    }

    /// <summary>
    /// Tier 3: Cross-matches the video title &amp; tags against WallArchivist's ClassificationRules
    /// (works &amp; characters Chinese &lt;-&gt; English/Japanese aliases) to generate compact supplementary
    /// queries so renamed Workshop uploads are still recalled.
    /// </summary>
    public static string[] BuildAliasExpandedQueries(
        string? rawTitle,
        string? cleanedTitle,
        IEnumerable<string>? tags,
        ClassificationRules? rules,
        IEnumerable<string>? alreadyTriedQueries = null,
        int maxQueries = 5)
    {
        if (rules?.Works is not { Length: > 0 } works || maxQueries <= 0)
            return [];

        string combinedSource = string.Join(" ",
            new[] { rawTitle, cleanedTitle }
                .Concat(tags ?? [])
                .Where(s => !string.IsNullOrWhiteSpace(s)));
        string normalizedSource = TextKey.Normalize(combinedSource);
        if (normalizedSource.Length == 0)
            return [];

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(cleanedTitle)) seen.Add(cleanedTitle.Trim());
        if (alreadyTriedQueries is not null)
        {
            foreach (string q in alreadyTriedQueries)
            {
                if (!string.IsNullOrWhiteSpace(q)) seen.Add(q.Trim());
            }
        }

        var matchedWorks = new List<WorkRule>();
        var matchedCharacters = new List<(WorkRule Work, CharacterRule Character, bool MatchedOnCjk)>();

        foreach (var work in works)
        {
            bool workMatched = MatchesRule(normalizedSource, work.Name, work.Aliases, wholeWords: false, out _);
            if (workMatched) matchedWorks.Add(work);

            if (work.Characters is not { Length: > 0 }) continue;
            foreach (var ch in work.Characters)
            {
                if (ch.RequiresWork && !workMatched) continue;
                if (MatchesRule(normalizedSource, ch.Name, ch.Aliases, ch.MatchWholeWords, out bool matchedCjk))
                {
                    matchedCharacters.Add((work, ch, matchedCjk));
                }
            }
        }

        var queries = new List<string>();
        void TryAdd(string? q)
        {
            string trimmed = Regex.Replace((q ?? "").Trim(), @"\s{2,}", " ");
            if (trimmed.Length < 2) return;
            if (BilibiliTitleCleaner.IsPureBiliNoise(trimmed)) return;
            if (seen.Add(trimmed) && queries.Count < maxQueries)
                queries.Add(trimmed);
        }

        // Priority 1: Matched character canonical name & cross-language aliases (highest recall for renamed Workshop items)
        foreach (var (work, ch, matchedCjk) in matchedCharacters)
        {
            var allNames = EnumerateTerms(ch.Name, ch.Aliases).ToList();
            // Always add the canonical character name compactly (in case Bilibili title had extra poetic fluff)
            TryAdd(ch.Name);

            // Prioritize opposite-script aliases first (e.g. CJK title "守岸人" -> English "Shorekeeper")
            foreach (string term in allNames)
            {
                bool isCjk = ContainsCjk(term);
                if (isCjk != matchedCjk)
                {
                    TryAdd(term);
                    string withoutThe = LeadingThePattern.Replace(term, "").Trim();
                    if (!string.Equals(withoutThe, term, StringComparison.OrdinalIgnoreCase) && withoutThe.Length >= 3)
                        TryAdd(withoutThe);
                }
            }

            // Also try Work alias + Character alias pairing (e.g. "Wuthering Waves Shorekeeper")
            string? workOpposite = EnumerateTerms(work.Name, work.Aliases)
                .FirstOrDefault(t => ContainsCjk(t) != matchedCjk && t.Length >= 3);
            string? charOpposite = allNames
                .FirstOrDefault(t => ContainsCjk(t) != matchedCjk && t.Length >= 2);
            if (workOpposite is not null && charOpposite is not null)
            {
                string compactChar = LeadingThePattern.Replace(charOpposite, "").Trim();
                TryAdd($"{workOpposite} {(compactChar.Length >= 2 ? compactChar : charOpposite)}");
            }

            // Remaining same-script aliases (e.g. alternate transliterations)
            foreach (string term in allNames)
                TryAdd(term);

            if (queries.Count >= maxQueries) break;
        }

        // Priority 2: If no character matched (or slots remain), expand matched work cross-language aliases
        if (queries.Count < maxQueries && matchedWorks.Count > 0)
        {
            bool sourceHasCjk = ContainsCjk(combinedSource);
            foreach (var work in matchedWorks)
            {
                foreach (string term in EnumerateTerms(work.Name, work.Aliases))
                {
                    if (ContainsCjk(term) != sourceHasCjk && term.Length >= 3)
                        TryAdd(term);
                }
                if (queries.Count >= maxQueries) break;
            }
        }

        return queries.ToArray();
    }

    public static bool IsVisualHighConfidence(IReadOnlyList<RankedCandidateResult> rankedCandidates)
    {
        if (rankedCandidates.Count == 0) return false;
        var top1 = rankedCandidates[0];
        var top2 = rankedCandidates.Count > 1 ? rankedCandidates[1] : null;
        float bestVisual = top1.VisualScore ?? 0f;

        bool passedVisualHigh = bestVisual >= HighConfidenceVisualThreshold || top1.PassedSimilarMatcher;
        bool clearWinner = top2 is null
            || (top1.CombinedScore - top2.CombinedScore) >= 0.06f
            || (bestVisual - (top2.VisualScore ?? 0f)) >= 0.08f
            || (top1.PassedSimilarMatcher && !top2.PassedSimilarMatcher);

        return passedVisualHigh && clearWinner && !top1.HasTitleConflict;
    }

    /// <summary>
    /// Assigns the final harvest bucket for a video given its source classification, direct IDs,
    /// fake/cloud-share assessment, top visual-ranked candidates, and local ownership check.
    /// </summary>
    public static BilibiliHarvestBucket ClassifyHarvestBucket(
        BilibiliVideoClassification videoClass,
        IReadOnlyList<WorkshopRemoteItem> directResolvedItems,
        BilibiliFakeShareAssessment fakeAssessment,
        IReadOnlyList<RankedCandidateResult> rankedCandidates,
        Func<WorkshopRemoteItem, bool> isAlreadyOwned)
    {
        if (videoClass == BilibiliVideoClassification.IgnoredNonWallpaper)
            return BilibiliHarvestBucket.IgnoredNonWallpaper;

        if (videoClass == BilibiliVideoClassification.SuspectedCompilation && directResolvedItems.Count < 2)
            return BilibiliHarvestBucket.SuspectedCompilation;

        // Tier 1 explicit Direct Workshop IDs -> 100% confidence (or AlreadyOwned if all resolved IDs are already owned)
        if (directResolvedItems.Count > 0)
        {
            bool allOwned = directResolvedItems.All(isAlreadyOwned);
            return allOwned ? BilibiliHarvestBucket.AlreadyOwned : BilibiliHarvestBucket.HighConfidence;
        }

        var top1 = rankedCandidates.Count > 0 ? rankedCandidates[0] : null;
        float bestVisual = top1?.VisualScore ?? 0f;

        if (top1 is not null && IsVisualHighConfidence(rankedCandidates))
        {
            return isAlreadyOwned(top1.Item)
                ? BilibiliHarvestBucket.AlreadyOwned
                : BilibiliHarvestBucket.HighConfidence;
        }

        // Fake / Cloud-only share detector: no explicit Workshop ID + cloud bait + visual score < 0.65
        if (fakeAssessment.HasCloudBait && bestVisual < FakeCloudVisualBypassThreshold)
            return BilibiliHarvestBucket.SuspectedFakeCloudOnly;

        if (top1 is not null && (bestVisual >= NeedsReviewVisualThreshold || top1.PassedSimilarMatcher))
            return BilibiliHarvestBucket.NeedsReview;

        return BilibiliHarvestBucket.Unmatched;
    }

    private static bool TryParseValidWorkshopId(string digits, out ulong id)
    {
        if (ulong.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out id)
            && id >= MinWorkshopId
            && id <= MaxWorkshopId
            && id != WallpaperEngineAppId)
        {
            return true;
        }
        id = 0;
        return false;
    }

    private static bool MatchesRule(
        string normalizedSource,
        string name,
        string[]? aliases,
        bool wholeWords,
        out bool matchedOnCjk)
    {
        matchedOnCjk = false;
        foreach (string term in EnumerateTerms(name, aliases))
        {
            string norm = TextKey.Normalize(term);
            if (norm.Length < 2) continue;
            if (TextKey.ContainsTerm(normalizedSource, norm, wholeWords))
            {
                matchedOnCjk = ContainsCjk(term);
                return true;
            }
        }
        return false;
    }

    private static IEnumerable<string> EnumerateTerms(string name, string[]? aliases)
    {
        if (!string.IsNullOrWhiteSpace(name))
            yield return name.Trim();
        if (aliases is not null)
        {
            foreach (string a in aliases)
            {
                if (!string.IsNullOrWhiteSpace(a))
                    yield return a.Trim();
            }
        }
    }

    private static bool ContainsCjk(string text)
    {
        foreach (char c in text)
        {
            if ((c >= '\u4E00' && c <= '\u9FFF')
                || (c >= '\u3400' && c <= '\u4DBF')
                || (c >= '\u3040' && c <= '\u30FF'))
                return true;
        }
        return false;
    }
}
