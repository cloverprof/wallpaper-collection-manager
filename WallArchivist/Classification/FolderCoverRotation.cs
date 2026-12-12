using WallArchivist.Services;

namespace WallArchivist.Classification;

// Receives only the current filtered scope, inside the existing grouping pass. Pinned folders bypass it.
internal sealed class FolderCoverRotation(AppearanceSettings settings)
{
    private readonly Dictionary<FacetKey, List<WallpaperInfo>> _groups = [];

    internal void Include(FacetKey key, WallpaperInfo wallpaper, int priority)
    {
        if (!settings.CanRotate || priority is -1 or int.MaxValue || string.IsNullOrEmpty(wallpaper.PreviewPath)) return;
        bool allowed = wallpaper.EffectiveRating switch
        {
            WallpaperContentRating.Everyone or WallpaperContentRating.Questionable => true,
            WallpaperContentRating.Mature => settings.RotateMature,
            _ => settings.RotateUnknown
        };
        if (!allowed) return;
        if (!_groups.TryGetValue(key, out var images)) _groups[key] = images = [];
        images.Add(wallpaper);
    }

    internal IReadOnlyList<WallpaperInfo>? For(FacetKey key) =>
        _groups.TryGetValue(key, out var group) && group.Count > 1 ? group : null;
}
