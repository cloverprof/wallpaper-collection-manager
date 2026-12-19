using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WallArchivist.Services;

internal enum LutToneCategory
{
    None = 0,
    Warm = 1,
    Cool = 2,
    Film = 3,
    Cyber = 4,
    Retro = 5,
    Dark = 6,
    HighContrast = 7,
    Fresh = 8
}

/// <summary>
/// Rich human-readable metadata for every Wallpaper Engine built-in LUT filter.
/// </summary>
internal sealed record WallpaperLutDescriptor(
    string Id,
    int Number,
    string ChineseName,
    string EnglishName,
    string ChineseDescription,
    string EnglishDescription,
    LutToneCategory PrimaryCategory,
    IReadOnlyList<LutToneCategory> Categories,
    IReadOnlyList<string> ChineseTags,
    IReadOnlyList<string> EnglishTags,
    string AccentHex)
{
    public string GetDisplayName(bool? englishOverride = null) =>
        (englishOverride ?? UiText.IsEnglish) ? EnglishName : ChineseName;

    public string GetDescription(bool? englishOverride = null) =>
        (englishOverride ?? UiText.IsEnglish) ? EnglishDescription : ChineseDescription;

    public IReadOnlyList<string> GetTags(bool? englishOverride = null) =>
        (englishOverride ?? UiText.IsEnglish) ? EnglishTags : ChineseTags;
}

/// <summary>
/// Effective Wallpaper Engine color + LUT properties resolved from a WallpaperFilterRecipe.
/// </summary>
internal readonly record struct EffectiveWeColorParameters(
    bool ShowColorOptions,
    int Brightness,
    int Contrast,
    int Saturation,
    int HueShift,
    string BaseLutId,
    int LutStrength);

/// <summary>
/// Persistent, shareable named custom color + LUT filter recipe.
/// </summary>
internal sealed class WallpaperFilterRecipe
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Name { get; set; } = "";
    public int Brightness { get; set; } = 50;
    public int Contrast { get; set; } = 50;
    public int Saturation { get; set; } = 50;
    public int HueShift { get; set; } = 50;

    /// <summary>
    /// Intuitive shadow-mood curve in [-1.0, +1.0]:
    /// Negative deepens shadows (lower brightness + punchier contrast);
    /// Positive lifts shadows into airy soft daylight (higher brightness + softer contrast).
    /// </summary>
    public double ShadowMood { get; set; }

    public string BaseLutId { get; set; } = "";
    public int LutStrength { get; set; } = 100;
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;

    public WallpaperFilterRecipe CloneNormalized() => new()
    {
        Id = string.IsNullOrWhiteSpace(Id) ? Guid.NewGuid().ToString("N")[..12] : Id.Trim(),
        Name = Name.Trim(),
        Brightness = Math.Clamp(Brightness, 0, 100),
        Contrast = Math.Clamp(Contrast, 0, 100),
        Saturation = Math.Clamp(Saturation, 0, 100),
        HueShift = Math.Clamp(HueShift, 0, 100),
        ShadowMood = Math.Round(Math.Clamp(double.IsFinite(ShadowMood) ? ShadowMood : 0.0, -1.0, 1.0), 3),
        BaseLutId = BaseLutId?.Trim() ?? "",
        LutStrength = Math.Clamp(LutStrength, 0, 100),
        CreatedUtc = CreatedUtc == default ? DateTimeOffset.UtcNow : CreatedUtc,
        UpdatedUtc = UpdatedUtc == default ? DateTimeOffset.UtcNow : UpdatedUtc
    };
}

/// <summary>
/// Complete 25-LUT bilingual metadata catalog, category/tag helpers,
/// deterministic ShadowMood curve mapping, and recipe JSON/Base64 share codec.
/// </summary>
internal static class WallpaperColorFilters
{
    private const double ShadowMoodBrightnessSpan = 14.0;
    private const double ShadowMoodContrastSpan = 10.0;

