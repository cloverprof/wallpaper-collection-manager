using WallArchivist.Services;

namespace WallArchivist.Classification;

internal enum WallpaperNamingMode { Prefix, Replace, Restore }

internal sealed record WallpaperNamingRule(WallpaperNamingMode Mode, IReadOnlyList<FacetKind> Kinds,
    string Separator, bool RequireAllKinds, bool Overwrite,
    bool SkipTitleMatches = true, bool SkipAliasMatches = false)
{
    public string? Generate(WallpaperInfo wallpaper, IReadOnlyList<ClassificationTag> tags)
    {
        var parts = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool hadAnyTag = false;
        string normalizedTitle = Mode == WallpaperNamingMode.Prefix ? TextKey.Normalize(wallpaper.Title) : "";

        foreach (var kind in Kinds)
        {
            var matching = tags.Where(tag => tag.Key.Kind == kind && tag.Key.Id.Length > 0)
                .Select(tag => (Tag: tag, Label: (tag.NameInWork ?? tag.Name).Trim()))
                .Where(entry => entry.Label.Length > 0).ToArray();
            if (RequireAllKinds && matching.Length == 0) return null;
            if (matching.Length > 0) hadAnyTag = true;

            var labels = new List<string>();
            foreach (var entry in matching)
            {
                if (Mode == WallpaperNamingMode.Prefix && SkipTitleMatches
                    && WallpaperDisplayPrefixSettings.IsTagAlreadyInTitle(
                        normalizedTitle, entry.Label, entry.Tag.SearchAliases, SkipAliasMatches))
                    continue;
                if (seen.Add(entry.Label))
                    labels.Add(entry.Label);
            }

            if (labels.Count > 0) parts.Add(string.Join("、", labels));
        }

        if (!hadAnyTag) return null;
        if (parts.Count == 0)
            return Mode == WallpaperNamingMode.Prefix && !string.IsNullOrWhiteSpace(wallpaper.Title)
                ? wallpaper.Title
                : null;

        string labelText = string.Join(Separator, parts);
        if (Mode == WallpaperNamingMode.Replace || string.IsNullOrWhiteSpace(wallpaper.Title)) return labelText;

        string original = wallpaper.Title.Trim();
        string prefix = labelText + Separator;
        return original.Equals(labelText, StringComparison.OrdinalIgnoreCase)
            || original.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? wallpaper.Title : prefix + original;
    }

    public WallpaperNamingPreview Preview(IEnumerable<WallpaperInfo> wallpapers,
        Func<WallpaperInfo, IReadOnlyList<ClassificationTag>> tagsFor)
    {
        var changes = new List<WallpaperNameChange>();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int missingTags = 0, preserved = 0, unchanged = 0;
        foreach (var wallpaper in wallpapers)
        {
            if (wallpaper.ProjectJsonPath is not { Length: > 0 } path || !paths.Add(path)) continue;
            if (Mode == WallpaperNamingMode.Restore)
            {
                if (wallpaper.CustomDisplayName is null) unchanged++;
                else changes.Add(WallpaperNameChange.For(wallpaper, null));
                continue;
            }

            string? generated = Generate(wallpaper, tagsFor(wallpaper));
            if (generated is null) missingTags++;
            else if (!Overwrite && wallpaper.CustomDisplayName is not null) preserved++;
            else
            {
                string? name = generated == wallpaper.OriginalDisplayName ? null : generated;
                if (name == wallpaper.CustomDisplayName) unchanged++;
                else changes.Add(WallpaperNameChange.For(wallpaper, name));
            }
        }
        return new(changes, missingTags, preserved, unchanged);
    }
}

internal sealed record WallpaperNameChange(string Path, string? Previous, string? Name,
    string Before, string After)
{
    public static WallpaperNameChange For(WallpaperInfo wallpaper, string? name) =>
        new(wallpaper.ProjectJsonPath!, wallpaper.CustomDisplayName, name,
            wallpaper.DisplayName, name ?? wallpaper.OriginalDisplayName);
}

internal sealed record WallpaperNamingPreview(IReadOnlyList<WallpaperNameChange> Changes,
    int MissingTags, int Preserved, int Unchanged);
