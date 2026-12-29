using System.Globalization;
using System.Text.RegularExpressions;

namespace WallArchivist.Services;

/// <summary>
/// Logical facet category for Wallpaper Engine Steam Workshop tags.
/// </summary>
internal enum WorkshopFacetGroup
{
    Type,
    Rating,
    Genre,
    Resolution,
    Trait
}

/// <summary>
/// Bilingual official Wallpaper Engine Workshop tag entry mapping Steam's canonical English tag
/// to localized Chinese and English display names, plus optional resolution/aspect metadata.
/// </summary>
internal sealed record WorkshopFacetOption(
    WorkshopFacetGroup Group,
    string Tag,
    string DisplayNameZh,
    string DisplayNameEn,
    string[]? Aliases = null,
    int? Width = null,
    int? Height = null,
    string? AspectRatio = null,
    bool IsDynamic = false,
    bool IsMultiMonitor = false,
    bool IsPortrait = false,
    string? ShortNameZh = null,
    string? ShortNameEn = null)
{
    public string GetDisplayName(bool preferChinese = true) =>
        preferChinese ? DisplayNameZh : DisplayNameEn;

    public string GetCompactDisplayName(bool preferChinese = true) =>
        preferChinese ? (ShortNameZh ?? DisplayNameZh) : (ShortNameEn ?? DisplayNameEn);
}

/// <summary>
/// Official bilingual (EN tag &lt;-&gt; 中文显示名) Wallpaper Engine Workshop facet catalog
/// covering item types, content ratings, genres/categories, resolutions/aspect ratios, and traits,
/// plus pure monitor-matching helpers.
/// </summary>
internal static class WorkshopFacetCatalog
{
    private static readonly Regex ResolutionPairRegex = new(
        @"^(?<w>\d{3,5})\s*[xX×]\s*(?<h>\d{3,5})$",
        RegexOptions.Compiled);

    public static IReadOnlyList<WorkshopFacetOption> Types { get; } =
    [
        new(WorkshopFacetGroup.Type, "Scene", "场景", "Scene"),
        new(WorkshopFacetGroup.Type, "Video", "视频", "Video"),
        new(WorkshopFacetGroup.Type, "Web", "网页", "Web"),
        new(WorkshopFacetGroup.Type, "Application", "应用", "Application"),
        new(WorkshopFacetGroup.Type, "Preset", "预设", "Preset")
    ];

    public static IReadOnlyList<WorkshopFacetOption> Ratings { get; } =
    [
        new(WorkshopFacetGroup.Rating, "Everyone", "大众级（G）", "Everyone (G)", Aliases: ["G", "所有人", "大众级", "全年龄"]),
        new(WorkshopFacetGroup.Rating, "Questionable", "家长指导级（PG-13）", "Questionable (PG-13)", Aliases: ["PG13", "PG-13", "R15", "家长指导", "家长指导级", "轻度"]),
        new(WorkshopFacetGroup.Rating, "Mature", "限制级/成人级（R-18）", "Mature (R-18)", Aliases: ["R18", "R-18", "限制级", "成人级"])
    ];

    public static IReadOnlyList<WorkshopFacetOption> Genres { get; } =
    [
        new(WorkshopFacetGroup.Genre, "Abstract", "抽象", "Abstract"),
        new(WorkshopFacetGroup.Genre, "Animal", "动物", "Animal"),
        new(WorkshopFacetGroup.Genre, "Anime", "动漫", "Anime"),
        new(WorkshopFacetGroup.Genre, "Cartoon", "卡通", "Cartoon"),
        new(WorkshopFacetGroup.Genre, "CGI", "CGI", "CGI"),
        new(WorkshopFacetGroup.Genre, "Cyberpunk", "赛博朋克", "Cyberpunk"),
        new(WorkshopFacetGroup.Genre, "Fantasy", "奇幻", "Fantasy"),
        new(WorkshopFacetGroup.Genre, "Game", "游戏", "Game"),
        new(WorkshopFacetGroup.Genre, "Girls", "少女", "Girls"),
        new(WorkshopFacetGroup.Genre, "Guys", "男性角色", "Guys"),
        new(WorkshopFacetGroup.Genre, "Landscape", "风景", "Landscape"),
        new(WorkshopFacetGroup.Genre, "Medieval", "中世纪", "Medieval"),
        new(WorkshopFacetGroup.Genre, "Memes", "梗图", "Memes"),
        new(WorkshopFacetGroup.Genre, "MMO", "网游", "MMO"),
        new(WorkshopFacetGroup.Genre, "Music", "音乐", "Music"),
        new(WorkshopFacetGroup.Genre, "Nature", "自然", "Nature"),
        new(WorkshopFacetGroup.Genre, "Pixel Art", "像素风", "Pixel Art", Aliases: ["Pixel"]),
        new(WorkshopFacetGroup.Genre, "Relaxing", "治愈放松", "Relaxing"),
        new(WorkshopFacetGroup.Genre, "Retro", "复古", "Retro"),
        new(WorkshopFacetGroup.Genre, "Sci-Fi", "科幻", "Sci-Fi", Aliases: ["SciFi", "Sci Fi"]),
        new(WorkshopFacetGroup.Genre, "Sports", "体育", "Sports"),
        new(WorkshopFacetGroup.Genre, "Technology", "科技", "Technology"),
        new(WorkshopFacetGroup.Genre, "Television", "影视", "Television"),
        new(WorkshopFacetGroup.Genre, "Vehicle", "载具", "Vehicle"),
        new(WorkshopFacetGroup.Genre, "Unspecified", "未分类", "Unspecified")
    ];

