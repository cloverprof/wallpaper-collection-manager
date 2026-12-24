using WallArchivist.Services;

namespace WallArchivist.Classification;

internal sealed record SavedGalleryFolder(FacetKey Key, string Name);

internal sealed record SavedGalleryView(string Name, SavedGalleryFolder[] Folders, Dictionary<int, FacetKind> Groupings,
    int RatingMode, bool MissingCharacterOnly, string SearchText, string FolderSearch, bool ClassificationOpen,
    bool ShowWallpapers, GallerySortRule[] SortRules, WallpaperRatingFilter? AgeRatings = null,
    bool UnclassifiedOnly = false, bool Pinned = false, bool ThemeCachedOnly = false,
    int RatingFilterVersion = 0)
{
    public WallpaperRatingFilter GetAgeRatings() => AgeRatings is { } filter
        ? WallpaperContentRatings.MigrateLegacyFilter(filter, RatingFilterVersion)
        : WallpaperContentRatings.FromLegacyFilter(RatingMode);

    public static SavedGalleryView[] Normalize(IEnumerable<SavedGalleryView>? views) =>
        (views ?? []).OfType<SavedGalleryView>()
        .Where(view => !string.IsNullOrWhiteSpace(view.Name) && view.Name.Trim().Length <= 60)
        .Select(view => view with
        {
            Name = view.Name.Trim(),
            Folders = (view.Folders ?? []).OfType<SavedGalleryFolder>()
                .TakeWhile(folder => ClassificationFolderPath.IsActiveFacetKind(folder.Key.Kind)
                    && (!string.IsNullOrWhiteSpace(folder.Key.Id)
                        || folder.Key.Kind is FacetKind.Work or FacetKind.Author or FacetKind.Type)
                    && !string.IsNullOrWhiteSpace(folder.Name)).ToArray(),
            Groupings = (view.Groupings ?? []).Where(pair => pair.Key >= 0 && ClassificationFolderPath.IsActiveFacetKind(pair.Value))
                .ToDictionary(pair => pair.Key, pair => pair.Value),
            SearchText = view.SearchText ?? "",
            FolderSearch = view.FolderSearch ?? "",
            AgeRatings = view.AgeRatings is { } raw ? WallpaperContentRatings.MigrateLegacyFilter(raw, view.RatingFilterVersion) : null,
            RatingFilterVersion = WallpaperContentRatings.CurrentFilterVersion,
            SortRules = GallerySortRule.Normalize(view.SortRules)
        }).DistinctBy(view => view.Name, StringComparer.OrdinalIgnoreCase).ToArray();
}
