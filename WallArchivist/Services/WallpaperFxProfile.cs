using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using WallArchivist.Classification;

namespace WallArchivist.Services;

/// <summary>
/// Spatial anchor mode for the static atmospheric mist layer.
/// </summary>
public enum FogPlacement
{
    Bottom = 0,
    Top = 1,
    Edges = 2,
    Full = 3
}

/// <summary>
/// Line orientation mode for CRT / terminal scanlines.
/// </summary>
public enum ScanlineOrientation
{
    Horizontal = 0,
    Vertical = 1,
    Grid = 2
}

/// <summary>
/// Per-wallpaper GPU desktop atmosphere &amp; optical filter profile.
/// Pure data model with strict finite clamping, value equality, and zero-waste power-state flags.
/// </summary>
public sealed class WallpaperFxProfile : IEquatable<WallpaperFxProfile>
{
    public const string DefaultStaticFogColorHex = "#D8E4F2";
    public const string DefaultDynamicFogColorHex = "#DCE8F8";
    public const string DefaultDustColorHex = "#FFF4DC";
    public const string DefaultScanlineColorHex = "#000000";

    public const double DefaultVignetteRadius = 62.0;
    public const double DefaultGrainScale = 100.0;
    public const double DefaultScanlineDensity = 2.0;
    public const double DefaultScanlineFlicker = 0.0;
    public const double DefaultScanlineFlickerSpeed = 100.0;
    public const double DefaultStaticFogHeight = 48.0;
    public const double DefaultDynamicFogSpeed = 60.0;
    public const double DefaultDynamicFogScale = 100.0;
    public const double DefaultDynamicFogHeight = 58.0;
    public const double DefaultDynamicFogAngleDeg = 15.0;
    public const double DefaultDustSpeed = 55.0;
    public const double DefaultDustSize = 100.0;

    private const double Epsilon = 0.01;

    /// <summary>Master toggle. Defaults to false when all sliders are neutral.</summary>
    public bool Enabled { get; set; }

    // --- Color & Tone ---
    /// <summary>-100..+100 (0 = neutral; cool moonlight blue &lt;-&gt; warm golden amber).</summary>
    public double Temperature { get; set; }

    /// <summary>-100..+100 (0 = neutral; emerald/cyan &lt;-&gt; rose/magenta).</summary>
    public double Tint { get; set; }

    /// <summary>-50..+100 (0 = neutral; positive lifts deep shadows into matte cinema fade, negative deepens darks).</summary>
    public double BlackPoint { get; set; }

    /// <summary>0..80 (0 = off; gentle eye-care neutral screen dim).</summary>
    public double NightDim { get; set; }

    /// <summary>0..100 smooth elliptical vignette opacity.</summary>
    public double VignetteStrength { get; set; }

    /// <summary>20..95 (default 62) vignette inner clear radius percentage.</summary>
    public double VignetteRadius { get; set; } = DefaultVignetteRadius;

    // --- Film & Texture ---
    /// <summary>0..100 analog 35mm hash grain strength.</summary>
    public double GrainStrength { get; set; }

    /// <summary>50..250 (default 100) grain texel scale percentage.</summary>
    public double GrainScale { get; set; } = DefaultGrainScale;

    /// <summary>Whether film grain animates at 24fps cinema shutter (default true).</summary>
    public bool GrainAnimated { get; set; } = true;

    /// <summary>0..100 CRT scanline strength.</summary>
    public double ScanlineStrength { get; set; }

    /// <summary>1..4 (default 2) CRT scanline pixel pitch.</summary>
    public double ScanlineDensity { get; set; } = DefaultScanlineDensity;

    /// <summary>CRT / terminal scanline orientation (Horizontal / Vertical / Grid).</summary>
    public ScanlineOrientation ScanlineOrientation { get; set; } = ScanlineOrientation.Horizontal;

    /// <summary>CRT / terminal scanline tint color in #RRGGBB format (default #000000).</summary>
    public string ScanlineColorHex { get; set; } = DefaultScanlineColorHex;

    /// <summary>0..100 (default 0 = static zero GPU power) dynamic random signal flicker &amp; interference streaks.</summary>
    public double ScanlineFlicker { get; set; } = DefaultScanlineFlicker;

    /// <summary>20..250 (default 100) dynamic scanline flicker speed percentage.</summary>
    public double ScanlineFlickerSpeed { get; set; } = DefaultScanlineFlickerSpeed;

    // --- Atmosphere & Fog ---
    /// <summary>0..100 static mist density.</summary>
    public double StaticFogDensity { get; set; }

    /// <summary>15..100 (default 48) static mist reach percentage.</summary>
    public double StaticFogHeight { get; set; } = DefaultStaticFogHeight;

    /// <summary>Static mist spatial placement (Bottom / Top / Edges / Full).</summary>
    public FogPlacement StaticFogPlacement { get; set; } = FogPlacement.Bottom;

    /// <summary>Static mist color in #RRGGBB format (default #D8E4F2).</summary>
    public string StaticFogColorHex { get; set; } = DefaultStaticFogColorHex;