    public static IReadOnlyList<WorkshopFacetOption> Resolutions { get; } =
    [
        new(WorkshopFacetGroup.Resolution, "1280 x 720", "720p (1280×720)", "1280 × 720 (720p)",
            Aliases: ["1280x720", "720p", "HD"], Width: 1280, Height: 720, AspectRatio: "16:9",
            ShortNameZh: "720p", ShortNameEn: "720p"),
        new(WorkshopFacetGroup.Resolution, "1920 x 1080", "1080p (1920×1080)", "1920 × 1080 (1080p)",
            Aliases: ["1920x1080", "1080p", "FHD"], Width: 1920, Height: 1080, AspectRatio: "16:9",
            ShortNameZh: "1080p", ShortNameEn: "1080p"),
        new(WorkshopFacetGroup.Resolution, "2560 x 1440", "2K (2560×1440)", "2560 × 1440 (2K)",
            Aliases: ["2560x1440", "1440p", "2K", "QHD"], Width: 2560, Height: 1440, AspectRatio: "16:9",
            ShortNameZh: "2K · 1440p", ShortNameEn: "2K · 1440p"),
        new(WorkshopFacetGroup.Resolution, "3840 x 2160", "4K (3840×2160)", "3840 × 2160 (4K)",
            Aliases: ["3840x2160", "2160p", "4K", "UHD"], Width: 3840, Height: 2160, AspectRatio: "16:9",
            ShortNameZh: "4K · 2160p", ShortNameEn: "4K · 2160p"),
        new(WorkshopFacetGroup.Resolution, "Ultrawide Standard 2560 x 1080", "超宽带鱼屏 2560×1080", "Ultrawide 2560 × 1080",
            Aliases: ["2560x1080", "Ultrawide 2560 x 1080", "Ultrawide"], Width: 2560, Height: 1080, AspectRatio: "21:9",
            ShortNameZh: "21:9 超宽", ShortNameEn: "21:9 Wide"),
        new(WorkshopFacetGroup.Resolution, "Ultrawide 3440 x 1440", "超宽带鱼屏 3440×1440", "Ultrawide 3440 × 1440",
            Aliases: ["3440x1440"], Width: 3440, Height: 1440, AspectRatio: "21:9",
            ShortNameZh: "21:9 · 1440p", ShortNameEn: "21:9 · 1440p"),
        new(WorkshopFacetGroup.Resolution, "Dual Monitor", "双屏 (Dual Monitor)", "Dual Monitor",
            Aliases: ["Dual", "Dual 3840 x 1080", "Dual 5120 x 1440", "Dual 7680 x 2160"],
            AspectRatio: "32:9", IsMultiMonitor: true,
            ShortNameZh: "双屏", ShortNameEn: "Dual"),
        new(WorkshopFacetGroup.Resolution, "Dual 3840 x 1080", "双屏 3840×1080", "Dual 3840 × 1080",
            Aliases: ["3840x1080"], Width: 3840, Height: 1080, AspectRatio: "32:9", IsMultiMonitor: true,
            ShortNameZh: "双屏 1080p", ShortNameEn: "Dual 1080p"),
        new(WorkshopFacetGroup.Resolution, "Dual 5120 x 1440", "双屏 5120×1440", "Dual 5120 × 1440",
            Aliases: ["5120x1440"], Width: 5120, Height: 1440, AspectRatio: "32:9", IsMultiMonitor: true,
            ShortNameZh: "双屏 1440p", ShortNameEn: "Dual 1440p"),
        new(WorkshopFacetGroup.Resolution, "Triple Monitor", "三屏 (Triple Monitor)", "Triple Monitor",
            Aliases: ["Triple", "Triple 5760 x 1080", "Triple 7680 x 1440", "Triple 11520 x 2160"],
            AspectRatio: "48:9", IsMultiMonitor: true,
            ShortNameZh: "三屏", ShortNameEn: "Triple"),
        new(WorkshopFacetGroup.Resolution, "Triple 5760 x 1080", "三屏 5760×1080", "Triple 5760 × 1080",
            Aliases: ["5760x1080"], Width: 5760, Height: 1080, AspectRatio: "48:9", IsMultiMonitor: true,
            ShortNameZh: "三屏 1080p", ShortNameEn: "Triple 1080p"),
        new(WorkshopFacetGroup.Resolution, "Triple 7680 x 1440", "三屏 7680×1440", "Triple 7680 × 1440",
            Aliases: ["7680x1440"], Width: 7680, Height: 1440, AspectRatio: "48:9", IsMultiMonitor: true,
            ShortNameZh: "三屏 1440p", ShortNameEn: "Triple 1440p"),
        new(WorkshopFacetGroup.Resolution, "Portrait", "竖屏 (Portrait)", "Portrait",
            Aliases: ["Vertical", "9:16"], AspectRatio: "9:16", IsPortrait: true,
            ShortNameZh: "竖屏", ShortNameEn: "Portrait"),
        new(WorkshopFacetGroup.Resolution, "Portrait 1080 x 1920", "竖屏 1080×1920", "Portrait 1080 × 1920",
            Aliases: ["1080x1920"], Width: 1080, Height: 1920, AspectRatio: "9:16", IsPortrait: true,
            ShortNameZh: "竖屏 1080p", ShortNameEn: "9:16 1080p"),
        new(WorkshopFacetGroup.Resolution, "Portrait 1440 x 2560", "竖屏 1440×2560", "Portrait 1440 × 2560",
            Aliases: ["1440x2560"], Width: 1440, Height: 2560, AspectRatio: "9:16", IsPortrait: true,
            ShortNameZh: "竖屏 2K", ShortNameEn: "9:16 1440p"),
        new(WorkshopFacetGroup.Resolution, "Portrait 2160 x 3840", "竖屏 2160×3840", "Portrait 2160 × 3840",
            Aliases: ["2160x3840"], Width: 2160, Height: 3840, AspectRatio: "9:16", IsPortrait: true,
            ShortNameZh: "竖屏 4K", ShortNameEn: "9:16 2160p"),
        new(WorkshopFacetGroup.Resolution, "Dynamic resolution", "动态分辨率", "Dynamic resolution",
            Aliases: ["Dynamic", "Auto"], AspectRatio: "dynamic", IsDynamic: true,
            ShortNameZh: "动态分辨率", ShortNameEn: "Dynamic"),
        new(WorkshopFacetGroup.Resolution, "Other resolution", "其他分辨率", "Other resolution",
            Aliases: ["Other"],
            ShortNameZh: "其他", ShortNameEn: "Other")
    ];

