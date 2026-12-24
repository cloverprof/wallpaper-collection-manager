using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;
using WallArchivist.Classification;

namespace WallArchivist.Services;

public enum ThemePreference { FollowSystem, Light, Dark }
public enum TextReadabilityMode { Auto, AlwaysShadow, Off }
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CloseBehavior { AskOnce, MinimizeToTray, Exit }
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CoverRotationPattern { Random = 0, RowWave = 1, ColumnWave = 2, DiagonalWave = 3, Sequential = 4, Checkerboard = 5 }
internal enum WindowFinish { Solid, Acrylic, Blur, Glass, Mica }

internal sealed record SceneTheme(string Id, string Name, string? Atlas, int Row, string Night, string Day,
    string NightAccent, string DayAccent, int Radius = 11)
{
    internal static readonly SceneTheme[] All =
    [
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
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ActivePresetId { get; init; }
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
    public TextReadabilityMode TextReadability { get; init; } = TextReadabilityMode.Auto;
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
    internal static string LegacyArtworkPath(string directory, string id) => ValidId(id)
        ? Path.Combine(directory, "theme-" + id + ".png") : throw new ArgumentException(nameof(id));
    internal static string ArtworkPath(string directory, string id)
    {
        if (!ValidId(id)) throw new ArgumentException(nameof(id));
        string presetPath = ThemePresetStore.PresetArtworkPath(directory, id);
        return File.Exists(presetPath) ? presetPath : Path.Combine(directory, "theme-" + id + ".png");
    }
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
    public CoverRotationPattern CoverRotationPattern { get; init; } = CoverRotationPattern.Random;
    public int CoverTransitionMs { get; init; } = CoverCrossfadeStateMachine.DefaultCrossfadeDurationMs;
    public int Texture { get; init; } = 70;
    public bool CompactHeader { get; init; }
    public bool FillPreviews { get; init; } = true;
    public CardAspectRatio CardAspectRatio { get; init; } = CardAspectRatio.Square;
    public CardInfoLayout CardInfoLayout { get; init; } = CardInfoLayout.Footer;
    public bool CardLayoutUserSet { get; init; }
    public CardDensity CardDensity { get; init; } = CardDensity.Standard;
    public int CardTitleLines { get; init; } = 2;
    public bool CardShowTypeBadge { get; init; } = true;
    public bool CardShowSizeBadge { get; init; } = true;
    public bool CardShowRatingBadge { get; init; } = true;
    public bool UiSoundsEnabled { get; init; }
    public string UiSoundPack { get; init; } = UiSoundPackIds.SoftGlass;
    public double UiSoundVolume { get; init; } = 0.55;
    public string UiSoundCustomFolder { get; init; } = "";
    public bool AutoBackupEnabled { get; init; } = true;
    public string ExtraBackupFolder { get; init; } = "";
    public bool AutoCheckUpdates { get; init; } = true;
    public CloseBehavior CloseBehavior { get; init; } = CloseBehavior.AskOnce;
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
        ActivePresetId = ActivePresetId is { } pid && pid != Guid.Empty ? pid : null,
        Icon = Icon is { } icon && ValidId(icon.Id) ? icon.Clamp() : null,
        ArtworkId = ValidId(ArtworkId) ? ArtworkId : null, ArtworkTint = Hex(ArtworkTint), ArtworkAccent = Hex(ArtworkAccent),
        ArtworkAspect = double.IsFinite(ArtworkAspect) ? Math.Clamp(ArtworkAspect, .01, 100) : 16d / 9,
        FocusX = Math.Clamp(FocusX, 0, 100), FocusY = Math.Clamp(FocusY, 0, 100), Zoom = Math.Clamp(Zoom, 100, 250),
        RailX = Math.Clamp(RailX, 0, 100), RailY = Math.Clamp(RailY, 0, 100), RailZoom = Math.Clamp(RailZoom, 100, 250),
        RailSurface = Math.Clamp(RailSurface, 0, 100), RailArtworkOpacity = Math.Clamp(RailArtworkOpacity, 0, 100),
        TextReadability = Enum.IsDefined(TextReadability) ? TextReadability : TextReadabilityMode.Auto,
        Finish = Enum.IsDefined(Finish) ? Finish : WindowFinish.Solid,
        Surface = Math.Clamp(Surface, 0, 100), Tint = Math.Clamp(Tint, 0, 100),
        Saturation = Math.Clamp(Saturation, 0, 100),
        Frost = Math.Clamp(Frost, 0, 100), Refraction = Math.Clamp(Refraction, 0, 100),
        Shade = Math.Clamp(Shade, 0, 80), Pattern = Math.Clamp(Pattern, 0, 3),
        Mode = Enum.IsDefined(Mode) ? Mode : ThemePreference.FollowSystem,
        CardAspectRatio = Enum.IsDefined(CardAspectRatio) ? CardAspectRatio : CardAspectRatio.Square,
        CardInfoLayout = Enum.IsDefined(CardInfoLayout) ? CardInfoLayout : CardInfoLayout.Footer,
        CardDensity = Enum.IsDefined(CardDensity) ? CardDensity : CardDensity.Standard,
        CardTitleLines = CardLayoutSpec.ResolveTitleMaxLines(CardTitleLines),
        Texture = Math.Clamp(Texture, 0, 100), Accent = Hex(Accent), Background = Hex(Background), IntervalSeconds = Math.Clamp(IntervalSeconds, 5, 120),
        CoverRotationPattern = Enum.IsDefined(CoverRotationPattern) ? CoverRotationPattern : CoverRotationPattern.Random,
        CoverTransitionMs = Math.Clamp(CoverTransitionMs, CoverCrossfadeStateMachine.MinCrossfadeDurationMs, CoverCrossfadeStateMachine.MaxCrossfadeDurationMs),
        ThemeCacheLimitMb = ThemeCacheLimitMb <= 0 ? 0 : Math.Clamp(ThemeCacheLimitMb, 50, 4096),
        UiSoundPack = UiSoundPackIds.Normalize(UiSoundPack),
        UiSoundVolume = double.IsFinite(UiSoundVolume) ? Math.Clamp(Math.Round(UiSoundVolume, 3), 0d, 1d) : 0.55,
        UiSoundCustomFolder = NormalizeCustomSoundFolder(UiSoundCustomFolder),
        ExtraBackupFolder = NormalizeCustomSoundFolder(ExtraBackupFolder),
        CloseBehavior = Enum.IsDefined(CloseBehavior) ? CloseBehavior : CloseBehavior.AskOnce
    };

    private const int MaxAppearanceBytes = 1 * 1024 * 1024;
    private const string GlassModuleFileName = "wall_glass.dll";

    internal static bool IsGlassModuleAvailable(string? baseDirectory = null) =>
        OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
        && RuntimeInformation.ProcessArchitecture == Architecture.X64
        && File.Exists(Path.Combine(baseDirectory ?? AppContext.BaseDirectory, GlassModuleFileName));

    /// <summary>
    /// Curated flagship out-of-the-box preset applied ONLY on fresh installs when appearance.json does not exist.
    /// Existing users' saved appearance.json profiles are never altered or overwritten.
    /// </summary>
    internal static AppearanceSettings CreateFreshInstallDefault(bool? glassModuleAvailable = null)
    {
        bool hasGlass = glassModuleAvailable ?? IsGlassModuleAvailable();
        return new AppearanceSettings
        {
            Mode = ThemePreference.Dark,
            Finish = hasGlass ? WindowFinish.Glass : WindowFinish.Acrylic,
            Surface = 38,
            Frost = 31,
            Tint = 45,
            Refraction = 69,
            FollowWallpaper = true,
            RailFollowWindowMaterial = true,
            TextReadability = TextReadabilityMode.Auto,
            RotateCovers = true,
            LowMemory = false,
            AutoCheckUpdates = true,
            CloseBehavior = CloseBehavior.AskOnce,
            UiSoundsEnabled = false
        }.Normalize();
    }

    internal static AppearanceSettings PersistThemeMode(string directory, ThemePreference mode)
    {
        var safeMode = Enum.IsDefined(mode) ? mode : ThemePreference.Dark;
        var updated = (Read(directory) with { Mode = safeMode, Background = null }).Normalize();
        updated.Save(directory);
        return updated;
    }

    internal static AppearanceSettings PersistCloseBehavior(string directory, CloseBehavior behavior)
    {
        var safeBehavior = Enum.IsDefined(behavior) ? behavior : CloseBehavior.AskOnce;
        var updated = (Read(directory) with { CloseBehavior = safeBehavior }).Normalize();
        updated.Save(directory);
        return updated;
    }

    /// <summary>
    /// Migrates legacy appearance profiles whose card layout defaulted to Overlay without an explicit user choice.
    /// Explicit choices (CardLayoutUserSet == true, or legacy Minimal which was never a default) are preserved.
    /// </summary>
    internal static AppearanceSettings MigrateLegacyCardLayout(AppearanceSettings prefs) =>
        !prefs.CardLayoutUserSet && prefs.CardInfoLayout == CardInfoLayout.Overlay
            ? prefs with { CardInfoLayout = CardInfoLayout.Footer }
            : prefs;

    internal static AppearanceSettings Read(string directory)
    {
        string path = Path.Combine(directory, FileName);
        if (!File.Exists(path)) return CreateFreshInstallDefault();
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length == 0 || stream.Length > MaxAppearanceBytes)
                throw new InvalidDataException($"Appearance file size out of range: {stream.Length}");
            using var reader = new StreamReader(stream);
            var raw = JsonSerializer.Deserialize<AppearanceSettings>(reader.ReadToEnd(), ClassificationRules.JsonOptions)
                ?? throw new InvalidDataException("Appearance JSON deserialized to null.");
            var prefs = MigrateLegacyCardLayout(raw.Normalize());
            if (prefs.ArtworkId is { } id && !File.Exists(ArtworkPath(directory, id)))
                prefs = prefs with { ArtworkId = null, Scene = prefs.Personal ? SceneTheme.DefaultId : prefs.Scene };
            if (prefs.Icon is { } icon && !icon.Exists(directory)) prefs = prefs with { Icon = null };
            return prefs;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or NotSupportedException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not read appearance settings {path}: {ex.Message}");
            return CreateFreshInstallDefault();
        }
    }

    internal void Save(string directory) => ClassificationStore.WriteAtomic(Path.Combine(directory, FileName),
        JsonSerializer.Serialize(Normalize(), ClassificationRules.JsonOptions));
}

