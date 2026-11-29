namespace WallpaperDockWinUI.Services;

internal enum WallpaperContentRating { Unknown, Everyone, Questionable, Mature }

internal static class WallpaperContentRatings
{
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
