namespace WallpaperDockWinUI.Classification;

internal enum GallerySortField
{
    WallpaperCount,
    Name,
    SubscriptionTime
}

internal sealed record GallerySortRule(GallerySortField Field, bool Descending)
{
    public static GallerySortRule[] Normalize(IEnumerable<GallerySortRule>? rules) =>
        (rules ?? []).OfType<GallerySortRule>().Where(rule => Enum.IsDefined(rule.Field))
            .DistinctBy(rule => rule.Field).ToArray();
}