/// <summary>
/// Manages per-user Windows Startup registration under HKCU\...\Run (zero Admin/UAC required).
/// Launches silently into the system tray via <c>--tray-start</c> so Windows login never flashes a window.
/// </summary>
internal static class StartupRegistration
{
    internal const string RunSubKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    internal const string ValueName = "WallArchivist";
    internal const string TrayStartArgument = "--tray-start";

    internal static string BuildCommandLine(string executablePath, string profileDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(profileDirectory);
        string exe = executablePath.Trim().Trim('"');
        string profile = Path.TrimEndingDirectorySeparator(Path.GetFullPath(profileDirectory));
        if (profile.EndsWith('\\')) profile += "\\";
        return $"\"{exe}\" --profile \"{profile}\" {TrayStartArgument}";
    }

    internal static bool IsTrayStartRequested(string[]? args)
    {
        if (args is null || args.Length == 0) return false;
        foreach (string raw in args)
        {
            if (string.Equals((raw ?? "").Trim().Trim('"'), TrayStartArgument, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    internal static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunSubKeyPath, writable: false);
            return key?.GetValue(ValueName) is string value && !string.IsNullOrWhiteSpace(value);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException or ObjectDisposedException)
        {
            System.Diagnostics.Debug.WriteLine($"StartupRegistration.IsEnabled failed: {ex.Message}");
            return false;
        }
    }

    internal static bool TrySetEnabled(
        bool enabled,
        out string? errorMessage,
        string? executablePath = null,
        string? profileDirectory = null)
    {
        errorMessage = null;
        try
        {
            if (enabled)
            {
                string? exe = string.IsNullOrWhiteSpace(executablePath) ? Environment.ProcessPath : executablePath;
                if (string.IsNullOrWhiteSpace(exe))
                {
                    errorMessage = UiText.Get("无法确定当前程序路径。");
                    return false;
                }
                string profile = string.IsNullOrWhiteSpace(profileDirectory)
                    ? LocalDataPaths.ProfileDirectory
                    : profileDirectory;
                string command = BuildCommandLine(exe, profile);
                using var key = Registry.CurrentUser.CreateSubKey(RunSubKeyPath, writable: true);
                if (key is null)
                {
                    errorMessage = UiText.Get("无法写入开机自启注册表项。");
                    return false;
                }
                key.SetValue(ValueName, command, RegistryValueKind.String);
                return true;
            }
            else
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunSubKeyPath, writable: true);
                key?.DeleteValue(ValueName, throwOnMissingValue: false);
                return true;
            }
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException or ArgumentException or ObjectDisposedException)
        {
            errorMessage = ex.Message;
            System.Diagnostics.Debug.WriteLine($"StartupRegistration.TrySetEnabled({enabled}) failed: {ex.Message}");
            return false;
        }
    }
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

