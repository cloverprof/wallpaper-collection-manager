namespace WallArchivist.Services;

internal enum WallpaperContentRating { Unknown, Everyone, Questionable, Mature }

public enum ArchiveRating
{
    Unknown = 0,
    Safe = 1,
    Mild = 2,
    Nsfw = 3,
    Adult = 4
}

public enum RatingSource
{
    Manual = 0,
    AiPatch = 1,
    LocalVision = 2
}

[Flags]
internal enum WallpaperRatingFilter
{
    None = 0,
    Everyone = 1,
    Questionable = 2,
    Mature = 4,
    Unknown = 8,
    Nsfw = 16,
    LegacyAll = Everyone | Questionable | Mature | Unknown,
    All = Everyone | Questionable | Nsfw | Mature | Unknown
}

internal static class WallpaperContentRatings
{
    internal const int CurrentFilterVersion = 2;

    internal static readonly ArchiveRating[] AllRefinedRatings =
    [
        ArchiveRating.Safe,
        ArchiveRating.Mild,
        ArchiveRating.Nsfw,
        ArchiveRating.Adult
    ];

    public static ArchiveRating ToArchiveRating(WallpaperContentRating rating) => rating switch
    {
        WallpaperContentRating.Everyone => ArchiveRating.Safe,
        WallpaperContentRating.Questionable => ArchiveRating.Mild,
        WallpaperContentRating.Mature => ArchiveRating.Adult,
        _ => ArchiveRating.Unknown
    };

    public static WallpaperContentRating ToWorkshopRating(ArchiveRating rating) => rating switch
    {
        ArchiveRating.Safe => WallpaperContentRating.Everyone,
        ArchiveRating.Mild => WallpaperContentRating.Questionable,
        ArchiveRating.Nsfw or ArchiveRating.Adult => WallpaperContentRating.Mature,
        _ => WallpaperContentRating.Unknown
    };

    public static WallpaperRatingFilter ToFilterFlag(ArchiveRating rating) => rating switch
    {
        ArchiveRating.Safe => WallpaperRatingFilter.Everyone,
        ArchiveRating.Mild => WallpaperRatingFilter.Questionable,
        ArchiveRating.Nsfw => WallpaperRatingFilter.Nsfw,
        ArchiveRating.Adult => WallpaperRatingFilter.Mature,
        _ => WallpaperRatingFilter.Unknown
    };

    public static WallpaperRatingFilter ToWorkshopFilter(WallpaperRatingFilter filter)
    {
        var result = filter & WallpaperRatingFilter.LegacyAll;
        if ((filter & WallpaperRatingFilter.Nsfw) != 0)
            result |= WallpaperRatingFilter.Mature;
        return result == WallpaperRatingFilter.None ? WallpaperRatingFilter.Everyone : result;
    }

    public static bool Allows(this WallpaperRatingFilter filter, WallpaperContentRating rating) =>
        (filter & (rating switch
        {
            WallpaperContentRating.Everyone => WallpaperRatingFilter.Everyone,
            WallpaperContentRating.Questionable => WallpaperRatingFilter.Questionable,
            WallpaperContentRating.Mature => WallpaperRatingFilter.Mature | WallpaperRatingFilter.Nsfw,
            _ => WallpaperRatingFilter.Unknown
        })) != 0;

    public static bool Allows(this WallpaperRatingFilter filter, ArchiveRating rating) =>
        (filter & ToFilterFlag(rating)) != 0;

    public static WallpaperRatingFilter FromLegacyFilter(int mode) => mode switch
    {
        1 => WallpaperRatingFilter.All & ~(WallpaperRatingFilter.Nsfw | WallpaperRatingFilter.Mature),
        2 => WallpaperRatingFilter.Mature,
        _ => WallpaperRatingFilter.All
    };

    /// <summary>
    /// Losslessly migrates persisted rating filter bitmasks to <see cref="CurrentFilterVersion"/>.
    /// Legacy bitmasks (version &lt; 2) that included <see cref="WallpaperRatingFilter.Mature"/> expand
    /// to <c>Nsfw | Mature</c> so previously hidden/selected mature filters remain safe with zero leaks.
    /// </summary>
    public static WallpaperRatingFilter MigrateLegacyFilter(WallpaperRatingFilter raw, int version)
    {
        if (version >= CurrentFilterVersion)
            return (raw & ~WallpaperRatingFilter.All) == 0 ? raw : WallpaperRatingFilter.All;

        if ((raw & ~WallpaperRatingFilter.LegacyAll) != 0)
            return WallpaperRatingFilter.All;

        if ((raw & WallpaperRatingFilter.Mature) != 0)
            return raw | WallpaperRatingFilter.Nsfw;

        return raw;
    }

    public static ArchiveRating ResolveEffectiveRating(
        WallpaperContentRating rawWorkshop,
        ArchiveRating? refined,
        RatingSource? source)
    {
        var mapped = ToArchiveRating(rawWorkshop);
        if (refined is { } r && r != ArchiveRating.Unknown && Enum.IsDefined(r))
        {
            if (source == RatingSource.Manual)
                return r;
            if ((source is RatingSource.AiPatch or RatingSource.LocalVision) && r >= mapped)
                return r;
        }
        return mapped;
    }

