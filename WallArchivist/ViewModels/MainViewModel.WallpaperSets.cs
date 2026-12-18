using System.IO;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ViewModels;

public partial class MainViewModel
{
    internal IReadOnlyList<WallpaperInfo> WallpaperSetLibrary => _wallpapers;

    internal static string WallpaperSetTitle(WallpaperInfo wallpaper) => wallpaper.DisplayName;

    internal static WallpaperSetItem ToWallpaperSetItem(WallpaperInfo wallpaper) =>
        new(ClassificationFolderCover.IdentityOf(wallpaper)!, WallpaperSetTitle(wallpaper));

    internal Dictionary<string, List<string>> BuildWallpaperReferenceLookup()
    {
        var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        void AddRef(string? key, string label)
        {
            if (string.IsNullOrWhiteSpace(key)) return;
            if (!map.TryGetValue(key, out var list)) map[key] = list = [];
            if (!list.Contains(label, StringComparer.Ordinal)) list.Add(label);
        }

        try
        {
            var sets = new WallpaperSetStore(LocalDataPaths.ProfileDirectory);
            sets.Load();
            foreach (var folder in sets.AllFolders)
            {
                string label = UiText.Format($"壁纸集「{folder.Name}」");
                foreach (var item in folder.Wallpapers)
                    AddRef(item.Key, label);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            System.Diagnostics.Debug.WriteLine($"Failed loading wallpaper sets for reference lookup: {ex.Message}");
        }

        foreach (var (playlistName, items) in _playlistContents)
        {
            string label = UiText.Format($"播放列表「{playlistName}」");
            foreach (var wp in items)
            {
                if (ClassificationFolderCover.IdentityOf(wp) is { } id)
                    AddRef(id, label);
                if (!string.IsNullOrWhiteSpace(wp.ProjectJsonPath))
                    AddRef(wp.ProjectJsonPath, label);
            }
        }
        return map;
    }

    internal static string[] ReferencesForWallpaper(WallpaperInfo wallpaper, IReadOnlyDictionary<string, List<string>> lookup)
    {
        var hits = new List<string>();
        if (ClassificationFolderCover.IdentityOf(wallpaper) is { } id && lookup.TryGetValue(id, out var byId))
            hits.AddRange(byId);
        if (!string.IsNullOrWhiteSpace(wallpaper.ProjectJsonPath) && lookup.TryGetValue(wallpaper.ProjectJsonPath, out var byPath))
            hits.AddRange(byPath);
        return hits.Distinct(StringComparer.Ordinal).ToArray();
    }

    internal IEnumerable<WallpaperInfo> SearchWallpaperSetLibrary(IEnumerable<WallpaperInfo> source, string query)
    {
        query = query.Trim();
        if (query.Length == 0) return source;
        string normalized = TextKey.Normalize(query);
        return source.Where(wallpaper =>
            (wallpaper.Title?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
            (wallpaper.CustomDisplayName?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
            (normalized.Length > 0 && wallpaper.ProjectJsonPath is { } path
                && _classificationIndex?.Matches(path, [], normalized) == true));
    }

    internal WallpaperInfo[] WallpaperSetSourceMembers(IReadOnlyList<WallpaperInfo> scope, FacetKey key)
    {
        var keys = new HashSet<FacetKey> { key };
        return scope.Where(wallpaper => IsInClassificationFolder(wallpaper, key.Kind, keys)).ToArray();
    }

    internal async Task<WallpaperSetImport> BuildWallpaperSetImportAsync(string name, FacetKey[] path, FacetKind[] levels,
        WallpaperInfo[] source)
    {
        await _classificationUpdate.WaitAsync();
        try { return await Task.Run(() => BuildWallpaperSetImport(name, path, levels, source)); }
        finally { _classificationUpdate.Release(); }
    }

    private WallpaperSetImport BuildWallpaperSetImport(string name, FacetKey[] path, FacetKind[] levels,
        WallpaperInfo[] source)
    {
        // A wallpaper can belong to multiple branches. Bound the size of the resulting snapshot.
        const int maxEntries = 100_000;
        int entries = 0;
        return Build(name, path, source, 0);

        WallpaperSetImport Build(string folderName, FacetKey[] folderPath, WallpaperInfo[] scope, int depth)
        {
            if (++entries > maxEntries) throw TooManyEntries();
            var children = new List<WallpaperSetImport>();
            var placed = new HashSet<WallpaperInfo>();
            if (depth < levels.Length)
            {
                foreach (var option in ClassificationFolderOptions(levels[depth], "", scope, folderPath))
                {
                    var members = WallpaperSetSourceMembers(scope, option.Key);
                    if (members.Length == 0) continue;
                    children.Add(Build(option.Name, [.. folderPath, option.Key], members, depth + 1));
                    placed.UnionWith(members);
                }
            }

            var direct = scope.Where(wallpaper => !placed.Contains(wallpaper)).Select(ToWallpaperSetItem)
                .DistinctBy(item => item.Key, StringComparer.OrdinalIgnoreCase).ToArray();
            entries += direct.Length;
            if (entries > maxEntries) throw TooManyEntries();
            return new(folderName, direct, children.ToArray());
        }

        static InvalidDataException TooManyEntries() => new(UiText.Get("生成的文件夹和壁纸条目过多。减少导入层级后重试。"));
    }
}