    private static readonly JsonSerializerOptions CompactJson = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly JsonSerializerOptions IndentedJson = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static readonly IReadOnlyList<WallpaperLutDescriptor> AllDescriptors =
    [
        new("", 0, "无", "None",
            "保留壁纸原始色彩与光影，不叠加任何 LUT 滤镜。",
            "Keep original wallpaper colors and lighting with no LUT filter applied.",
            LutToneCategory.None, [LutToneCategory.None],
            ["原色"], ["Original"], "#94A3B8"),

        new("k23_b", 1, "1 鲜明对比", "1 Vibrant Contrast",
            "拉高明暗反差与色彩饱满度，画面更通透锐利，适合动漫与风光壁纸。",
            "Punches up micro-contrast and saturation for crisp, vivid anime and scenic wallpapers.",
            LutToneCategory.HighContrast, [LutToneCategory.HighContrast, LutToneCategory.Fresh],
            ["高对比", "通透"], ["High Contrast", "Vivid"], "#F97316"),

        new("lutx32_adventure", 2, "2 暗夜虹彩", "2 Vibrant Darkness",
            "压暗背景暗部同时点亮霓虹与高光彩度，营造深邃暗夜氛围。",
            "Deepens shadows while keeping highlights and neon hues luminous for dramatic night scenes.",
            LutToneCategory.Dark, [LutToneCategory.Dark, LutToneCategory.Cyber, LutToneCategory.HighContrast],
            ["暗调", "赛博", "高对比"], ["Dark", "Cyber", "High Contrast"], "#6366F1"),

        new("lutx32_coloration", 3, "3 色彩增强", "3 Color Boost",
            "整体提升色彩鲜艳度而不过度压暗阴影，让平淡画面瞬间鲜活。",
            "Boosts overall color richness cleanly without crushing shadows, livening up muted scenes.",
            LutToneCategory.Fresh, [LutToneCategory.Fresh, LutToneCategory.HighContrast],
            ["鲜艳", "高对比"], ["Vivid", "Fresh"], "#EC4899"),

        new("simple_film", 4, "4 阴影增强", "4 Shadow Boost",
            "带有经典胶片暗部颗粒质感，拉深阴影层次且肤色自然柔和。",
            "Adds classic film shadow depth with rich blacks and natural, gentle skin tones.",
            LutToneCategory.Film, [LutToneCategory.Film, LutToneCategory.Dark],
            ["胶片", "暗调"], ["Film", "Dark"], "#475569"),

        new("lutx32_bluenavy", 5, "5 月光", "5 Moon Light",
            "通体沁入静谧深海蓝冷调，宛如月色洒落夜空，适合夜景与护眼暗色桌面。",
            "Bathes the scene in calm deep-navy moonlight tones; ideal for night scenes and low-glare desktops.",
            LutToneCategory.Cool, [LutToneCategory.Cool, LutToneCategory.Dark],
            ["冷调", "暗调"], ["Cool", "Dark"], "#1D4ED8"),

        new("80s_post-apocalyptic_action", 6, "6 深夜", "6 Late Night",
            "八十年代暗夜电影调色，深蓝阴影搭配冷冽高光，极具硬核夜色张力。",
            "80s nocturnal cinema grading with deep midnight blues and crisp, moody highlights.",
            LutToneCategory.Dark, [LutToneCategory.Dark, LutToneCategory.Film, LutToneCategory.Cool],
            ["暗调", "胶片", "冷调"], ["Dark", "Film", "Cool"], "#1E293B"),

        new("desert_4", 7, "7 沙漠", "7 Desert",
            "沙金暖黄与低饱和干爽质感，呈现辽阔炽热的戈壁光影。",
            "Dry golden-sand warmth with slightly muted tones evoking sunlit desert landscapes.",
            LutToneCategory.Warm, [LutToneCategory.Warm, LutToneCategory.Film],
            ["暖调", "胶片"], ["Warm", "Film"], "#D97706"),

        new("desperado", 8, "8 正午阳光", "8 Midday Sun",
            "强烈明媚的暖色日光与高反差，高光透亮，充满盛夏午后冲击力。",
            "Bright, punchy high-contrast sunlight with golden warmth and energetic midday clarity.",
            LutToneCategory.Warm, [LutToneCategory.Warm, LutToneCategory.HighContrast],
            ["暖调", "高对比"], ["Warm", "High Contrast"], "#F59E0B"),

        new("lutx32_dusk", 9, "9 日出", "9 Sunrise",
            "柔和晨曦橙粉与淡蓝阴影交织，温暖清透而不刺眼。",
            "Soft dawn peach highlights paired with airy cool shadows for a gentle sunrise glow.",
            LutToneCategory.Warm, [LutToneCategory.Warm, LutToneCategory.Fresh],
            ["暖调", "清新"], ["Warm", "Fresh"], "#FB923C"),

        new("lutx32_honeyb", 10, "10 蜂蜜", "10 Honey",
            "温润甜蜜的蜂蜜琥珀色调，柔化硬朗边缘，给人物和插画增添暖融质感。",
            "Smooth honey-gold warmth that softens harsh edges and flatters portraits and anime art.",
            LutToneCategory.Warm, [LutToneCategory.Warm, LutToneCategory.Film],
            ["暖调", "胶片"], ["Warm", "Film"], "#EAB308"),

        new("lutx32_sandyskyd", 11, "11 秋天", "11 Autumn",
            "金棕落叶暖意与柔和淡青天空对比，带来浓郁秋日氛围感。",
            "Rich golden-brown foliage tones balanced with soft muted skies for an autumn mood.",
            LutToneCategory.Warm, [LutToneCategory.Warm, LutToneCategory.Retro],
            ["暖调", "复古"], ["Warm", "Retro"], "#C2410C"),

        new("lutx32_slate", 12, "12 现代深褐色", "12 Sepia Modern",
            "克制高级的现代棕褐复古调，保留细节层次而不显陈旧泛黄。",
            "Refined modern sepia grading that delivers nostalgic warmth while preserving crisp detail.",
            LutToneCategory.Retro, [LutToneCategory.Retro, LutToneCategory.Film, LutToneCategory.Warm],
            ["复古", "胶片", "暖调"], ["Retro", "Film", "Warm"], "#78716C"),

        new("lutx32_westernf", 13, "13 西部", "13 Western",
            "粗粝硬朗的西部片暖棕调与深沉暗角反差，凸显故事张力。",
            "Gritty western cinema warmth with earthy browns and bold shadow contrast.",
            LutToneCategory.Film, [LutToneCategory.Film, LutToneCategory.Warm, LutToneCategory.Retro],
            ["胶片", "暖调", "复古"], ["Film", "Warm", "Retro"], "#92400E"),

        new("setting_sun", 14, "14 日落", "14 Sunset",
            "浓烈落日余晖橙红浸润高光，黄昏氛围极强，非常适合逆光与晚霞场景。",
            "Deep amber-crimson sunset glow that enriches backlit scenes and golden-hour skies.",
            LutToneCategory.Warm, [LutToneCategory.Warm, LutToneCategory.Film],
            ["暖调", "胶片"], ["Warm", "Film"], "#EA580C"),

        new("tower", 15, "15 炫色崩裂", "15 Color Crush",
            "极致霓虹青紫撞色与高反差冲击，专为赛博朋克与科幻特效壁纸打造。",
            "Bold neon magenta-cyan color split with intense contrast tailored for cyberpunk and sci-fi.",
            LutToneCategory.Cyber, [LutToneCategory.Cyber, LutToneCategory.HighContrast],
            ["赛博", "高对比"], ["Cyber", "High Contrast"], "#A855F7"),

        new("lutx32_amber", 16, "16 琥珀", "16 Amber",
            "浓郁暖琥珀与暗金影调，柔和护眼，夜间使用桌面也能温暖舒适。",
            "Rich warm amber and dark gold tones that reduce blue glare for cozy evening viewing.",
            LutToneCategory.Warm, [LutToneCategory.Warm, LutToneCategory.Dark],
            ["暖调", "暗调"], ["Warm", "Dark"], "#B45309"),

        new("aliens_2", 17, "17 毒绿色", "17 Toxic Green",
            "科幻霓虹荧光绿与暗影对比，自带黑客帝国与异星赛博冷光感。",
            "Acidic sci-fi emerald-green tint against dark shadows for Matrix-style cyber aesthetics.",
            LutToneCategory.Cyber, [LutToneCategory.Cyber, LutToneCategory.Dark],
            ["赛博", "暗调"], ["Cyber", "Dark"], "#22C55E"),

        new("lutx32_daisy", 18, "18 雏菊", "18 Daisy",
            "轻盈明亮的日系清新奶油暖白调，画面通透减压，适合浅色主题桌面。",
            "Airy pastel daylight tones with gentle creamy warmth, great for bright minimalist desktops.",
            LutToneCategory.Fresh, [LutToneCategory.Fresh, LutToneCategory.Warm],
            ["清新", "暖调"], ["Fresh", "Warm"], "#FACC15"),

        new("lutx32_emeraldd", 19, "19 翡翠", "19 Emerald",
            "深邃青翠森系冷绿调，凸显林木水景的清冷高级感。",
            "Deep forest-emerald cool grading that elevates nature, foliage, and misty water scenes.",
            LutToneCategory.Cool, [LutToneCategory.Cool, LutToneCategory.Film],
            ["冷调", "胶片"], ["Cool", "Film"], "#059669"),

        new("lutx32_ferne", 20, "20 阴天", "20 Overcast",
            "柔和低饱和阴雨冷灰调，削弱刺眼高光，让桌面图标更清晰易读。",
            "Soft desaturated overcast cool-gray grading that tames bright highlights for clean desktop legibility.",
            LutToneCategory.Cool, [LutToneCategory.Cool, LutToneCategory.Fresh],
            ["冷调", "清新"], ["Cool", "Fresh"], "#64748B"),

        new("lutx32_backsea", 21, "21 蓝移", "21 Blueshift",
            "清冽青蓝偏色与海风冷调高光，呈现未来感与清凉通透视效。",
            "Crisp cyan-blue shift with cool oceanic highlights for a sleek, refreshing visual tone.",
            LutToneCategory.Cool, [LutToneCategory.Cool, LutToneCategory.Cyber],
            ["冷调", "赛博"], ["Cool", "Cyber"], "#0EA5E9"),

        new("lutx32_beach", 22, "22 海滩", "22 Beach",
            "澄澈晴空青蓝配温暖沙滩阳光，清爽明快，还原夏日海滨电影感。",
            "Turquoise sky blues paired with sunlit sandy warmth for breezy coastal cinema vibes.",
            LutToneCategory.Fresh, [LutToneCategory.Fresh, LutToneCategory.Warm, LutToneCategory.Cool],
            ["清新", "暖调", "冷调"], ["Fresh", "Warm", "Cool"], "#06B6D4"),

        new("lutx32_studio", 23, "23 影棚布光", "23 Studio Lighting",
            "平衡细腻的棚拍中性对比与立体高光，提升人物主体质感而不偏色。",
            "Balanced neutral studio contrast and sculpted highlights that sharpen subjects without color cast.",
            LutToneCategory.HighContrast, [LutToneCategory.HighContrast, LutToneCategory.Film],
            ["高对比", "胶片"], ["High Contrast", "Film"], "#E2E8F0"),

        new("sharp_wasteland", 24, "24 荒原", "24 Wasteland",
            "低饱和灰褐冷峻废土质感叠加硬朗锐化对比，末世氛围十足。",
            "Bleached, desaturated post-apocalyptic earth tones with sharp, rugged contrast.",
            LutToneCategory.Retro, [LutToneCategory.Retro, LutToneCategory.HighContrast, LutToneCategory.Dark],
            ["复古", "高对比", "暗调"], ["Retro", "High Contrast", "Dark"], "#71717A"),

        new("gamebob_2", 25, "25 复古掌机", "25 Retro Handheld",
            "经典复古像素掌机单色橄榄绿液晶质感，瞬间化身怀旧游戏风桌面。",
            "Classic monochrome olive-green LCD handheld screen palette for instant retro gaming nostalgia.",
            LutToneCategory.Retro, [LutToneCategory.Retro, LutToneCategory.Cyber],
            ["复古", "赛博"], ["Retro", "Cyber"], "#84CC16")
    ];

