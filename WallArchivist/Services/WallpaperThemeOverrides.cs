using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using WallArchivist.Classification;

namespace WallArchivist.Services;

/// <summary>
/// Canonical wallpaper identity key shared across Layer A overrides, Layer B cache,
/// search filters, backup/restore, and health inspection.
/// Prefers Steam Workshop ID ("workshop:{id}") and falls back to a normalized folder key.
/// </summary>
internal static class WallpaperThemeKey
{
    internal static string? FromWallpaper(WallpaperInfo? wallpaper)
    {
        if (wallpaper is null) return null;
        ulong id = WorkshopSubscriptions.IdOf(wallpaper);
        if (id != 0) return $"workshop:{id}";
        return FromPath(wallpaper.ProjectJsonPath);
    }

    internal static string? FromDirectory(string? directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath)) return null;
        string trimmed = directoryPath.Trim();
        if (trimmed.StartsWith("workshop:", StringComparison.OrdinalIgnoreCase))
        {
            string idPart = trimmed["workshop:".Length..].Trim();
            return ulong.TryParse(idPart, out ulong parsed) && parsed != 0 ? $"workshop:{parsed}" : null;
        }
        if (trimmed.StartsWith("unavailable:", StringComparison.OrdinalIgnoreCase))
            return trimmed;

        try
        {
            string normalized = Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(trimmed.Replace('/', Path.DirectorySeparatorChar)));
            if (TryExtractWorkshopIdFromDir(normalized, out ulong workshopId))
                return $"workshop:{workshopId}";
            return normalized;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    internal static string? FromPath(string? fileOrDirectoryPath)
    {
        if (string.IsNullOrWhiteSpace(fileOrDirectoryPath)) return null;
        string trimmed = fileOrDirectoryPath.Trim();
        if (trimmed.StartsWith("workshop:", StringComparison.OrdinalIgnoreCase))
            return FromDirectory(trimmed);
        if (trimmed.StartsWith("unavailable:", StringComparison.OrdinalIgnoreCase))
            return trimmed;

        try
        {
            string normalized = trimmed.Replace('/', Path.DirectorySeparatorChar);
            string full = Path.GetFullPath(normalized);
            string? folder;
            if (Directory.Exists(full))
            {
                folder = full;
            }
            else if (File.Exists(full) || Path.HasExtension(full))
            {
                folder = Path.GetDirectoryName(full);
            }
            else
            {
                folder = full;
            }
            return string.IsNullOrEmpty(folder) ? null : FromDirectory(folder);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    internal static string MapForBackup(string key) =>
        FromPath(key) ?? key;

    private static bool TryExtractWorkshopIdFromDir(string normalizedDir, out ulong workshopId)
    {
        workshopId = 0;
        var parts = normalizedDir.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 4
            && parts[^2] == "431960"
            && parts[^3].Equals("content", StringComparison.OrdinalIgnoreCase)
            && parts[^4].Equals("workshop", StringComparison.OrdinalIgnoreCase)
            && ulong.TryParse(parts[^1], out ulong id) && id != 0)
        {
            workshopId = id;
            return true;
        }
        return false;
    }
}

