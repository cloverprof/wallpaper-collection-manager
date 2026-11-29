using System.IO;
using WallpaperDockWinUI.Classification;
using WallpaperDockWinUI.Services;

namespace WallpaperDockWinUI.ViewModels;

public partial class MainViewModel
{
    internal IReadOnlyList<WallpaperInfo> WallpaperSetLibrary => _wallpapers;

    internal static string WallpaperSetTitle(WallpaperInfo wallpaper) => wallpaper.DisplayName;

    internal static WallpaperSetItem ToWallpaperSetItem(WallpaperInfo wallpaper) =>
        new(ClassificationFolderCover.IdentityOf(wallpaper)!, WallpaperSetTitle(wallpaper));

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
