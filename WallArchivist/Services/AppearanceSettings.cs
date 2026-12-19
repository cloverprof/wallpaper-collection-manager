using System.Globalization;
using System.IO;
using System.Text.Json;
using WallArchivist.Classification;

namespace WallArchivist.Services;

public enum ThemePreference { FollowSystem, Light, Dark }
internal enum WindowFinish { Solid, Acrylic, Blur, Glass, Mica }

internal sealed record SceneTheme(string Id, string Name, string? Atlas, int Row, string Night, string Day,
    string NightAccent, string DayAccent, int Radius = 11)
{
    internal static readonly SceneTheme[] All =
    [
        new("winter", UiText.Get("冬日雪岭"), "Seasons", 0, "10192B", "EDF3FC", "9DC8FF", "225EA1"),
        new("noel", UiText.Get("圣诞灯火"), "Seasons", 1, "0F231F", "F4F4E9", "F3C181", "8C3C33"),
        new("sakura", UiText.Get("樱色暮春"), "Seasons", 2, "271D29", "FBF1F0", "FFA9B4", "A33255", 7),
        new("gothic", UiText.Get("哥特蔷薇"), "Seasons", 3, "1B111A", "F5EBEB", "F28996", "8C203E", 4),
        new("mono", UiText.Get("黑白留白"), null, 0, "151515", "F7F7F7", "EDEDED", "242424", 3),
        new("city", UiText.Get("东京晨雾"), "Tokyo", 0, "071D29", "E9F6F7", "56DEDB", "006A76", 6),
        new("camp", UiText.Get("荒原湖畔"), "Moor", 0, "171F37", "F1F2FA", "FFBE8E", "914821"),
        new("prism", UiText.Get("蓝晶光轨"), "Prism", 0, "0D1122", "EFF1FB", "97ABFF", "414DBC", 13),
        new("gilt", UiText.Get("鎏金画廊"), "Orbit", 0, "201B18", "F8F2E6", "EFC689", "825514", 5)
    ];

    internal const string DefaultId = "city", CustomId = "custom";
    internal static readonly SceneTheme Personal = new(CustomId, UiText.Get("自定义壁纸主题"), "Personal", 0,
        "121821", "F1F4F8", "91C5F9", "215A9A", 8);

    internal static SceneTheme Find(string? id) => id == CustomId ? Personal
        : All.FirstOrDefault(t => t.Id == id) ?? All.First(t => t.Id == DefaultId);
}

internal sealed record IconCrop(string Id, int Zoom = 100, int X = 0, int Y = 0)
{
    // Shift is in thousandths of the viewport. The visible area stays within the source square.
    internal IconCrop Clamp()
    {
        int zoom = Math.Clamp(Zoom, 100, 400);
        int limit = (zoom - 100) * 5;
        return this with { Zoom = zoom, X = Math.Clamp(X, -limit, limit), Y = Math.Clamp(Y, -limit, limit) };
    }

    internal string PathIn(string directory, string extension) => AppearanceSettings.ValidId(Id)
        ? Path.Combine(directory, $"icon-{Id}{extension}") : throw new ArgumentException(nameof(Id));
    internal bool Exists(string directory) => File.Exists(PathIn(directory, ".png")) && File.Exists(PathIn(directory, ".ico"));
}

