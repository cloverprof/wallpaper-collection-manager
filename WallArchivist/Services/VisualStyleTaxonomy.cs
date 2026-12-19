using WallArchivist.Classification;

namespace WallArchivist.Services;

internal sealed record VisualCategoryDef(
    FacetKind Kind,
    string Id,
    string Name,
    string[] SearchAliases);

/// <summary>
/// Single source of truth for all 5 visual classification dimensions:
/// 10 ColorTone, 3 Brightness, 3 Complexity, 12 Mood, and 14 StyleScale categories.
/// </summary>
internal static class VisualStyleTaxonomy
{
    internal static readonly VisualCategoryDef[] ColorTones =
    [
        Def(FacetKind.ColorTone, "blue", "蓝调", ["蓝", "蓝色", "深蓝", "蔚蓝", "海蓝", "宝蓝", "夜蓝", "冷蓝", "blue", "azure", "navy", "cobalt"]),
        Def(FacetKind.ColorTone, "cyan", "青蓝", ["青", "青色", "青蓝", "碧蓝", "湖蓝", "浅蓝", "天蓝", "冰蓝", "水蓝", "蓝", "cyan", "teal", "aqua", "turquoise", "blue"]),
        Def(FacetKind.ColorTone, "red", "红调", ["红", "红色", "绯红", "暗红", "朱红", "猩红", "赤红", "深红", "酒红", "red", "crimson", "scarlet"]),
        Def(FacetKind.ColorTone, "pink", "粉调", ["粉", "粉色", "樱粉", "桃粉", "粉红", "玫红", "洋红", "pink", "sakura", "rose", "magenta"]),
        Def(FacetKind.ColorTone, "orange", "暖橙", ["橙", "橙色", "暖橙", "橘色", "橘红", "琥珀", "夕阳橙", "暖色", "暖调", "orange", "amber", "warm"]),
        Def(FacetKind.ColorTone, "yellow", "金黄", ["黄", "黄色", "金黄", "金色", "暖黄", "柠檬黄", "明黄", "yellow", "gold", "golden"]),
        Def(FacetKind.ColorTone, "green", "绿调", ["绿", "绿色", "翠绿", "森绿", "碧绿", "青绿", "嫩绿", "草绿", "green", "emerald", "jade"]),
        Def(FacetKind.ColorTone, "purple", "紫调", ["紫", "紫色", "紫调", "霓虹紫", "紫罗兰", "薰衣草", "暗紫", "purple", "violet", "lavender"]),
        Def(FacetKind.ColorTone, "monochrome", "黑白", ["黑白", "灰度", "灰阶", "单色", "水墨黑白", "素描", "无彩", "黑灰", "bw", "b&w", "monochrome", "grayscale", "greyscale", "blackwhite", "noir"]),
        Def(FacetKind.ColorTone, "ivory", "素白", ["白", "白色", "素白", "纯白", "米白", "雪白", "亮白", "浅白", "white", "ivory", "snowwhite"])
    ];

    internal static readonly VisualCategoryDef[] BrightnessLevels =
    [
        Def(FacetKind.Brightness, "dark", "深色", ["深", "深色", "暗", "暗色", "暗调", "护眼", "夜间", "暗黑", "dark", "night", "dim", "lowkey"]),
        Def(FacetKind.Brightness, "balanced", "均衡", ["均衡", "中等", "适中", "柔和", "正常", "自然光", "balanced", "medium", "mid", "neutral"]),
        Def(FacetKind.Brightness, "bright", "明亮", ["亮", "明亮", "浅色", "亮色", "高亮", "通透", "清亮", "bright", "light", "highkey"])
    ];

    internal static readonly VisualCategoryDef[] ComplexityLevels =
    [
        Def(FacetKind.Complexity, "minimal", "极简", ["极简", "简约", "简单", "留白", "干净", "素净", "简洁", "清爽简洁", "minimal", "minimalist", "simple", "clean"]),
        Def(FacetKind.Complexity, "moderate", "适中", ["适中", "均衡", "一般", "中等", "moderate", "balanced", "medium"]),
        Def(FacetKind.Complexity, "intricate", "华丽", ["华丽", "复杂", "繁复", "很花", "花哨", "满屏", "细节丰富", "精致", "密集", "浓郁", "intricate", "busy", "ornate", "detailed", "complex", "rich"])
    ];

