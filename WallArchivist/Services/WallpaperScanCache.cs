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
    internal sealed record CacheWritePayload(int Version, IReadOnlyDictionary<string, CachedWallpaperScan> Entries);
    internal sealed record CachePayload(int Version, Dictionary<string, CachedWallpaperScan> Entries);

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
                var payload = JsonSerializer.Deserialize(stream, ClassificationJsonContext.WebIndented.CachePayload);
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
        string? tempPath = null;
        try
        {
            string? dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            tempPath = _path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
            {
                JsonSerializer.Serialize(fs, new CacheWritePayload(CurrentVersion, _entries), ClassificationJsonContext.WebIndented.CacheWritePayload);
            }
            if (File.Exists(_path))
                File.Replace(tempPath, _path, null, ignoreMetadataErrors: true);
            else
                File.Move(tempPath, _path, overwrite: true);
            tempPath = null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not write wallpaper scan cache: {error.Message}");
        }
        finally
        {
            if (tempPath is not null)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