internal readonly record struct ArgbColor(byte A, byte R, byte G, byte B);

internal readonly record struct RegionVisualStats(double MeanLuma, double LumaStdDev, double MeanOklabL = -1d)
{
    internal static readonly RegionVisualStats DarkCalm = new(0.14, 0.08);
    internal static readonly RegionVisualStats LightCalm = new(0.92, 0.05);
    internal static readonly RegionVisualStats MidGray = new(0.50, 0.08);
}

internal readonly record struct ArtworkReadabilityStats(
    RegionVisualStats BannerTitle,
    RegionVisualStats BannerCaption,
    RegionVisualStats BannerOverall,
    RegionVisualStats Rail,
    RegionVisualStats FolderChrome)
{
    internal static readonly ArtworkReadabilityStats DarkCalm = new(
        RegionVisualStats.DarkCalm, RegionVisualStats.DarkCalm, RegionVisualStats.DarkCalm, RegionVisualStats.DarkCalm, RegionVisualStats.DarkCalm);
    internal static readonly ArtworkReadabilityStats LightCalm = new(
        RegionVisualStats.LightCalm, RegionVisualStats.LightCalm, RegionVisualStats.LightCalm, RegionVisualStats.LightCalm, RegionVisualStats.LightCalm);
}

internal readonly record struct TextReadabilityDecision(
    bool UseDarkInk,
    bool UseShadow,
    ArgbColor ShadowColor,
    float ShadowBlurRadius,
    float ShadowOpacity,
    float ShadowOffsetY = 1f,
    bool TightGlyphShadow = false);

