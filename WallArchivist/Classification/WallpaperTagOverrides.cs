namespace WallArchivist.Classification;

internal sealed record WallpaperTagOverrides(ClassificationTag[] Added, FacetKey[] Removed)
{
    public bool IsEmpty => Added.Length == 0 && Removed.Length == 0;

    public static bool CanEdit(FacetKey key) => ClassificationFolderPath.IsActiveFacetKind(key.Kind)
        && key.Kind is not (FacetKind.Preference or FacetKind.TitleKeyword or FacetKind.Rating)
        && !Services.VisualStyleTaxonomy.IsVisualFacet(key.Kind)
        && !string.IsNullOrWhiteSpace(key.Id);

    public static FacetKey? ParentWork(FacetKey key)
    {
        if (key.Kind != FacetKind.Character) return null;
        int split = key.Id.IndexOf('/');
        return split > 0 ? new FacetKey(FacetKind.Work, key.Id[..split]) : null;
    }

    public static WallpaperTagOverrides FromSelection(IEnumerable<ClassificationTag> automatic,
        WallpaperTagOverrides? previous, IEnumerable<ClassificationTag> selection)
    {
        var autoKeys = automatic.Select(tag => tag.Key).Where(CanEdit).ToHashSet();
        var selected = selection.Where(tag => CanEdit(tag.Key)).DistinctBy(tag => tag.Key).ToArray();
        var selectedKeys = selected.Select(tag => tag.Key).ToHashSet();
        var manuallyAdded = (previous?.Added ?? []).Select(tag => tag.Key).ToHashSet();
        return new(
            selected.Where(tag => manuallyAdded.Contains(tag.Key) || !autoKeys.Contains(tag.Key)).ToArray(),
            (previous?.Removed ?? []).Concat(autoKeys).Where(key => !selectedKeys.Contains(key)).Distinct().ToArray());
    }

    public static bool Matches(ClassificationTag tag, string query)
    {
        string normalized = TextKey.Normalize(query);
        return TextKey.Normalize(tag.Name).Contains(normalized, StringComparison.Ordinal)
            || TextKey.Normalize(tag.Key.Id).Contains(normalized, StringComparison.Ordinal)
            || tag.SearchAliases?.Any(alias => alias.Contains(normalized, StringComparison.Ordinal)) == true;
    }

    public static bool MatchesName(ClassificationTag tag, string query)
    {
        string normalized = TextKey.Normalize(query);
        return TextKey.Normalize(tag.NameInWork ?? tag.Name) == normalized
            || tag.SearchAliases?.Contains(normalized) == true;
    }
}
