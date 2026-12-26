using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using WallArchivist.Classification;

namespace WallArchivist.Services;

/// <summary>
/// Full theme-only snapshot saved inside a named custom preset.
/// Deliberately excludes card layout (aspect/density/info layout/badges) and
/// system/behavior settings (LowMemory, updates, close behavior, UI sounds, icon, backup, rotation).
/// </summary>
internal sealed record ThemePresetSettings
{
    public string Scene { get; init; } = SceneTheme.DefaultId;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ArtworkId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ArtworkTint { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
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
    public int Texture { get; init; } = 70;
    public ThemePreference Mode { get; init; } = ThemePreference.FollowSystem;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Accent { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Background { get; init; }

    public bool CompactHeader { get; init; }
    public bool FollowWallpaper { get; init; } = true;
    public bool SmartFaceFraming { get; init; } = true;

    [JsonIgnore]
    internal bool Personal => Scene == SceneTheme.CustomId;

    internal ThemePresetSettings Normalize()
    {
        bool validArtwork = AppearanceSettings.ValidId(ArtworkId);
        string resolvedScene = Scene == SceneTheme.CustomId && validArtwork
            ? SceneTheme.CustomId
            : SceneTheme.Find(Scene).Id;
        if (resolvedScene == SceneTheme.CustomId && !validArtwork)
            resolvedScene = SceneTheme.DefaultId;

        return this with
        {
            Scene = resolvedScene,
            ArtworkId = resolvedScene == SceneTheme.CustomId && validArtwork ? ArtworkId!.ToLowerInvariant() : null,
            ArtworkTint = AppearanceSettings.Hex(ArtworkTint),
            ArtworkAccent = AppearanceSettings.Hex(ArtworkAccent),
            ArtworkAspect = double.IsFinite(ArtworkAspect) ? Math.Clamp(ArtworkAspect, .01, 100) : 16d / 9,
            FocusX = Math.Clamp(FocusX, 0, 100),
            FocusY = Math.Clamp(FocusY, 0, 100),
            Zoom = Math.Clamp(Zoom, 100, 250),
            RailX = Math.Clamp(RailX, 0, 100),
            RailY = Math.Clamp(RailY, 0, 100),
            RailZoom = Math.Clamp(RailZoom, 100, 250),
            RailSurface = Math.Clamp(RailSurface, 0, 100),
            RailArtworkOpacity = Math.Clamp(RailArtworkOpacity, 0, 100),
            TextReadability = Enum.IsDefined(TextReadability) ? TextReadability : TextReadabilityMode.Auto,
            Finish = Enum.IsDefined(Finish) ? Finish : WindowFinish.Solid,
            Surface = Math.Clamp(Surface, 0, 100),
            Tint = Math.Clamp(Tint, 0, 100),
            Frost = Math.Clamp(Frost, 0, 100),
            Refraction = Math.Clamp(Refraction, 0, 100),
            Saturation = Math.Clamp(Saturation, 0, 100),
            Shade = Math.Clamp(Shade, 0, 80),
            Pattern = Math.Clamp(Pattern, 0, 3),
            Texture = Math.Clamp(Texture, 0, 100),
            Mode = Enum.IsDefined(Mode) ? Mode : ThemePreference.FollowSystem,
            Accent = AppearanceSettings.Hex(Accent),
            Background = AppearanceSettings.Hex(Background)
        };
    }

    internal static ThemePresetSettings FromAppearance(AppearanceSettings source)
    {
        var n = source.Normalize();
        return new ThemePresetSettings
        {
            Scene = n.Scene,
            ArtworkId = n.ArtworkId?.ToLowerInvariant(),
            ArtworkTint = n.ArtworkTint,
            ArtworkAccent = n.ArtworkAccent,
            ArtworkAspect = n.ArtworkAspect,
            FocusX = n.FocusX,
            FocusY = n.FocusY,
            Zoom = n.Zoom,
            RailX = n.RailX,
            RailY = n.RailY,
            RailZoom = n.RailZoom,
            RailVisible = n.RailVisible,
            RailFollowWindowMaterial = n.RailFollowWindowMaterial,
            RailTranslucent = n.RailTranslucent,
            RailSurface = n.RailSurface,
            RailArtworkOpacity = n.RailArtworkOpacity,
            TextReadability = n.TextReadability,
            Finish = n.Finish,
            Surface = n.Surface,
            Tint = n.Tint,
            Frost = n.Frost,
            Refraction = n.Refraction,
            RealtimeGlass = n.RealtimeGlass,
            Saturation = n.Saturation,
            FreezeBehind = n.FreezeBehind,
            Shade = n.Shade,
            Pattern = n.Pattern,
            Texture = n.Texture,
            Mode = n.Mode,
            Accent = n.Accent,
            Background = n.Background,
            CompactHeader = n.CompactHeader,
            FollowWallpaper = n.FollowWallpaper,
            SmartFaceFraming = n.SmartFaceFraming
        }.Normalize();
    }

    /// <summary>
    /// Applies only theme, artwork crop, glass material, accent, readability, rail transparency,
    /// and CompactHeader fields onto <paramref name="target"/>. Card layout and system/behavior
    /// settings on <paramref name="target"/> are deliberately preserved untouched.
    /// </summary>
    internal AppearanceSettings ApplyTo(AppearanceSettings target)
    {
        var p = Normalize();
        return (target with
        {
            Scene = p.Scene,
            ArtworkId = p.ArtworkId,
            ArtworkTint = p.ArtworkTint,
            ArtworkAccent = p.ArtworkAccent,
            ArtworkAspect = p.ArtworkAspect,
            FocusX = p.FocusX,
            FocusY = p.FocusY,
            Zoom = p.Zoom,
            RailX = p.RailX,
            RailY = p.RailY,
            RailZoom = p.RailZoom,
            RailVisible = p.RailVisible,
            RailFollowWindowMaterial = p.RailFollowWindowMaterial,
            RailTranslucent = p.RailTranslucent,
            RailSurface = p.RailSurface,
            RailArtworkOpacity = p.RailArtworkOpacity,
            TextReadability = p.TextReadability,
            Finish = p.Finish,
            Surface = p.Surface,
            Tint = p.Tint,
            Frost = p.Frost,
            Refraction = p.Refraction,
            RealtimeGlass = p.RealtimeGlass,
            Saturation = p.Saturation,
            FreezeBehind = p.FreezeBehind,
            Shade = p.Shade,
            Pattern = p.Pattern,
            Texture = p.Texture,
            Mode = p.Mode,
            Accent = p.Accent,
            Background = p.Background,
            CompactHeader = p.CompactHeader,
            FollowWallpaper = p.FollowWallpaper,
            SmartFaceFraming = p.SmartFaceFraming
        }).Normalize();
    }

    internal bool Matches(AppearanceSettings settings)
    {
        var a = Normalize();
        var b = FromAppearance(settings);
        return string.Equals(a.Scene, b.Scene, StringComparison.Ordinal)
            && string.Equals(a.ArtworkId, b.ArtworkId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(a.ArtworkTint, b.ArtworkTint, StringComparison.OrdinalIgnoreCase)
            && string.Equals(a.ArtworkAccent, b.ArtworkAccent, StringComparison.OrdinalIgnoreCase)
            && Math.Abs(a.ArtworkAspect - b.ArtworkAspect) < 0.0005
            && a.FocusX == b.FocusX
            && a.FocusY == b.FocusY
            && a.Zoom == b.Zoom
            && a.RailX == b.RailX
            && a.RailY == b.RailY
            && a.RailZoom == b.RailZoom
            && a.RailVisible == b.RailVisible
            && a.RailFollowWindowMaterial == b.RailFollowWindowMaterial
            && a.RailTranslucent == b.RailTranslucent
            && a.RailSurface == b.RailSurface
            && a.RailArtworkOpacity == b.RailArtworkOpacity
            && a.TextReadability == b.TextReadability
            && a.Finish == b.Finish
            && a.Surface == b.Surface
            && a.Tint == b.Tint
            && a.Frost == b.Frost
            && a.Refraction == b.Refraction
            && a.RealtimeGlass == b.RealtimeGlass
            && a.Saturation == b.Saturation
            && a.FreezeBehind == b.FreezeBehind
            && a.Shade == b.Shade
            && a.Pattern == b.Pattern
            && a.Texture == b.Texture
            && a.Mode == b.Mode
            && string.Equals(a.Accent, b.Accent, StringComparison.OrdinalIgnoreCase)
            && string.Equals(a.Background, b.Background, StringComparison.OrdinalIgnoreCase)
            && a.CompactHeader == b.CompactHeader
            && a.FollowWallpaper == b.FollowWallpaper
            && a.SmartFaceFraming == b.SmartFaceFraming;
    }

    internal string EffectiveAccentHex(bool isLight = false)
    {
        if (AppearanceSettings.Hex(Accent) is { } explicitHex)
            return explicitHex;
        if (Personal && ArtworkTint is { } tintHex)
        {
            var (_, synthesizedAccent) = ThemeVisualAnalyzer.SynthesizeFromHex(tintHex, ArtworkAccent, isLight);
            return synthesizedAccent.ToHex();
        }
        var scene = SceneTheme.Find(Scene);
        return isLight ? scene.DayAccent : scene.NightAccent;
    }

    internal string BuildSubtitle() => $"{FormatModeLabel(Mode)} · {FormatFinishLabel(Finish)}";

    internal static string FormatModeLabel(ThemePreference mode) => mode switch
    {
        ThemePreference.Light => UiText.Get("浅色"),
        ThemePreference.Dark => UiText.Get("深色"),
        _ => UiText.Get("跟随系统")
    };

    internal static string FormatFinishLabel(WindowFinish finish) => finish switch
    {
        WindowFinish.Glass => UiText.Get("玻璃"),
        WindowFinish.Acrylic => UiText.Get("亚克力"),
        WindowFinish.Blur => UiText.Get("毛玻璃"),
        WindowFinish.Mica => UiText.Get("云母"),
        _ => UiText.Get("纯色")
    };
}

internal sealed record ThemePreset
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "";
    public ThemePresetSettings Settings { get; init; } = new();

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceWallpaperKey { get; init; }

    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedUtc { get; init; } = DateTimeOffset.UtcNow;

    internal ThemePreset Normalize()
    {
        var now = DateTimeOffset.UtcNow;
        var created = CreatedUtc == default ? now : CreatedUtc;
        var updated = UpdatedUtc == default ? created : UpdatedUtc;
        return this with
        {
            Id = Id == Guid.Empty ? Guid.NewGuid() : Id,
            Name = ThemePresetStore.NormalizeName(Name),
            Settings = (Settings ?? new ThemePresetSettings()).Normalize(),
            SourceWallpaperKey = string.IsNullOrWhiteSpace(SourceWallpaperKey) ? null : SourceWallpaperKey.Trim(),
            CreatedUtc = created,
            UpdatedUtc = updated
        };
    }
}

internal sealed record ThemePresetDocument(int Version, List<ThemePreset> Presets);

/// <summary>
/// Manages user-defined named theme presets in <c>theme-presets.json</c> with Guid primary keys
/// (allowing multiple presets on the same wallpaper) and reference-counted artwork management
/// under <c>theme-presets/{artworkId}.png</c>.
/// </summary>
public sealed class ThemePresetStore
{
    internal const string FileName = "theme-presets.json";
    internal const string ArtworkDirectoryName = "theme-presets";
    internal const string ArtworkPathPrefix = ArtworkDirectoryName + "/";
    internal const int CurrentVersion = 1;
    internal const int MaxStoreBytes = 4 * 1024 * 1024;
    internal const int MaxPresets = 200;
    internal const int MaxNameLength = 60;

    private readonly string _profileDirectory;
    private readonly string _filePath;
    private readonly object _gate = new();
    private List<ThemePreset> _presets;

    internal event EventHandler? Changed;

    public ThemePresetStore() : this(LocalDataPaths.ProfileDirectory) { }

    internal ThemePresetStore(string profileDirectory)
    {
        _profileDirectory = Path.GetFullPath(profileDirectory);
        _filePath = Path.Combine(_profileDirectory, FileName);
        _presets = ReadFileOrEmpty(_profileDirectory);
    }

    internal string ProfileDirectory => _profileDirectory;

    internal int Count
    {
        get { lock (_gate) return _presets.Count; }
    }

    internal static string ArtworkDirectoryPath(string profileDirectory) =>
        Path.Combine(profileDirectory, ArtworkDirectoryName);

    internal static string PresetArtworkPath(string profileDirectory, string artworkId) =>
        AppearanceSettings.ValidId(artworkId)
            ? Path.Combine(profileDirectory, ArtworkDirectoryName, artworkId.ToLowerInvariant() + ".png")
            : throw new ArgumentException("Invalid artwork id.", nameof(artworkId));

    internal static bool IsPresetArtworkRelativePath(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return false;
        string normalized = relativePath.Trim().Replace('\\', '/');
        if (!normalized.StartsWith(ArtworkPathPrefix, StringComparison.OrdinalIgnoreCase))
            return false;
        string file = normalized[ArtworkPathPrefix.Length..];
        if (file.Length != 36 || file.Contains('/') || !file.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            return false;
        return AppearanceSettings.ValidId(file[..32]);
    }

    internal static string NormalizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return UiText.Get("未命名预设");
        string trimmed = name.Trim();
        return trimmed.Length > MaxNameLength ? trimmed[..MaxNameLength].TrimEnd() : trimmed;
    }

    internal IReadOnlyList<ThemePreset> List()
    {
        lock (_gate)
            return _presets.ToArray();
    }

    internal ThemePreset? Get(Guid id)
    {
        if (id == Guid.Empty) return null;
        lock (_gate)
            return _presets.FirstOrDefault(p => p.Id == id);
    }

    internal ThemePreset Create(string name, AppearanceSettings source, string? sourceWallpaperKey = null, byte[]? artworkPngBytes = null)
    {
        var settings = ThemePresetSettings.FromAppearance(source);
        var now = DateTimeOffset.UtcNow;
        var preset = new ThemePreset
        {
            Id = Guid.NewGuid(),
            Name = NormalizeName(name),
            Settings = settings,
            SourceWallpaperKey = string.IsNullOrWhiteSpace(sourceWallpaperKey) ? null : sourceWallpaperKey.Trim(),
            CreatedUtc = now,
            UpdatedUtc = now
        }.Normalize();

        lock (_gate)
        {
            if (_presets.Count >= MaxPresets)
                throw new InvalidOperationException(UiText.Format($"主题预设数量已达上限（{MaxPresets}）。"));
            if (HasDuplicateNameLocked(preset.Name, excludeId: null))
                throw new InvalidOperationException(UiText.Get("已存在同名预设。"));

            bool wroteArt = false;
            if (settings.Personal && settings.ArtworkId is { } artId)
            {
                wroteArt = !File.Exists(PresetArtworkPath(_profileDirectory, artId));
                EnsurePresetArtworkFile(_profileDirectory, artId, artworkPngBytes);
            }
            try
            {
                _presets.Add(preset);
                SaveLocked();
            }
            catch
            {
                _presets.RemoveAll(p => p.Id == preset.Id);
                if (wroteArt && settings.ArtworkId is { } rollbackArtId)
                    TryDeleteUnreferencedArtwork(_profileDirectory, rollbackArtId);
                throw;
            }
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return preset;
    }

    internal ThemePreset? UpdateFromAppearance(Guid id, AppearanceSettings source, string? sourceWallpaperKey = null, byte[]? artworkPngBytes = null)
    {
        if (id == Guid.Empty) return null;
        var nextSettings = ThemePresetSettings.FromAppearance(source);
        string? oldArtworkId = null;
        ThemePreset? updated = null;
        lock (_gate)
        {
            int idx = _presets.FindIndex(p => p.Id == id);
            if (idx < 0) return null;

            bool wroteArt = false;
            if (nextSettings.Personal && nextSettings.ArtworkId is { } nextArtId)
            {
                wroteArt = !File.Exists(PresetArtworkPath(_profileDirectory, nextArtId));
                EnsurePresetArtworkFile(_profileDirectory, nextArtId, artworkPngBytes);
            }

            var existing = _presets[idx];
            oldArtworkId = existing.Settings.ArtworkId;
            updated = (existing with
            {
                Settings = nextSettings,
                SourceWallpaperKey = sourceWallpaperKey ?? existing.SourceWallpaperKey,
                UpdatedUtc = DateTimeOffset.UtcNow
            }).Normalize();
            try
            {
                _presets[idx] = updated;
                SaveLocked();
            }
            catch
            {
                _presets[idx] = existing;
                if (wroteArt && nextSettings.ArtworkId is { } rollbackArtId)
                    TryDeleteUnreferencedArtwork(_profileDirectory, rollbackArtId);
                throw;
            }
        }

        if (!string.IsNullOrWhiteSpace(oldArtworkId)
            && !string.Equals(oldArtworkId, nextSettings.ArtworkId, StringComparison.OrdinalIgnoreCase))
        {
            TryDeleteUnreferencedArtwork(_profileDirectory, oldArtworkId);
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return updated;
    }

    internal ThemePreset? Rename(Guid id, string newName)
    {
        if (id == Guid.Empty || string.IsNullOrWhiteSpace(newName)) return null;
        string normalizedName = NormalizeName(newName);
        ThemePreset? updated = null;
        lock (_gate)
        {
            int idx = _presets.FindIndex(p => p.Id == id);
            if (idx < 0) return null;
            if (HasDuplicateNameLocked(normalizedName, excludeId: id))
                throw new InvalidOperationException(UiText.Get("已存在同名预设。"));
            updated = (_presets[idx] with
            {
                Name = normalizedName,
                UpdatedUtc = DateTimeOffset.UtcNow
            }).Normalize();
            _presets[idx] = updated;
            SaveLocked();
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return updated;
    }

    internal ThemePreset? Duplicate(Guid id, string? copyName = null)
    {
        if (id == Guid.Empty) return null;
        ThemePreset? copy = null;
        lock (_gate)
        {
            var source = _presets.FirstOrDefault(p => p.Id == id);
            if (source is null) return null;
            if (_presets.Count >= MaxPresets)
                throw new InvalidOperationException(UiText.Format($"主题预设数量已达上限（{MaxPresets}）。"));
            string baseName = string.IsNullOrWhiteSpace(copyName)
                ? NormalizeName(UiText.Format($"{source.Name} 副本"))
                : NormalizeName(copyName);
            string finalName = baseName;
            if (string.IsNullOrWhiteSpace(copyName))
            {
                for (int suffix = 2; HasDuplicateNameLocked(finalName, excludeId: null); suffix++)
                {
                    string tag = $" {suffix}";
                    string stem = baseName.Length + tag.Length > MaxNameLength
                        ? baseName[..(MaxNameLength - tag.Length)].TrimEnd()
                        : baseName;
                    finalName = stem + tag;
                }
            }
            else if (HasDuplicateNameLocked(finalName, excludeId: null))
            {
                throw new InvalidOperationException(UiText.Get("已存在同名预设。"));
            }

            var now = DateTimeOffset.UtcNow;
            copy = (source with
            {
                Id = Guid.NewGuid(),
                Name = finalName,
                CreatedUtc = now,
                UpdatedUtc = now
            }).Normalize();

            string? artworkToEnsure = copy.Settings.Personal ? copy.Settings.ArtworkId : null;
            bool wroteArt = false;
            if (artworkToEnsure is not null)
            {
                wroteArt = !File.Exists(PresetArtworkPath(_profileDirectory, artworkToEnsure));
                EnsurePresetArtworkFile(_profileDirectory, artworkToEnsure);
            }
            try
            {
                _presets.Add(copy);
                SaveLocked();
            }
            catch
            {
                _presets.RemoveAll(p => p.Id == copy.Id);
                if (wroteArt && artworkToEnsure is not null)
                    TryDeleteUnreferencedArtwork(_profileDirectory, artworkToEnsure);
                throw;
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return copy;
    }

    private bool HasDuplicateNameLocked(string name, Guid? excludeId)
    {
        string trimmed = name.Trim();
        return _presets.Any(p =>
            p.Id != excludeId
            && string.Equals(p.Name.Trim(), trimmed, StringComparison.OrdinalIgnoreCase));
    }

    internal bool Delete(Guid id, string? activePersistedArtworkId = null)
    {
        if (id == Guid.Empty) return false;
        string? removedArtworkId = null;
        bool removed;
        lock (_gate)
        {
            int idx = _presets.FindIndex(p => p.Id == id);
            if (idx < 0) return false;
            removedArtworkId = _presets[idx].Settings.ArtworkId;
            _presets.RemoveAt(idx);
            SaveLocked();
            removed = true;
        }

        if (removed && !string.IsNullOrWhiteSpace(removedArtworkId))
            TryDeleteUnreferencedArtwork(_profileDirectory, removedArtworkId, activePersistedArtworkId);

        if (removed) Changed?.Invoke(this, EventArgs.Empty);
        return removed;
    }

    internal int CountArtworkReferences(string? artworkId)
    {
        if (!AppearanceSettings.ValidId(artworkId)) return 0;
        lock (_gate)
            return _presets.Count(p => string.Equals(p.Settings.ArtworkId, artworkId, StringComparison.OrdinalIgnoreCase));
    }

    internal bool IsArtworkReferenced(string? artworkId) => CountArtworkReferences(artworkId) > 0;

    internal void Reload()
    {
        var fresh = ReadFileOrEmpty(_profileDirectory);
        lock (_gate)
            _presets = fresh;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    internal static int CountArtworkReferencesInProfile(string profileDirectory, string? artworkId)
    {
        if (!AppearanceSettings.ValidId(artworkId)) return 0;
        var presets = ReadFileOrEmpty(profileDirectory);
        return presets.Count(p => string.Equals(p.Settings.ArtworkId, artworkId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Returns true if any saved preset in <paramref name="profileDirectory"/> references <paramref name="artworkId"/>.
    /// Fails safe returning true if <c>theme-presets.json</c> exists but cannot be parsed, preventing accidental deletion.
    /// </summary>
    internal static bool IsArtworkReferencedInProfile(string profileDirectory, string? artworkId)
    {
        if (!AppearanceSettings.ValidId(artworkId)) return false;
        string path = Path.Combine(profileDirectory, FileName);
        if (!File.Exists(path)) return false;
        if (!TryReadSingle(path, out var presets))
        {
            string backup = path + ".previous";
            if (!File.Exists(backup) || !TryReadSingle(backup, out presets))
                return true; // Fail safe: never delete artwork if the preset index cannot be read.
        }
        return presets.Any(p => string.Equals(p.Settings.ArtworkId, artworkId, StringComparison.OrdinalIgnoreCase));
    }

    internal static void EnsurePresetArtworkFile(string profileDirectory, string artworkId, byte[]? pngBytes = null)
    {
        if (!AppearanceSettings.ValidId(artworkId))
            throw new ArgumentException("Invalid artwork id.", nameof(artworkId));

        string dir = ArtworkDirectoryPath(profileDirectory);
        Directory.CreateDirectory(dir);
        string dest = PresetArtworkPath(profileDirectory, artworkId);
        if (File.Exists(dest) && new FileInfo(dest).Length > 0)
            return;

        string temp = $"{dest}.{Guid.NewGuid():N}.tmp";
        try
        {
            if (pngBytes is { Length: > 0 })
            {
                File.WriteAllBytes(temp, pngBytes);
                File.Move(temp, dest, overwrite: true);
                return;
            }

            string legacy = AppearanceSettings.LegacyArtworkPath(profileDirectory, artworkId);
            if (!File.Exists(legacy))
                return;

            File.Copy(legacy, temp, overwrite: true);
            File.Move(temp, dest, overwrite: true);
            try { File.Delete(legacy); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine($"Legacy artwork cleanup deferred ({legacy}): {ex.Message}");
            }
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); } catch { }
            }
        }
    }

    /// <summary>
    /// Safely deletes <paramref name="artworkId"/> PNG files from both <c>theme-presets/</c> and legacy root
    /// only when zero saved presets reference it AND it is not the active persisted appearance artwork.
    /// </summary>
    internal static bool TryDeleteUnreferencedArtwork(string profileDirectory, string? artworkId, string? preserveArtworkId = null)
    {
        if (!AppearanceSettings.ValidId(artworkId)) return false;
        if (!string.IsNullOrWhiteSpace(preserveArtworkId)
            && string.Equals(artworkId, preserveArtworkId, StringComparison.OrdinalIgnoreCase))
            return false;

        if (IsArtworkReferencedInProfile(profileDirectory, artworkId))
            return false;

        // Protect active persisted appearance.json artwork as well.
        string appearancePath = Path.Combine(profileDirectory, AppearanceSettings.FileName);
        if (File.Exists(appearancePath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllBytes(appearancePath));
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && (doc.RootElement.TryGetProperty("artworkId", out var idEl)
                        || doc.RootElement.TryGetProperty("ArtworkId", out idEl))
                    && idEl.ValueKind == JsonValueKind.String
                    && string.Equals(idEl.GetString(), artworkId, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return false; // Fail safe if appearance.json cannot be inspected.
            }
        }

        string validId = artworkId!;
        bool deleted = false;
        foreach (string candidate in new[]
        {
            PresetArtworkPath(profileDirectory, validId),
            AppearanceSettings.LegacyArtworkPath(profileDirectory, validId)
        })
        {
            if (!File.Exists(candidate)) continue;
            try
            {
                File.Delete(candidate);
                deleted = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine($"Could not delete unreferenced artwork {candidate}: {ex.Message}");
            }
        }
        return deleted;
    }

    internal static HashSet<string> CollectReferencedArtworkIds(byte[]? themePresetsJsonBytes)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (themePresetsJsonBytes is null || themePresetsJsonBytes.Length == 0)
            return ids;
        try
        {
            var doc = JsonSerializer.Deserialize<ThemePresetDocument>(themePresetsJsonBytes, ClassificationRules.JsonOptions);
            if (doc?.Presets is null) return ids;
            foreach (var preset in doc.Presets)
            {
                if (preset?.Settings?.ArtworkId is { } id && AppearanceSettings.ValidId(id))
                    ids.Add(id.ToLowerInvariant());
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not enumerate preset artwork IDs: {ex.Message}");
        }
        return ids;
    }

    internal static byte[] MergeJsonBytes(byte[] localBytes, byte[] importedBytes)
    {
        List<ThemePreset> local;
        try
        {
            local = DeserializeDocument(localBytes);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            System.Diagnostics.Debug.WriteLine($"ThemePresetStore.MergeJsonBytes ignoring corrupt local JSON: {ex.Message}");
            local = [];
        }
        var imported = DeserializeDocument(importedBytes);
        var byId = new Dictionary<Guid, ThemePreset>();
        foreach (var item in local)
        {
            var n = item.Normalize();
            byId[n.Id] = n;
        }
        foreach (var item in imported)
        {
            var n = item.Normalize();
            if (!byId.TryGetValue(n.Id, out var existing) || n.UpdatedUtc > existing.UpdatedUtc)
                byId[n.Id] = n;
        }
        var merged = byId.Values
            .OrderBy(p => p.CreatedUtc)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Take(MaxPresets)
            .ToList();
        return Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new ThemePresetDocument(CurrentVersion, merged), ClassificationRules.JsonOptions));
    }

    internal static JsonElement NormalizeDocumentJson(JsonElement value)
    {
        var doc = value.Deserialize<ThemePresetDocument>(ClassificationRules.JsonOptions);
        var presets = (doc?.Presets ?? [])
            .Where(p => p is not null)
            .Select(p => p.Normalize())
            .GroupBy(p => p.Id)
            .Select(g => g.OrderByDescending(p => p.UpdatedUtc).First())
            .OrderBy(p => p.CreatedUtc)
            .Take(MaxPresets)
            .ToList();
        return JsonSerializer.SerializeToElement(new ThemePresetDocument(CurrentVersion, presets), ClassificationRules.JsonOptions);
    }

    private void SaveLocked()
    {
        var doc = new ThemePresetDocument(CurrentVersion, _presets);
        string json = JsonSerializer.Serialize(doc, ClassificationRules.JsonOptions);
        ClassificationStore.WriteAtomic(_filePath, json, keepBackup: true);
    }

    private static List<ThemePreset> ReadFileOrEmpty(string profileDirectory)
    {
        string path = Path.Combine(profileDirectory, FileName);
        if (!File.Exists(path)) return [];
        if (TryReadSingle(path, out var presets)) return presets;
        string backup = path + ".previous";
        if (File.Exists(backup) && TryReadSingle(backup, out var recovered)) return recovered;
        return [];
    }

    private static List<ThemePreset> DeserializeDocument(byte[] bytes)
    {
        if (bytes.Length == 0 || bytes.Length > MaxStoreBytes) return [];
        var doc = JsonSerializer.Deserialize<ThemePresetDocument>(bytes, ClassificationRules.JsonOptions);
        return doc?.Presets?.Where(p => p is not null).ToList() ?? [];
    }

    private static bool TryReadSingle(string path, out List<ThemePreset> result)
    {
        result = [];
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length == 0 || stream.Length > MaxStoreBytes) return false;
            var doc = JsonSerializer.Deserialize<ThemePresetDocument>(stream, ClassificationRules.JsonOptions);
            if (doc?.Presets is null) return false;
            result = doc.Presets
                .Where(p => p is not null)
                .Select(p => p.Normalize())
                .GroupBy(p => p.Id)
                .Select(g => g.OrderByDescending(p => p.UpdatedUtc).First())
                .OrderBy(p => p.CreatedUtc)
                .Take(MaxPresets)
                .ToList();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not read {path}: {ex.Message}");
            return false;
        }
    }
}