    /// <summary>0..100 animated volumetric FBM drift fog density.</summary>
    public double DynamicFogDensity { get; set; }

    /// <summary>10..200 (default 60) dynamic fog drift speed percentage.</summary>
    public double DynamicFogSpeed { get; set; } = DefaultDynamicFogSpeed;

    /// <summary>40..200 (default 100) dynamic fog cloud scale percentage.</summary>
    public double DynamicFogScale { get; set; } = DefaultDynamicFogScale;

    /// <summary>20..100 (default 58) dynamic fog vertical reach percentage.</summary>
    public double DynamicFogHeight { get; set; } = DefaultDynamicFogHeight;

    /// <summary>-180..180 (default 15) dynamic fog drift direction in degrees.</summary>
    public double DynamicFogAngleDeg { get; set; } = DefaultDynamicFogAngleDeg;

    /// <summary>Dynamic fog color in #RRGGBB format (default #DCE8F8).</summary>
    public string DynamicFogColorHex { get; set; } = DefaultDynamicFogColorHex;

    /// <summary>0..100 floating ambient dust / bokeh motes density.</summary>
    public double DustDensity { get; set; }

    /// <summary>10..200 (default 55) dust drift speed percentage.</summary>
    public double DustSpeed { get; set; } = DefaultDustSpeed;

    /// <summary>50..200 (default 100) dust particle size percentage.</summary>
    public double DustSize { get; set; } = DefaultDustSize;

    /// <summary>Dust mote tint color in #RRGGBB format (default #FFF4DC).</summary>
    public string DustColorHex { get; set; } = DefaultDustColorHex;

    /// <summary>True when at least one visual effect intensity slider is non-zero.</summary>
    [JsonIgnore]
    public bool HasAnyEffect =>
        Math.Abs(Temperature) > Epsilon
        || Math.Abs(Tint) > Epsilon
        || Math.Abs(BlackPoint) > Epsilon
        || NightDim > Epsilon
        || VignetteStrength > Epsilon
        || GrainStrength > Epsilon
        || ScanlineStrength > Epsilon
        || StaticFogDensity > Epsilon
        || DynamicFogDensity > Epsilon
        || DustDensity > Epsilon;

    /// <summary>True when all effect sliders are at neutral/off defaults.</summary>
    [JsonIgnore]
    public bool IsDefault => !HasAnyEffect;

    /// <summary>True when the GPU overlay should actually render (master toggle ON and at least one non-zero effect).</summary>
    [JsonIgnore]
    public bool IsActive => Enabled && HasAnyEffect;

    /// <summary>
    /// True when the active profile requires continuous time-driven frame ticks (~30fps).
    /// Static-only profiles (e.g. Temperature + Vignette + Static Fog + non-animated grain) return false
    /// so the renderer draws exactly ONE frame and uses 0.0% steady-state GPU.
    /// </summary>
    [JsonIgnore]
    public bool HasAnimation =>
        IsActive && (
            DynamicFogDensity > Epsilon
            || DustDensity > Epsilon
            || (GrainStrength > Epsilon && GrainAnimated)
            || (ScanlineStrength > Epsilon && ScanlineFlicker > Epsilon));

    /// <summary>Creates a fresh neutral default profile (Enabled = false).</summary>
    public static WallpaperFxProfile CreateDefault() => new();

    /// <summary>
    /// Returns a clamped, finite, hex-normalized clone of this profile.
    /// </summary>
    public WallpaperFxProfile CloneNormalized() => new()
    {
        Enabled = Enabled,
        Temperature = ClampFinite(Temperature, -100.0, 100.0, 0.0),
        Tint = ClampFinite(Tint, -100.0, 100.0, 0.0),
        BlackPoint = ClampFinite(BlackPoint, -50.0, 100.0, 0.0),
        NightDim = ClampFinite(NightDim, 0.0, 80.0, 0.0),
        VignetteStrength = ClampFinite(VignetteStrength, 0.0, 100.0, 0.0),
        VignetteRadius = ClampFinite(VignetteRadius, 20.0, 95.0, DefaultVignetteRadius),
        GrainStrength = ClampFinite(GrainStrength, 0.0, 100.0, 0.0),
        GrainScale = ClampFinite(GrainScale, 50.0, 250.0, DefaultGrainScale),
        GrainAnimated = GrainAnimated,
        ScanlineStrength = ClampFinite(ScanlineStrength, 0.0, 100.0, 0.0),
        ScanlineDensity = ClampFinite(ScanlineDensity, 1.0, 4.0, DefaultScanlineDensity),
        ScanlineOrientation = Enum.IsDefined(ScanlineOrientation) ? ScanlineOrientation : ScanlineOrientation.Horizontal,
        ScanlineColorHex = NormalizeColorHex(ScanlineColorHex, DefaultScanlineColorHex),
        ScanlineFlicker = ClampFinite(ScanlineFlicker, 0.0, 100.0, DefaultScanlineFlicker),
        ScanlineFlickerSpeed = ClampFinite(ScanlineFlickerSpeed, 20.0, 250.0, DefaultScanlineFlickerSpeed),
        StaticFogDensity = ClampFinite(StaticFogDensity, 0.0, 100.0, 0.0),
        StaticFogHeight = ClampFinite(StaticFogHeight, 15.0, 100.0, DefaultStaticFogHeight),
        StaticFogPlacement = Enum.IsDefined(StaticFogPlacement) ? StaticFogPlacement : FogPlacement.Bottom,
        StaticFogColorHex = NormalizeColorHex(StaticFogColorHex, DefaultStaticFogColorHex),
        DynamicFogDensity = ClampFinite(DynamicFogDensity, 0.0, 100.0, 0.0),
        DynamicFogSpeed = ClampFinite(DynamicFogSpeed, 10.0, 200.0, DefaultDynamicFogSpeed),
        DynamicFogScale = ClampFinite(DynamicFogScale, 40.0, 200.0, DefaultDynamicFogScale),
        DynamicFogHeight = ClampFinite(DynamicFogHeight, 20.0, 100.0, DefaultDynamicFogHeight),
        DynamicFogAngleDeg = ClampFinite(DynamicFogAngleDeg, -180.0, 180.0, DefaultDynamicFogAngleDeg),
        DynamicFogColorHex = NormalizeColorHex(DynamicFogColorHex, DefaultDynamicFogColorHex),
        DustDensity = ClampFinite(DustDensity, 0.0, 100.0, 0.0),
        DustSpeed = ClampFinite(DustSpeed, 10.0, 200.0, DefaultDustSpeed),
        DustSize = ClampFinite(DustSize, 50.0, 200.0, DefaultDustSize),
        DustColorHex = NormalizeColorHex(DustColorHex, DefaultDustColorHex)
    };

