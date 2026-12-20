using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using WallArchivist.Classification;

namespace WallArchivist.Services;

public sealed record CachedWallpaperScan(
    long ProjectWriteTicks,
    long ProjectFileLength,
    long DirectoryWriteTicks,
    long TotalBytes,
    string? Title,
    string? PreviewPath,
    string? ThemeColor,
    string? WallpaperType,
    string? ProjectAuthor,
    int ProjectRating,
    string[] WorkshopTags,
    bool? IsApproved = null);

public sealed class WallpaperScanCache
{
    private const int CurrentVersion = 1;
    private sealed record CachePayload(int Version, Dictionary<string, CachedWallpaperScan> Entries);

    private readonly string _path;
    private readonly ConcurrentDictionary<string, CachedWallpaperScan> _entries;
    private int _dirty;

    private WallpaperScanCache(string path, Dictionary<string, CachedWallpaperScan> entries)
    {
        _path = path;
        _entries = new ConcurrentDictionary<string, CachedWallpaperScan>(entries, StringComparer.OrdinalIgnoreCase);
    }

    public static WallpaperScanCache Load(string profileDirectory)
    {
        string path = Path.Combine(profileDirectory, "workshop.scan-cache.json");
        try
        {
            if (File.Exists(path))
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                var payload = JsonSerializer.Deserialize<CachePayload>(stream, ClassificationRules.JsonOptions);
                if (payload is { Version: CurrentVersion, Entries: not null })
                    return new WallpaperScanCache(path, payload.Entries);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not read wallpaper scan cache: {error.Message}");
        }
        return new WallpaperScanCache(path, new Dictionary<string, CachedWallpaperScan>(StringComparer.OrdinalIgnoreCase));
    }

    public bool TryGet(string projectJsonPath, out CachedWallpaperScan entry) =>
        _entries.TryGetValue(projectJsonPath, out entry!);

    public void Set(string projectJsonPath, CachedWallpaperScan entry)
    {
        _entries[projectJsonPath] = entry;
        Interlocked.Exchange(ref _dirty, 1);
    }

    public void Prune(IReadOnlySet<string> activePaths)
    {
        foreach (string key in _entries.Keys)
        {
            if (!activePaths.Contains(key) && _entries.TryRemove(key, out _))
                Interlocked.Exchange(ref _dirty, 1);
        }
    }

    public void SaveIfDirty()
    {
        if (Interlocked.Exchange(ref _dirty, 0) == 0) return;
        try
        {
            var payload = new CachePayload(CurrentVersion,
                new Dictionary<string, CachedWallpaperScan>(_entries, StringComparer.OrdinalIgnoreCase));
            ClassificationStore.WriteAtomic(_path, JsonSerializer.Serialize(payload, ClassificationRules.JsonOptions));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not write wallpaper scan cache: {error.Message}");
        }
    }
}
