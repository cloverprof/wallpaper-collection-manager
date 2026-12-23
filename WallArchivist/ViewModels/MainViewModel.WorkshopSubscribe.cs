using System.Globalization;
using System.IO;
using WallArchivist.Services;

namespace WallArchivist.ViewModels;

public partial class MainViewModel
{
    private WallpaperInfo[]? _installedIndexSource;
    private Dictionary<ulong, WallpaperInfo>? _installedByWorkshopId;

    internal IReadOnlyList<WallpaperInfo> AllWallpapersSnapshot => _wallpapersSnapshot;

    internal WallpaperInfo? FindInstalledWallpaperByWorkshopId(ulong workshopId)
    {
        if (workshopId == 0) return null;
        var snapshot = _wallpapersSnapshot;
        var index = Volatile.Read(ref _installedByWorkshopId);
        if (index is null || !ReferenceEquals(Volatile.Read(ref _installedIndexSource), snapshot))
        {
            var rebuilt = new Dictionary<ulong, WallpaperInfo>(snapshot.Length);
            foreach (var w in snapshot)
            {
                if (string.IsNullOrEmpty(w.ProjectJsonPath) || string.IsNullOrEmpty(w.WorkshopId))
                    continue;
                if (ulong.TryParse(w.WorkshopId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) && id != 0)
                    rebuilt.TryAdd(id, w);
            }
            Volatile.Write(ref _installedByWorkshopId, rebuilt);
            Volatile.Write(ref _installedIndexSource, snapshot);
            index = rebuilt;
        }

        if (index.TryGetValue(workshopId, out var match)
            && !string.IsNullOrEmpty(match.ProjectJsonPath)
            && File.Exists(match.ProjectJsonPath))
        {
            return match;
        }
        return null;
    }

    internal string? CachedWorkshopAuthorName(ulong ownerSteamId)
    {
        if (ownerSteamId == 0) return null;
        string key = ownerSteamId.ToString(CultureInfo.InvariantCulture);
        if (_workshopCache.Names.TryGetValue(key, out string? name) && !string.IsNullOrWhiteSpace(name))
            return name;
        return null;
    }

    internal void UnmarkRemovedWorkshopIds(IEnumerable<ulong> workshopIds)
    {
        if (_removedWorkshopProjects.Count == 0) return;
        var targets = workshopIds
            .Where(id => id != 0)
            .Select(id => id.ToString(CultureInfo.InvariantCulture))
            .ToHashSet(StringComparer.Ordinal);
        if (targets.Count == 0) return;

        _removedWorkshopProjects.RemoveWhere(path =>
        {
            string? dir = Path.GetDirectoryName(path);
            string? folderName = string.IsNullOrEmpty(dir) ? null : Path.GetFileName(dir);
            return folderName is not null && targets.Contains(folderName);
        });
    }
}