internal readonly record struct FolderChromeReadabilityDecision(
    bool OverrideColors,
    RgbColor AccentColor,
    RgbColor AccentHoverColor,
    RgbColor AccentPressedColor,
    RgbColor SecondaryCountColor,
    double ScrimAlpha,
    TextReadabilityDecision ShadowDecision);

/// <summary>
/// Pure, deterministic 3-zone adaptive text readability policy shared across the top banner,
/// native caption buttons, sidebar rail labels, and unit checks.
/// Uses perceptual sRGB luma (0..1) so mid-gray (#808080) lands at ~0.50.
/// </summary>
internal static class TextReadabilityMath
{
    internal const double DarkZoneMaxLuma = 0.42;
    internal const double BrightZoneMinLuma = 0.62;
    internal const double DarkModeBrightZoneMinLuma = 0.78;
    internal const double DarkModeCalmMaxStdDev = 0.18;
    internal const double InkFlipThreshold = 0.56;
    internal const double CalmMaxStdDev = 0.22;
    internal const double DarkGlassBackingLuma = 0.12;
    internal const double LightGlassBackingLuma = 0.85;
    internal const float SoftShadowBlurRadius = 5f;
    internal const float SoftShadowOpacity = 0.52f;
    internal const float AlwaysShadowDarkOpacity = 0.60f;
    internal const float AlwaysShadowLightOpacity = 0.65f;

    internal static readonly ArgbColor DarkShadowColor = new(0x99, 0x00, 0x00, 0x00);
    internal static readonly ArgbColor LightShadowColor = new(0xA6, 0xFF, 0xFF, 0xFF);
    internal static readonly ArgbColor DarkInkHeading = new(0xFF, 0x14, 0x18, 0x1F);
    internal static readonly ArgbColor DarkInkCaption = new(0xD9, 0x1F, 0x27, 0x33);
    internal static readonly ArgbColor LightInkHeading = new(0xFF, 0xFF, 0xFF, 0xFF);
    internal static readonly ArgbColor LightInkCaption = new(0xEF, 0xF0, 0xF9, 0xFF);