internal sealed record AppearanceSettings
{
    internal const string FileName = "appearance.json";
    public string Scene { get; init; } = SceneTheme.DefaultId;
    public string? ArtworkId { get; init; }
    public IconCrop? Icon { get; init; }
    public string? ArtworkTint { get; init; }
    public string? ArtworkAccent { get; init; }
    public double ArtworkAspect { get; init; } = 16d / 9;
    public int FocusX { get; init; } = 50;
    public int FocusY { get; init; } = 50;
    public int Zoom { get; init; } = 100;
    public int RailX { get; init; } = 50;
    public int RailY { get; init; } = 50;
    public int RailZoom { get; init; } = 100;
    public bool RailVisible { get; init; } = true;
    public bool RailFollowWindowMaterial { get; init; } = true;
    public bool RailTranslucent { get; init; } = true;
    public int RailSurface { get; init; } = 35;
    public int RailArtworkOpacity { get; init; } = 45;
    public WindowFinish Finish { get; init; }
    public int Surface { get; init; } = 38;
    public int Tint { get; init; } = 45;
    public int Frost { get; init; } = 31;
    public int Refraction { get; init; } = 69;
    public bool RealtimeGlass { get; init; }
    public int Saturation { get; init; } = 62;
    public bool FreezeBehind { get; init; } = true;
    public int Shade { get; init; } = 12;
    public int Pattern { get; init; } = 1;
    internal bool Personal => Scene == SceneTheme.CustomId;
    internal string Ink => !Personal ? Scene : Pattern switch { 1 => "grain", 2 => "camp", 3 => "city", _ => "none" };
    internal static bool ValidId(string? id) => id is { Length: 32 } && id.All(char.IsAsciiHexDigit);
    internal static string ArtworkPath(string directory, string id) => ValidId(id)
        ? Path.Combine(directory, "theme-" + id + ".png") : throw new ArgumentException(nameof(id));
    public ThemePreference Mode { get; init; } = ThemePreference.FollowSystem;
    public string? Accent { get; init; }
    public string? Background { get; init; }
    public bool LowMemory { get; init; }
    public bool FollowWallpaper { get; init; } = true;
    public bool SmartFaceFraming { get; init; } = true;
    public int ThemeCacheLimitMb { get; init; } = 250;
    public bool RotateMature { get; init; }
    public bool RotateUnknown { get; init; }
    public bool RotateCovers { get; init; } = true;
    public int IntervalSeconds { get; init; } = 12;
    public int Texture { get; init; } = 70;
    public bool CompactHeader { get; init; }
    public bool FillPreviews { get; init; } = true;
    public bool UiSoundsEnabled { get; init; }
    public string UiSoundPack { get; init; } = UiSoundPackIds.SoftGlass;
    public double UiSoundVolume { get; init; } = 0.55;
    public string UiSoundCustomFolder { get; init; } = "";
    public bool AutoBackupEnabled { get; init; } = true;
    public string ExtraBackupFolder { get; init; } = "";
    public bool AutoCheckUpdates { get; init; } = true;
    internal SceneTheme Theme => SceneTheme.Find(Scene);
    internal int CacheCapacity => LowMemory ? 36 : 128;
    internal int DecodeHeight => LowMemory ? 128 : 200;
    internal bool CanRotate => RotateCovers && !LowMemory;
    internal bool CanPlayUiSounds => UiSoundsEnabled && !LowMemory && UiSoundVolume > 0.001;

    private static string NormalizeCustomSoundFolder(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        string trimmed = value.Trim();
        if (trimmed.Length > 512) return "";
        foreach (char c in trimmed)
        {
            if (char.IsControl(c)) return "";
        }
        return trimmed.IndexOfAny(Path.GetInvalidPathChars()) >= 0 ? "" : trimmed;
    }

    internal static string? Hex(string? value)
    {
        var hex = value?.Trim().TrimStart('#');
        return hex is { Length: 6 } && int.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out _)
            ? hex.ToUpperInvariant() : null;
    }

    internal AppearanceSettings Normalize() => this with
    {
        Scene = Personal && !ValidId(ArtworkId) ? SceneTheme.DefaultId : Theme.Id,
        Icon = Icon is { } icon && ValidId(icon.Id) ? icon.Clamp() : null,
        ArtworkId = ValidId(ArtworkId) ? ArtworkId : null, ArtworkTint = Hex(ArtworkTint), ArtworkAccent = Hex(ArtworkAccent),
        ArtworkAspect = double.IsFinite(ArtworkAspect) ? Math.Clamp(ArtworkAspect, .01, 100) : 16d / 9,
        FocusX = Math.Clamp(FocusX, 0, 100), FocusY = Math.Clamp(FocusY, 0, 100), Zoom = Math.Clamp(Zoom, 100, 250),
        RailX = Math.Clamp(RailX, 0, 100), RailY = Math.Clamp(RailY, 0, 100), RailZoom = Math.Clamp(RailZoom, 100, 250),
        RailSurface = Math.Clamp(RailSurface, 0, 100), RailArtworkOpacity = Math.Clamp(RailArtworkOpacity, 0, 100),
        Finish = Enum.IsDefined(Finish) ? Finish : WindowFinish.Solid,
        Surface = Math.Clamp(Surface, 0, 100), Tint = Math.Clamp(Tint, 0, 100),
        Saturation = Math.Clamp(Saturation, 0, 100),
        Frost = Math.Clamp(Frost, 0, 100), Refraction = Math.Clamp(Refraction, 0, 100),
        Shade = Math.Clamp(Shade, 0, 80), Pattern = Math.Clamp(Pattern, 0, 3),
        Mode = Enum.IsDefined(Mode) ? Mode : ThemePreference.FollowSystem,
        Texture = Math.Clamp(Texture, 0, 100), Accent = Hex(Accent), Background = Hex(Background), IntervalSeconds = Math.Clamp(IntervalSeconds, 5, 120),
        ThemeCacheLimitMb = ThemeCacheLimitMb <= 0 ? 0 : Math.Clamp(ThemeCacheLimitMb, 50, 4096),
        UiSoundPack = UiSoundPackIds.Normalize(UiSoundPack),
        UiSoundVolume = double.IsFinite(UiSoundVolume) ? Math.Clamp(Math.Round(UiSoundVolume, 3), 0d, 1d) : 0.55,
        UiSoundCustomFolder = NormalizeCustomSoundFolder(UiSoundCustomFolder),
        ExtraBackupFolder = NormalizeCustomSoundFolder(ExtraBackupFolder)
    };

    private const int MaxAppearanceBytes = 1 * 1024 * 1024;

    internal static AppearanceSettings Read(string directory)
    {
        string path = Path.Combine(directory, FileName);
        if (!File.Exists(path)) return new();
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length == 0 || stream.Length > MaxAppearanceBytes)
                throw new InvalidDataException($"Appearance file size out of range: {stream.Length}");
            using var reader = new StreamReader(stream);
            var prefs = JsonSerializer.Deserialize<AppearanceSettings>(reader.ReadToEnd(), ClassificationRules.JsonOptions)?.Normalize()
                ?? throw new InvalidDataException("Appearance JSON deserialized to null.");
            if (prefs.ArtworkId is { } id && !File.Exists(ArtworkPath(directory, id)))
                prefs = prefs with { ArtworkId = null, Scene = prefs.Personal ? SceneTheme.DefaultId : prefs.Scene };
            if (prefs.Icon is { } icon && !icon.Exists(directory)) prefs = prefs with { Icon = null };
            return prefs;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or NotSupportedException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not read appearance settings {path}: {ex.Message}");
            return new();
        }
    }

    internal void Save(string directory) => ClassificationStore.WriteAtomic(Path.Combine(directory, FileName),
        JsonSerializer.Serialize(Normalize(), ClassificationRules.JsonOptions));
}

