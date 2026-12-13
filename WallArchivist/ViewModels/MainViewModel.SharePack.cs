using System.Globalization;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ViewModels;

internal sealed record SharePackScopeOption(
    string Id,
    string Label,
    string SuggestedTitle,
    IReadOnlyList<WallpaperInfo> Wallpapers,
    WallpaperSetImport? SetTree = null)
{
    public override string ToString() => Label;
}

public partial class MainViewModel
{
    internal List<SharePackScopeOption> GetSharePackScopes(
        IReadOnlyList<WallpaperInfo>? explicitWallpapers = null,
        string? explicitTitle = null,
        WallpaperSetImport? explicitSetTree = null)
    {
        var scopes = new List<SharePackScopeOption>();

        if (explicitWallpapers is { Count: > 0 })
        {
            string title = string.IsNullOrWhiteSpace(explicitTitle) ? UiText.Get("精选壁纸") : explicitTitle.Trim();
            int count = explicitWallpapers.Count;
            scopes.Add(new SharePackScopeOption(
                "explicit",
                UiText.Format($"指定范围：{title}（{count:N0} 张）"),
                title,
                explicitWallpapers,
                explicitSetTree));
        }

        if (Wallpapers.Count > 0 && Wallpapers.Count < _wallpapers.Count)
        {
            int count = Wallpapers.Count;
            scopes.Add(new SharePackScopeOption(
                "filtered",
                UiText.Format($"当前筛选视图（{count:N0} 张）"),
                UiText.Get("当前筛选壁纸精选"),
                Wallpapers.ToArray()));
        }

        int libCount = _wallpapers.Count;
        scopes.Add(new SharePackScopeOption(
            "library",
            UiText.Format($"整个壁纸库（{libCount:N0} 张）"),
            UiText.Get("我的 Wallpaper Engine 壁纸库"),
            _wallpapers.ToArray()));

        try
        {
            var store = new WallpaperSetStore(LocalDataPaths.ProfileDirectory);
            store.Load();
            var byIdentity = _wallpapers
                .Select(w => (Key: ClassificationFolderCover.IdentityOf(w), Wallpaper: w))
                .Where(p => !string.IsNullOrEmpty(p.Key))
                .DistinctBy(p => p.Key!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(p => p.Key!, p => p.Wallpaper, StringComparer.OrdinalIgnoreCase);

            foreach (var root in store.Children(null).OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                var setWallpapers = store.WallpapersIn([root.Id])
                    .Select(item => byIdentity.GetValueOrDefault(item.Key))
                    .OfType<WallpaperInfo>()
                    .DistinctBy(w => w.ProjectJsonPath, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                if (setWallpapers.Length == 0) continue;
                int setCount = setWallpapers.Length;
                string setName = root.Name;
                scopes.Add(new SharePackScopeOption(
                    "set:" + root.Id,
                    UiText.Format($"壁纸集：{setName}（{setCount:N0} 张）"),
                    setName,
                    setWallpapers,
                    store.ExportSubtree(root.Id)));
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Share pack scope scan skipped wallpaper sets: {ex.Message}");
        }

        return scopes;
    }

    internal WallpaperInfo[] AllLibraryWallpapersInFolder(FacetKey[] folderPath)
    {
        if (folderPath.Length == 0 || _classificationIndex is null) return _wallpapers.ToArray();
        var indexed = folderPath.Where(f => f.Kind != FacetKind.Preference).ToArray();
        var preferences = folderPath.Where(f => f.Kind == FacetKind.Preference).ToArray();
        return _wallpapers
            .Where(w => w.ProjectJsonPath is { Length: > 0 } path
                && (indexed.Length == 0 || _classificationIndex.Matches(path, indexed))
                && (preferences.Length == 0 || MatchesPreferences(w, preferences)))
            .ToArray();
    }

    internal WallpaperSharePack CreateSharePack(
        SharePackScopeOption scope,
        string title,
        string? note,
        WallpaperRatingFilter chosenRatings,
        bool includeRules,
        bool includeCustomNames,
        bool includeSetStructure)
    {
        var eligible = scope.Wallpapers
            .Where(w => WorkshopSubscriptions.IdOf(w) != 0 && chosenRatings.Allows(w.EffectiveRating))
            .ToArray();

        WallpaperSetImport? setTree = null;
        if (includeSetStructure)
            setTree = scope.SetTree;

        return WallpaperSharePack.Create(
            title,
            note,
            eligible,
            _classificationRules,
            _classificationIndex,
            DiskSizeOf,
            includeRules,
            includeCustomNames,
            setTree);
    }

    internal int ApplySharePackDisplayNames(WallpaperSharePack pack, IReadOnlySet<ulong> selectedIds, bool overwriteExisting = false)
    {
        var currentMeta = _favoritesService.GetAllMetadataMap();
        var changes = new Dictionary<string, (string? Previous, string? Name)>(StringComparer.OrdinalIgnoreCase);
        var inMemoryUpdates = new List<(WallpaperInfo Wallpaper, string Name)>();

        foreach (var entry in pack.Items)
        {
            if (string.IsNullOrWhiteSpace(entry.CustomDisplayName)) continue;
            ulong id = entry.NumericId;
            if (id == 0 || !selectedIds.Contains(id)) continue;

            string newName = entry.CustomDisplayName.Trim();
            var installed = FindInstalledWallpaperByWorkshopId(id);
            if (installed?.ProjectJsonPath is { Length: > 0 } localPath)
            {
                if (!overwriteExisting && !string.IsNullOrWhiteSpace(installed.CustomDisplayName))
                    continue;
                string key = WorkshopWallpaperReference.ExistingKey(currentMeta, localPath);
                string? prev = currentMeta.GetValueOrDefault(key)?.CustomDisplayName;
                if (!string.Equals(prev, newName, StringComparison.Ordinal))
                {
                    changes[localPath] = (prev, newName);
                    inMemoryUpdates.Add((installed, newName));
                }
            }
            else
            {
                string workshopRef = $"workshop:{id}";
                string? prev = currentMeta.GetValueOrDefault(workshopRef)?.CustomDisplayName;
                if (!overwriteExisting && !string.IsNullOrWhiteSpace(prev))
                    continue;
                if (!string.Equals(prev, newName, StringComparison.Ordinal))
                    changes[workshopRef] = (prev, newName);
            }
        }

        if (changes.Count == 0) return 0;
        _favoritesService.SetDisplayNames(changes);
        foreach (var (wp, name) in inMemoryUpdates)
            wp.DisplayNameOverride = name;
        return changes.Count;
    }

    internal WallpaperSetFolder ImportSharePackWallpaperSet(WallpaperSetImport tree)
    {
        var store = new WallpaperSetStore(LocalDataPaths.ProfileDirectory);
        store.Load();
        return store.ImportRootSet(tree);
    }
}