    /// <summary>
    /// Returns a normalized clone that automatically enables <see cref="Enabled"/> whenever any slider
    /// moves off neutral default (for seamless slider dragging in Studio V2).
    /// </summary>
    public WallpaperFxProfile WithAutoEnabled()
    {
        var clone = CloneNormalized();
        if (clone.HasAnyEffect)
            clone.Enabled = true;
        return clone;
    }

    /// <summary>
    /// Enables this profile in-place if any effect slider is non-zero.
    /// </summary>
    public void AutoEnableIfModified()
    {
        if (HasAnyEffect)
            Enabled = true;
    }

    public bool Equals(WallpaperFxProfile? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null) return false;
        return Enabled == other.Enabled
            && NearlyEqual(Temperature, other.Temperature)
            && NearlyEqual(Tint, other.Tint)
            && NearlyEqual(BlackPoint, other.BlackPoint)
            && NearlyEqual(NightDim, other.NightDim)
            && NearlyEqual(VignetteStrength, other.VignetteStrength)
            && NearlyEqual(VignetteRadius, other.VignetteRadius)
            && NearlyEqual(GrainStrength, other.GrainStrength)
            && NearlyEqual(GrainScale, other.GrainScale)
            && GrainAnimated == other.GrainAnimated
            && NearlyEqual(ScanlineStrength, other.ScanlineStrength)
            && NearlyEqual(ScanlineDensity, other.ScanlineDensity)
            && ScanlineOrientation == other.ScanlineOrientation
            && StringComparer.OrdinalIgnoreCase.Equals(ScanlineColorHex, other.ScanlineColorHex)
            && NearlyEqual(ScanlineFlicker, other.ScanlineFlicker)
            && NearlyEqual(ScanlineFlickerSpeed, other.ScanlineFlickerSpeed)
            && NearlyEqual(StaticFogDensity, other.StaticFogDensity)
            && NearlyEqual(StaticFogHeight, other.StaticFogHeight)
            && StaticFogPlacement == other.StaticFogPlacement
            && StringComparer.OrdinalIgnoreCase.Equals(StaticFogColorHex, other.StaticFogColorHex)
            && NearlyEqual(DynamicFogDensity, other.DynamicFogDensity)
            && NearlyEqual(DynamicFogSpeed, other.DynamicFogSpeed)
            && NearlyEqual(DynamicFogScale, other.DynamicFogScale)
            && NearlyEqual(DynamicFogHeight, other.DynamicFogHeight)
            && NearlyEqual(DynamicFogAngleDeg, other.DynamicFogAngleDeg)
            && StringComparer.OrdinalIgnoreCase.Equals(DynamicFogColorHex, other.DynamicFogColorHex)
            && NearlyEqual(DustDensity, other.DustDensity)
            && NearlyEqual(DustSpeed, other.DustSpeed)
            && NearlyEqual(DustSize, other.DustSize)
            && StringComparer.OrdinalIgnoreCase.Equals(DustColorHex, other.DustColorHex);
    }

    public override bool Equals(object? obj) => Equals(obj as WallpaperFxProfile);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Enabled);
        hash.Add(Math.Round(Temperature, 2));
        hash.Add(Math.Round(Tint, 2));
        hash.Add(Math.Round(BlackPoint, 2));
        hash.Add(Math.Round(NightDim, 2));
        hash.Add(Math.Round(VignetteStrength, 2));
        hash.Add(Math.Round(VignetteRadius, 2));
        hash.Add(Math.Round(GrainStrength, 2));
        hash.Add(Math.Round(GrainScale, 2));
        hash.Add(GrainAnimated);
        hash.Add(Math.Round(ScanlineStrength, 2));
        hash.Add(Math.Round(ScanlineDensity, 2));
        hash.Add(ScanlineOrientation);
        hash.Add(ScanlineColorHex, StringComparer.OrdinalIgnoreCase);
        hash.Add(Math.Round(ScanlineFlicker, 2));
        hash.Add(Math.Round(ScanlineFlickerSpeed, 2));
        hash.Add(Math.Round(StaticFogDensity, 2));
        hash.Add(Math.Round(StaticFogHeight, 2));
        hash.Add(StaticFogPlacement);
        hash.Add(StaticFogColorHex, StringComparer.OrdinalIgnoreCase);
        hash.Add(Math.Round(DynamicFogDensity, 2));
        hash.Add(Math.Round(DynamicFogSpeed, 2));
        hash.Add(Math.Round(DynamicFogScale, 2));
        hash.Add(Math.Round(DynamicFogHeight, 2));
        hash.Add(Math.Round(DynamicFogAngleDeg, 2));
        hash.Add(DynamicFogColorHex, StringComparer.OrdinalIgnoreCase);
        hash.Add(Math.Round(DustDensity, 2));
        hash.Add(Math.Round(DustSpeed, 2));
        hash.Add(Math.Round(DustSize, 2));
        hash.Add(DustColorHex, StringComparer.OrdinalIgnoreCase);
        return hash.ToHashCode();
    }

    internal static (float R, float G, float B) ParseColorFloat3(string? hex, string fallbackHex)
    {
        if (!WallpaperColorMath.TryParseHex(hex, out var rgb)
            && !WallpaperColorMath.TryParseHex(fallbackHex, out rgb))
        {
            rgb = (216, 228, 242);
        }
        return (rgb.R / 255f, rgb.G / 255f, rgb.B / 255f);
    }

    internal static string NormalizeColorHex(string? raw, string fallbackHex)
    {
        if (WallpaperColorMath.TryParseHex(raw, out var rgb))
            return WallpaperColorMath.ToHex(rgb.R, rgb.G, rgb.B);
        return fallbackHex;
    }

    private static double ClampFinite(double value, double min, double max, double fallback)
    {
        if (!double.IsFinite(value)) return fallback;
        return Math.Round(Math.Clamp(value, min, max), 2);
    }

    private static bool NearlyEqual(double a, double b) => Math.Abs(a - b) <= 0.005;
}

