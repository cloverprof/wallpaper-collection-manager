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

internal static partial class BilibiliTitleCleaner
{
    private static readonly Regex HashtagPattern = new(
        @"#[^#\s]{1,30}#?",
        RegexOptions.Compiled);

    private static readonly Regex VerticalBarSplitPattern = new(
        @"\s*[｜|丨︱│┃¦]\s*",
        RegexOptions.Compiled);

    private static readonly Regex BiliNoisePhrasePattern = new(
        @"(?:Wallpaper\s*Engine|Wallpaper|小红车|壁纸引擎|AI\s*动态壁纸|AI\s*静态壁纸|动态壁纸分享|动态壁纸推荐|静态壁纸分享|动态壁纸|静态壁纸|视频壁纸|车机壁纸|桌面美化|动态桌面|AI\s*壁纸|AI\s*绘制|AI\s*生成|AI\s*重绘|AI\s*制作|AI\s*修复|AI\s*补帧|AI\s*超分|电脑壁纸|桌面壁纸|超清壁纸|高清壁纸|护眼壁纸|神仙壁纸|绝美壁纸|精品壁纸|壁纸收藏|壁纸分享|壁纸推荐|壁纸自取|壁纸|创意工坊|工坊同名|工坊自取|置顶自取|评论区自取|简介自取|免费自取|免费分享|免费白嫖|可白嫖|白嫖|免费|自制分享|自制|搬运|补档|必看|强烈推荐|求三连|一键三连|无水印|原画质|原画|无损|极清|超高清|超清|高清|蓝光|丝滑|音频响应|可交互|互动壁纸|Live\s*2D\s*待机动画|Live\s*2D|待机动画|动态立绘|纯代码音乐律动?|纯代码渲染|代码渲染|[248]K\s*(?:动态|静态)|[248]K\s*\d{2,3}\s*(?:fps|帧|Hz)?|[248]K|1080[Pp]|1440[Pp]|2160[Pp]|UHD|HDR|ULTRA\s*HD|Hi-?Res|\d{2,3}\s*kHz|FLAC|\d{2,3}\s*(?:fps|帧|Hz)|Live\s*Wallpaper|Animated\s*Wallpaper|Desktop\s*Wallpaper|(?<![A-Za-z])(?:Krea\s*\d*(?:\.\d+)?|minimax\s*h?\d*(?:\.\d+)?|Topaz(?:\s*星光\s*[\d.]*)?|ChatGPT|Codex|Sora\s*\d*|Midjourney|ComfyUI|Runway|Kling|Vidu|PixVerse)(?![A-Za-z])|Topaz\s*星光\s*[\d.]*|星光\s*2\.\d+|即梦\s*AI|可灵\s*AI|海螺\s*AI)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BracketSegmentPattern = new(
        @"([【\[（\(『「])([^】\]）\)』」]{1,64})([】\]）\)』」])",
        RegexOptions.Compiled);