    internal static double PerceptualLuma(byte r, byte g, byte b) =>
        (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255d;

    internal static double LinearToPerceptualLuma(double linearLuma)
    {
        double l = double.IsFinite(linearLuma) ? Math.Clamp(linearLuma, 0d, 1d) : 0.35;
        return l <= 0.0031308 ? l * 12.92 : 1.055 * Math.Pow(l, 1d / 2.4) - 0.055;
    }

    internal static RegionVisualStats CompositeOver(RegionVisualStats background, double overlayLuma, double overlayAlpha)
    {
        double alpha = double.IsFinite(overlayAlpha) ? Math.Clamp(overlayAlpha, 0d, 1d) : 0d;
        double luma = double.IsFinite(overlayLuma) ? Math.Clamp(overlayLuma, 0d, 1d) : 0d;
        double mean = double.IsFinite(background.MeanLuma) ? Math.Clamp(background.MeanLuma, 0d, 1d) : 0.35;
        double stddev = double.IsFinite(background.LumaStdDev) ? Math.Clamp(background.LumaStdDev, 0d, 1d) : 0d;
        double inv = 1d - alpha;
        return new RegionVisualStats(mean * inv + luma * alpha, stddev * inv);
    }

    internal static bool IsBannerLowOpacityTranslucent(bool showScene, bool translucent, WindowFinish finish, int surface)
    {
        if (!translucent) return false;
        if (!showScene) return surface < 35;
        return finish is WindowFinish.Glass or WindowFinish.Blur ? surface < 30 : surface < 20;
    }

    internal static bool IsRailLowOpacityTranslucent(RailTransparencyResult rail, double midScrimAlpha) =>
        rail.IsTranslucent && rail.CombinedOpacity(midScrimAlpha) < 0.65;

    internal static RegionVisualStats CompositeRailStats(
        RegionVisualStats rawArtStats,
        RailTransparencyResult rail,
        double panePerceptualLuma,
        bool darkMode)
    {
        double fallbackPane = darkMode ? DarkGlassBackingLuma : LightGlassBackingLuma;
        double pane = double.IsFinite(panePerceptualLuma) ? Math.Clamp(panePerceptualLuma, 0d, 1d) : fallbackPane;
        double artMean = double.IsFinite(rawArtStats.MeanLuma) ? Math.Clamp(rawArtStats.MeanLuma, 0d, 1d) : 0.35;
        double artStd = double.IsFinite(rawArtStats.LumaStdDev) ? Math.Clamp(rawArtStats.LumaStdDev, 0d, 1d) : 0.08;
        double artAlpha = double.IsFinite(rail.ArtOpacity) ? Math.Clamp((double)rail.ArtOpacity, 0d, 1d) : 1d;

        RegionVisualStats under = rail.IsTranslucent
            ? CompositeOver(new RegionVisualStats(fallbackPane, 0.04), pane, Math.Clamp(rail.PaneMidOpacity, 0d, 1d))
            : new RegionVisualStats(pane, 0.04);

        double invArt = 1d - artAlpha;
        return new RegionVisualStats(
            under.MeanLuma * invArt + artMean * artAlpha,
            under.LumaStdDev * invArt + artStd * artAlpha);
    }

    internal static TextReadabilityDecision EvaluateRail(
        TextReadabilityMode mode,
        RegionVisualStats rawStats,
        bool hasPersonalArt,
        RailTransparencyResult rail,
        double panePerceptualLuma,
        double midScrimAlpha,
        bool darkMode,
        bool highContrast = false,
        bool lowMemory = false)
    {
        // Enforce strict global polarity: Dark Mode never flips sidebar text to black ink, Light Mode never flips to white ink.
        bool preferWhiteOnDarkGlass = darkMode;
        bool railLowOpacity = IsRailLowOpacityTranslucent(rail, midScrimAlpha);

        RegionVisualStats effectiveStats = hasPersonalArt
            ? CompositeRailStats(rawStats, rail, panePerceptualLuma, darkMode)
            : new RegionVisualStats(
                double.IsFinite(panePerceptualLuma) ? Math.Clamp(panePerceptualLuma, 0d, 1d) : (darkMode ? 0.14 : 0.92),
                0.04);

        // On a Dark Mode translucent sidebar, keep crisp white ink AND enable subtle dark GPU soft shadow
        // whenever visible rail artwork is mid-bright, bright, or busy (even if compositing against a dark
        // backing pulls the average luma below 0.42), because bright artwork highlights or a brighter window
        // behind the glass would otherwise wash out unshadowed white labels.
        bool translucentArtNeedsShadow = darkMode && rail.IsTranslucent && hasPersonalArt && rail.ArtOpacity >= 0.10f
            && ((double.IsFinite(rawStats.MeanLuma) && rawStats.MeanLuma >= DarkZoneMaxLuma)
                || (double.IsFinite(rawStats.LumaStdDev) && rawStats.LumaStdDev >= CalmMaxStdDev));

        return Evaluate(
            mode,
            effectiveStats,
            defaultUseDarkInk: !darkMode,
            isLowOpacityTranslucent: railLowOpacity || translucentArtNeedsShadow,
            highContrast: highContrast,
            lowMemory: lowMemory,
            preferWhiteOnDarkGlass: preferWhiteOnDarkGlass,
            darkMode: darkMode,
            preferDarkOnLight: !darkMode);
    }

    internal static TextReadabilityDecision Evaluate(
        TextReadabilityMode mode,
        RegionVisualStats stats,
        bool defaultUseDarkInk = false,
        bool isLowOpacityTranslucent = false,
        bool highContrast = false,
        bool lowMemory = false,
        bool preferWhiteOnDarkGlass = false,
        bool darkMode = false,
        bool preferDarkOnLight = false)
    {
        var normalizedMode = Enum.IsDefined(mode) ? mode : TextReadabilityMode.Auto;
        double mean = double.IsFinite(stats.MeanLuma)
            ? Math.Clamp(stats.MeanLuma, 0d, 1d)
            : (defaultUseDarkInk ? 0.90 : 0.15);
        double stddev = double.IsFinite(stats.LumaStdDev)
            ? Math.Clamp(stats.LumaStdDev, 0d, 1d)
            : 0d;

        // High contrast always honors system ink and never creates Composition shadows.
        if (highContrast)
            return new TextReadabilityDecision(defaultUseDarkInk, false, DarkShadowColor, 0f, 0f);

        if (normalizedMode == TextReadabilityMode.Off)
            return new TextReadabilityDecision(defaultUseDarkInk, false, DarkShadowColor, 0f, 0f);

        bool allowShadow = !lowMemory;
        bool lockWhiteInk = preferWhiteOnDarkGlass || darkMode;
        bool lockDarkInk = !lockWhiteInk && preferDarkOnLight;
        double brightZoneMin = darkMode ? DarkModeBrightZoneMinLuma : BrightZoneMinLuma;
        double brightZoneMaxStdDev = darkMode ? DarkModeCalmMaxStdDev : CalmMaxStdDev;
        bool darkModeCalmNearWhite = mean > brightZoneMin && stddev < brightZoneMaxStdDev;

        if (normalizedMode == TextReadabilityMode.AlwaysShadow)
        {
            bool useDarkInk = !lockWhiteInk && (lockDarkInk || (darkMode ? darkModeCalmNearWhite : mean > InkFlipThreshold));
            ArgbColor shadowColor = useDarkInk ? LightShadowColor : DarkShadowColor;
            float shadowOpacity = allowShadow ? (useDarkInk ? AlwaysShadowLightOpacity : AlwaysShadowDarkOpacity) : 0f;
            return new TextReadabilityDecision(
                useDarkInk,
                allowShadow,
                shadowColor,
                allowShadow ? SoftShadowBlurRadius : 0f,
                shadowOpacity);
        }

        // Zone 1: Dark & calm -> white ink (or locked dark ink + light shadow in pure Light Mode).
        if (mean < DarkZoneMaxLuma && stddev < CalmMaxStdDev && !isLowOpacityTranslucent)
        {
            if (lockDarkInk)
                return new TextReadabilityDecision(true, allowShadow, LightShadowColor, allowShadow ? SoftShadowBlurRadius : 0f, allowShadow ? SoftShadowOpacity : 0f);
            return new TextReadabilityDecision(false, false, DarkShadowColor, 0f, 0f);
        }

        // Zone 2: Uniform bright / white -> dark charcoal ink, zero shadow.
        // Never flip to dark ink in Dark Mode (strict single-polarity rule: zero mixed black/white chrome).
        if (!lockWhiteInk && darkModeCalmNearWhite && !isLowOpacityTranslucent)
            return new TextReadabilityDecision(true, false, LightShadowColor, 0f, 0f);

        // Zone 3: Mid-gray dead zone, warm pastel in Dark Mode, high-contrast busy art, or low-opacity glass.
        bool zone3DarkInk = !lockWhiteInk && (lockDarkInk || (darkMode ? darkModeCalmNearWhite : mean > InkFlipThreshold));
        ArgbColor zone3Shadow = zone3DarkInk ? LightShadowColor : DarkShadowColor;
        return new TextReadabilityDecision(
            zone3DarkInk,
            allowShadow,
            zone3Shadow,
            allowShadow ? SoftShadowBlurRadius : 0f,
            allowShadow ? SoftShadowOpacity : 0f);
    }
}

/// <summary>
/// Deterministic readability policy for the bare-glass FolderChrome row (ClassificationPanel).
/// Applies restrained OKLCH lightness/chroma nudges, optional vertical-feathered ambient scrim,
/// and continuous tight Composition glyph shadow under dark glass polarity so colored links stay crisp.
/// </summary>
internal static class FolderChromeReadabilityMath
{
    internal const double BrightLumaThreshold = 0.55;
    internal const double ScrimStartLuma = 0.50;
    internal const double ScrimSlope = 0.9;
    internal const double MaxScrimAlpha = 0.32;
    internal const double AccentMaxChroma = 0.08;
    internal const double SecondaryCountChroma = 0.015;
    internal const double MinTintedChroma = 0.005;
    internal const float TightShadowBlurRadius = 1.9f;
    internal const float TightShadowLayerScale = 0.38f;
    internal const float TightShadowDropBlurRadius = 3.8f;
    internal const float TightShadowDropOffsetY = 1.1f;
    internal const float TightShadowDropLayerScale = 0.36f;
    internal const float TightShadowMinOpacity = 0.24f;
    internal const float TightShadowMaxOpacity = 0.72f;
    internal const float TightShadowBusyFloor = 0.58f;
    internal const double TightShadowBusyMinStdDev = 0.18;