/// <summary>
/// Optional Wallpaper Engine native color/LUT suggestion paired with a built-in GPU FX preset.
/// Studio V2 (Task 28B) can apply both the WE native layer and the GPU FX layer in one click.
/// </summary>
public sealed record WallpaperFxWeNativeSuggestion(
    int? Brightness = null,
    int? Contrast = null,
    int? Saturation = null,
    int? HueShift = null,
    string? BaseLutId = null,
    int? LutStrength = null);

/// <summary>
/// Curated built-in atmosphere &amp; optical filter preset definition.
/// </summary>
public sealed class WallpaperFxPreset
{
    private readonly WallpaperFxProfile _template;

    public required string Id { get; init; }
    public required string ChineseName { get; init; }
    public required string EnglishName { get; init; }
    public required string ChineseDescription { get; init; }
    public required string EnglishDescription { get; init; }
    public required string AccentHex { get; init; }
    public WallpaperFxWeNativeSuggestion? WeNativeSuggestion { get; init; }

    public WallpaperFxPreset(WallpaperFxProfile template)
    {
        _template = template.CloneNormalized();
    }

    /// <summary>Returns a fresh normalized clone so callers cannot mutate built-in presets.</summary>
    public WallpaperFxProfile CreateProfile() => _template.CloneNormalized();

    public string GetDisplayName(bool? englishOverride = null) =>
        (englishOverride ?? UiText.IsEnglish) ? EnglishName : ChineseName;

    public string GetDescription(bool? englishOverride = null) =>
        (englishOverride ?? UiText.IsEnglish) ? EnglishDescription : ChineseDescription;
}