    public static IReadOnlyList<WorkshopFacetOption> Traits { get; } =
    [
        new(WorkshopFacetGroup.Trait, "Audio Responsive", "音频响应", "Audio Responsive", Aliases: ["Audio", "Music Visualizer"]),
        new(WorkshopFacetGroup.Trait, "Customizable", "可自定义", "Customizable"),
        new(WorkshopFacetGroup.Trait, "Approved", "官方精选", "Approved"),
        new(WorkshopFacetGroup.Trait, "HDR", "HDR", "HDR"),
        new(WorkshopFacetGroup.Trait, "Media Integration", "媒体联动", "Media Integration"),
        new(WorkshopFacetGroup.Trait, "Puppet Warp", "人偶变形", "Puppet Warp"),
        new(WorkshopFacetGroup.Trait, "Corsair iCUE", "海盗船 iCUE", "Corsair iCUE"),
        new(WorkshopFacetGroup.Trait, "Razer Chroma", "雷蛇 Chroma 灯效", "Razer Chroma"),
        new(WorkshopFacetGroup.Trait, "Clock", "时钟", "Clock"),
        new(WorkshopFacetGroup.Trait, "Interactive", "可交互", "Interactive"),
        new(WorkshopFacetGroup.Trait, "Mobile compatible", "移动端兼容", "Mobile compatible"),
        new(WorkshopFacetGroup.Trait, "Video Texture", "视频贴图", "Video Texture"),
        new(WorkshopFacetGroup.Trait, "3D", "3D", "3D"),
        new(WorkshopFacetGroup.Trait, "Asset", "素材", "Asset")
    ];

