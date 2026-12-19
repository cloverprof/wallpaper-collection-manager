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
