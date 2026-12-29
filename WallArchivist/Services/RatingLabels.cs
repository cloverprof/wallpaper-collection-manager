namespace WallArchivist.Services;

public enum RatingLabelMode
{
    Local4Tier = 0,
    WeNative = 1
}

internal readonly record struct RatingTier(
    string Label,
    WallpaperRatingFilter Flags,
    ArchiveRating AssignAs);

/// <summary>
/// Single source of truth for local 4-tier vs Wallpaper Engine native 3-tier age rating labels,
/// filter tiers, lossless assignment resolution, and Workshop rating display names.
/// </summary>
internal static class RatingLabels
{
    private const WallpaperRatingFilter WeMatureFlags = WallpaperRatingFilter.Nsfw | WallpaperRatingFilter.Mature;
    private static volatile int _mode;

    internal static RatingLabelMode Mode => (RatingLabelMode)_mode;
    internal static bool IsWeNative => Mode == RatingLabelMode.WeNative;

    /// <summary>
    /// Fires on the UI thread when <see cref="Mode"/> changes.
    /// Every subscriber must unsubscribe on window close, hide, or unload.
    /// </summary>
    internal static event Action? ModeChanged;

    internal static int ModeChangedSubscriberCount => ModeChanged?.GetInvocationList().Length ?? 0;

    internal static void SetMode(RatingLabelMode mode, bool notify = true)
    {
        var normalized = mode == RatingLabelMode.WeNative
            ? RatingLabelMode.WeNative
            : RatingLabelMode.Local4Tier;
        int prev = Interlocked.Exchange(ref _mode, (int)normalized);
        if (prev != (int)normalized && notify)
            ModeChanged?.Invoke();
    }

    internal static void SetUseWeNativeRatings(bool enabled, bool notify = true) =>
        SetMode(enabled ? RatingLabelMode.WeNative : RatingLabelMode.Local4Tier, notify);

    internal static string Name(ArchiveRating rating) => Name(rating, Mode);

    internal static string Name(ArchiveRating rating, RatingLabelMode mode) => mode == RatingLabelMode.WeNative
        ? rating switch
        {
            ArchiveRating.Safe => UiText.Get("大众级（G）"),
            ArchiveRating.Mild => UiText.Get("家长指导级（PG-13）"),
            ArchiveRating.Nsfw or ArchiveRating.Adult => UiText.Get("限制级/成人级（R-18）"),
            _ => UiText.Get("未分级")
        }
        : rating switch
        {
            ArchiveRating.Safe => UiText.Get("全年龄"),
            ArchiveRating.Mild => UiText.Get("轻度"),
            ArchiveRating.Nsfw => UiText.Get("大尺度"),
            ArchiveRating.Adult => "R-18",
            _ => UiText.Get("未分级")
        };

    internal static string Badge(ArchiveRating rating) => Badge(rating, Mode);

    internal static string Badge(ArchiveRating rating, RatingLabelMode mode) => mode == RatingLabelMode.WeNative
        ? rating switch
        {
            ArchiveRating.Mild => "PG-13",
            ArchiveRating.Nsfw or ArchiveRating.Adult => "R-18",
            _ => ""
        }
        : rating switch
        {
            ArchiveRating.Mild => UiText.Get("轻度"),
            ArchiveRating.Nsfw => UiText.Get("大尺度"),
            ArchiveRating.Adult => "R-18",
            _ => ""
        };

    internal static string WorkshopName(WallpaperContentRating rating) => rating switch
    {
        WallpaperContentRating.Everyone => UiText.Get("大众级（G）"),
        WallpaperContentRating.Questionable => UiText.Get("家长指导级（PG-13）"),
        WallpaperContentRating.Mature => UiText.Get("限制级/成人级（R-18）"),
        _ => UiText.Get("未分级")
    };

    internal static string WorkshopBadge(WallpaperContentRating rating) => rating switch
    {
        WallpaperContentRating.Questionable => "PG-13",
        WallpaperContentRating.Mature => "R-18",
        _ => ""
    };

    internal static IReadOnlyList<RatingTier> Tiers => GetTiers(Mode);