    public static IReadOnlyList<WorkshopFacetOption> All { get; } =
        [.. Types, .. Ratings, .. Genres, .. Resolutions, .. Traits];

    private static readonly Dictionary<string, WorkshopFacetOption> ByTag = BuildLookup();

    private static Dictionary<string, WorkshopFacetOption> BuildLookup()
    {
        var map = new Dictionary<string, WorkshopFacetOption>(StringComparer.OrdinalIgnoreCase);
        foreach (var opt in All)
        {
            map.TryAdd(opt.Tag, opt);
            if (opt.Aliases is { Length: > 0 })
            {
                foreach (string alias in opt.Aliases)
                {
                    if (!string.IsNullOrWhiteSpace(alias))
                        map.TryAdd(alias.Trim(), opt);
                }
            }
        }
        return map;
    }

    public static IReadOnlyList<WorkshopFacetOption> GetGroup(WorkshopFacetGroup group) => group switch
    {
        WorkshopFacetGroup.Type => Types,
        WorkshopFacetGroup.Rating => Ratings,
        WorkshopFacetGroup.Genre => Genres,
        WorkshopFacetGroup.Resolution => Resolutions,
        WorkshopFacetGroup.Trait => Traits,
        _ => []
    };

    public static bool TryGetByTag(string? tag, out WorkshopFacetOption? option)
    {
        option = null;
        if (string.IsNullOrWhiteSpace(tag)) return false;
        string trimmed = tag.Trim();
        if (ByTag.TryGetValue(trimmed, out option))
            return true;

        var match = ResolutionPairRegex.Match(trimmed);
        if (match.Success)
        {
            string normalized = $"{match.Groups["w"].Value} x {match.Groups["h"].Value}";
            if (ByTag.TryGetValue(normalized, out option))
                return true;
        }
        return false;
    }

    public static string GetDisplayName(string? englishTag, bool preferChinese = true)
    {
        if (string.IsNullOrWhiteSpace(englishTag)) return "";
        if (TryGetByTag(englishTag, out var opt) && opt is not null)
            return opt.GetDisplayName(preferChinese);
        return englishTag.Trim();
    }

    public static string GetCompactDisplayName(string? englishTag, bool preferChinese = true)
    {
        if (string.IsNullOrWhiteSpace(englishTag)) return "";
        if (TryGetByTag(englishTag, out var opt) && opt is not null)
            return opt.GetCompactDisplayName(preferChinese);
        return englishTag.Trim();
    }

    public static string? ToCanonicalTag(string? tagOrAlias)
    {
        if (string.IsNullOrWhiteSpace(tagOrAlias)) return null;
        return TryGetByTag(tagOrAlias, out var opt) && opt is not null
            ? opt.Tag
            : tagOrAlias.Trim();
    }

    public static IReadOnlyList<string> GetTagsForAspectRatio(string? aspectRatio)
    {
        if (string.IsNullOrWhiteSpace(aspectRatio)) return [];
        string normalized = aspectRatio.Trim();
        return Resolutions
            .Where(r => string.Equals(r.AspectRatio, normalized, StringComparison.OrdinalIgnoreCase))
            .Select(static r => r.Tag)
            .ToArray();
    }

    /// <summary>
    /// Classifies a monitor's physical pixel dimensions into an aspect ratio code
    /// (<c>16:9</c>, <c>21:9</c>, <c>32:9</c>, <c>48:9</c>, <c>9:16</c>, or <c>null</c> for non-positive input).
    /// </summary>
    public static string? ClassifyAspectRatio(int pixelWidth, int pixelHeight)
    {
        if (pixelWidth <= 0 || pixelHeight <= 0) return null;
        double ratio = pixelWidth / (double)pixelHeight;

        if (ratio < 0.85) return "9:16";
        if (ratio >= 4.4) return "48:9";
        if (ratio >= 2.95) return "32:9";
        if (ratio >= 2.05) return "21:9";
        return "16:9";
    }

