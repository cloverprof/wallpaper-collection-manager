namespace WallpaperDockWinUI.Services;

internal enum WallpaperContentRating { Unknown, Everyone, Questionable, Mature }

[Flags]
internal enum WallpaperRatingFilter
{
    None = 0,
    Everyone = 1,
    Questionable = 2,
    Mature = 4,
    Unknown = 8,
    All = Everyone | Questionable | Mature | Unknown
}

internal static class WallpaperContentRatings
{
    public static bool Allows(this WallpaperRatingFilter filter, WallpaperContentRating rating) =>
        (filter & (rating switch
        {
            WallpaperContentRating.Everyone => WallpaperRatingFilter.Everyone,
            WallpaperContentRating.Questionable => WallpaperRatingFilter.Questionable,
            WallpaperContentRating.Mature => WallpaperRatingFilter.Mature,
            _ => WallpaperRatingFilter.Unknown
        })) != 0;

    public static WallpaperRatingFilter FromLegacyFilter(int mode) => mode switch
    {
        1 => WallpaperRatingFilter.All & ~WallpaperRatingFilter.Mature,
        2 => WallpaperRatingFilter.Mature,
        _ => WallpaperRatingFilter.All
    };

    public static WallpaperContentRating Parse(string? value) => value?.Trim().ToUpperInvariant() switch
    {
        "EVERYONE" or "所有人" or "大众级" => WallpaperContentRating.Everyone,
        "QUESTIONABLE" or "R15" => WallpaperContentRating.Questionable,
        "MATURE" or "R18" => WallpaperContentRating.Mature,
        _ => WallpaperContentRating.Unknown
    };

    public static WallpaperContentRating Stricter(WallpaperContentRating first, WallpaperContentRating second) =>
        first >= second ? first : second;

    public static WallpaperContentRating FromTags(IEnumerable<string> tags)
    {
        var rating = WallpaperContentRating.Unknown;
        foreach (var tag in tags)
            rating = Stricter(rating, Parse(tag));
        return rating;
    }
}