    internal static IReadOnlyList<RatingTier> GetTiers(RatingLabelMode mode) => mode == RatingLabelMode.WeNative
        ?
        [
            new(UiText.Get("大众级（G）"), WallpaperRatingFilter.Everyone, ArchiveRating.Safe),
            new(UiText.Get("家长指导级（PG-13）"), WallpaperRatingFilter.Questionable, ArchiveRating.Mild),
            new(UiText.Get("限制级/成人级（R-18）"), WeMatureFlags, ArchiveRating.Adult),
            new(UiText.Get("未分级"), WallpaperRatingFilter.Unknown, ArchiveRating.Unknown)
        ]
        :
        [
            new(UiText.Get("全年龄"), WallpaperRatingFilter.Everyone, ArchiveRating.Safe),
            new(UiText.Get("轻度"), WallpaperRatingFilter.Questionable, ArchiveRating.Mild),
            new(UiText.Get("大尺度"), WallpaperRatingFilter.Nsfw, ArchiveRating.Nsfw),
            new("R-18", WallpaperRatingFilter.Mature, ArchiveRating.Adult),
            new(UiText.Get("未分级"), WallpaperRatingFilter.Unknown, ArchiveRating.Unknown)
        ];

    internal static IReadOnlyList<RatingTier> AssignTiers => GetAssignTiers(Mode);

    internal static IReadOnlyList<RatingTier> GetAssignTiers(RatingLabelMode mode) => mode == RatingLabelMode.WeNative
        ?
        [
            new(UiText.Get("大众级（G）"), WallpaperRatingFilter.Everyone, ArchiveRating.Safe),
            new(UiText.Get("家长指导级（PG-13）"), WallpaperRatingFilter.Questionable, ArchiveRating.Mild),
            new(UiText.Get("限制级/成人级（R-18）"), WeMatureFlags, ArchiveRating.Adult)
        ]
        :
        [
            new(UiText.Get("全年龄"), WallpaperRatingFilter.Everyone, ArchiveRating.Safe),
            new(UiText.Get("轻度"), WallpaperRatingFilter.Questionable, ArchiveRating.Mild),
            new(UiText.Get("大尺度"), WallpaperRatingFilter.Nsfw, ArchiveRating.Nsfw),
            new("R-18", WallpaperRatingFilter.Mature, ArchiveRating.Adult)
        ];

    internal static bool MatchesTier(ArchiveRating rating, RatingTier tier) =>
        (tier.Flags & WallpaperContentRatings.ToFilterFlag(rating)) != 0;

    internal static WallpaperRatingFilter NormalizeFilter(WallpaperRatingFilter ratings) =>
        NormalizeFilter(ratings, Mode);

    internal static WallpaperRatingFilter NormalizeFilter(WallpaperRatingFilter ratings, RatingLabelMode mode) =>
        mode == RatingLabelMode.WeNative && (ratings & WeMatureFlags) != WallpaperRatingFilter.None
            ? ratings | WeMatureFlags
            : ratings;

    internal static bool IsTierChecked(WallpaperRatingFilter ratings, RatingTier tier) =>
        tier.Flags != WallpaperRatingFilter.None && (ratings & tier.Flags) != WallpaperRatingFilter.None;

    internal static ArchiveRating ResolveAssignment(ArchiveRating current, RatingTier chosen) =>
        ResolveAssignment(current, chosen, Mode);

    internal static ArchiveRating ResolveAssignment(ArchiveRating current, RatingTier chosen, RatingLabelMode mode)
    {
        if (mode == RatingLabelMode.WeNative
            && chosen.Flags == WeMatureFlags
            && current is ArchiveRating.Nsfw or ArchiveRating.Adult)
        {
            return current;
        }
        return chosen.AssignAs;
    }

    internal static string FormatFilterSummary(WallpaperRatingFilter ratings) =>
        FormatFilterSummary(ratings, Mode);

    internal static string FormatFilterSummary(WallpaperRatingFilter ratings, RatingLabelMode mode)
    {
        if (ratings == WallpaperRatingFilter.None)
            return UiText.Get("未选");

        var normalized = NormalizeFilter(ratings, mode);
        var tiers = GetTiers(mode);
        if (normalized == WallpaperRatingFilter.Everyone)
            return tiers[0].Label;

        var parts = new List<string>(tiers.Count);
        for (int i = 0; i < tiers.Count; i++)
        {
            if (IsTierChecked(normalized, tiers[i]))
                parts.Add(tiers[i].Label);
        }
        return parts.Count == 0 ? UiText.Get("未选") : string.Join(" / ", parts);
    }

    internal static string FormatRotateMatureLabel() => FormatRotateMatureLabel(Mode);

    internal static string FormatRotateMatureLabel(RatingLabelMode mode)
    {
        string range = mode == RatingLabelMode.WeNative
            ? Name(ArchiveRating.Nsfw, mode)
            : $"{Name(ArchiveRating.Nsfw, mode)} / {Name(ArchiveRating.Adult, mode)}";
        return UiText.Format($"封面轮换允许敏感分级：{range}");
    }
}
