namespace WallArchivist.Classification;

internal enum GallerySortField
{
    WallpaperCount,
    Name,
    SubscriptionTime,
    DiskSize
}

internal sealed record GallerySortRule(GallerySortField Field, bool Descending)
{
    public static GallerySortRule[] Normalize(IEnumerable<GallerySortRule>? rules) =>
        (rules ?? []).OfType<GallerySortRule>().Where(rule => Enum.IsDefined(rule.Field))
            .DistinctBy(rule => rule.Field).ToArray();
}