    internal static readonly VisualCategoryDef[] Moods =
    [
        Def(FacetKind.Mood, "melancholic", "忧郁静谧", ["忧郁", "静谧", "悲伤", "伤感", "蓝调忧郁", "深色忧郁", "沉静", "宁静", "melancholic", "melancholy", "serene", "sad", "pensive", "bluehour"]),
        Def(FacetKind.Mood, "healing", "治愈温暖", ["治愈", "温暖", "温馨", "舒缓", "惬意", "日常", "柔和", "healing", "warm", "cozy", "peaceful", "comforting"]),
        Def(FacetKind.Mood, "dark-brooding", "暗黑压抑", ["暗黑", "压抑", "阴郁", "深渊", "肃杀", "沉重", "阴暗", "dark", "brooding", "ominous", "gloomy", "eerie"]),
        Def(FacetKind.Mood, "dreamy", "梦幻唯美", ["梦幻", "唯美", "仙气", "童话", "星梦", "朦胧", "空灵唯美", "dreamy", "ethereal", "aesthetic", "fairy", "magical"]),
        Def(FacetKind.Mood, "epic-intense", "热血张力", ["热血", "张力", "燃", "战斗", "激烈", "震撼", "爆发", "史诗燃", "epic", "intense", "action", "dramatic", "battle", "fiery"]),
        Def(FacetKind.Mood, "cyber-neon", "赛博迷幻", ["赛博", "迷幻", "霓虹", "蒸汽波", "炫酷", "故障艺术", "cyber", "neon", "cyberpunk", "synthwave", "psychedelic", "glitch"]),
        Def(FacetKind.Mood, "fresh-breezy", "清爽通透", ["清爽", "通透", "清新", "夏日", "晴朗", "明快", "蓝天", "fresh", "breezy", "crisp", "summer", "clear", "airy"]),
        Def(FacetKind.Mood, "mysterious", "神秘奇幻", ["神秘", "奇幻", "魔幻", "秘境", "遗迹", "幽深", "异界神秘", "mysterious", "mystery", "arcane", "mystic"]),
        Def(FacetKind.Mood, "romantic", "浪漫温柔", ["浪漫", "温柔", "甜美", "唯美浪漫", "粉嫩", "黄昏浪漫", "心动", "romantic", "gentle", "tender", "sweet"]),
        Def(FacetKind.Mood, "solitary", "孤独空灵", ["孤独", "空灵", "辽阔", "寂寥", "苍茫", "独行", "旷野", "孤寂", "solitary", "lonely", "vast", "desolate", "solitude"]),
        Def(FacetKind.Mood, "retro-nostalgic", "复古怀旧", ["复古", "怀旧", "胶片", "老电影", "昭和", "港风", "旧时光", "retro", "nostalgic", "vintage", "film", "lofi"]),
        Def(FacetKind.Mood, "lively-playful", "元气俏皮", ["元气", "俏皮", "活泼", "欢快", "可爱", "明朗", "萌", "活力", "lively", "playful", "cheerful", "vibrant", "cute", "upbeat"])
    ];

    internal static readonly VisualCategoryDef[] StyleScales =
    [
        Def(FacetKind.StyleScale, "grand-epic", "宏大史诗", ["宏大", "史诗", "大场面", "恢弘", "壮阔", "远景", "巨构", "奇观", "grand", "epic", "monumental", "panorama", "sweeping", "colossal"]),
        Def(FacetKind.StyleScale, "character-closeup", "人物特写", ["人物", "特写", "肖像", "单人", "头像", "近景", "角色特写", "portrait", "closeup", "character", "solo"]),
        Def(FacetKind.StyleScale, "duo-group", "双人群像", ["双人", "群像", "多人", "合照", "众人", "组合", "duo", "group", "couple", "ensemble"]),
        Def(FacetKind.StyleScale, "ornate-painterly", "厚涂华丽", ["厚涂", "华丽厚涂", "油画", "精致厚涂", "插画厚涂", "史诗插画", "painterly", "ornate", "impasto", "lush"]),
        Def(FacetKind.StyleScale, "anime-fresh", "日系清新", ["日系", "二次元", "动漫", "赛璐璐", "新海诚", "动画风", "清新动漫", "anime", "cel", "japanese", "manga"]),
        Def(FacetKind.StyleScale, "scifi-mecha", "科幻机甲", ["科幻", "机甲", "未来", "飞船", "星际", "高科技", "机械", "scifi", "mecha", "futuristic", "spaceship"]),
        Def(FacetKind.StyleScale, "chinese-ink", "古风水墨", ["古风", "水墨", "国风", "仙侠", "武侠", "汉服", "山水画", "东方古典", "ink", "inkwash", "chinese", "xianxia", "guofeng"]),
        Def(FacetKind.StyleScale, "high-fantasy", "奇幻异界", ["奇幻", "异界", "魔法", "城堡", "龙", "精灵", "西幻", "剑与魔法", "fantasy", "magic", "medieval", "rpg"]),
        Def(FacetKind.StyleScale, "photorealistic", "写实摄影", ["写实", "摄影", "实拍", "真实", "照片", "逼真", "photo", "photorealistic", "realistic", "photography", "real"]),
        Def(FacetKind.StyleScale, "minimal-abstract", "极简抽象", ["极简", "抽象", "几何", "线条", "矢量", "扁平", "图形", "abstract", "geometric", "minimal", "vector", "graphic"]),
        Def(FacetKind.StyleScale, "pixel-retro", "像素复古", ["像素", "像素风", "8bit", "16bit", "点阵", "复古游戏", "pixel", "pixelart", "retrogame", "sprite"]),
        Def(FacetKind.StyleScale, "dark-gothic", "暗黑哥特", ["暗黑", "哥特", "废土", "末世", "魂系", "暗黑奇幻", "颓废", "gothic", "darkfantasy", "wasteland", "apocalyptic"]),
        Def(FacetKind.StyleScale, "urban-city", "都市街景", ["都市", "街景", "城市", "街道", "现代都市", "巷弄", "建筑", "urban", "city", "cityscape", "street", "metropolis"]),
        Def(FacetKind.StyleScale, "nature-ecology", "自然生态", ["自然", "生态", "风景", "山水", "森林", "海洋", "四季", "动物", "植物", "nature", "landscape", "wildlife", "outdoor"])
    ];