internal readonly record struct RailTransparencyResult(
    bool IsTranslucent,
    int PaneAlphaTop,
    int PaneAlphaMid,
    int PaneAlphaBottom,
    float ArtOpacity,
    double ScrimScale,
    byte[] StripAlphas)
{
    internal double PaneMidOpacity => PaneAlphaMid / 255d;

    /// <summary>Effective opacity through pane glaze, artwork, and readability scrim.</summary>
    internal double CombinedOpacity(double scrimProfileAlpha)
    {
        double pane = Math.Clamp(PaneMidOpacity, 0d, 1d);
        double art = Math.Clamp(ArtOpacity, 0d, 1d);
        double scrim = Math.Clamp(scrimProfileAlpha, 0d, 1d);
        return 1d - (1d - pane) * (1d - art) * (1d - scrim);
    }
}

/// <summary>
/// Pure transparency math shared by <c>MainPage.Materials</c>, <c>RailBackdrop</c>, and unit checks.
/// Scales pane glaze, full-height artwork opacity, and scrim alpha together so glass/acrylic finishes
/// stay genuinely translucent instead of stacking near-opaque layers.
/// </summary>
internal static class RailTransparencyMath
{
    private static readonly (float Offset, double Weight)[] ScrimShape =
        [(0f, 1.16), (.16f, 1.02), (.42f, .86), (.64f, .88), (.84f, 1.04), (1f, 1.2)];

    internal static readonly float[] StripStops = [0f, .12f, .30f, .54f, .74f, .90f, 1f];
    private static readonly byte[] OpaqueStripAlphas = [0, 6, 32, 42, 24, 12, 6];
    private static readonly byte[] TranslucentStripAlphas = [0, 4, 22, 28, 16, 8, 4];

    internal static bool IsRailTranslucent(bool backdropAvailable, WindowFinish windowFinish, AppearanceSettings prefs)
    {
        if (!backdropAvailable) return false;
        return prefs.RailFollowWindowMaterial ? windowFinish != WindowFinish.Solid : prefs.RailTranslucent;
    }

