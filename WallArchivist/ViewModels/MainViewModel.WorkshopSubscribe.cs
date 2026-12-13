using System.Globalization;
using System.IO;
using WallArchivist.Services;

namespace WallArchivist.ViewModels;

public partial class MainViewModel
{
    internal IReadOnlyList<WallpaperInfo> AllWallpapersSnapshot => _wallpapers.ToArray();

    internal WallpaperInfo? FindInstalledWallpaperByWorkshopId(ulong workshopId)
    {
        if (workshopId == 0) return null;
        string target = workshopId.ToString(CultureInfo.InvariantCulture);
        return _wallpapers.FirstOrDefault(w =>
            string.Equals(w.WorkshopId, target, StringComparison.Ordinal)
            && !string.IsNullOrEmpty(w.ProjectJsonPath)
            && File.Exists(w.ProjectJsonPath));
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