    private static readonly Regex MidStringNoisePattern = new(
        @"(?:(?<=^|[\s_\-—/\\])(?:AI\s*动态壁纸|AI\s*静态壁纸|动态壁纸分享|动态壁纸推荐|动态壁纸|静态壁纸|视频壁纸|自制动态壁纸|自制静态壁纸|自制分享|自制|补档|壁纸推荐|壁纸分享|Wallpaper\s*Engine|Wallpaper|小红车|壁纸引擎|[248]k\s*(?:动态|静态)|4k\s*60\s*帧|4k\s*120\s*帧|[248]k\s*\d{2,3}\s*(?:fps|帧|Hz)|[248]k|1080[Pp]|1440[Pp]|2160[Pp]|\d{2,3}\s*(?:fps|帧|Hz)|HDR|Hi-?Res|\d{2,3}\s*kHz|(?<![A-Za-z])(?:Krea\s*\d*(?:\.\d+)?|minimax\s*h?\d*(?:\.\d+)?|Topaz(?:\s*星光\s*[\d.]*)?|ChatGPT|Codex)(?![A-Za-z]))(?=$|[\s_\-—/\\!！~～，,。]))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TrailingCtaClausePattern = new(
        @"(?:[\s,，。!！~～\-—·•]*(?:评论区自取|置顶自取|简介自取|工坊自取|工坊同名|和?原视频都在动态置顶|都在动态置顶|适合当壁纸(?:[，,]\s*原图放在评论区)?|原图放在评论区|原图在评论区|原图评论区自取|壁纸推荐|壁纸分享|自制动态壁纸|自制静态壁纸|自制|补档|求三连|一键三连|动态壁纸|静态壁纸|壁纸)[\s!！~～]*)+$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LeadingTrailingNoisePattern = new(
        @"^(?:[\s_!！。，,·•\-—~～|｜丨︱│┃¦/\\:：]*(?:免费|自制动态壁纸|自制静态壁纸|自制|搬运|补档|必看|小红车|壁纸引擎|AI\s*动态壁纸|AI\s*壁纸|超高清|超清|高清|无水印|[248]K\s*(?:动态|静态)|4K\s*60帧|4K\s*120帧|4K|2K|8K|60帧|120帧|144帧|240帧|HDR|Hi-?Res|\d{2,3}\s*kHz|Wallpaper\s*Engine|Wallpaper|动态壁纸|静态壁纸|视频壁纸|Live\s*2D\s*待机动画|Live\s*2D|待机动画|动态立绘|(?<![A-Za-z])(?:Krea\s*\d*(?:\.\d+)?|minimax\s*h?\d*(?:\.\d+)?|Topaz(?:\s*星光\s*[\d.]*)?|ChatGPT|Codex)(?![A-Za-z]))[\s_!！。，,·•\-—~～|｜丨︱│┃¦/\\:：]*)+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TrailingNoisePattern = new(
        @"(?:[\s_!！。，,·•\-—~～|｜丨︱│┃¦/\\:：]*(?:免费|自制动态壁纸|自制静态壁纸|自制|搬运|补档|必看|小红车|壁纸引擎|AI\s*动态壁纸|AI\s*壁纸|超高清|超清|高清|无水印|求三连|一键三连|置顶自取|评论区自取|简介自取|工坊自取|工坊同名|免费分享|壁纸分享|壁纸推荐|动态壁纸|静态壁纸|视频壁纸|壁纸|[248]K\s*(?:动态|静态)|4K\s*60帧|4K\s*120帧|4K|2K|8K|60帧|120帧|144帧|240帧|HDR|Hi-?Res|\d{2,3}\s*kHz|Wallpaper\s*Engine|Wallpaper|Live\s*2D\s*待机动画|Live\s*2D|待机动画|动态立绘|(?<![A-Za-z])(?:Krea\s*\d*(?:\.\d+)?|minimax\s*h?\d*(?:\.\d+)?|Topaz(?:\s*星光\s*[\d.]*)?|ChatGPT|Codex)(?![A-Za-z]))[\s_!！~～]*)+$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly char[] ClauseTrimChars =
        [' ', '｜', '|', '丨', '︱', '│', '┃', '¦', '!', '！', '·', '•', '/', '\\', '-', '—', '：', ':', '~', '～', '_', '，', ',', '“', '”', '"', '\''];

    public static BilibiliCleanedTitle Clean(string? rawTitle)
    {
        string raw = (rawTitle ?? "").Trim();
        if (raw.Length == 0)
            return new BilibiliCleanedTitle("", "", [], []);

        // 1. Strip #hashtags first (Bilibili titles often append #动态壁纸 #WallpaperEngine)
        string working = HashtagPattern.Replace(raw, " ");

        // 2. Drop pure Bilibili clickbait/noise brackets (including 『』 and 「」!) and clean mixed brackets
        working = BracketSegmentPattern.Replace(working, match =>
        {
            string inner = match.Groups[2].Value.Trim();
            if (inner.Length == 0 || IsPureBiliNoise(inner))
                return " ";
            // Remove leading/trailing/mid noise words inside mixed brackets like 【鸣潮动态壁纸】 -> 鸣潮, [krea2_动态壁纸] -> ""
            string strippedInner = StripBoundaryBiliNoise(inner);
            strippedInner = MidStringNoisePattern.Replace(strippedInner, " ").Trim(ClauseTrimChars);
            if (strippedInner.Length == 0 || IsPureBiliNoise(strippedInner))
                return " ";
            char open = match.Groups[1].Value[0];
            return open is '【' or '[' or '『' or '「' ? $" {strippedInner} " : match.Value;
        });

        // 3. Strip leading/trailing/mid-string Bilibili noise phrases outside brackets on each vertical-bar clause
        //    Includes U+FE31 ︱, │, ┃, ¦ so 27+ vertical-bar Bilibili titles never leak bar characters!
        string[] clauses = VerticalBarSplitPattern.Split(working);
        var kept = new List<string>(clauses.Length);
        foreach (string clause in clauses)
        {
            string c = clause.Trim();
            if (c.Length == 0 || IsPureBiliNoise(c)) continue;
            c = TrailingCtaClausePattern.Replace(c, "").Trim();
            c = MidStringNoisePattern.Replace(c, " ");
            c = StripBoundaryBiliNoise(c);
            c = TrailingCtaClausePattern.Replace(c, "").Trim();
            c = MultiSpaceRegex().Replace(c, " ").Trim(ClauseTrimChars);
            if (c.Length > 0 && !IsPureBiliNoise(c))
                kept.Add(c);
        }

        // Preserve meaningful spaces between character & subtitle (NEVER collapse CJK spaces on digital Bilibili titles!)
        string preCleaned = MultiSpaceRegex().Replace(string.Join(" ", kept), " ").Trim();
        preCleaned = TrailingCtaClausePattern.Replace(preCleaned, "").Trim(ClauseTrimChars);
        if (preCleaned.Length == 0)
            preCleaned = raw;

        // 4. Reuse ScreenshotTitleCleaner for spec extraction & supplemental fallback candidates
        var rawAnalysis = ScreenshotTitleCleaner.Analyze(raw);
        var cleanAnalysis = ScreenshotTitleCleaner.Analyze(preCleaned);

        string finalQuery = preCleaned;

        var fallbacks = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { finalQuery };
        void AddFallback(string? q)
        {
            string trimmed = MultiSpaceRegex().Replace((q ?? "").Trim(), " ").Trim(ClauseTrimChars);
            if (trimmed.Length >= 2 && !IsPureBiliNoise(trimmed) && seen.Add(trimmed))
                fallbacks.Add(trimmed);
        }

        // Clause-level fallbacks (e.g. "鸣潮 清宵 枫落剑冢" -> "清宵 枫落剑冢", "鸣潮 守岸人" -> "守岸人", "天气越来越冷了呢 -- 安和昂" -> "天气越来越冷了呢")
        string[] spaceTokens = finalQuery.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (spaceTokens.Length >= 3)
            AddFallback(string.Join(" ", spaceTokens.Skip(1)));
        else if (spaceTokens.Length == 2 && spaceTokens[1].Length >= 2)
            AddFallback(spaceTokens[1]);

        if (kept.Count >= 2)
        {
            if (kept.Count >= 3)
                AddFallback(string.Join(" ", kept.Skip(1)));
            foreach (string clause in kept.OrderByDescending(k => k.Length))
                AddFallback(clause);
        }

        // Dash / double-dash split fallbacks (e.g. "与你共享蔚蓝晴空 -- 22 33" -> "与你共享蔚蓝晴空", "流萤-携漫天星光而来" -> "携漫天星光而来")
        string[] dashParts = DashSplitRegex().Split(finalQuery);
        if (dashParts.Length >= 2)
        {
            foreach (string part in dashParts.OrderByDescending(p => p.Length))
                AddFallback(part);
        }

        foreach (string fb in cleanAnalysis.FallbackQueries) AddFallback(fb);
        if (!string.Equals(cleanAnalysis.CleanedQuery, finalQuery, StringComparison.OrdinalIgnoreCase)
            && !BiliNoisePhrasePattern.IsMatch(cleanAnalysis.CleanedQuery))
        {
            AddFallback(cleanAnalysis.CleanedQuery);
        }

        return new BilibiliCleanedTitle(
            RawTitle: raw,
            CleanedQuery: finalQuery,
            FallbackQueries: fallbacks.Take(5).ToArray(),
            ExtractedSpecs: rawAnalysis.ExtractedSpecs);
    }

    private static string StripBoundaryBiliNoise(string text)
    {
        string s = text.Trim();
        for (int i = 0; i < 4; i++)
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
        residual = PureBiliPunctuationRegex().Replace(residual, "");
        return residual.Length == 0;
    }

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex MultiSpaceRegex();

    [GeneratedRegex(@"\s*(?:--|——|—|\s-\s|-)\s*")]
    private static partial Regex DashSplitRegex();

    [GeneratedRegex(@"[\s【】\[\]（）\(\)《》〈〉「」『』<>|｜丨︱│┃¦\-—_~～!！?？.,，。:：;；/\\·•+＋&＆#]+")]
    private static partial Regex PureBiliPunctuationRegex();
}

internal static partial class BilibiliHarvestMatcher
{
    public const float HighConfidenceVisualThreshold = 0.78f;
    public const float HighConfidenceVisualWithExactTitleThreshold = 0.68f;
    public const float FakeCloudVisualBypassThreshold = 0.65f;
    public const float NeedsReviewVisualThreshold = 0.55f;