    public static RatingSource? ResolveEffectiveRatingSource(
        WallpaperContentRating rawWorkshop,
        ArchiveRating? refined,
        RatingSource? source)
    {
        var mapped = ToArchiveRating(rawWorkshop);
        var effective = ResolveEffectiveRating(rawWorkshop, refined, source);
        if (effective == mapped || source is not { } s || !Enum.IsDefined(s))
            return null;
        return s;
    }

    public static WallpaperContentRating Parse(string? value) => value?.Trim().ToUpperInvariant() switch
    {
        "EVERYONE" or "所有人" or "大众级" or "全年龄" or "SAFE" => WallpaperContentRating.Everyone,
        "QUESTIONABLE" or "R15" or "MILD" or "轻度擦边" => WallpaperContentRating.Questionable,
        "MATURE" or "R18" or "R-18" or "ADULT" or "NSFW" or "工作场所不宜" => WallpaperContentRating.Mature,
        _ => WallpaperContentRating.Unknown
    };

    public static bool TryParsePatchRating(string? value, out ArchiveRating rating)
    {
        switch (value)
        {
            case "safe":
                rating = ArchiveRating.Safe;
                return true;
            case "mild":
                rating = ArchiveRating.Mild;
                return true;
            case "nsfw":
                rating = ArchiveRating.Nsfw;
                return true;
            case "adult":
                rating = ArchiveRating.Adult;
                return true;
            default:
                rating = ArchiveRating.Unknown;
                return false;
        }
    }

    public static bool TryParseRatingBasis(string? value, out string basis)
    {
        if (value is null)
        {
            basis = "cover";
            return true;
        }
        if (value is "cover" or "full")
        {
            basis = value;
            return true;
        }
        basis = "cover";
        return false;
    }

    public static ArchiveRating? ParseArchiveRatingAlias(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "g" or "everyone" or "safe" or "大众" or "大众级" or "全年龄" => ArchiveRating.Safe,
        "pg13" or "pg-13" or "r15" or "r-15" or "questionable" or "mild" or "家长指导" or "擦边" or "轻度擦边" => ArchiveRating.Mild,
        "nsfw" or "工作场所不宜" => ArchiveRating.Nsfw,
        "r18" or "r-18" or "mature" or "adult" or "成人" or "限制级" => ArchiveRating.Adult,
        "unknown" or "unrated" or "未知" or "未分级" => ArchiveRating.Unknown,
        _ => null
    };

    public static string DisplayName(ArchiveRating rating) => rating switch
    {
        ArchiveRating.Safe => UiText.Get("全年龄"),
        ArchiveRating.Mild => UiText.Get("轻度擦边"),
        ArchiveRating.Nsfw => UiText.Get("工作场所不宜"),
        ArchiveRating.Adult => "R-18",
        _ => UiText.Get("未分级")
    };

    public static string ShortBadge(ArchiveRating rating) => rating switch
    {
        ArchiveRating.Mild => UiText.Get("擦边"),
        ArchiveRating.Nsfw => "NSFW",
        ArchiveRating.Adult => "R-18",
        _ => ""
    };

    public static string WorkshopDisplayName(WallpaperContentRating rating) => rating switch
    {
        WallpaperContentRating.Everyone => UiText.Get("全年龄"),
        WallpaperContentRating.Questionable => UiText.Get("轻度擦边"),
        WallpaperContentRating.Mature => "R-18",
        _ => UiText.Get("未分级")
    };

    public static string WorkshopRawName(WallpaperContentRating rating) => rating switch
    {
        WallpaperContentRating.Everyone => "Everyone",
        WallpaperContentRating.Questionable => "Questionable",
        WallpaperContentRating.Mature => "Mature",
        _ => "Unknown"
    };

    public static string SourceDisplayLabel(RatingSource source) => source switch
    {
        RatingSource.Manual => UiText.Get("由你修正"),
        RatingSource.AiPatch => UiText.Get("由 AI 修正"),
        RatingSource.LocalVision => UiText.Get("由本地视觉修正"),
        _ => UiText.Get("由你修正")
    };

    public static string? FormatOriginNote(WallpaperInfo wallpaper)
    {
        if (!wallpaper.IsRatingRefined || wallpaper.EffectiveRatingSource is not { } source)
            return null;
        return UiText.Format($"工坊原标 {WorkshopRawName(wallpaper.RawWorkshopRating)} · {SourceDisplayLabel(source)}");
    }

    public static string ToStableId(ArchiveRating rating) => rating switch
    {
        ArchiveRating.Safe => "safe",
        ArchiveRating.Mild => "mild",
        ArchiveRating.Nsfw => "nsfw",
        ArchiveRating.Adult => "adult",
        _ => "unknown"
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

    public static string FormatCompactFilterSummary(WallpaperRatingFilter ratings)
    {
        if (ratings == WallpaperRatingFilter.None) return UiText.Get("未选");
        if (ratings == WallpaperRatingFilter.Everyone) return UiText.Get("全年龄");
        var parts = new List<string>(5);
        if ((ratings & WallpaperRatingFilter.Everyone) != 0) parts.Add(UiText.Get("全年龄"));
        if ((ratings & WallpaperRatingFilter.Questionable) != 0) parts.Add(UiText.Get("擦边"));
        if ((ratings & WallpaperRatingFilter.Nsfw) != 0) parts.Add("NSFW");
        if ((ratings & WallpaperRatingFilter.Mature) != 0) parts.Add("R-18");
        if ((ratings & WallpaperRatingFilter.Unknown) != 0) parts.Add(UiText.Get("未分级"));
        return string.Join(" / ", parts);
    }
}