    /// <summary>
    /// Pure helper that recommends official Wallpaper Engine Steam Workshop resolution tags
    /// matching the user's monitor dimensions (exact tier when known, or closest ratio family),
    /// ordered from most specific to fallback tags.
    /// </summary>
    public static string[] RecommendResolutionTagsForMonitor(
        int pixelWidth,
        int pixelHeight,
        bool includeDynamic = true,
        bool includeHigherStandardTiers = false)
    {
        if (pixelWidth <= 0 || pixelHeight <= 0)
            return includeDynamic ? ["Dynamic resolution"] : [];

        var tags = new List<string>(6);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string tag)
        {
            if (seen.Add(tag))
                tags.Add(tag);
        }

        string? aspect = ClassifyAspectRatio(pixelWidth, pixelHeight);
        string exactKey = string.Create(CultureInfo.InvariantCulture, $"{pixelWidth} x {pixelHeight}");
        if (TryGetByTag(exactKey, out var exact) && exact is { Group: WorkshopFacetGroup.Resolution })
            Add(exact.Tag);

        switch (aspect)
        {
            case "9:16":
                Add("Portrait");
                if (pixelWidth >= 2160) Add("Portrait 2160 x 3840");
                else if (pixelWidth >= 1440) Add("Portrait 1440 x 2560");
                else Add("Portrait 1080 x 1920");
                break;

            case "48:9":
                Add("Triple Monitor");
                if (pixelHeight >= 1440) Add("Triple 7680 x 1440");
                else Add("Triple 5760 x 1080");
                break;

            case "32:9":
                Add("Dual Monitor");
                if (pixelHeight >= 1440) Add("Dual 5120 x 1440");
                else Add("Dual 3840 x 1080");
                break;

            case "21:9":
                if (pixelWidth >= 3440 || pixelHeight >= 1440)
                {
                    Add("Ultrawide 3440 x 1440");
                    if (includeHigherStandardTiers)
                        Add("Ultrawide Standard 2560 x 1080");
                }
                else
                {
                    Add("Ultrawide Standard 2560 x 1080");
                }
                break;

            default:
                if (pixelWidth >= 3840 || pixelHeight >= 2160)
                    Add("3840 x 2160");
                else if (pixelWidth >= 2560 || pixelHeight >= 1440)
                {
                    Add("2560 x 1440");
                    if (includeHigherStandardTiers)
                        Add("3840 x 2160");
                }
                else if (pixelWidth >= 1920 || pixelHeight >= 1080)
                {
                    Add("1920 x 1080");
                    if (includeHigherStandardTiers)
                    {
                        Add("2560 x 1440");
                        Add("3840 x 2160");
                    }
                }
                else
                {
                    Add("1280 x 720");
                    if (includeHigherStandardTiers)
                        Add("1920 x 1080");
                }
                break;
        }

        if (includeDynamic)
            Add("Dynamic resolution");

        return tags.ToArray();
    }

    /// <summary>
    /// Builds a structured <see cref="WorkshopResolutionFilter"/> tailored to the given monitor dimensions.
    /// </summary>
    public static WorkshopResolutionFilter BuildMonitorResolutionFilter(
        int pixelWidth,
        int pixelHeight,
        bool includeDynamic = true,
        bool includeHigherStandardTiers = false)
    {
        if (pixelWidth <= 0 || pixelHeight <= 0)
            return new WorkshopResolutionFilter { IncludeDynamic = includeDynamic };

        string? aspect = ClassifyAspectRatio(pixelWidth, pixelHeight);
        string[] tags = RecommendResolutionTagsForMonitor(
            pixelWidth, pixelHeight, includeDynamic: includeDynamic, includeHigherStandardTiers: includeHigherStandardTiers);

        return new WorkshopResolutionFilter
        {
            Tags = tags,
            AspectRatios = aspect is null ? [] : [aspect],
            MinWidth = pixelWidth,
            MinHeight = pixelHeight,
            IncludeDynamic = includeDynamic,
            IncludeMultiMonitor = aspect is "32:9" or "48:9",
            IncludePortrait = aspect == "9:16"
        };
    }
}
