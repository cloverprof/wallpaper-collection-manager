using WallArchivist.Services;

namespace WallArchivist.Classification;

internal enum WallpaperSetKind
{
    Manual = 0,
    SmartFilter = 1
}

/// <summary>
/// Dynamic query definition stored on a SmartFilter wallpaper set (V2).
/// Strictly stores committed search chips (never live input draft) and preserves the distinction
/// between SortRules == null (do not override global sort) and SortRules == [] (explicit default order).
/// </summary>
internal sealed record SmartSetQuery(
    SavedGalleryFolder[] Folders,
    Dictionary<int, FacetKind> Groupings,
    string[] CommittedTokens,
    string FolderSearch,
    bool ClassificationOpen,
    bool ShowWallpapers,
    WallpaperRatingFilter AgeRatings,
    bool MissingCharacterOnly,
    bool UnclassifiedOnly,
    bool ThemeCachedOnly,
    bool WorkshopFavoriteFilter,
    ulong[]? WorkshopFavoriteIds,
    GallerySortRule[]? SortRules,
    int RatingFilterVersion = 0)
{
    internal const int MaxNameLength = 60;
    internal const int MaxFavoriteIds = 50_000;

    public string ToSearchQuery() =>
        CommittedTokens is { Length: > 0 } ? string.Join(" ", CommittedTokens) : "";

    public static SmartSetQuery Normalize(SmartSetQuery query)
    {
        var folders = (query.Folders ?? [])
            .OfType<SavedGalleryFolder>()
            .TakeWhile(folder => ClassificationFolderPath.IsActiveFacetKind(folder.Key.Kind)
                && (!string.IsNullOrWhiteSpace(folder.Key.Id)
                    || folder.Key.Kind is FacetKind.Work or FacetKind.Author or FacetKind.Type)
                && !string.IsNullOrWhiteSpace(folder.Name))
            .Select(folder => folder with { Name = folder.Name.Trim() })
            .ToArray();

        var groupings = (query.Groupings ?? [])
            .Where(pair => pair.Key >= 0 && ClassificationFolderPath.IsActiveFacetKind(pair.Value))
            .ToDictionary(pair => pair.Key, pair => pair.Value);

        var chips = new SearchChipState();
        foreach (string? raw in query.CommittedTokens ?? [])
            chips.AddCommitted(raw);
        var committedTokens = chips.CommittedTokens.ToArray();

        var ratings = WallpaperContentRatings.MigrateLegacyFilter(query.AgeRatings, query.RatingFilterVersion);

        bool hasWorkshopFav = query.WorkshopFavoriteFilter;
        ulong[]? favoriteIds = hasWorkshopFav
            ? (query.WorkshopFavoriteIds ?? []).Where(id => id != 0).Distinct().Take(MaxFavoriteIds).ToArray()
            : null;
        if (hasWorkshopFav && favoriteIds is { Length: 0 })
            favoriteIds = [];

        // Preserve null (no override / inherit global) vs empty array (explicit default order).
        GallerySortRule[]? sortRules = query.SortRules is null
            ? null
            : GallerySortRule.Normalize(query.SortRules);

        return new SmartSetQuery(
            folders,
            groupings,
            committedTokens,
            query.FolderSearch ?? "",
            query.ClassificationOpen,
            query.ShowWallpapers,
            ratings,
            query.MissingCharacterOnly,
            query.UnclassifiedOnly,
            query.ThemeCachedOnly,
            hasWorkshopFav,
            favoriteIds,
            sortRules,
            WallpaperContentRatings.CurrentFilterVersion);
    }

    public static SmartSetQuery FromSavedView(SavedGalleryView view)
    {
        var chips = new SearchChipState();
        chips.LoadFromCombined(view.SearchText);
        // Preserve explicit empty array if V1 view saved [] (default order); null only if JSON omitted sortRules.
        GallerySortRule[]? sortRules = view.SortRules is null
            ? null
            : GallerySortRule.Normalize(view.SortRules);

        return Normalize(new SmartSetQuery(
            view.Folders ?? [],
            view.Groupings is null ? [] : new Dictionary<int, FacetKind>(view.Groupings),
            chips.CommittedTokens.ToArray(),
            view.FolderSearch ?? "",
            view.ClassificationOpen,
            view.ShowWallpapers,
            view.GetAgeRatings(),
            view.MissingCharacterOnly,
            view.UnclassifiedOnly,
            view.ThemeCachedOnly,
            WorkshopFavoriteFilter: false,
            WorkshopFavoriteIds: null,
            SortRules: sortRules,
            RatingFilterVersion: WallpaperContentRatings.CurrentFilterVersion));
    }

    public static bool HasRandomSort(IReadOnlyList<GallerySortRule>? rules) =>
        rules is { Count: > 0 } && rules.Any(rule => rule.Field == GallerySortField.Random);

    public bool ContentEquals(SmartSetQuery? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null) return false;

        var a = Normalize(this);
        var b = Normalize(other);

        if (a.ClassificationOpen != b.ClassificationOpen
            || a.ShowWallpapers != b.ShowWallpapers
            || a.AgeRatings != b.AgeRatings
            || a.MissingCharacterOnly != b.MissingCharacterOnly
            || a.UnclassifiedOnly != b.UnclassifiedOnly
            || a.ThemeCachedOnly != b.ThemeCachedOnly
            || a.WorkshopFavoriteFilter != b.WorkshopFavoriteFilter
            || !string.Equals(a.FolderSearch, b.FolderSearch, StringComparison.Ordinal))
            return false;

        if (!a.Folders.SequenceEqual(b.Folders)) return false;
        if (a.Groupings.Count != b.Groupings.Count) return false;
        foreach (var (depth, kind) in a.Groupings)
        {
            if (!b.Groupings.TryGetValue(depth, out var otherKind) || otherKind != kind)
                return false;
        }
        if (!a.CommittedTokens.SequenceEqual(b.CommittedTokens, StringComparer.Ordinal)) return false;

        if ((a.WorkshopFavoriteIds is null) != (b.WorkshopFavoriteIds is null)) return false;
        if (a.WorkshopFavoriteIds is not null && b.WorkshopFavoriteIds is not null)
        {
            if (a.WorkshopFavoriteIds.Length != b.WorkshopFavoriteIds.Length
                || !a.WorkshopFavoriteIds.OrderBy(x => x).SequenceEqual(b.WorkshopFavoriteIds.OrderBy(x => x)))
                return false;
        }

        // Distinguish null (no override) vs [] (explicit default order).
        if ((a.SortRules is null) != (b.SortRules is null)) return false;
        if (a.SortRules is not null && b.SortRules is not null && !a.SortRules.SequenceEqual(b.SortRules))
            return false;

        return true;
    }

    public static string BuildDefaultName(
        SmartSetQuery query,
        Func<GallerySortField, string> sortFieldLabel,
        Func<WallpaperRatingFilter, string> ratingLabel,
        string fallbackName)
    {
        var parts = new List<string>(4);
        if (query.ClassificationOpen && query.Folders.Length > 0)
            parts.Add(query.Folders[^1].Name);

        foreach (string token in query.CommittedTokens)
        {
            string display = SearchChipState.FormatDisplayValue(token, out bool negated);
            int colon = display.IndexOfAny([':', '：']);
            string concise = colon > 0 && colon < display.Length - 1 ? display[(colon + 1)..] : display;
            concise = negated ? $"-{concise}" : concise;
            if (!string.IsNullOrWhiteSpace(concise) && parts.Count < 3)
                parts.Add(concise);
        }

        if (parts.Count < 3 && query.AgeRatings != WallpaperRatingFilter.All)
            parts.Add(ratingLabel(query.AgeRatings));
        if (parts.Count < 3 && query.WorkshopFavoriteFilter)
            parts.Add(UiText.Get("WE 收藏"));
        if (parts.Count < 3 && query.UnclassifiedOnly)
            parts.Add(UiText.Get("未归类"));
        if (parts.Count < 3 && query.MissingCharacterOnly)
            parts.Add(UiText.Get("缺角色"));
        if (parts.Count < 3 && query.ThemeCachedOnly)
            parts.Add(UiText.Get("主题缓存"));

        if (query.SortRules is { Length: > 0 } rules)
            parts.Add(UiText.Format($"按{sortFieldLabel(rules[0].Field)}"));

        string combined = string.Join(" · ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));
        if (string.IsNullOrWhiteSpace(combined))
            combined = fallbackName;
        return combined.Length > MaxNameLength ? combined[..MaxNameLength].TrimEnd() : combined;
    }

    public static string DeduplicateName(string baseName, Func<string, bool> isNameInUse)
    {
        string trimmed = string.IsNullOrWhiteSpace(baseName) ? UiText.Get("智能集") : baseName.Trim();
        if (trimmed.Length > MaxNameLength) trimmed = trimmed[..MaxNameLength].TrimEnd();
        if (!isNameInUse(trimmed)) return trimmed;
        for (int suffix = 2; suffix < 10_000; suffix++)
        {
            string tag = $" ({suffix})";
            string stem = trimmed.Length + tag.Length > MaxNameLength
                ? trimmed[..(MaxNameLength - tag.Length)].TrimEnd()
                : trimmed;
            string candidate = stem + tag;
            if (!isNameInUse(candidate)) return candidate;
        }
        return $"{Guid.NewGuid():N}"[..8];
    }
}

internal static class SmartSetRandomSeed
{
    public static int Next(int current, Func<int, int, int>? roller = null)
    {
        var roll = roller ?? ((min, max) => Random.Shared.Next(min, max));
        int next = roll(1, int.MaxValue);
        if (next == current)
            next = current == int.MaxValue ? 1 : current + 1;
        return next;
    }
}