    internal static readonly (float X, float Y)[] TightShadowOffsets =
    [
        (-0.75f, 0.0f),
        (0.75f, 0.0f),
        (0.0f, -0.75f),
        (0.0f, 0.75f)
    ];

    internal static readonly ArgbColor ScrimBaseColor = new(0xFF, 0x0A, 0x0F, 0x18);

    /// <summary>
    /// Smoothly scales tight glyph shadow opacity with background perceptual luma (no cliff threshold),
    /// gently separating colored accent strokes on dark glass and cleanly outlining them on mid-gray/bright glass.
    /// </summary>
    internal static float ComputeShadowOpacity(double folderChromeLuma, double lumaStdDev = 0.0)
    {
        double t = double.IsFinite(folderChromeLuma) ? Math.Clamp(folderChromeLuma, 0.0, 1.0) : 0.5;
        float baseOpacity = (float)(TightShadowMinOpacity + ((TightShadowMaxOpacity - TightShadowMinOpacity) * t));
        bool isBusy = double.IsFinite(lumaStdDev) && lumaStdDev >= TightShadowBusyMinStdDev;
        return isBusy ? Math.Max(baseOpacity, TightShadowBusyFloor) : baseOpacity;
    }

    internal static double ComputeScrimAlpha(double folderChromeLuma, bool isLightSurface, bool highContrast = false)
    {
        if (highContrast || isLightSurface || !double.IsFinite(folderChromeLuma) || folderChromeLuma < BrightLumaThreshold)
            return 0.0;
        return Math.Clamp((folderChromeLuma - ScrimStartLuma) * ScrimSlope, 0.0, MaxScrimAlpha);
    }