    private static readonly Dictionary<string, WallpaperLutDescriptor> ById =
        AllDescriptors.ToDictionary(d => d.Id, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Returns only the 25 actual LUT filters (excluding the empty "None" option).
    /// </summary>
    public static IReadOnlyList<WallpaperLutDescriptor> GetLutDescriptors() =>
        AllDescriptors.Skip(1).ToArray();

    public static WallpaperLutDescriptor? FindById(string? lutId) =>
        ById.TryGetValue(lutId?.Trim() ?? "", out var desc) ? desc : null;

    public static string GetCategoryLabel(LutToneCategory category, bool? englishOverride = null)
    {
        bool en = englishOverride ?? UiText.IsEnglish;
        return category switch
        {
            LutToneCategory.None => en ? "Original" : "原色",
            LutToneCategory.Warm => en ? "Warm" : "暖调",
            LutToneCategory.Cool => en ? "Cool" : "冷调",
            LutToneCategory.Film => en ? "Film" : "胶片",
            LutToneCategory.Cyber => en ? "Cyber" : "赛博",
            LutToneCategory.Retro => en ? "Retro" : "复古",
            LutToneCategory.Dark => en ? "Dark" : "暗调",
            LutToneCategory.HighContrast => en ? "High Contrast" : "高对比",
            LutToneCategory.Fresh => en ? "Fresh" : "清新",
            _ => en ? "All" : "全部"
        };
    }

    public static IReadOnlyList<WallpaperLutDescriptor> FilterByCategory(LutToneCategory? category, bool includeNone = true)
    {
        IEnumerable<WallpaperLutDescriptor> source = includeNone ? AllDescriptors : AllDescriptors.Skip(1);
        if (category is null) return source.ToArray();
        return source.Where(d => d.Categories.Contains(category.Value)).ToArray();
    }

    public static IReadOnlyList<WallpaperLutDescriptor> Search(string? query, LutToneCategory? category = null, bool includeNone = true)
    {
        var items = FilterByCategory(category, includeNone);
        if (string.IsNullOrWhiteSpace(query)) return items;

        string q = query.Trim();
        return items.Where(d =>
            d.Id.Contains(q, StringComparison.OrdinalIgnoreCase)
            || d.ChineseName.Contains(q, StringComparison.OrdinalIgnoreCase)
            || d.EnglishName.Contains(q, StringComparison.OrdinalIgnoreCase)
            || d.ChineseDescription.Contains(q, StringComparison.OrdinalIgnoreCase)
            || d.EnglishDescription.Contains(q, StringComparison.OrdinalIgnoreCase)
            || d.ChineseTags.Any(t => t.Contains(q, StringComparison.OrdinalIgnoreCase))
            || d.EnglishTags.Any(t => t.Contains(q, StringComparison.OrdinalIgnoreCase))).ToArray();
    }

    /// <summary>
    /// Deterministically maps recipe sliders + ShadowMood [-1..+1] onto exact WE color/LUT property values.
    /// ShadowMood = 0 preserves Brightness & Contrast identically;
    /// ShadowMood &lt; 0 deepens shadows (brightness down, contrast up);
    /// ShadowMood &gt; 0 lifts shadows softly (brightness up, contrast down).
    /// </summary>
    public static EffectiveWeColorParameters ResolveEffectiveWeColorParams(WallpaperFilterRecipe recipe)
    {
        var norm = recipe.CloneNormalized();
        double mood = norm.ShadowMood;
        int effBrs = Math.Clamp((int)Math.Round(norm.Brightness + mood * ShadowMoodBrightnessSpan), 0, 100);
        int effCon = Math.Clamp((int)Math.Round(norm.Contrast - mood * ShadowMoodContrastSpan), 0, 100);
        int effSa = norm.Saturation;
        int effHue = norm.HueShift;

        bool enableColorOptions = effBrs != 50 || effCon != 50 || effSa != 50 || effHue != 50;
        string lutId = norm.BaseLutId;
        int lutAmt = string.IsNullOrEmpty(lutId) ? 100 : norm.LutStrength;

        return new EffectiveWeColorParameters(
            enableColorOptions,
            effBrs,
            effCon,
            effSa,
            effHue,
            lutId,
            lutAmt);
    }

    /// <summary>
    /// Produces the exact 7 Wallpaper Engine color &amp; LUT property keys for this recipe.
    /// </summary>
    public static Dictionary<string, JsonNode?> ToWePropertyDelta(WallpaperFilterRecipe recipe)
    {
        var p = ResolveEffectiveWeColorParams(recipe);
        return new Dictionary<string, JsonNode?>(7, StringComparer.OrdinalIgnoreCase)
        {
            ["wec_e"] = JsonValue.Create(p.ShowColorOptions),
            ["wec_brs"] = JsonValue.Create(p.Brightness),
            ["wec_con"] = JsonValue.Create(p.Contrast),
            ["wec_sa"] = JsonValue.Create(p.Saturation),
            ["wec_hue"] = JsonValue.Create(p.HueShift),
            ["wcc_v"] = JsonValue.Create(p.BaseLutId),
            ["wcc_amt"] = JsonValue.Create(p.LutStrength)
        };
    }

    /// <summary>
    /// Applies a custom filter recipe onto a wallpaper's live WE property map and returns the mutated delta.
    /// </summary>
    public static Dictionary<string, JsonNode?> ApplyToConfig(
        WallpaperFilterRecipe recipe,
        IDictionary<string, JsonNode?> targetValues)
    {
        var delta = ToWePropertyDelta(recipe);
        foreach (var (k, v) in delta)
            targetValues[k] = v?.DeepClone();
        return delta;
    }

    /// <summary>
    /// Captures a wallpaper's current WE color + LUT values as a new WallpaperFilterRecipe.
    /// </summary>
    public static WallpaperFilterRecipe FromWePropertyValues(
        string name,
        IReadOnlyDictionary<string, JsonNode?> values,
        double shadowMood = 0.0)
    {
        bool colorEnabled = ReadBool(values, "wec_e", false);
        int brs = colorEnabled ? ReadInt(values, "wec_brs", 50) : 50;
        int con = colorEnabled ? ReadInt(values, "wec_con", 50) : 50;
        int sa = colorEnabled ? ReadInt(values, "wec_sa", 50) : 50;
        int hue = colorEnabled ? ReadInt(values, "wec_hue", 50) : 50;
        string lutId = ReadString(values, "wcc_v", "");
        int lutAmt = ReadInt(values, "wcc_amt", 100);

        return new WallpaperFilterRecipe
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            Name = name,
            Brightness = brs,
            Contrast = con,
            Saturation = sa,
            HueShift = hue,
            ShadowMood = shadowMood,
            BaseLutId = lutId,
            LutStrength = lutAmt,
            CreatedUtc = DateTimeOffset.UtcNow,
            UpdatedUtc = DateTimeOffset.UtcNow
        }.CloneNormalized();
    }