/// <summary>
/// Catalog of 6 curated built-in GPU atmosphere &amp; optical filter presets.
/// </summary>
public static class WallpaperFxPresets
{
    public static readonly IReadOnlyList<WallpaperFxPreset> All =
    [
        new WallpaperFxPreset(new WallpaperFxProfile
        {
            Enabled = true,
            Temperature = 14,
            BlackPoint = 16,
            GrainStrength = 22,
            GrainAnimated = true,
            VignetteStrength = 32
        })
        {
            Id = "film_35mm",
            ChineseName = "35mm 胶片",
            EnglishName = "35mm Film",
            ChineseDescription = "微暖琥珀色温、哑光暗部淡入、24fps 电影颗粒与柔和光学暗角。",
            EnglishDescription = "Subtle warm tone, matte lifted blacks, 24fps 35mm grain, and soft optical vignette.",
            AccentHex = "#D97706",
            WeNativeSuggestion = new(Contrast: 54, Saturation: 46, BaseLutId: "simple_film", LutStrength: 35)
        },

        new WallpaperFxPreset(new WallpaperFxProfile
        {
            Enabled = true,
            Temperature = 6,
            DynamicFogDensity = 38,
            DynamicFogSpeed = 45,
            DynamicFogHeight = 52,
            DustDensity = 26
        })
        {
            Id = "morning_mist",
            ChineseName = "清晨薄雾",
            EnglishName = "Morning Mist",
            ChineseDescription = "微暖晨光叠加底部体积流动薄雾与缓慢飘浮的空气微尘光斑。",
            EnglishDescription = "Gentle dawn warmth layered with drifting lower volumetric mist and floating sunlit dust.",
            AccentHex = "#38BDF8",
            WeNativeSuggestion = new(Brightness: 53, Contrast: 48, Saturation: 50)
        },

        new WallpaperFxPreset(new WallpaperFxProfile
        {
            Enabled = true,
            Temperature = -24,
            Tint = -6,
            StaticFogDensity = 28,
            StaticFogPlacement = FogPlacement.Bottom,
            VignetteStrength = 38,
            NightDim = 14
        })
        {
            Id = "rainy_night",
            ChineseName = "冷调雨夜",
            EnglishName = "Rainy Night",
            ChineseDescription = "月光冷蓝色温、微青色调、底部静谧薄雾、深邃暗角与轻度护眼压暗。",
            EnglishDescription = "Cool moonlight tone, emerald tint, low static mist, moody vignette, and subtle night dim.",
            AccentHex = "#3B82F6",
            WeNativeSuggestion = new(Brightness: 47, Contrast: 53, Saturation: 46, BaseLutId: "lutx32_bluenavy", LutStrength: 30)
        },

        new WallpaperFxPreset(new WallpaperFxProfile
        {
            Enabled = true,
            Temperature = 22,
            NightDim = 30,
            VignetteStrength = 24
        })
        {
            Id = "night_care",
            ChineseName = "深夜护眼",
            EnglishName = "Night Eye-Care",
            ChineseDescription = "柔和暖黄低蓝光过滤与中性舒适压暗，零动画零 GPU 常驻开销。",
            EnglishDescription = "Warm low-glare filter with comfortable neutral dim and zero continuous GPU overhead.",
            AccentHex = "#F59E0B",
            WeNativeSuggestion = new(Brightness: 46, Contrast: 48, Saturation: 45)
        },

        new WallpaperFxPreset(new WallpaperFxProfile
        {
            Enabled = true,
            ScanlineStrength = 26,
            BlackPoint = 12,
            GrainStrength = 16,
            VignetteStrength = 36
        })
        {
            Id = "retro_crt",
            ChineseName = "复古显像管",
            EnglishName = "Retro CRT",
            ChineseDescription = "细腻 CRT 扫描线、微提暗部灰阶、细胶片颗粒与屏幕四周暗角。",
            EnglishDescription = "Crisp CRT scanlines, subtly lifted blacks, fine grain, and classic tube vignetting.",
            AccentHex = "#10B981",
            WeNativeSuggestion = new(Contrast: 55, Saturation: 48)
        },

        new WallpaperFxPreset(new WallpaperFxProfile
        {
            Enabled = true,
            ScanlineStrength = 34,
            ScanlineDensity = 2.0,
            ScanlineOrientation = ScanlineOrientation.Grid,
            ScanlineColorHex = "#38E8B5",
            ScanlineFlicker = 55,
            ScanlineFlickerSpeed = 100,
            BlackPoint = 8,
            VignetteStrength = 30
        })
        {
            Id = "amadeus_terminal",
            ChineseName = "Amadeus 终端",
            EnglishName = "Amadeus Terminal",
            ChineseDescription = "青绿色 CRT 网格扫线与随机信号闪烁亮带，致敬终端显示器氛围；全屏自动暂停。",
            EnglishDescription = "Teal CRT grid scanlines with stepped signal flicker and interference streaks; pauses in fullscreen.",
            AccentHex = "#38E8B5",
            WeNativeSuggestion = new(Contrast: 54, Saturation: 48)
        },

        new WallpaperFxPreset(new WallpaperFxProfile
        {
            Enabled = true,
            BlackPoint = 20,
            StaticFogDensity = 22,
            StaticFogPlacement = FogPlacement.Top,
            StaticFogHeight = 40,
            Tint = 8
        })
        {
            Id = "airy_pastel",
            ChineseName = "日系空气感",
            EnglishName = "Airy Pastel",
            ChineseDescription = "通透柔和的哑光影调、顶部轻盈漫射薄雾与淡淡玫瑰粉空气氛围。",
            EnglishDescription = "Lifted matte shadow tone with airy upper mist and a delicate rose-pastel tint.",
            AccentHex = "#F472B6",
            WeNativeSuggestion = new(Brightness: 54, Contrast: 45, Saturation: 47, BaseLutId: "lutx32_daisy", LutStrength: 28)
        }
    ];

