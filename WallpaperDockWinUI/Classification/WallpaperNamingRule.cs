using WallpaperDockWinUI.Services;

namespace WallpaperDockWinUI.Classification;

internal enum WallpaperNamingMode { Prefix, Replace, Restore }

internal sealed record WallpaperNamingRule(WallpaperNamingMode Mode, IReadOnlyList<FacetKind> Kinds,
    string Separator, bool RequireAllKinds, bool Overwrite)
{
    public string? Generate(WallpaperInfo wallpaper, IReadOnlyList<ClassificationTag> tags)
    {
        var parts = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kind in Kinds)
        {
            var labels = tags.Where(tag => tag.Key.Kind == kind && tag.Key.Id.Length > 0)
                .Select(tag => (tag.NameInWork ?? tag.Name).Trim())
                .Where(label => label.Length > 0).ToArray();
            if (RequireAllKinds && labels.Length == 0) return null;
            string part = string.Join("、", labels.Where(seen.Add));
            if (part.Length > 0) parts.Add(part);
        }

        if (parts.Count == 0) return null;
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