    public static string ExportRecipeJson(WallpaperFilterRecipe recipe)
    {
        var norm = recipe.CloneNormalized();
        var obj = new JsonObject
        {
            ["schema"] = "wallarchivist.filter-recipe.v1",
            ["id"] = norm.Id,
            ["name"] = norm.Name,
            ["brightness"] = norm.Brightness,
            ["contrast"] = norm.Contrast,
            ["saturation"] = norm.Saturation,
            ["hueShift"] = norm.HueShift,
            ["shadowMood"] = norm.ShadowMood,
            ["baseLutId"] = norm.BaseLutId,
            ["lutStrength"] = norm.LutStrength,
            ["createdUtc"] = norm.CreatedUtc
        };
        return obj.ToJsonString(IndentedJson);
    }

    public static string ExportRecipeBase64(WallpaperFilterRecipe recipe)
    {
        var norm = recipe.CloneNormalized();
        var obj = new JsonObject
        {
            ["schema"] = "wallarchivist.filter-recipe.v1",
            ["id"] = norm.Id,
            ["name"] = norm.Name,
            ["brightness"] = norm.Brightness,
            ["contrast"] = norm.Contrast,
            ["saturation"] = norm.Saturation,
            ["hueShift"] = norm.HueShift,
            ["shadowMood"] = norm.ShadowMood,
            ["baseLutId"] = norm.BaseLutId,
            ["lutStrength"] = norm.LutStrength,
            ["createdUtc"] = norm.CreatedUtc
        };
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(obj.ToJsonString(CompactJson)));
    }

    public static WallpaperFilterRecipe ParseRecipeSharePayload(string rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
            throw new FormatException(UiText.Get("预设内容为空。"));

        string trimmed = rawInput.Trim();
        string jsonText = trimmed;
        if (!trimmed.StartsWith('{'))
        {
            try
            {
                jsonText = Encoding.UTF8.GetString(Convert.FromBase64String(trimmed)).Trim();
            }
            catch (FormatException)
            {
                throw new FormatException(UiText.Get("无法解析预设内容，请提供有效的 JSON 或 Base64 字符串。"));
            }
        }

        JsonNode? parsed;
        try { parsed = JsonNode.Parse(jsonText); }
        catch (JsonException) { throw new FormatException(UiText.Get("JSON 格式有误，请检查后重试。")); }

        if (parsed is not JsonObject obj)
            throw new FormatException(UiText.Get("预设 JSON 根节点必须是对象。"));

        // Verify at least one recognized filter recipe or WE color key exists so arbitrary JSON is rejected cleanly.
        bool hasKnownField = obj.Any(kv => kv.Key.ToLowerInvariant() is
            "schema" or "brightness" or "contrast" or "saturation" or "hueshift"
            or "shadowmood" or "baselutid" or "lutstrength"
            or "wec_brs" or "wec_con" or "wec_sa" or "wec_hue" or "wcc_v" or "wcc_amt");
        if (!hasKnownField)
            throw new FormatException(UiText.Get("无法解析预设内容，请提供有效的 JSON 或 Base64 字符串。"));

        string id = ReadJsonString(obj, "id") ?? Guid.NewGuid().ToString("N")[..12];
        string name = ReadJsonString(obj, "name") ?? (UiText.IsEnglish ? "Imported Filter" : "导入的滤镜配方");
        int brs = ReadJsonInt(obj, "brightness") ?? ReadJsonInt(obj, "wec_brs") ?? 50;
        int con = ReadJsonInt(obj, "contrast") ?? ReadJsonInt(obj, "wec_con") ?? 50;
        int sa = ReadJsonInt(obj, "saturation") ?? ReadJsonInt(obj, "wec_sa") ?? 50;
        int hue = ReadJsonInt(obj, "hueShift") ?? ReadJsonInt(obj, "wec_hue") ?? 50;
        double mood = ReadJsonDouble(obj, "shadowMood") ?? 0.0;
        string baseLut = ReadJsonString(obj, "baseLutId") ?? ReadJsonString(obj, "wcc_v") ?? "";
        int lutAmt = ReadJsonInt(obj, "lutStrength") ?? ReadJsonInt(obj, "wcc_amt") ?? 100;

        DateTimeOffset createdUtc = DateTimeOffset.UtcNow;
        if (ReadJsonString(obj, "createdUtc") is { Length: > 0 } createdText
            && DateTimeOffset.TryParse(createdText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedTime))
        {
            createdUtc = parsedTime;
        }

        return new WallpaperFilterRecipe
        {
            Id = id,
            Name = name,
            Brightness = brs,
            Contrast = con,
            Saturation = sa,
            HueShift = hue,
            ShadowMood = mood,
            BaseLutId = baseLut,
            LutStrength = lutAmt,
            CreatedUtc = createdUtc,
            UpdatedUtc = DateTimeOffset.UtcNow
        }.CloneNormalized();
    }

    private static string? ReadJsonString(JsonObject obj, string key)
    {
        foreach (var (k, v) in obj)
        {
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase) && v is JsonValue jv && jv.TryGetValue<string>(out var s))
                return s;
        }
        return null;
    }

    private static int? ReadJsonInt(JsonObject obj, string key)
    {
        double? d = ReadJsonDouble(obj, key);
        return d is { } val ? (int)Math.Round(val) : null;
    }

    private static double? ReadJsonDouble(JsonObject obj, string key)
    {
        foreach (var (k, v) in obj)
        {
            if (!string.Equals(k, key, StringComparison.OrdinalIgnoreCase) || v is not JsonValue jv) continue;
            if (jv.TryGetValue<double>(out double d) && double.IsFinite(d)) return d;
            if (jv.TryGetValue<int>(out int i)) return i;
            if (jv.TryGetValue<long>(out long l)) return l;
            if (jv.TryGetValue<string>(out var s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double p) && double.IsFinite(p))
                return p;
        }
        return null;
    }

    private static int ReadInt(IReadOnlyDictionary<string, JsonNode?> values, string key, int fallback)
    {
        if (!values.TryGetValue(key, out var node) || node is not JsonValue v) return fallback;
        if (v.TryGetValue<int>(out int i)) return i;
        if (v.TryGetValue<long>(out long l)) return (int)l;
        if (v.TryGetValue<double>(out double d) && double.IsFinite(d)) return (int)Math.Round(d);
        if (v.TryGetValue<string>(out var s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double p))
            return (int)Math.Round(p);
        return fallback;
    }

    private static bool ReadBool(IReadOnlyDictionary<string, JsonNode?> values, string key, bool fallback)
    {
        if (!values.TryGetValue(key, out var node) || node is not JsonValue v) return fallback;
        if (v.TryGetValue<bool>(out bool b)) return b;
        if (v.TryGetValue<int>(out int i)) return i != 0;
        if (v.TryGetValue<string>(out var s)) return s.Equals("true", StringComparison.OrdinalIgnoreCase) || s == "1";
        return fallback;
    }

    private static string ReadString(IReadOnlyDictionary<string, JsonNode?> values, string key, string fallback) =>
        values.TryGetValue(key, out var node) && node is JsonValue v && v.TryGetValue<string>(out var s) ? s : fallback;
}