    internal static (double Offset, double Alpha)[] ComputeScrimStops(double scrimAlpha)
    {
        double a = double.IsFinite(scrimAlpha) ? Math.Clamp(scrimAlpha, 0.0, MaxScrimAlpha) : 0.0;
        return [(0.0, 0.0), (0.25, a), (0.75, a), (1.0, 0.0)];
    }

    internal static ArgbColor CompositeWashColor(RgbColor background, byte backgroundAlpha, double scrimAlpha)
    {
        double aBg = backgroundAlpha / 255.0;
        double aScrim = double.IsFinite(scrimAlpha) ? Math.Clamp(scrimAlpha, 0.0, 1.0) : 0.0;
        double aOut = aScrim + aBg * (1.0 - aScrim);
        if (aOut <= 1e-6)
            return new ArgbColor(0, ScrimBaseColor.R, ScrimBaseColor.G, ScrimBaseColor.B);

        byte Blend(byte scrimCh, byte bgCh) =>
            (byte)Math.Clamp((int)Math.Round((scrimCh * aScrim + bgCh * aBg * (1.0 - aScrim)) / aOut), 0, 255);

        return new ArgbColor(
            (byte)Math.Clamp((int)Math.Round(aOut * 255.0), 0, 255),
            Blend(ScrimBaseColor.R, background.R),
            Blend(ScrimBaseColor.G, background.G),
            Blend(ScrimBaseColor.B, background.B));
    }