/// <summary>
/// Layer A: Sparse per-wallpaper manual theme & framing override.
/// Only explicitly modified fields are stored (~150 B per record) and never evicted by cache LRU.
/// </summary>
internal sealed record WallpaperThemeOverride
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? FocusX { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? FocusY { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Zoom { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? RailX { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? RailY { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? RailZoom { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Accent { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Background { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ThemePreference? Mode { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Shade { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Pattern { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Texture { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? VideoFramePercent { get; set; }

    public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;

    [JsonIgnore]
    internal bool HasAnyOverride =>
        FocusX.HasValue || FocusY.HasValue || Zoom.HasValue ||
        RailX.HasValue || RailY.HasValue || RailZoom.HasValue ||
        Accent is not null || Background is not null || Mode.HasValue ||
        Shade.HasValue || Pattern.HasValue || Texture.HasValue ||
        VideoFramePercent.HasValue;

    internal WallpaperThemeOverride Normalize() => this with
    {
        FocusX = FocusX is { } fx ? Math.Clamp(fx, 0, 100) : null,
        FocusY = FocusY is { } fy ? Math.Clamp(fy, 0, 100) : null,
        Zoom = Zoom is { } z ? Math.Clamp(z, 100, 250) : null,
        RailX = RailX is { } rx ? Math.Clamp(rx, 0, 100) : null,
        RailY = RailY is { } ry ? Math.Clamp(ry, 0, 100) : null,
        RailZoom = RailZoom is { } rz ? Math.Clamp(rz, 100, 250) : null,
        Accent = AppearanceSettings.Hex(Accent),
        Background = AppearanceSettings.Hex(Background),
        Mode = Mode is { } m && Enum.IsDefined(m) ? m : null,
        Shade = Shade is { } s ? Math.Clamp(s, 0, 80) : null,
        Pattern = Pattern is { } p ? Math.Clamp(p, 0, 3) : null,
        Texture = Texture is { } t ? Math.Clamp(t, 0, 100) : null,
        VideoFramePercent = VideoFramePercent is { } vp ? Math.Clamp(vp, 0, 95) : null,
        UpdatedUtc = UpdatedUtc == default ? DateTimeOffset.UtcNow : UpdatedUtc
    };

    /// <summary>
    /// Applies saved manual overrides over auto-computed framing and base appearance settings.
    /// Manual fields always take precedence; unedited fields fall back to smart auto defaults.
    /// </summary>
    internal AppearanceSettings ApplyTo(AppearanceSettings baseSettings, ThemeFraming autoFraming)
    {
        var n = Normalize();
        return baseSettings with
        {
            FocusX = n.FocusX ?? autoFraming.FocusX,
            FocusY = n.FocusY ?? autoFraming.FocusY,
            Zoom = n.Zoom ?? autoFraming.Zoom,
            RailX = n.RailX ?? autoFraming.RailX,
            RailY = n.RailY ?? autoFraming.RailY,
            RailZoom = n.RailZoom ?? autoFraming.RailZoom,
            Accent = n.Accent,
            Background = n.Background,
            Mode = n.Mode ?? baseSettings.Mode,
            Shade = n.Shade ?? baseSettings.Shade,
            Pattern = n.Pattern ?? baseSettings.Pattern,
            Texture = n.Texture ?? baseSettings.Texture
        };
    }

    /// <summary>
    /// Computes the sparse override record from the user's editing session.
    /// Preserves previously overridden fields from <paramref name="existing"/> while capturing
    /// any newly changed fields between <paramref name="baseline"/> and <paramref name="edited"/>.
    /// </summary>
    internal static WallpaperThemeOverride? CaptureDiff(
        AppearanceSettings baseline,
        AppearanceSettings edited,
        WallpaperThemeOverride? existing,
        int? videoFramePercent = null,
        bool videoFrameChanged = false,
        bool colorsReset = false)
    {
        var b = baseline.Normalize();
        var e = edited.Normalize();
        var prev = existing?.Normalize();

        bool bannerChanged = e.FocusX != b.FocusX || e.FocusY != b.FocusY || e.Zoom != b.Zoom;
        bool railChanged = e.RailX != b.RailX || e.RailY != b.RailY || e.RailZoom != b.RailZoom;

        int? focusX = bannerChanged ? e.FocusX : prev?.FocusX;
        int? focusY = bannerChanged ? e.FocusY : prev?.FocusY;
        int? zoom = bannerChanged ? e.Zoom : prev?.Zoom;

        int? railX = railChanged ? e.RailX : prev?.RailX;
        int? railY = railChanged ? e.RailY : prev?.RailY;
        int? railZoom = railChanged ? e.RailZoom : prev?.RailZoom;

        string? accent = colorsReset ? e.Accent : (e.Accent != b.Accent ? e.Accent : prev?.Accent);
        string? background = colorsReset ? e.Background : (e.Background != b.Background ? e.Background : prev?.Background);
        ThemePreference? mode = colorsReset
            ? (e.Mode != ThemePreference.FollowSystem ? e.Mode : null)
            : (e.Mode != b.Mode ? e.Mode : prev?.Mode);

        int? shade = e.Shade != b.Shade ? e.Shade : prev?.Shade;
        int? pattern = e.Pattern != b.Pattern ? e.Pattern : prev?.Pattern;
        int? texture = e.Texture != b.Texture ? e.Texture : prev?.Texture;
        int? framePct = videoFrameChanged ? videoFramePercent : prev?.VideoFramePercent;

        var result = new WallpaperThemeOverride
        {
            FocusX = focusX,
            FocusY = focusY,
            Zoom = zoom,
            RailX = railX,
            RailY = railY,
            RailZoom = railZoom,
            Accent = accent,
            Background = background,
            Mode = mode,
            Shade = shade,
            Pattern = pattern,
            Texture = texture,
            VideoFramePercent = framePct,
            UpdatedUtc = DateTimeOffset.UtcNow
        }.Normalize();

        return result.HasAnyOverride ? result : null;
    }

    /// <summary>
    /// Drops the banner and/or sidebar framing so that target falls back to smart auto framing again
    /// (e.g. after "Reset to auto" in the visual cropper). Returns null when nothing else remains.
    /// </summary>
    internal WallpaperThemeOverride? WithoutFraming(bool banner, bool rail)
    {
        if (!banner && !rail) return HasAnyOverride ? this : null;
        var trimmed = this with
        {
            FocusX = banner ? null : FocusX,
            FocusY = banner ? null : FocusY,
            Zoom = banner ? null : Zoom,
            RailX = rail ? null : RailX,
            RailY = rail ? null : RailY,
            RailZoom = rail ? null : RailZoom
        };
        return trimmed.HasAnyOverride ? trimmed : null;
    }
}

/// <summary>
/// Persistent Layer A store backed by wallpaper-theme-overrides.json with atomic writes
/// and automatic .previous recovery.
/// </summary>
public sealed class WallpaperThemeOverrideStore
{
    internal const string FileName = "wallpaper-theme-overrides.json";
    private const int MaxStoreBytes = 8 * 1024 * 1024;
    private readonly string _profileDirectory;
    private readonly string _filePath;
    private readonly object _gate = new();
    private Dictionary<string, WallpaperThemeOverride> _records;
    private bool _loaded;

    internal event EventHandler? Changed;
    internal bool IsLoaded => Volatile.Read(ref _loaded);

    public WallpaperThemeOverrideStore() : this(LocalDataPaths.ProfileDirectory, deferLoad: true) { }

    internal WallpaperThemeOverrideStore(string profileDirectory, bool deferLoad = false)
    {
        _profileDirectory = profileDirectory;
        _filePath = Path.Combine(profileDirectory, FileName);
        if (deferLoad)
        {
            _records = new Dictionary<string, WallpaperThemeOverride>(StringComparer.OrdinalIgnoreCase);
            _loaded = false;
        }
        else
        {
            _records = ReadFileOrEmpty(profileDirectory);
            _loaded = true;
        }
    }

    internal void EnsureLoaded()
    {
        if (Volatile.Read(ref _loaded)) return;
        lock (_gate)
            EnsureLoadedLocked();
    }

    private void EnsureLoadedLocked()
    {
        if (_loaded) return;
        _records = ReadFileOrEmpty(_profileDirectory);
        Volatile.Write(ref _loaded, true);
    }

    internal int Count
    {
        get { lock (_gate) { EnsureLoadedLocked(); return _records.Count; } }
    }

    internal WallpaperThemeOverride? Get(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        string canonical = WallpaperThemeKey.FromPath(key) ?? key;
        lock (_gate)
        {
            EnsureLoadedLocked();
            return _records.TryGetValue(canonical, out var found) ? found
                : _records.TryGetValue(key, out found) ? found : null;
        }
    }

    internal bool TryGet(string? key, out WallpaperThemeOverride value)
    {
        if (Get(key) is { } found)
        {
            value = found;
            return true;
        }
        value = default!;
        return false;
    }

    internal bool Contains(string? key) => Get(key) is not null;

    internal bool ContainsWallpaper(WallpaperInfo? wallpaper) =>
        WallpaperThemeKey.FromWallpaper(wallpaper) is { } key && Contains(key);

    internal IReadOnlyDictionary<string, WallpaperThemeOverride> Snapshot()
    {
        lock (_gate)
        {
            EnsureLoadedLocked();
            return new Dictionary<string, WallpaperThemeOverride>(_records, StringComparer.OrdinalIgnoreCase);
        }
    }

    internal HashSet<string> SnapshotKeys()
    {
        lock (_gate)
        {
            EnsureLoadedLocked();
            return new HashSet<string>(_records.Keys, StringComparer.OrdinalIgnoreCase);
        }
    }

    internal void Set(string key, WallpaperThemeOverride? value)
    {
        string? canonical = WallpaperThemeKey.FromPath(key);
        if (string.IsNullOrWhiteSpace(canonical)) return;

        var normalized = value?.Normalize();
        if (normalized is null || !normalized.HasAnyOverride)
        {
            Remove(canonical);
            return;
        }

        lock (_gate)
        {
            EnsureLoadedLocked();
            _records[canonical] = normalized;
            SaveLocked();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    internal bool Remove(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        string canonical = WallpaperThemeKey.FromPath(key) ?? key;
        bool removed;
        lock (_gate)
        {
            EnsureLoadedLocked();
            removed = _records.Remove(canonical);
            if (!string.Equals(canonical, key, StringComparison.OrdinalIgnoreCase))
                removed |= _records.Remove(key);
            if (removed) SaveLocked();
        }
        if (removed) Changed?.Invoke(this, EventArgs.Empty);
        return removed;
    }

    internal int RemoveMany(IEnumerable<string> keys)
    {
        int removed = 0;
        lock (_gate)
        {
            EnsureLoadedLocked();
            foreach (string raw in keys)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string canonical = WallpaperThemeKey.FromPath(raw) ?? raw;
                bool hit = _records.Remove(canonical);
                if (!string.Equals(canonical, raw, StringComparison.OrdinalIgnoreCase))
                    hit |= _records.Remove(raw);
                if (hit) removed++;
            }
            if (removed > 0) SaveLocked();
        }
        if (removed > 0) Changed?.Invoke(this, EventArgs.Empty);
        return removed;
    }

    internal void Reload()
    {
        var fresh = ReadFileOrEmpty(_profileDirectory);
        lock (_gate)
        {
            _records = fresh;
            Volatile.Write(ref _loaded, true);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void SaveLocked()
    {
        string json = JsonSerializer.Serialize(_records, AppStoresJsonContext.WebIndented.DictionaryStringWallpaperThemeOverride);
        ClassificationStore.WriteAtomic(_filePath, json, keepBackup: true);
    }

    internal static Dictionary<string, WallpaperThemeOverride> ReadFileOrEmpty(string profileDirectory)
    {
        string path = Path.Combine(profileDirectory, FileName);
        if (!File.Exists(path)) return new(StringComparer.OrdinalIgnoreCase);

        if (TryReadSingle(path, out var records)) return records;
        string backup = path + ".previous";
        if (File.Exists(backup) && TryReadSingle(backup, out var recovered)) return recovered;
        return new(StringComparer.OrdinalIgnoreCase);
    }

    internal static Dictionary<string, WallpaperThemeOverride> NormalizeMap(
        IReadOnlyDictionary<string, WallpaperThemeOverride> raw,
        Func<string, string>? keyMapper = null)
    {
        var result = new Dictionary<string, WallpaperThemeOverride>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in raw)
        {
            if (string.IsNullOrWhiteSpace(k) || v is null) continue;
            var norm = v.Normalize();
            if (!norm.HasAnyOverride) continue;
            string mapped = keyMapper is not null ? keyMapper(k) : (WallpaperThemeKey.FromPath(k) ?? k);
            if (string.IsNullOrWhiteSpace(mapped)) continue;
            result[mapped] = norm;
        }
        return result;
    }

    private static bool TryReadSingle(string path, out Dictionary<string, WallpaperThemeOverride> result)
    {
        result = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length == 0 || stream.Length > MaxStoreBytes) return false;
            var raw = JsonSerializer.Deserialize(stream, AppStoresJsonContext.WebIndented.DictionaryStringWallpaperThemeOverride);
            if (raw is null) return false;
            result = NormalizeMap(raw);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not read {path}: {ex.Message}");
            return false;
        }
    }
}