    private static readonly Dictionary<string, WallpaperFxPreset> ById =
        All.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);

    public static WallpaperFxPreset? FindById(string? presetId) =>
        !string.IsNullOrWhiteSpace(presetId) && ById.TryGetValue(presetId.Trim(), out var preset)
            ? preset
            : null;
}

/// <summary>
/// User-created named custom recipe bundling optional WE native overrides + GPU FX profile.
/// </summary>
public sealed class CustomFxRecipe
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Name { get; set; } = "";
    public WallpaperFxProfile FxProfile { get; set; } = WallpaperFxProfile.CreateDefault();
    public Dictionary<string, JsonNode?>? WeProperties { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;

    public CustomFxRecipe CloneNormalized()
    {
        Dictionary<string, JsonNode?>? propsCopy = null;
        if (WeProperties is { Count: > 0 })
        {
            propsCopy = new Dictionary<string, JsonNode?>(WeProperties.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in WeProperties)
            {
                if (!string.IsNullOrWhiteSpace(k) && v is not null)
                    propsCopy[k.Trim()] = v.DeepClone();
            }
            if (propsCopy.Count == 0) propsCopy = null;
        }

        var now = DateTimeOffset.UtcNow;
        return new CustomFxRecipe
        {
            Id = string.IsNullOrWhiteSpace(Id) ? Guid.NewGuid().ToString("N")[..12] : Id.Trim(),
            Name = (Name ?? "").Trim(),
            FxProfile = (FxProfile ?? WallpaperFxProfile.CreateDefault()).CloneNormalized(),
            WeProperties = propsCopy,
            CreatedUtc = CreatedUtc == default ? now : CreatedUtc,
            UpdatedUtc = UpdatedUtc == default ? now : UpdatedUtc
        };
    }
}

/// <summary>
/// Atomic JSON persistence store (<c>wallpaper-fx.json</c>) for per-wallpaper GPU FX profiles
/// and user-created named custom FX recipes.
/// </summary>
public sealed class WallpaperFxStore
{
    internal const string FileName = "wallpaper-fx.json";
    internal const int CurrentSchemaVersion = 1;

    internal static readonly JsonSerializerOptions StoreJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal sealed class PersistedFxDocument
    {
        public int Version { get; set; } = CurrentSchemaVersion;
        public Dictionary<string, WallpaperFxProfile> ProfilesByWallpaper { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public List<CustomFxRecipe> CustomFxRecipes { get; set; } = [];
    }

    private readonly string _storePath;
    private readonly object _gate = new();
    private PersistedFxDocument _state;

    public event EventHandler? Changed;

    public string StorePath => _storePath;

    public int Count
    {
        get
        {
            lock (_gate)
                return _state.ProfilesByWallpaper.Count;
        }
    }

    public WallpaperFxStore(string? profileDirectory = null)
    {
        string dir = string.IsNullOrWhiteSpace(profileDirectory) ? LocalDataPaths.ProfileDirectory : profileDirectory;
        _storePath = Path.Combine(dir, FileName);
        _state = LoadState(_storePath);
    }

    public static string NormalizeWallpaperKey(string? wallpaperFileKey)
    {
        if (string.IsNullOrWhiteSpace(wallpaperFileKey)) return "";
        return WallpaperConfigSchema.NormalizeFileKey(wallpaperFileKey.Trim());
    }

    public WallpaperFxProfile GetProfile(string? wallpaperFileKey)
    {
        return TryGetProfile(wallpaperFileKey, out var profile) ? profile : WallpaperFxProfile.CreateDefault();
    }

    public bool TryGetProfile(string? wallpaperFileKey, out WallpaperFxProfile profile)
    {
        string key = NormalizeWallpaperKey(wallpaperFileKey);
        if (key.Length == 0)
        {
            profile = WallpaperFxProfile.CreateDefault();
            return false;
        }

        lock (_gate)
        {
            if (_state.ProfilesByWallpaper.TryGetValue(key, out var found) && found is not null)
            {
                profile = found.CloneNormalized();
                return true;
            }

            // Fallback: match sibling file in the same wallpaper folder (e.g. project.json vs scene.pkg)
            string? folderPrefix = ExtractParentFolderPrefix(key);
            if (folderPrefix is not null)
            {
                foreach (var (existingKey, existingProfile) in _state.ProfilesByWallpaper)
                {
                    if (existingProfile is not null
                        && existingKey.StartsWith(folderPrefix, StringComparison.OrdinalIgnoreCase)
                        && existingKey.IndexOf('/', folderPrefix.Length) < 0)
                    {
                        profile = existingProfile.CloneNormalized();
                        return true;
                    }
                }
            }
        }

        profile = WallpaperFxProfile.CreateDefault();
        return false;
    }

    public bool HasCustomProfile(string? wallpaperFileKey) => TryGetProfile(wallpaperFileKey, out _);

    public bool HasAnyActiveProfile()
    {
        lock (_gate)
        {
            foreach (var p in _state.ProfilesByWallpaper.Values)
            {
                if (p is { IsActive: true })
                    return true;
            }
            return false;
        }
    }

    public void SetProfile(string wallpaperFileKey, WallpaperFxProfile? profile)
    {
        string key = NormalizeWallpaperKey(wallpaperFileKey);
        if (key.Length == 0) return;

        bool changed = false;
        lock (_gate)
        {
            if (profile is null || profile.CloneNormalized() is not { IsDefault: false } normalized)
            {
                changed = _state.ProfilesByWallpaper.Remove(key);
            }
            else
            {
                if (!_state.ProfilesByWallpaper.TryGetValue(key, out var existing) || !normalized.Equals(existing))
                {
                    _state.ProfilesByWallpaper[key] = normalized;
                    changed = true;
                }
            }

            if (changed)
                SaveStateLocked();
        }

        if (changed)
            Changed?.Invoke(this, EventArgs.Empty);
    }

    public bool RemoveProfile(string wallpaperFileKey)
    {
        string key = NormalizeWallpaperKey(wallpaperFileKey);
        if (key.Length == 0) return false;

        bool removed;
        lock (_gate)
        {
            removed = _state.ProfilesByWallpaper.Remove(key);
            if (removed)
                SaveStateLocked();
        }

        if (removed)
            Changed?.Invoke(this, EventArgs.Empty);
        return removed;
    }

    /// <summary>
    /// Filter-scoped batch apply helper for Studio V2. Writes all normalized keys in a single atomic save.
    /// Returns the number of unique non-empty wallpaper keys updated.
    /// </summary>
    public int ApplyToKeys(IEnumerable<string> keys, WallpaperFxProfile? profile)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var normalized = profile?.CloneNormalized();
        bool clear = normalized is null || normalized.IsDefault;

        var uniqueKeys = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string rawKey in keys)
        {
            string key = NormalizeWallpaperKey(rawKey);
            if (key.Length > 0 && seen.Add(key))
                uniqueKeys.Add(key);
        }

