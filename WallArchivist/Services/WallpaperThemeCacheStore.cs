using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using WallArchivist.Classification;

namespace WallArchivist.Services;

internal sealed record ThemeCacheEntry
{
    public string Key { get; set; } = "";
    public string WallpaperType { get; set; } = "other";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ImageFileName { get; set; }

    public long ImageBytes { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public double Aspect { get; set; } = 16d / 9;
    public ThemePalette Palette { get; set; } = new("728DA2", null, IsNeutral: true);
    public ThemeFraming Framing { get; set; } = ThemeFraming.Default;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceFilePath { get; set; }

    public long SourceWriteTicks { get; set; }
    public long SourceLength { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? VideoFramePercent { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DisplayTitle { get; set; }

    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastAccessedUtc { get; set; } = DateTimeOffset.UtcNow;

    [JsonIgnore]
    internal bool HasImageFile => !string.IsNullOrWhiteSpace(ImageFileName) && ImageBytes > 0;
}

internal sealed record ThemeCacheIndex
{
    public int Version { get; set; } = 1;
    public Dictionary<string, ThemeCacheEntry> Entries { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed record ThemeCacheStats(
    int TotalEntries,
    int ImageFileEntries,
    int MetadataOnlyEntries,
    long TotalImageBytes,
    int OrphanEntries,
    long OrphanImageBytes,
    IReadOnlyDictionary<string, (int Count, long Bytes)> ByType);

/// <summary>
/// Layer B: Type-aware theme artwork & visual-analysis cache backed by theme-cache/ + index.json.
/// - Static "image" wallpapers store metadata only (0 extra pixel bytes on disk).
/// - Video / scene / web / application wallpapers store uncropped full-frame JPEGs (<=2560x1440, Q88).
/// - LRU eviction protects wallpapers that have Layer A manual overrides first and NEVER deletes Layer A overrides.
/// - Access timestamps are debounced in memory and flushed atomically.
/// </summary>
public sealed class WallpaperThemeCacheStore : IDisposable
{
    internal const string FolderName = "theme-cache";
    internal const string IndexFileName = "index.json";
    internal const uint CacheMaxWidth = 2560;
    internal const uint CacheMaxHeight = 1440;
    internal const float CacheJpegQuality = 0.88f;
    private const int MaxIndexBytes = 8 * 1024 * 1024;
    private const int MaxJpegBytes = 32 * 1024 * 1024;

    private readonly string _cacheDirectory;
    private readonly string _indexPath;
    private readonly Func<string, bool> _hasManualOverride;
    private readonly int _touchDebounceMs;
    private readonly object _gate = new();
    private readonly Timer _flushTimer;
    private Dictionary<string, ThemeCacheEntry> _entries;
    private bool _loaded;
    private bool _dirty;
    private bool _disposed;

    internal event EventHandler? Changed;
    internal string CacheDirectory => _cacheDirectory;
    internal bool IsLoaded => Volatile.Read(ref _loaded);

    public WallpaperThemeCacheStore(WallpaperThemeOverrideStore overrideStore)
        : this(LocalDataPaths.ProfileDirectory, overrideStore.Contains, touchDebounceMs: 5000, deferLoad: true) { }

    internal WallpaperThemeCacheStore(
        string profileDirectory,
        Func<string, bool>? hasManualOverride = null,
        int touchDebounceMs = 5000,
        bool deferLoad = false)
    {
        _cacheDirectory = Path.Combine(profileDirectory, FolderName);
        _indexPath = Path.Combine(_cacheDirectory, IndexFileName);
        _hasManualOverride = hasManualOverride ?? (_ => false);
        _touchDebounceMs = Math.Max(50, touchDebounceMs);
        if (deferLoad)
        {
            _entries = new Dictionary<string, ThemeCacheEntry>(StringComparer.OrdinalIgnoreCase);
            _loaded = false;
        }
        else
        {
            _entries = LoadAndReconcile();
            _loaded = true;
        }
        _flushTimer = new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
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
        _entries = LoadAndReconcile();
        Volatile.Write(ref _loaded, true);
    }

    internal int Count
    {
        get { lock (_gate) { EnsureLoadedLocked(); return _entries.Count; } }
    }

    internal bool Contains(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        string canonical = WallpaperThemeKey.FromPath(key) ?? key;
        lock (_gate)
        {
            EnsureLoadedLocked();
            return _entries.ContainsKey(canonical);
        }
    }

    internal bool ContainsWallpaper(WallpaperInfo? wallpaper) =>
        WallpaperThemeKey.FromWallpaper(wallpaper) is { } key && Contains(key);

    internal bool TryGetEntry(string? key, out ThemeCacheEntry entry)
    {
        entry = default!;
        if (string.IsNullOrWhiteSpace(key)) return false;
        string canonical = WallpaperThemeKey.FromPath(key) ?? key;
        lock (_gate)
        {
            EnsureLoadedLocked();
            return _entries.TryGetValue(canonical, out entry!);
        }
    }

    internal IReadOnlyList<ThemeCacheEntry> SnapshotEntries()
    {
        lock (_gate)
        {
            EnsureLoadedLocked();
            return _entries.Values.ToArray();
        }
    }

    internal HashSet<string> SnapshotKeys()
    {
        lock (_gate)
        {
            EnsureLoadedLocked();
            return new HashSet<string>(_entries.Keys, StringComparer.OrdinalIgnoreCase);
        }
    }

    internal string? ResolveImagePath(ThemeCacheEntry entry)
    {
        if (!entry.HasImageFile || !IsSafeFileName(entry.ImageFileName)) return null;
        return Path.Combine(_cacheDirectory, entry.ImageFileName!);
    }

    /// <summary>
    /// Checks whether a valid, up-to-date cache entry exists for the wallpaper.
    /// For static image wallpapers, verifies the original image stamp and returns <paramref name="imageFilePath"/> = null.
    /// For video/scene/web/application wallpapers, verifies the cached JPEG file exists on disk.
    /// </summary>
    internal bool TryGetValid(
        string? key,
        DesktopWallpaperSource? source,
        int? expectedVideoPercent,
        out ThemeCacheEntry entry,
        out string? imageFilePath)
    {
        entry = default!;
        imageFilePath = null;
        if (string.IsNullOrWhiteSpace(key)) return false;
        string canonical = WallpaperThemeKey.FromPath(key) ?? key;

        ThemeCacheEntry? found;
        lock (_gate)
        {
            EnsureLoadedLocked();
            _entries.TryGetValue(canonical, out found);
        }
        if (found is null) return false;

        string type = NormalizeType(found.WallpaperType);
        if (type == "image")
        {
            string? srcPath = source?.DirectImagePath ?? found.SourceFilePath;
            if (string.IsNullOrWhiteSpace(srcPath)) return false;
            var stamp = DesktopWallpaperResolver.ReadFileStamp(srcPath);
            if (!stamp.Exists || stamp.WriteTicks != found.SourceWriteTicks || stamp.Length != found.SourceLength)
                return false;
            entry = found;
            imageFilePath = null;
            return true;
        }

        if (type == "video")
        {
            if (expectedVideoPercent.HasValue && found.VideoFramePercent != expectedVideoPercent.Value)
                return false;
            string? vidPath = source?.VideoPath ?? found.SourceFilePath;
            if (!string.IsNullOrWhiteSpace(vidPath) && found.SourceWriteTicks != 0)
            {
                var stamp = DesktopWallpaperResolver.ReadFileStamp(vidPath);
                if (!stamp.Exists || stamp.WriteTicks != found.SourceWriteTicks || stamp.Length != found.SourceLength)
                    return false;
            }
        }
        else if (found.SourceFilePath is { Length: > 0 } projectPath && found.SourceWriteTicks != 0)
        {
            var stamp = DesktopWallpaperResolver.ReadFileStamp(projectPath);
            if (stamp.Exists && (stamp.WriteTicks != found.SourceWriteTicks || stamp.Length != found.SourceLength))
                return false;
        }

        string? cachedPath = ResolveImagePath(found);
        if (cachedPath is null || !DesktopWallpaperResolver.ReadFileStamp(cachedPath).Exists)
            return false;

        entry = found;
        imageFilePath = cachedPath;
        return true;
    }

    internal void Touch(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        string canonical = WallpaperThemeKey.FromPath(key) ?? key;
        lock (_gate)
        {
            if (_disposed) return;
            EnsureLoadedLocked();
            if (!_entries.TryGetValue(canonical, out var existing)) return;
            var now = DateTimeOffset.UtcNow;
            if ((now - existing.LastAccessedUtc).TotalSeconds < 30) return;
            _entries[canonical] = existing with { LastAccessedUtc = now };
            _dirty = true;
            _flushTimer.Change(_touchDebounceMs, Timeout.Infinite);
        }
    }

    /// <summary>
    /// Stores lightweight metadata-only cache for static "image" wallpapers (zero pixel copy on disk).
    /// </summary>
    internal ThemeCacheEntry? PutImageMetadata(
        string key,
        string sourceImagePath,
        int width,
        int height,
        double aspect,
        ThemePalette palette,
        ThemeFraming framing,
        string? displayTitle = null)
    {
        string? canonical = WallpaperThemeKey.FromPath(key);
        if (string.IsNullOrWhiteSpace(canonical)) return null;
        var stamp = DesktopWallpaperResolver.ReadFileStamp(sourceImagePath);
        if (!stamp.Exists) return null;

        var now = DateTimeOffset.UtcNow;
        var entry = new ThemeCacheEntry
        {
            Key = canonical,
            WallpaperType = "image",
            ImageFileName = null,
            ImageBytes = 0,
            Width = Math.Max(0, width),
            Height = Math.Max(0, height),
            Aspect = double.IsFinite(aspect) && aspect > 0 ? aspect : 16d / 9,
            Palette = palette,
            Framing = framing,
            SourceFilePath = sourceImagePath,
            SourceWriteTicks = stamp.WriteTicks,
            SourceLength = stamp.Length,
            VideoFramePercent = null,
            DisplayTitle = string.IsNullOrWhiteSpace(displayTitle) ? null : displayTitle.Trim(),
            CreatedUtc = now,
            LastAccessedUtc = now
        };

        string? staleFile = null;
        lock (_gate)
        {
            EnsureLoadedLocked();
            if (_entries.TryGetValue(canonical, out var old) && old.HasImageFile)
                staleFile = ResolveImagePath(old);
            _entries[canonical] = entry;
            SaveLocked();
        }
        TryDeleteFile(staleFile);
        Changed?.Invoke(this, EventArgs.Empty);
        return entry;
    }

    /// <summary>
    /// Stores a full-frame JPEG cache entry from a pre-written temp file (zero LOH managed byte copy).
    /// </summary>
    internal ThemeCacheEntry? PutImageFromTempFile(
        string key,
        string wallpaperType,
        string tempJpegPath,
        int width,
        int height,
        double aspect,
        ThemePalette palette,
        ThemeFraming framing,
        int limitMb,
        string? sourceFilePath = null,
        int? videoFramePercent = null,
        string? displayTitle = null)
    {
        string? canonical = WallpaperThemeKey.FromPath(key);
        if (string.IsNullOrWhiteSpace(canonical))
        {
            TryDeleteFile(tempJpegPath);
            return null;
        }

        string normType = NormalizeType(wallpaperType);
        if (normType == "image")
        {
            TryDeleteFile(tempJpegPath);
            return sourceFilePath is { Length: > 0 }
                ? PutImageMetadata(canonical, sourceFilePath, width, height, aspect, palette, framing, displayTitle)
                : null;
        }

        var tempStamp = DesktopWallpaperResolver.ReadFileStamp(tempJpegPath);
        if (!tempStamp.Exists || tempStamp.Length > MaxJpegBytes)
        {
            TryDeleteFile(tempJpegPath);
            return null;
        }

        string fileName = MakeImageFileName(canonical);
        string destPath = Path.Combine(_cacheDirectory, fileName);
        var srcStamp = !string.IsNullOrWhiteSpace(sourceFilePath)
            ? DesktopWallpaperResolver.ReadFileStamp(sourceFilePath)
            : default;

        var now = DateTimeOffset.UtcNow;
        var entry = new ThemeCacheEntry
        {
            Key = canonical,
            WallpaperType = normType,
            ImageFileName = fileName,
            ImageBytes = tempStamp.Length,
            Width = Math.Max(0, width),
            Height = Math.Max(0, height),
            Aspect = double.IsFinite(aspect) && aspect > 0 ? aspect : 16d / 9,
            Palette = palette,
            Framing = framing,
            SourceFilePath = sourceFilePath,
            SourceWriteTicks = srcStamp.WriteTicks,
            SourceLength = srcStamp.Length,
            VideoFramePercent = normType == "video" ? videoFramePercent : null,
            DisplayTitle = string.IsNullOrWhiteSpace(displayTitle) ? null : displayTitle.Trim(),
            CreatedUtc = now,
            LastAccessedUtc = now
        };

        List<string> toDelete = [];
        lock (_gate)
        {
            EnsureLoadedLocked();
            Directory.CreateDirectory(_cacheDirectory);
            if (_entries.TryGetValue(canonical, out var old) && old.HasImageFile
                && !string.Equals(old.ImageFileName, fileName, StringComparison.OrdinalIgnoreCase)
                && ResolveImagePath(old) is { } oldPath)
            {
                toDelete.Add(oldPath);
            }

            File.Move(tempJpegPath, destPath, overwrite: true);
            _entries[canonical] = entry;
            EvictLocked(limitMb, protectedKey: canonical, toDelete);
            SaveLocked();
        }

        foreach (string path in toDelete) TryDeleteFile(path);
        Changed?.Invoke(this, EventArgs.Empty);
        return entry;
    }

    /// <summary>
    /// Stores a full-frame JPEG cache entry from in-memory bytes (convenient for tests and non-stream producers).
    /// </summary>
    internal ThemeCacheEntry? PutImageBytes(
        string key,
        string wallpaperType,
        ReadOnlySpan<byte> jpegBytes,
        int width,
        int height,
        double aspect,
        ThemePalette palette,
        ThemeFraming framing,
        int limitMb,
        string? sourceFilePath = null,
        int? videoFramePercent = null,
        string? displayTitle = null)
    {
        if (jpegBytes.IsEmpty || jpegBytes.Length > MaxJpegBytes) return null;
        Directory.CreateDirectory(_cacheDirectory);
        string temp = CreateTempFilePath();
        try
        {
            using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                fs.Write(jpegBytes);
            return PutImageFromTempFile(key, wallpaperType, temp, width, height, aspect, palette, framing,
                limitMb, sourceFilePath, videoFramePercent, displayTitle);
        }
        catch
        {
            TryDeleteFile(temp);
            throw;
        }
    }

    internal string CreateTempFilePath()
    {
        Directory.CreateDirectory(_cacheDirectory);
        return Path.Combine(_cacheDirectory, $"stage-{Guid.NewGuid():N}.tmp");
    }

    internal (int EvictedCount, long FreedBytes) EnforceLimit(int limitMb, string? protectedKey = null)
    {
        if (limitMb <= 0) return (0, 0);
        List<string> toDelete = [];
        int evicted;
        long freed;
        lock (_gate)
        {
            EnsureLoadedLocked();
            (evicted, freed) = EvictLocked(limitMb, protectedKey, toDelete);
            if (evicted > 0) SaveLocked();
        }
        foreach (string path in toDelete) TryDeleteFile(path);
        if (evicted > 0) Changed?.Invoke(this, EventArgs.Empty);
        return (evicted, freed);
    }

    internal (int RemovedCount, long FreedBytes) Remove(string? key) =>
        string.IsNullOrWhiteSpace(key) ? (0, 0) : RemoveMany([key]);

    internal (int RemovedCount, long FreedBytes) RemoveMany(IEnumerable<string> keys)
    {
        int removed = 0;
        long freed = 0;
        List<string> toDelete = [];
        lock (_gate)
        {
            EnsureLoadedLocked();
            foreach (string raw in keys)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string canonical = WallpaperThemeKey.FromPath(raw) ?? raw;
                if (!_entries.Remove(canonical, out var entry)) continue;
                removed++;
                if (entry.HasImageFile)
                {
                    freed += entry.ImageBytes;
                    if (ResolveImagePath(entry) is { } imgPath) toDelete.Add(imgPath);
                }
            }
            if (removed > 0) SaveLocked();
        }
        foreach (string path in toDelete) TryDeleteFile(path);
        if (removed > 0) Changed?.Invoke(this, EventArgs.Empty);
        return (removed, freed);
    }

    internal (int RemovedCount, long FreedBytes) RemoveOrphans(IReadOnlySet<string> activeKeys)
    {
        List<string> orphanKeys;
        lock (_gate)
        {
            EnsureLoadedLocked();
            orphanKeys = _entries.Keys
                .Where(k => !activeKeys.Contains(k))
                .ToList();
        }
        return orphanKeys.Count == 0 ? (0, 0) : RemoveMany(orphanKeys);
    }

    internal (int RemovedCount, long FreedBytes) ClearAll()
    {
        int removed;
        long freed = 0;
        List<string> toDelete = [];
        lock (_gate)
        {
            EnsureLoadedLocked();
            removed = _entries.Count;
            foreach (var entry in _entries.Values)
            {
                if (entry.HasImageFile)
                {
                    freed += entry.ImageBytes;
                    if (ResolveImagePath(entry) is { } imgPath) toDelete.Add(imgPath);
                }
            }
            _entries.Clear();
            if (removed > 0 || File.Exists(_indexPath)) SaveLocked();
        }
        foreach (string path in toDelete) TryDeleteFile(path);
        // Also sweep any leftover stray .jpg/.tmp files in theme-cache directory.
        try
        {
            if (Directory.Exists(_cacheDirectory))
            {
                foreach (string stray in Directory.EnumerateFiles(_cacheDirectory, "*.jpg"))
                    TryDeleteFile(stray);
                foreach (string tmp in Directory.EnumerateFiles(_cacheDirectory, "*.tmp"))
                    TryDeleteFile(tmp);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"ThemeCache sweep warning: {ex.Message}");
        }
        if (removed > 0) Changed?.Invoke(this, EventArgs.Empty);
        return (removed, freed);
    }

    internal ThemeCacheStats GetStats(IReadOnlySet<string>? activeKeys = null)
    {
        lock (_gate)
        {
            EnsureLoadedLocked();
            int total = _entries.Count;
            int imageCount = 0;
            int metaCount = 0;
            long totalBytes = 0;
            int orphanCount = 0;
            long orphanBytes = 0;
            var byType = new Dictionary<string, (int Count, long Bytes)>(StringComparer.OrdinalIgnoreCase);

            foreach (var entry in _entries.Values)
            {
                if (entry.HasImageFile)
                {
                    imageCount++;
                    totalBytes += entry.ImageBytes;
                }
                else
                {
                    metaCount++;
                }

                string type = NormalizeType(entry.WallpaperType);
                long bytes = entry.HasImageFile ? entry.ImageBytes : 0;
                byType[type] = byType.TryGetValue(type, out var acc)
                    ? (acc.Count + 1, acc.Bytes + bytes)
                    : (1, bytes);

                if (activeKeys is not null && !activeKeys.Contains(entry.Key))
                {
                    orphanCount++;
                    orphanBytes += bytes;
                }
            }

            return new ThemeCacheStats(total, imageCount, metaCount, totalBytes, orphanCount, orphanBytes, byType);
        }
    }

    internal (int MatchedEntries, int ImageEntries, long TotalBytes) MeasureSelection(IEnumerable<string> keys)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int matched = 0, images = 0;
        long bytes = 0;
        lock (_gate)
        {
            EnsureLoadedLocked();
            foreach (string raw in keys)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string canonical = WallpaperThemeKey.FromPath(raw) ?? raw;
                if (!seen.Add(canonical)) continue;
                if (!_entries.TryGetValue(canonical, out var entry)) continue;
                matched++;
                if (entry.HasImageFile)
                {
                    images++;
                    bytes += entry.ImageBytes;
                }
            }
        }
        return (matched, images, bytes);
    }

    internal void Flush()
    {
        lock (_gate)
        {
            if (!_dirty) return;
            try { SaveLocked(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine($"ThemeCache flush failed: {ex.Message}");
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _flushTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }
        Flush();
        _flushTimer.Dispose();
    }

    private (int EvictedCount, long FreedBytes) EvictLocked(int limitMb, string? protectedKey, List<string> toDelete)
    {
        if (limitMb <= 0) return (0, 0);
        long limitBytes = (long)limitMb * 1024L * 1024L;

        long totalBytes = 0;
        foreach (var e in _entries.Values)
            if (e.HasImageFile) totalBytes += e.ImageBytes;
        if (totalBytes <= limitBytes) return (0, 0);

        string? protectedCanonical = protectedKey is not null ? (WallpaperThemeKey.FromPath(protectedKey) ?? protectedKey) : null;

        // Evict non-overridden entries FIRST, then oldest LastAccessedUtc (Layer A protection).
        var candidates = _entries.Values
            .Where(e => e.HasImageFile &&
                (protectedCanonical is null || !string.Equals(e.Key, protectedCanonical, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(e => _hasManualOverride(e.Key) ? 1 : 0)
            .ThenBy(e => e.LastAccessedUtc)
            .ThenBy(e => e.CreatedUtc)
            .ThenBy(e => e.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        int evicted = 0;
        long freed = 0;
        foreach (var candidate in candidates)
        {
            if (totalBytes <= limitBytes) break;
            if (!_entries.Remove(candidate.Key)) continue;
            totalBytes -= candidate.ImageBytes;
            freed += candidate.ImageBytes;
            evicted++;
            if (ResolveImagePath(candidate) is { } path) toDelete.Add(path);
        }
        return (evicted, freed);
    }

    private void SaveLocked()
    {
        _flushTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        _dirty = false;
        Directory.CreateDirectory(_cacheDirectory);
        var model = new ThemeCacheIndex { Version = 1, Entries = _entries };
        string json = JsonSerializer.Serialize(model, AppStoresJsonContext.WebIndented.ThemeCacheIndex);
        ClassificationStore.WriteAtomic(_indexPath, json, keepBackup: true);
    }

    private Dictionary<string, ThemeCacheEntry> LoadAndReconcile()
    {
        // Sweep abandoned temp files on startup.
        try
        {
            if (Directory.Exists(_cacheDirectory))
            {
                foreach (string tmp in Directory.EnumerateFiles(_cacheDirectory, "*.tmp"))
                    TryDeleteFile(tmp);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"ThemeCache temp cleanup skipped: {ex.Message}");
        }

        var loaded = TryReadIndex(_indexPath)
            ?? TryReadIndex(_indexPath + ".previous")
            ?? new Dictionary<string, ThemeCacheEntry>(StringComparer.OrdinalIgnoreCase);

        if (loaded.Count == 0) return loaded;

        var reconciled = new Dictionary<string, ThemeCacheEntry>(loaded.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (rawKey, entry) in loaded)
        {
            if (string.IsNullOrWhiteSpace(rawKey) || entry is null) continue;
            string canonical = WallpaperThemeKey.FromPath(rawKey) ?? rawKey;
            string normType = NormalizeType(entry.WallpaperType);

            if (normType == "image")
            {
                reconciled[canonical] = entry with
                {
                    Key = canonical,
                    WallpaperType = "image",
                    ImageFileName = null,
                    ImageBytes = 0
                };
                continue;
            }

            if (!IsSafeFileName(entry.ImageFileName)) continue;
            string imgPath = Path.Combine(_cacheDirectory, entry.ImageFileName!);
            var stamp = DesktopWallpaperResolver.ReadFileStamp(imgPath);
            if (!stamp.Exists) continue;

            reconciled[canonical] = entry with
            {
                Key = canonical,
                WallpaperType = normType,
                ImageBytes = stamp.Length
            };
        }

        if (PurgeDuplicateStaleOverrideEntries(reconciled))
        {
            try
            {
                Directory.CreateDirectory(_cacheDirectory);
                var model = new ThemeCacheIndex { Version = 1, Entries = reconciled };
                string json = JsonSerializer.Serialize(model, AppStoresJsonContext.WebIndented.ThemeCacheIndex);
                ClassificationStore.WriteAtomic(_indexPath, json, keepBackup: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine($"ThemeCache stale-duplicate save skipped: {ex.Message}");
            }
        }

        return reconciled;
    }

    /// <summary>
    /// Self-heals Layer B cache entries poisoned by a stale WallpaperEngineOverride.jpg that was
    /// written under multiple different non-video wallpapers (exact byte size + identical SHA-256).
    /// Layer A manual overrides are never modified.
    /// </summary>
    private bool PurgeDuplicateStaleOverrideEntries(Dictionary<string, ThemeCacheEntry> reconciled)
    {
        var bySize = new Dictionary<long, List<ThemeCacheEntry>>();
        foreach (var entry in reconciled.Values)
        {
            if (!entry.HasImageFile || entry.ImageBytes <= 0 || entry.WallpaperType == "video")
                continue;
            if (!bySize.TryGetValue(entry.ImageBytes, out var bucket))
            {
                bucket = [];
                bySize[entry.ImageBytes] = bucket;
            }
            bucket.Add(entry);
        }

        List<ThemeCacheEntry>? poisoned = null;
        foreach (var bucket in bySize.Values)
        {
            if (bucket.Count < 2) continue;

            var byHash = new Dictionary<string, List<ThemeCacheEntry>>(StringComparer.Ordinal);
            foreach (var entry in bucket)
            {
                string? path = ResolveImagePath(entry);
                if (path is null) continue;
                string? hash = TryComputeFileSha256Hex(path);
                if (hash is null) continue;
                if (!byHash.TryGetValue(hash, out var sameHash))
                {
                    sameHash = [];
                    byHash[hash] = sameHash;
                }
                sameHash.Add(entry);
            }

            foreach (var sameHash in byHash.Values)
            {
                if (sameHash.Count < 2) continue;
                poisoned ??= [];
                poisoned.AddRange(sameHash);
            }
        }

        if (poisoned is null || poisoned.Count == 0)
            return false;

        foreach (var entry in poisoned)
        {
            if (reconciled.Remove(entry.Key) && ResolveImagePath(entry) is { } path)
                TryDeleteFile(path);
        }
        return true;
    }

    private static string? TryComputeFileSha256Hex(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            byte[] hash = SHA256.HashData(fs);
            return Convert.ToHexString(hash);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static Dictionary<string, ThemeCacheEntry>? TryReadIndex(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length == 0 || stream.Length > MaxIndexBytes) return null;
            var index = JsonSerializer.Deserialize(stream, AppStoresJsonContext.WebIndented.ThemeCacheIndex);
            if (index is null || index.Version != 1 || index.Entries is null) return null;
            return new Dictionary<string, ThemeCacheEntry>(index.Entries, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not read theme cache index {path}: {ex.Message}");
            return null;
        }
    }

    internal static string MakeImageFileName(string canonicalKey)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonicalKey.ToLowerInvariant()));
        return Convert.ToHexString(hash.AsSpan(0, 16)).ToLowerInvariant() + ".jpg";
    }

    internal static string NormalizeType(string? wallpaperType)
    {
        string t = (wallpaperType ?? "").Trim().ToLowerInvariant();
        return t is "image" or "video" or "scene" or "web" or "application" or "preset" ? t : "other";
    }

    private static bool IsSafeFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        if (fileName.Contains('\\') || fileName.Contains('/') || fileName.Contains("..")) return false;
        return string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal);
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"ThemeCache delete skipped for {path}: {ex.Message}");
        }
    }
}