    private static readonly Dictionary<FacetKey, VisualCategoryDef> ByKey = BuildLookup();

    private static Dictionary<FacetKey, VisualCategoryDef> BuildLookup()
    {
        var map = new Dictionary<FacetKey, VisualCategoryDef>(64);
        foreach (var def in ColorTones) map[new(def.Kind, def.Id)] = def;
        foreach (var def in BrightnessLevels) map[new(def.Kind, def.Id)] = def;
        foreach (var def in ComplexityLevels) map[new(def.Kind, def.Id)] = def;
        foreach (var def in Moods) map[new(def.Kind, def.Id)] = def;
        foreach (var def in StyleScales) map[new(def.Kind, def.Id)] = def;
        return map;
    }

    private static VisualCategoryDef Def(FacetKind kind, string id, string name, string[] rawAliases)
    {
        var normalized = new HashSet<string>(StringComparer.Ordinal)
        {
            TextKey.Normalize(name),
            TextKey.Normalize(id)
        };
        foreach (string a in rawAliases)
        {
            string n = TextKey.Normalize(a);
            if (n.Length > 0) normalized.Add(n);
        }
        normalized.Remove("");
        return new VisualCategoryDef(kind, id, name, normalized.ToArray());
    }

    internal static bool IsVisualFacet(FacetKind kind) => kind is
        FacetKind.ColorTone or FacetKind.Brightness or FacetKind.Complexity or FacetKind.Mood or FacetKind.StyleScale;

    internal static bool TryGet(FacetKind kind, string? id, out VisualCategoryDef def)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            def = default!;
            return false;
        }
        return ByKey.TryGetValue(new FacetKey(kind, id), out def!);
    }

    internal static string CanonicalId(FacetKind kind, string? id) =>
        TryGet(kind, id, out var def) ? def.Id : (id ?? "");

    internal static string DisplayName(FacetKind kind, string id) =>
        TryGet(kind, id, out var def) ? UiText.Get(def.Name) : id;

    internal static bool MatchesQuery(FacetKind kind, string id, string rawValue, string normalizedValue)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        if (id.Contains(rawValue, StringComparison.OrdinalIgnoreCase)) return true;

        if (TryGet(kind, id, out var def))
        {
            if (def.Name.Contains(rawValue, StringComparison.OrdinalIgnoreCase)) return true;
            if (normalizedValue.Length > 0)
            {
                string[] aliases = def.SearchAliases;
                for (int i = 0; i < aliases.Length; i++)
                {
                    if (aliases[i].Contains(normalizedValue, StringComparison.Ordinal))
                        return true;
                }
            }
            if (UiText.IsEnglish)
            {
                string localized = UiText.Get(def.Name);
                if (localized.Contains(rawValue, StringComparison.OrdinalIgnoreCase)) return true;
                if (normalizedValue.Length > 0
                    && TextKey.Normalize(localized).Contains(normalizedValue, StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }
}