        if (uniqueKeys.Count == 0) return 0;

        int updated = 0;
        bool changed = false;
        lock (_gate)
        {
            foreach (string key in uniqueKeys)
            {
                if (clear)
                {
                    if (_state.ProfilesByWallpaper.Remove(key))
                        changed = true;
                    updated++;
                }
                else
                {
                    var clone = normalized!.CloneNormalized();
                    if (!_state.ProfilesByWallpaper.TryGetValue(key, out var existing) || !clone.Equals(existing))
                        changed = true;
                    _state.ProfilesByWallpaper[key] = clone;
                    updated++;
                }
            }

            if (changed)
                SaveStateLocked();
        }

        if (changed)
            Changed?.Invoke(this, EventArgs.Empty);
        return updated;
    }

    public IReadOnlyDictionary<string, WallpaperFxProfile> SnapshotProfiles()
    {
        lock (_gate)
        {
            var copy = new Dictionary<string, WallpaperFxProfile>(_state.ProfilesByWallpaper.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in _state.ProfilesByWallpaper)
                if (v is not null) copy[k] = v.CloneNormalized();
            return copy;
        }
    }

    public IReadOnlyList<CustomFxRecipe> ListCustomRecipes()
    {
        lock (_gate)
        {
            if (_state.CustomFxRecipes is not { Count: > 0 })
                return [];

            return _state.CustomFxRecipes
                .Select(r => r.CloneNormalized())
                .OrderByDescending(r => r.UpdatedUtc)
                .ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
        }
    }

    public CustomFxRecipe SaveCustomRecipe(CustomFxRecipe recipe)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        var normalized = recipe.CloneNormalized();
        if (string.IsNullOrWhiteSpace(normalized.Name))
            throw new InvalidOperationException(UiText.Get("请输入预设名称。"));

        var now = DateTimeOffset.UtcNow;
        CustomFxRecipe result;
        lock (_gate)
        {
            _state.CustomFxRecipes ??= [];
            int idx = _state.CustomFxRecipes.FindIndex(r =>
                string.Equals(r.Id, normalized.Id, StringComparison.OrdinalIgnoreCase)
                || string.Equals(r.Name, normalized.Name, StringComparison.OrdinalIgnoreCase));

            if (idx >= 0)
            {
                var prev = _state.CustomFxRecipes[idx];
                normalized.Id = string.IsNullOrWhiteSpace(prev.Id) ? normalized.Id : prev.Id;
                normalized.CreatedUtc = prev.CreatedUtc == default ? now : prev.CreatedUtc;
                normalized.UpdatedUtc = now;
                _state.CustomFxRecipes[idx] = normalized;
            }
            else
            {
                normalized.CreatedUtc = normalized.CreatedUtc == default ? now : normalized.CreatedUtc;
                normalized.UpdatedUtc = now;
                _state.CustomFxRecipes.Add(normalized);
            }

            SaveStateLocked();
            result = normalized.CloneNormalized();
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return result;
    }

    public bool DeleteCustomRecipe(string idOrName)
    {
        if (string.IsNullOrWhiteSpace(idOrName)) return false;
        string trimmed = idOrName.Trim();

        bool removed;
        lock (_gate)
        {
            if (_state.CustomFxRecipes is not { Count: > 0 }) return false;
            removed = _state.CustomFxRecipes.RemoveAll(r =>
                string.Equals(r.Id, trimmed, StringComparison.OrdinalIgnoreCase)
                || string.Equals(r.Name, trimmed, StringComparison.OrdinalIgnoreCase)) > 0;
            if (removed)
                SaveStateLocked();
        }

        if (removed)
            Changed?.Invoke(this, EventArgs.Empty);
        return removed;
    }

    public void ReloadFromDisk()
    {
        lock (_gate)
            _state = LoadState(_storePath);
    }

    /// <summary>
    /// Smart cross-PC merge helper for <see cref="PersonalDataVaultService"/>.
    /// Keeps local per-wallpaper FX profiles while importing missing ones, and merges custom recipes by newest timestamp.
    /// </summary>
    internal static byte[] MergeJsonBytes(byte[] localBytes, byte[] importedBytes)
    {
        PersistedFxDocument? local;
        try
        {
            local = DeserializeDocument(localBytes);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            System.Diagnostics.Debug.WriteLine($"WallpaperFxStore.MergeJsonBytes ignoring corrupt local JSON: {ex.Message}");
            local = null;
        }
        var imported = DeserializeDocument(importedBytes);
        if (local is null) return importedBytes;
        if (imported is null) return localBytes;

        foreach (var (key, impProfile) in imported.ProfilesByWallpaper)
        {
            if (impProfile is null || impProfile.IsDefault) continue;
            if (!local.ProfilesByWallpaper.ContainsKey(key))
                local.ProfilesByWallpaper[key] = impProfile.CloneNormalized();
        }

        var recipeByName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < local.CustomFxRecipes.Count; i++)
        {
            string name = local.CustomFxRecipes[i].Name;
            if (!string.IsNullOrWhiteSpace(name))
                recipeByName[name] = i;
        }

        foreach (var impRecipe in imported.CustomFxRecipes)
        {
            if (string.IsNullOrWhiteSpace(impRecipe.Name)) continue;
            if (recipeByName.TryGetValue(impRecipe.Name, out int existingIdx))
            {
                if (impRecipe.UpdatedUtc > local.CustomFxRecipes[existingIdx].UpdatedUtc)
                    local.CustomFxRecipes[existingIdx] = impRecipe.CloneNormalized();
            }
            else
            {
                recipeByName[impRecipe.Name] = local.CustomFxRecipes.Count;
                local.CustomFxRecipes.Add(impRecipe.CloneNormalized());
            }
        }

        return JsonSerializer.SerializeToUtf8Bytes(local, AppStoresJsonContext.FxStore.PersistedFxDocument);
    }

    private void SaveStateLocked()
    {
        string json = JsonSerializer.Serialize(_state, AppStoresJsonContext.FxStore.PersistedFxDocument);
        ClassificationStore.WriteAtomic(_storePath, json, keepBackup: true);
    }

    private static PersistedFxDocument LoadState(string path)
    {
        foreach (string candidate in new[] { path, path + ".previous" })
        {
            if (!File.Exists(candidate)) continue;
            try
            {
                byte[] bytes = File.ReadAllBytes(candidate);
                var doc = DeserializeDocument(bytes);
                if (doc is not null)
                    return doc;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                System.Diagnostics.Debug.WriteLine($"WallpaperFxStore load warning ({candidate}): {ex.Message}");
            }
        }

        return new PersistedFxDocument();
    }

    private static PersistedFxDocument? DeserializeDocument(byte[] bytes)
    {
        if (bytes.Length == 0) return null;
        var parsed = JsonSerializer.Deserialize(bytes, AppStoresJsonContext.FxStore.PersistedFxDocument);
        if (parsed is null) return null;

        var normalized = new PersistedFxDocument { Version = CurrentSchemaVersion };
        if (parsed.ProfilesByWallpaper is not null)
        {
            foreach (var (rawKey, rawProfile) in parsed.ProfilesByWallpaper)
            {
                string key = NormalizeWallpaperKey(rawKey);
                if (key.Length == 0 || rawProfile is null) continue;
                var clean = rawProfile.CloneNormalized();
                if (!clean.IsDefault)
                    normalized.ProfilesByWallpaper[key] = clean;
            }
        }

        if (parsed.CustomFxRecipes is not null)
        {
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rawRecipe in parsed.CustomFxRecipes)
            {
                if (rawRecipe is null) continue;
                var clean = rawRecipe.CloneNormalized();
                if (string.IsNullOrWhiteSpace(clean.Name) || !seenNames.Add(clean.Name)) continue;
                normalized.CustomFxRecipes.Add(clean);
            }
        }

        return normalized;
    }

    private static string? ExtractParentFolderPrefix(string normalizedKey)
    {
        int slash = normalizedKey.LastIndexOf('/');
        return slash > 0 ? normalizedKey[..(slash + 1)] : null;
    }
}