    private const ulong WallpaperEngineAppId = 431960UL;
    private const ulong MinWorkshopId = 100_000_000UL;
    private const ulong MaxWorkshopId = 99_999_999_999UL;

    // Positive wallpaper-share indicators (wallpaper-specific; excludes generic Steam game-mod Workshop links)
    private static readonly Regex StrongWallpaperIndicatorPattern = new(
        @"(?:Wallpaper\s*Engine|小红车|壁纸引擎|动态壁纸|静态壁纸|视频壁纸|车机壁纸|桌面美化|动态桌面|精品壁纸|壁纸收藏|壁纸分享|壁纸推荐|壁纸合集|电脑壁纸|桌面壁纸|超清壁纸|高清壁纸|护眼壁纸|AI\s*壁纸|壁纸\s*ID|壁纸编号|WE\s*ID|Live\s*Wallpaper|Animated\s*Wallpaper|Desktop\s*Wallpaper|Steam\s*壁纸|4K\s*壁纸|2K\s*壁纸)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Motion-art / Live2D indicators (guarded by negative/mod filter + duration <= 180s -> catches BV1jQk8zMEmg with 0 FP!)
    private static readonly Regex MotionArtWallpaperIndicatorPattern = new(
        @"(?:Live\s*2D|待机动画|动态立绘|动态图)",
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

    private static readonly Regex ShortProbeExcludePattern = new(
        @"(?:(?<![A-Za-z])cos(?:play)?(?![A-Za-z])|穿搭|丝袜|白丝|黑丝|袜子|手办|漫展|直拍|CS2|CSGO|开箱|教程|评测|测评|穿搭分享|试穿|模型展示|做饭|家常菜|美食|日常记录)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SameUpVisualArtHintPattern = new(
        @"(?:[248]K|1080[Pp]|1440[Pp]|HDR|60\s*帧|120\s*帧|60\s*fps|CG|Live\s*2D|原画|立绘|插画|动图|纯享|重制|重置)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> ShortProbeAllowedCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "绘画",
        "手机游戏",
        "单机游戏",
        "网络游戏",
        "MMD·3D",
        "原创音乐",
        "翻唱",
        "MAD·AMV",
        "综合"
    };

    private static readonly Regex TagProbePositivePattern = new(
        @"(?:动态壁纸|壁纸|Wallpaper|小红车|4k壁纸|2k壁纸|Live\s*2D|精品壁纸|壁纸收藏)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TagProbeNegativePattern = new(
        @"(?:(?<![A-Za-z])cos(?:play)?(?![A-Za-z])|漫画|提示词|模组|手办|穿搭)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Multi-wallpaper compilation / showcase indicators (expanded for 系列壁纸XX, 宝藏壁纸XX, 壁纸103, 【加藤惠】篇, 牧濑红莉栖篇)
    private static readonly Regex CompilationPattern = new(
        @"(?:壁纸合集|动态壁纸合集|推荐合集|精选合集|壁纸推荐合集|壁纸盘点|壁纸汇总|壁纸精选集|壁纸大全|年度壁纸|(?:系列|宝藏|精选|神仙|热门)壁纸\s*\d+|壁纸\s*\d{3}(?!\s*[pP帧kKHz])|【[^】]{1,20}】篇|(?:[:：\s]|^)\S{2,16}篇(?=$|[\s！!，,。])|精选\s*\d+\s*[张款个套期]|推荐\s*\d+\s*[张款个套]|分享\s*\d+\s*[张款个套]|盘点\s*\d*\s*[张款个套]?|\d+\s*[张款个套]\s*(?:超清|高清|4K|2K|神仙|绝美|动态|静态|护眼|热门)?\s*壁纸|Top\s*\d+|个人艺术创作集|个人作品展示集|作品展示集|个人作品集|艺术创作集|合集|合辑|盘点|精选提示词展示|提示词展示)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex NumberedListLinePattern = new(
        @"^\s*(?:(?:\d{1,2}\s*[\.、\)）])|(?:[\(（]\d{1,2}[\)）])|[①②③④⑤⑥⑦⑧⑨⑩])\s*(.+?)\s*$",
        RegexOptions.Compiled);

    private static readonly Regex TimestampOnlyLinePattern = new(
        @"^\d{1,2}:\d{2}(?::\d{2})?(?:\s*[-~～]\s*\d{1,2}:\d{2})?$",
        RegexOptions.Compiled);

    private static readonly Regex CompilationAuthorSuffixPattern = new(
        @"\s*(?:发布|作者|UP|by|By|BY)\s*[:：]?\s*.+$",
        RegexOptions.Compiled);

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

    // Recognizes parenthetical 9-10 digit Workshop IDs on a Steam/Wallpaper Engine/创意工坊/小红车 line: e.g. "...——原创(3849239058)"
    private static readonly Regex ParentheticalWorkshopIdPattern = new(
        @"[\(（]\s*(\d{9,10})\s*[\)）]",
        RegexOptions.Compiled);

    private static readonly Regex StrongWorkshopLinePattern = new(
        @"(?:Steam|Wallpaper\s*Engine|创意工坊|小红车)",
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

    // Creator/Author hint extraction from description and UP replies (e.g. "作者：Ziyv梓雨", "steam名我有吉士先走了", "by b站 炑月烟火")
    private static readonly Regex SteamCreatorNameHintPattern = new(
        @"steam\s*(?:名|名称|昵称|账号|id|叫)?\s*[:：是为叫]?\s*([^\s,，。；;!！?？\n\r）\)】\]""'《》]{2,32})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AuthorHintPattern = new(
        @"(?:小红车|工坊|壁纸|原|steam)?\s*作者\s*[:：是为]\s*([^\s,，。；;!！?？\n\r）\)】\]""'《》]{2,32})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ByAuthorHintPattern = new(
        @"(?<![A-Za-z])by\s*(?:b站\s*)?([^\s,，。；;!！?？\n\r）\)】\]""'《》]{2,32})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> CreatorHintStopwords = new(StringComparer.OrdinalIgnoreCase)
    {
        "本人", "自制", "网络", "未知", "见水印", "见评论区", "见置顶", "侵权删", "侵删",
        "the", "myself", "me", "ai", "steam", "wallpaper", "engine", "bilibili"
    };

    // Explicit Steam/Workshop search-term hints in description / UP replies (e.g. "小红车搜 终焉之律者 可以搜到", "直接搜结线之花")
    private static readonly Regex WorkshopSearchHintPattern = new(
        @"(?:(?:小红车|创意工坊|工坊|wallpaper(?:\s*engine)?|steam|直接)\s*(?:搜|搜索|查|找)\s*[:：""'“「『《【]?\s*)([^\s,，。；;!！?？\n\r""'”」』》】\)）]{2,28})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex WorkshopSearchHintTrailingFillerPattern = new(
        @"(?:可以搜到|就能搜到|就可以|就能找到|就行|即可|就好啦?|就有了|就行啦?)$",
        RegexOptions.Compiled);

    private static readonly HashSet<string> SearchHintStopwords = new(StringComparer.OrdinalIgnoreCase)
    {
        "id", "作者", "名字", "同名", "标题", "关键词", "即可", "就行", "一下", "这个", "壁纸", "小红车", "工坊", "steam", "wallpaper"
    };

    // Fake / Cloud-only share detection
    private static readonly Regex CloudDriveUrlPattern = new(
        @"(?:https?://)?(?:[A-Za-z0-9-]+\.)*(?:pan\.quark\.cn|pan\.baidu\.com|123pan\.com|123pan\.cn|123684\.com|123865\.com|alipan\.com|aliyundrive\.com|lanzou[a-z]?\.com|lanzoui\.com|lanzoux\.com|lanzouy\.com|pan\.xunlei\.com|cloud\.189\.cn)(?:/[^\s""'<>）\)】\]，。！？；、]*)?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CloudBaitKeywordPattern = new(
        @"(?:夸克网盘|夸克自取|夸克分享|夸克链接|夸夸|百度网盘|百度云|度盘|阿里云盘|蓝奏云|123网盘|123云盘|迅雷云盘|迅雷网盘|迅雷分享|迅雷自取|私信领|私信获取|私信自取|私信发|私信踢|公众号领|公众号自取|公众号回复|关注公众号|搜公众号|VX公众号|微信公众号|群文件|进群领|加群领|粉丝群领|Q群自取|QQ群领|网盘自取|网盘领取|网盘链接|提取码|夸克搜|关注后私信|爱发电自取)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Explicit non-Steam / unreleased platform notice detector
    private static readonly Regex NonSteamPlatformPattern = new(
        @"(?:千千壁纸|暂未上传至\s*WallPaper|还没上传|未上架|审核暂时还没过|审核还没过|审核未通过|(?:\d{2,4}\s*张\s*\d+(?:\.\d+)?\s*[GM]B?))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Tier-3 Alias safety filters
    private static readonly HashSet<string> AliasStopTerms = new(StringComparer.OrdinalIgnoreCase)
    {
        "次元", "二次元", "壁纸", "动态", "高清", "少女", "动漫", "美图", "风景", "游戏"
    };

    private static readonly Regex AiCodeContextPattern = new(
        @"(?:(?<![A-Za-z])(?:Codex|AGY|Project\s*AGY|ChatGPT|Claude|Opus|Krea\d*|Gemini)(?![A-Za-z])|纯代码|代码渲染|人工智能)",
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
            || WallpaperKeywordPattern.IsMatch(combinedAll)
            || MotionArtWallpaperIndicatorPattern.IsMatch(combinedAll);
    }

    public static bool HasStrongWallpaperIndicator(BilibiliVideoItem video)
    {
        ArgumentNullException.ThrowIfNull(video);
        string title = video.Title ?? "";
        string desc = video.Description ?? "";
        string pinned = video.PinnedComment ?? "";
        string tagsJoined = video.Tags is { Length: > 0 } ? string.Join(" ", video.Tags) : "";
        string combinedAll = $"{title}\n{desc}\n{pinned}\n{tagsJoined}";
        return StrongWallpaperIndicatorPattern.IsMatch(combinedAll);
    }

    /// <summary>
    /// Stage-0b Same-UP Recall Boost guard: returns true if an initially ignored video by a confirmed
    /// wallpaper UP (matching OwnerMid) is safe to promote into candidate analysis (0ms, 0 FP).
    /// </summary>
    public static bool IsEligibleForSameUpBoost(BilibiliVideoItem video)
    {
        ArgumentNullException.ThrowIfNull(video);
        if (video.OwnerMid <= 0) return false;
        if (video.DurationSeconds > 180) return false;
        string title = video.Title ?? "";
        string desc = video.Description ?? "";
        string combined = $"{title}\n{desc}";
        if (NonWallpaperNegativePattern.IsMatch(title)) return false;
        if (NonWallpaperGameModPattern.IsMatch(combined)) return false;
        if (ShortProbeExcludePattern.IsMatch(combined)) return false;
        bool allowedCategory = !string.IsNullOrWhiteSpace(video.CategoryName)
            && ShortProbeAllowedCategories.Contains(video.CategoryName.Trim());
        return allowedCategory || SameUpVisualArtHintPattern.IsMatch(combined);
    }

    /// <summary>
    /// Stage-0d Bounded Short-Video Tag Probe eligibility: catches short art/game videos with minimal
    /// titles &amp; descriptions whose wallpaper intent only exists in Bilibili Tags (omitted by Watch Later).
    /// </summary>
    public static bool IsEligibleForShortTagProbe(BilibiliVideoItem video)
    {
        ArgumentNullException.ThrowIfNull(video);
        if (string.IsNullOrWhiteSpace(video.Bvid)) return false;
        if (video.DurationSeconds <= 0 || video.DurationSeconds > 45) return false;
        if ((video.Description ?? "").Trim().Length > 30) return false;
        if (string.IsNullOrWhiteSpace(video.CategoryName) || !ShortProbeAllowedCategories.Contains(video.CategoryName.Trim()))
            return false;

        string title = video.Title ?? "";
        string desc = video.Description ?? "";
        string combined = $"{title}\n{desc}";
        if (NonWallpaperNegativePattern.IsMatch(title)) return false;
        if (NonWallpaperGameModPattern.IsMatch(combined)) return false;
        if (ShortProbeExcludePattern.IsMatch(combined)) return false;
        return true;
    }

    /// <summary>
    /// Evaluates Bilibili video tags fetched from /x/web-interface/view/detail for the bounded short-video probe.
    /// </summary>
    public static bool HasWallpaperTagSignal(IEnumerable<string>? tags)
    {
        if (tags is null) return false;
        bool positive = false;
        foreach (string raw in tags)
        {
            string tag = (raw ?? "").Trim();
            if (tag.Length == 0) continue;
            if (TagProbeNegativePattern.IsMatch(tag))
                return false;
            if (TagProbePositivePattern.IsMatch(tag))
                positive = true;
        }
        return positive;
    }

    /// <summary>
    /// Detects and extracts numbered multi-wallpaper lists in descriptions (e.g. "1. xxx 发布：yyy\n2. ...\n3. ...").
    /// Returns extracted item titles when at least 3 valid numbered items are present.
    /// </summary>
    public static string[] ParseCompilationItemList(string? description)
    {
        if (string.IsNullOrWhiteSpace(description)) return [];
        var items = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string rawLine in description.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var m = NumberedListLinePattern.Match(rawLine);
            if (!m.Success) continue;

            string entry = m.Groups[1].Value.Trim();
            if (entry.Length < 2) continue;
            if (TimestampOnlyLinePattern.IsMatch(entry)) continue;
            if (entry.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || entry.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                continue;
            if (NoiseIdPrefixPattern.IsMatch(entry) && entry.Length < 20)
                continue;

            string cleanedEntry = CompilationAuthorSuffixPattern.Replace(entry, "").Trim();
            cleanedEntry = cleanedEntry.Trim('《', '》', '「', '」', '『', '』', '"', '\'', '-', '—', ' ', '　');
            if (cleanedEntry.Length < 2) continue;
            if (seen.Add(cleanedEntry))
                items.Add(cleanedEntry);
        }

        return items.Count >= 3 ? items.ToArray() : [];
    }

    public static string[] ParseCompilationItemList(string? description, string? pinnedComment)
    {
        var fromDesc = ParseCompilationItemList(description);
        if (fromDesc.Length > 0) return fromDesc;
        return ParseCompilationItemList(pinnedComment);
    }

    /// <summary>
    /// Extracts Steam creator / original author hints from description and pinned/UP comments
    /// (e.g. "作者：Ziyv梓雨", "steam名我有吉士先走了", "by b站 炑月烟火").
    /// </summary>
    public static string[] ExtractCreatorHints(params string?[] texts)
    {
        var hints = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string raw)
        {
            string s = raw.Trim().Trim('：', ':', '“', '”', '"', '\'', '（', '(', '）', ')', '【', '】', '《', '》', '.', '。', ',', '，', '!', '！', '~', '～');
            if (s.Length is < 2 or > 32) return;
            if (CreatorHintStopwords.Contains(s)) return;
            if (s.All(char.IsDigit)) return;
            if (s.Contains("http", StringComparison.OrdinalIgnoreCase) || s.Contains(".com", StringComparison.OrdinalIgnoreCase)) return;
            if (seen.Add(s)) hints.Add(s);
        }

        foreach (string? text in texts)
        {
            if (string.IsNullOrWhiteSpace(text)) continue;
            foreach (Match m in SteamCreatorNameHintPattern.Matches(text))
                TryAdd(m.Groups[1].Value);
            foreach (Match m in AuthorHintPattern.Matches(text))
                TryAdd(m.Groups[1].Value);
            foreach (Match m in ByAuthorHintPattern.Matches(text))
                TryAdd(m.Groups[1].Value);
        }

        return hints.ToArray();
    }

    /// <summary>
    /// Extracts explicit Workshop search-name hints from descriptions and UP comments
    /// (e.g. "小红车搜 终焉之律者 可以搜到", "直接搜结线之花").
    /// </summary>
    public static string[] ExtractWorkshopSearchHints(params string?[] texts)
    {
        var hints = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string? text in texts)
        {
            if (string.IsNullOrWhiteSpace(text)) continue;
            foreach (Match m in WorkshopSearchHintPattern.Matches(text))
            {
                string raw = m.Groups[1].Value.Trim();
                raw = WorkshopSearchHintTrailingFillerPattern.Replace(raw, "").Trim();
                raw = raw.Trim('：', ':', '“', '”', '"', '\'', '（', '(', '）', ')', '【', '】', '《', '》', '「', '」', '『', '』', '.', '。', ',', '，', '!', '！', '~', '～');
                if (raw.Length is < 2 or > 28) continue;
                if (raw.All(char.IsDigit)) continue;
                if (SearchHintStopwords.Contains(raw)) continue;
                if (BilibiliTitleCleaner.IsPureBiliNoise(raw)) continue;
                if (raw.Contains("http", StringComparison.OrdinalIgnoreCase) || raw.Contains(".com", StringComparison.OrdinalIgnoreCase)) continue;
                if (seen.Add(raw)) hints.Add(raw);
            }
        }

        return hints.ToArray();
    }

    public static string? DetectExplicitNonSteamPlatformNote(BilibiliVideoItem video)
    {
        ArgumentNullException.ThrowIfNull(video);
        string combined = $"{video.Title}\n{video.Description}\n{video.PinnedComment}";
        var m = NonSteamPlatformPattern.Match(combined);
        if (!m.Success) return null;
        string matched = m.Value.Trim();
        if (matched.Contains("审核", StringComparison.Ordinal))
            return UiText.Get("UP 反馈创意工坊仍在审核中，暂未上架");
        if (matched.Contains("暂未上传", StringComparison.Ordinal) || matched.Contains("还没上传", StringComparison.Ordinal) || matched.Contains("未上架", StringComparison.Ordinal))
            return UiText.Get("UP 注明暂未上传至 Wallpaper Engine 创意工坊");
        if (matched.Contains("千千壁纸", StringComparison.Ordinal))
            return UiText.Get("来源为第三方壁纸平台（非 Steam 创意工坊）");
        return UiText.Get("疑似静态图包或非 Steam 创意工坊来源");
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
        bool hasMotionArtWallpaper = !hasStrongWallpaper
            && (video.DurationSeconds <= 0 || video.DurationSeconds <= 180)
            && !NonWallpaperNegativePattern.IsMatch(title)
            && !NonWallpaperGameModPattern.IsMatch(combinedAll)
            && MotionArtWallpaperIndicatorPattern.IsMatch(combinedAll);
        bool hasWallpaperKeyword = hasStrongWallpaper || hasMotionArtWallpaper || WallpaperKeywordPattern.IsMatch(combinedAll);

        // Guard 1: Non-Wallpaper-Engine Steam game mods (e.g. Project Zomboid 僵毁模组) without wallpaper keywords
        // must be ignored even if they contain a steamcommunity.com/sharedfiles URL or "创意工坊".
        if (!hasWallpaperKeyword && NonWallpaperGameModPattern.IsMatch(combinedAll))
            return BilibiliVideoClassification.IgnoredNonWallpaper;

        // Guard 2: Non-wallpaper content (ASMR, tutorials, vlogs, etc.) with no strong wallpaper indicator -> IgnoredNonWallpaper
        if (!hasStrongWallpaper && !hasMotionArtWallpaper)
        {
            if (NonWallpaperNegativePattern.IsMatch(title))
                return BilibiliVideoClassification.IgnoredNonWallpaper;

            if (!hasWallpaperKeyword && !idExtraction.HasExplicitId)
                return BilibiliVideoClassification.IgnoredNonWallpaper;
        }

        // Compilation detection: title matches CompilationPattern OR description has >= 3 numbered Workshop list items
        // AND description+pinned comment do NOT supply multiple explicit Workshop IDs -> SuspectedCompilation!
        bool looksLikeCompilation = CompilationPattern.IsMatch(title)
            || ParseCompilationItemList(desc).Length >= 3;
        if (looksLikeCompilation && idExtraction.ExplicitIds.Length < 2)
            return BilibiliVideoClassification.SuspectedCompilation;

        return BilibiliVideoClassification.GenuineSingleWallpaper;
    }

    /// <summary>
    /// Tier 1: Extracts explicit Steam Workshop URLs, labeled Workshop IDs (including multi-ID lists),
    /// parenthetical IDs on Steam/Workshop lines, and contextual bare 9-10 digit IDs from description,
    /// pinned/UP comments, and title while strictly ignoring Bilibili BV/av, UID, QQ group numbers, dates, and resolutions.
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
                foreach (Match dm in Digits8To11Regex().Matches(m.Groups[1].Value))
                {
                    if (TryParseValidWorkshopId(dm.Value, out ulong id) && explicitSeen.Add(id))
                        explicitIds.Add(id);
                }
            }

            // 3. Parenthetical 9-10 digit Workshop IDs on lines explicitly mentioning Steam/Wallpaper Engine/创意工坊/小红车
            //    (e.g. "壁纸Steam Wallpaper Engine创意工坊：[命运石之门]牧濑红莉栖 · 三战余烬——原创(3849239058)")
            string noUrls = StripUrlSchemeRegex().Replace(sanitized, " ");
            foreach (string line in noUrls.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (StrongWorkshopLinePattern.IsMatch(line))
                {
                    foreach (Match pm in ParentheticalWorkshopIdPattern.Matches(line))
                    {
                        int winStart = Math.Max(0, pm.Index - 32);
                        string prefixWindow = line[winStart..pm.Index];
                        if (PixivContextIndicatorPattern.IsMatch(prefixWindow))
                            continue;

                        if (TryParseValidWorkshopId(pm.Groups[1].Value, out ulong id) && explicitSeen.Add(id))
                            explicitIds.Add(id);
                    }
                }

                // 4. Contextual bare 9-10 digit Workshop IDs on lines that mention Workshop/WE/Steam/壁纸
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
            if (links.Count > 0) parts.Add(UiText.Format($"检测到 {links.Count} 个网盘链接"));
            if (keywords.Count > 0)
            {
                string kwSep = UiText.IsEnglish ? ", " : "、";
                parts.Add(UiText.Format($"命中引流词：{string.Join(kwSep, keywords.Take(3))}"));
            }
            reason = string.Join(UiText.IsEnglish ? "; " : "；", parts);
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

        bool isAiCodeContext = AiCodeContextPattern.IsMatch(combinedSource);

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
            bool workMatched = MatchesRule(normalizedSource, work.Name, work.Aliases, wholeWords: false, isAiCodeContext, out _);
            if (workMatched) matchedWorks.Add(work);

            if (work.Characters is not { Length: > 0 }) continue;
            foreach (var ch in work.Characters)
            {
                if (ch.RequiresWork && !workMatched) continue;
                if (MatchesRule(normalizedSource, ch.Name, ch.Aliases, ch.MatchWholeWords, isAiCodeContext, out bool matchedCjk))
                {
                    matchedCharacters.Add((work, ch, matchedCjk));
                }
            }
        }

        var queries = new List<string>();
        void TryAdd(string? q)
        {
            string trimmed = MultiSpaceRegex().Replace((q ?? "").Trim(), " ");
            if (trimmed.Length < 2) return;
            if (AliasStopTerms.Contains(trimmed)) return;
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
                .FirstOrDefault(t => ContainsCjk(t) != matchedCjk && t.Length >= 3 && !AliasStopTerms.Contains(t));
            string? charOpposite = allNames
                .FirstOrDefault(t => ContainsCjk(t) != matchedCjk && t.Length >= 2 && !AliasStopTerms.Contains(t));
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

    public static bool IsVisualHighConfidence(
        IReadOnlyList<RankedCandidateResult> rankedCandidates,
        string? cleanedQuery = null)
    {
        if (rankedCandidates.Count == 0) return false;
        var top1 = rankedCandidates[0];
        if (top1.HasTitleConflict) return false;
        if (top1.IsHighConfidenceEligible == false) return false;

        var top2 = rankedCandidates.Count > 1 ? rankedCandidates[1] : null;
        float bestVisual = top1.VisualScore ?? 0f;

        // Rule A: Creator/UP Attribution High (e.g. "by b站 炑月烟火", "by春日限", "Ziyv梓雨", "我有吉士先走了")
        if (top1.IsCreatorMatched && top1.TitleScore >= 0.42f)
            return true;

        bool clearWinner = top2 is null
            || (top1.CombinedScore - top2.CombinedScore) >= 0.06f
            || (bestVisual - (top2.VisualScore ?? 0f)) >= 0.08f
            || (top1.PassedSimilarMatcher && !top2.PassedSimilarMatcher);

        // Rule B: Visual High (existing >= 0.78 or SimilarWallpaperMatcher pass)
        bool passedVisualHigh = bestVisual >= HighConfidenceVisualThreshold || top1.PassedSimilarMatcher;
        if (passedVisualHigh && clearWinner)
            return true;

        // Rule C: Calibrated Visual + Exact Title High (vis >= 0.68 && titleScore >= 0.85 && distinctTitleLen >= 5 + clear margin)
        int distinctTitleLen = CountDistinctTitleLength(cleanedQuery ?? top1.Item.Title);
        if (bestVisual >= HighConfidenceVisualWithExactTitleThreshold
            && top1.TitleScore >= 0.85f
            && distinctTitleLen >= 5
            && clearWinner)
        {
            return true;
        }

        return false;
    }

    public static bool HasHighConfidenceOwnedMatch(
        IReadOnlyList<RankedCandidateResult> rankedCandidates,
        Func<WorkshopRemoteItem, bool> isAlreadyOwned)
    {
        if (rankedCandidates.Count == 0) return false;
        int limit = Math.Min(5, rankedCandidates.Count);
        float bestVisual = 0f;
        for (int i = 0; i < limit; i++)
        {
            if (rankedCandidates[i].VisualScore is { } v && v > bestVisual)
                bestVisual = v;
        }
        if (bestVisual < 0.85f) return false;

        for (int i = 0; i < limit; i++)
        {
            var c = rankedCandidates[i];
            if (isAlreadyOwned(c.Item)
                && !c.HasTitleConflict
                && c.IsHighConfidenceEligible != false
                && c.VisualScore is >= 0.85f
                && c.VisualScore.Value >= bestVisual - 0.05f)
            {
                return true;
            }
        }
        return false;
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
        Func<WorkshopRemoteItem, bool> isAlreadyOwned,
        string? cleanedQuery = null)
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

        if (HasHighConfidenceOwnedMatch(rankedCandidates, isAlreadyOwned))
            return BilibiliHarvestBucket.AlreadyOwned;

        var top1 = rankedCandidates.Count > 0 ? rankedCandidates[0] : null;
        float bestVisual = top1?.VisualScore ?? 0f;

        if (top1 is not null && IsVisualHighConfidence(rankedCandidates, cleanedQuery))
        {
            return isAlreadyOwned(top1.Item)
                ? BilibiliHarvestBucket.AlreadyOwned
                : BilibiliHarvestBucket.HighConfidence;
        }

        // Unique-title cloud bypass: if cloud bait exists, bypass SuspectedFakeCloudOnly when visual >= 0.65
        // OR when a distinctive title (>= 6 chars) matches strongly (titleScore >= 0.85 && visual >= 0.55)
        // OR when creator attribution matched!
        int distinctTitleLen = CountDistinctTitleLength(cleanedQuery ?? top1?.Item.Title);
        bool coverAllowsVisualBypass = top1 is not null && top1.IsHighConfidenceEligible != false;
        bool cloudBypassed = top1 is not null
            && !top1.HasTitleConflict
            && coverAllowsVisualBypass
            && (bestVisual >= FakeCloudVisualBypassThreshold
                || (top1.IsCreatorMatched && top1.TitleScore >= 0.42f)
                || (distinctTitleLen >= 6 && top1.TitleScore >= 0.85f && bestVisual >= NeedsReviewVisualThreshold));

        if (fakeAssessment.HasCloudBait && !cloudBypassed)
            return BilibiliHarvestBucket.SuspectedFakeCloudOnly;

        if (top1 is not null && (bestVisual >= NeedsReviewVisualThreshold || top1.PassedSimilarMatcher || (top1.IsCreatorMatched && top1.TitleScore >= 0.42f)))
            return BilibiliHarvestBucket.NeedsReview;

        return BilibiliHarvestBucket.Unmatched;
    }

    private static int CountDistinctTitleLength(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        string norm = TextKey.Normalize(text).Replace(" ", "", StringComparison.Ordinal);
        return norm.Length;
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
        bool isAiCodeContext,
        out bool matchedOnCjk)
    {
        matchedOnCjk = false;
        foreach (string term in EnumerateTerms(name, aliases))
        {
            string norm = TextKey.Normalize(term);
            if (norm.Length < 2) continue;
            if (AliasStopTerms.Contains(term) || AliasStopTerms.Contains(norm)) continue;
            if (isAiCodeContext && string.Equals(norm, "gemini", StringComparison.OrdinalIgnoreCase))
                continue;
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

    [GeneratedRegex(@"\d{8,11}")]
    private static partial Regex Digits8To11Regex();

    [GeneratedRegex(@"(?:https?://|steam://)\S+", RegexOptions.IgnoreCase)]
    private static partial Regex StripUrlSchemeRegex();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex MultiSpaceRegex();
}
