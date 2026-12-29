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

    internal IReadOnlyList<(ulong Id, string Name, int LocalCount)> EnumerateWorkshopCreators()
    {
        var counts = new Dictionary<ulong, int>();
        var names = new Dictionary<ulong, string>();

        foreach (var kv in _workshopCache.Names)
        {
            if (ulong.TryParse(kv.Key, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) && id != 0)
            {
                if (!string.IsNullOrWhiteSpace(kv.Value))
                    names[id] = kv.Value.Trim();
            }
        }

        if (_classificationIndex is { } index)
        {
            var keys = _wallpapersSnapshot
                .Select(static w => w.ProjectJsonPath)
                .Where(static p => !string.IsNullOrEmpty(p))
                .Cast<string>();
            var options = index.Options(Classification.FacetKind.Author, keys, [], limit: int.MaxValue);
            for (int i = 0; i < options.Count; i++)
            {
                var opt = options[i];
                if (ulong.TryParse(opt.Key.Id, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) && id != 0)
                {
                    counts[id] = opt.Count;
                    if (!names.ContainsKey(id) && !string.IsNullOrWhiteSpace(opt.Name))
                        names[id] = opt.Name.Trim();
                }
            }
        }

        var list = new List<(ulong Id, string Name, int LocalCount)>(Math.Max(counts.Count, names.Count));
        var allIds = new HashSet<ulong>(counts.Keys);
        foreach (ulong id in names.Keys) allIds.Add(id);
        foreach (ulong id in allIds)
        {
            counts.TryGetValue(id, out int count);
            names.TryGetValue(id, out string? name);
            if (count == 0 && string.IsNullOrWhiteSpace(name)) continue;
            list.Add((id, name ?? "", count));
        }
        return list;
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