    internal static FolderChromeReadabilityDecision Evaluate(
        RgbColor baseAccent,
        RegionVisualStats folderChromeStats,
        bool isLightSurface,
        TextReadabilityMode mode = TextReadabilityMode.Auto,
        bool highContrast = false,
        bool lowMemory = false)
    {
        if (highContrast)
        {
            return new FolderChromeReadabilityDecision(
                OverrideColors: false,
                AccentColor: baseAccent,
                AccentHoverColor: baseAccent,
                AccentPressedColor: baseAccent,
                SecondaryCountColor: baseAccent,
                ScrimAlpha: 0.0,
                ShadowDecision: new TextReadabilityDecision(isLightSurface, false, TextReadabilityMath.DarkShadowColor, 0f, 0f, TightShadowDropOffsetY));
        }

        double luma = double.IsFinite(folderChromeStats.MeanLuma)
            ? Math.Clamp(folderChromeStats.MeanLuma, 0.0, 1.0)
            : (isLightSurface ? 0.92 : 0.14);
        double lBg = double.IsFinite(folderChromeStats.MeanOklabL) && folderChromeStats.MeanOklabL >= 0.0
            ? Math.Clamp(folderChromeStats.MeanOklabL, 0.0, 1.0)
            : OklchColorMath.PerceptualLumaToOklabL(luma);
        var src = OklchColorMath.RgbToOklch(baseAccent);
        double chroma = Math.Min(src.C, AccentMaxChroma);
        double secChroma = src.C >= MinTintedChroma ? SecondaryCountChroma : 0.0;

        double accentL;
        double hoverL;
        double pressedL;
        double secondaryL;
        if (isLightSurface)
        {
            accentL = Math.Clamp(lBg - 0.30, 0.38, 0.50);
            hoverL = Math.Clamp(accentL - 0.06, 0.32, 0.44);
            pressedL = Math.Clamp(accentL + 0.06, 0.42, 0.56);
            secondaryL = 0.40;
        }
        else
        {
            accentL = Math.Clamp(lBg + 0.18, 0.86, 0.93);
            hoverL = 0.96;
            pressedL = 0.82;
            secondaryL = 0.93;
        }

        var normalizedMode = Enum.IsDefined(mode) ? mode : TextReadabilityMode.Auto;
        double scrimAlpha = ComputeScrimAlpha(luma, isLightSurface, highContrast: false);
        bool useShadow = !lowMemory && normalizedMode != TextReadabilityMode.Off && !isLightSurface;
        float shadowOpacity = useShadow ? ComputeShadowOpacity(luma, folderChromeStats.LumaStdDev) : 0f;
        var shadowDecision = new TextReadabilityDecision(
            UseDarkInk: isLightSurface,
            UseShadow: useShadow,
            ShadowColor: TextReadabilityMath.DarkShadowColor,
            ShadowBlurRadius: useShadow ? TightShadowBlurRadius : 0f,
            ShadowOpacity: shadowOpacity,
            ShadowOffsetY: TightShadowDropOffsetY,
            TightGlyphShadow: useShadow);

        return new FolderChromeReadabilityDecision(
            OverrideColors: true,
            AccentColor: OklchColorMath.OklchToRgb(accentL, chroma, src.H),
            AccentHoverColor: OklchColorMath.OklchToRgb(hoverL, chroma, src.H),
            AccentPressedColor: OklchColorMath.OklchToRgb(pressedL, chroma, src.H),
            SecondaryCountColor: OklchColorMath.OklchToRgb(secondaryL, secChroma, src.H),
            ScrimAlpha: scrimAlpha,
            ShadowDecision: shadowDecision);
    }
}
