using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ViewModels;

public partial class MainViewModel
{
    internal IReadOnlyList<WallpaperInfo> WallpapersForNaming(IReadOnlyList<FacetKey> folder)
    {
        var indexed = folder.Where(key => key.Kind != FacetKind.Preference).ToArray();
        var preferences = folder.Where(key => key.Kind == FacetKind.Preference).ToArray();
        return _wallpapers.Where(wallpaper => wallpaper.ProjectJsonPath is { Length: > 0 } path
            && MatchesContentRating(wallpaper)
            && (indexed.Length == 0 || _classificationIndex?.Matches(path, indexed) == true)
            && MatchesPreferences(wallpaper, preferences)).ToArray();
    }

    internal void SaveWallpaperNames(IReadOnlyList<WallpaperNameChange> changes)
    {
        if (changes.Count == 0) return;

        var paths = _wallpapers.Select(wallpaper => wallpaper.ProjectJsonPath).OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (IsLoading || changes.Any(change => !paths.Contains(change.Path)))
            throw new InvalidOperationException(UiText.Get("壁纸库已变化。请关闭窗口后重新预览。"));

        var metadata = _favoritesService.SetDisplayNames(changes.ToDictionary(change => change.Path,
            change => (change.Previous, change.Name), StringComparer.OrdinalIgnoreCase));
        foreach (var wallpaper in _wallpapers)
        {
            if (wallpaper.ProjectJsonPath is not { } path) continue;
            var entry = metadata.GetValueOrDefault(path)
                ?? metadata.GetValueOrDefault(WorkshopWallpaperReference.ForWallpaper(wallpaper));
            wallpaper.DisplayNameOverride = entry?.DisplayNameOverride;
        }

        var previousResults = Wallpapers;
        FilterWallpapers();
        if (ReferenceEquals(previousResults, Wallpapers)) OnPropertyChanged(nameof(Wallpapers));
    }
}