    internal static RailTransparencyResult Compute(
        bool backdropAvailable,
        WindowFinish windowFinish,
        AppearanceSettings prefs)
    {
        var normalized = prefs.Normalize();
        bool translucent = IsRailTranslucent(backdropAvailable, windowFinish, normalized);
        if (!translucent)
        {
            float artOpacity = normalized.RailFollowWindowMaterial ? 1f : normalized.RailArtworkOpacity / 100f;
            return new RailTransparencyResult(
                IsTranslucent: false,
                PaneAlphaTop: 255,
                PaneAlphaMid: 255,
                PaneAlphaBottom: 255,
                ArtOpacity: artOpacity,
                ScrimScale: 1.0,
                StripAlphas: ScaleStrip(OpaqueStripAlphas, artOpacity));
        }

        if (normalized.RailFollowWindowMaterial)
        {
            double s = normalized.Surface / 100d;
            double curve = 0.60 * s + 0.40 * s * s;
            bool airy = windowFinish is WindowFinish.Glass or WindowFinish.Blur;
            int top = windowFinish switch
            {
                WindowFinish.Glass => LerpByte(24, 242, curve),
                WindowFinish.Blur => LerpByte(28, 244, curve),
                _ => LerpByte(44, 246, curve)
            };
            int mid = windowFinish switch
            {
                WindowFinish.Glass => LerpByte(12, 234, curve),
                WindowFinish.Blur => LerpByte(16, 236, curve),
                _ => LerpByte(30, 240, curve)
            };
            int bottom = windowFinish switch
            {
                WindowFinish.Glass => LerpByte(28, 244, curve),
                WindowFinish.Blur => LerpByte(32, 246, curve),
                _ => LerpByte(48, 248, curve)
            };
            float artOpacity = (float)(airy ? 0.22 + 0.56 * s : 0.24 + 0.58 * s);
            double scrimScale = airy ? 0.24 + 0.62 * s : 0.28 + 0.62 * s;
            double stripFactor = 0.55 + 0.45 * s;
            return new RailTransparencyResult(
                IsTranslucent: true,
                PaneAlphaTop: top,
                PaneAlphaMid: mid,
                PaneAlphaBottom: bottom,
                ArtOpacity: Math.Clamp(artOpacity, 0f, 1f),
                ScrimScale: Math.Clamp(scrimScale, 0d, 1d),
                StripAlphas: ScaleStrip(TranslucentStripAlphas, stripFactor));
        }

        double rs = normalized.RailSurface / 100d;
        float customArt = normalized.RailArtworkOpacity / 100f;
        int customTop = (int)Math.Round(Math.Clamp(rs * 1.06, 0d, 1d) * 255d);
        int customMid = (int)Math.Round(rs * 255d);
        int customBottom = (int)Math.Round(Math.Clamp(rs * 1.08, 0d, 1d) * 255d);
        double customScrimScale = Math.Clamp(rs * customArt, 0d, 1d);
        return new RailTransparencyResult(
            IsTranslucent: true,
            PaneAlphaTop: customTop,
            PaneAlphaMid: customMid,
            PaneAlphaBottom: customBottom,
            ArtOpacity: customArt,
            ScrimScale: customScrimScale,
            StripAlphas: ScaleStrip(OpaqueStripAlphas, customArt));
    }

    /// <summary>Relative luminance (0..1) of the artwork's dominant tint; mid-grey when unknown.</summary>
    internal static double ArtworkLuma(string? hex)
    {
        if (AppearanceSettings.Hex(hex) is not { } valid ||
            !int.TryParse(valid, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int rgb)) return .35;
        static double Channel(int value)
        {
            double c = value / 255d;
            return c <= .03928 ? c / 12.92 : Math.Pow((c + .055) / 1.055, 2.4);
        }
        return .2126 * Channel(rgb >> 16 & 255) + .7152 * Channel(rgb >> 8 & 255) + .0722 * Channel(rgb & 255);
    }

    internal static (float Offset, double Alpha)[] ScrimProfile(bool light, double artworkLuma, bool translucent, double scrimScale = 1.0)
    {
        double luma = double.IsFinite(artworkLuma) ? Math.Clamp(artworkLuma, 0, 1) : .35;
        double scale = double.IsFinite(scrimScale) ? Math.Clamp(scrimScale, 0, 1) : 1.0;
        double clash = light ? 1 - Math.Sqrt(luma) : Math.Sqrt(luma);
        double baseAlpha = (light ? .56 : .46) + clash * (light ? .26 : .34);
        var result = new (float Offset, double Alpha)[ScrimShape.Length];
        for (int i = 0; i < ScrimShape.Length; i++)
        {
            double raw = Math.Clamp(baseAlpha * ScrimShape[i].Weight, .32, .94);
            result[i] = (ScrimShape[i].Offset, translucent ? Math.Clamp(raw * scale, 0d, .94) : raw);
        }
        return result;
    }

    private static int LerpByte(int from, int to, double t) =>
        Math.Clamp((int)Math.Round(from + (to - from) * Math.Clamp(t, 0d, 1d)), 0, 255);

    private static byte[] ScaleStrip(byte[] source, double factor)
    {
        double f = Math.Clamp(factor, 0d, 1d);
        var result = new byte[source.Length];
        for (int i = 0; i < source.Length; i++)
            result[i] = (byte)Math.Clamp((int)Math.Round(source[i] * f), 0, 255);
        return result;
    }
}
