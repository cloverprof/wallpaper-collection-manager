using WallArchivist.Services;

namespace WallArchivist.Classification;

public enum WallpaperDisplayPrefixMode { SmartByContext, Uniform, Off }

public enum WallpaperPrefixFormat { Separator, FullwidthBrackets, AsciiBrackets }

public enum WallpaperDisplayContext { RootSingle, WorkSingle, InsideCharacterFolder, FlatView }

internal sealed record WallpaperDisplayPrefixSettings
{
    public WallpaperDisplayPrefixMode Mode { get; init; } = WallpaperDisplayPrefixMode.SmartByContext;
    public FacetKind[] RootSingleKinds { get; init; } = [FacetKind.Work, FacetKind.Character];
    public FacetKind[] WorkSingleKinds { get; init; } = [FacetKind.Character];
    public FacetKind[] InsideCharacterFolderKinds { get; init; } = [];
    public FacetKind[] FlatViewKinds { get; init; } = [FacetKind.Character];
    public FacetKind[] UniformKinds { get; init; } = [FacetKind.Character];
    public WallpaperPrefixFormat Format { get; init; } = WallpaperPrefixFormat.Separator;
    public string Separator { get; init; } = " · ";
    public bool SkipTitleMatches { get; init; } = true;
    public bool SkipAliasMatches { get; init; } = true;
    public bool SkipCurrentFolderFacets { get; init; } = true;
    public bool SkipUniformScopeTags { get; init; } = true;
    public bool SkipTopicWorks { get; init; } = true;
    public bool RespectCustomDisplayName { get; init; } = true;

    public static WallpaperDisplayPrefixSettings Default { get; } = new();

    public static WallpaperDisplayPrefixSettings Normalize(WallpaperDisplayPrefixSettings? settings)
    {
        if (settings is null) return Default;
        return new WallpaperDisplayPrefixSettings
        {
            Mode = Enum.IsDefined(settings.Mode) ? settings.Mode : WallpaperDisplayPrefixMode.SmartByContext,
            RootSingleKinds = NormalizeKinds(settings.RootSingleKinds, Default.RootSingleKinds),
            WorkSingleKinds = NormalizeKinds(settings.WorkSingleKinds, Default.WorkSingleKinds),
            InsideCharacterFolderKinds = NormalizeKinds(settings.InsideCharacterFolderKinds, Default.InsideCharacterFolderKinds),
            FlatViewKinds = NormalizeKinds(settings.FlatViewKinds, Default.FlatViewKinds),
            UniformKinds = NormalizeKinds(settings.UniformKinds, Default.UniformKinds),
            Format = Enum.IsDefined(settings.Format) ? settings.Format : WallpaperPrefixFormat.Separator,
            Separator = NormalizeSeparator(settings.Separator),
            SkipTitleMatches = settings.SkipTitleMatches,
            SkipAliasMatches = settings.SkipAliasMatches,
            SkipCurrentFolderFacets = settings.SkipCurrentFolderFacets,
            SkipUniformScopeTags = settings.SkipUniformScopeTags,
            SkipTopicWorks = settings.SkipTopicWorks,
            RespectCustomDisplayName = settings.RespectCustomDisplayName
        };
    }

    public FacetKind[] KindsFor(WallpaperDisplayContext context) => Mode switch
    {
        WallpaperDisplayPrefixMode.Off => [],
        WallpaperDisplayPrefixMode.Uniform => UniformKinds,
        _ => context switch
        {
            WallpaperDisplayContext.RootSingle => RootSingleKinds,
            WallpaperDisplayContext.WorkSingle => WorkSingleKinds,
            WallpaperDisplayContext.InsideCharacterFolder => InsideCharacterFolderKinds,
            WallpaperDisplayContext.FlatView => FlatViewKinds,
            _ => []
        }
    };

    public string FormatDisplayTitle(WallpaperInfo wallpaper, IReadOnlyList<ClassificationTag> tags,
        WallpaperDisplayContext context, IReadOnlyList<FacetKey> folderFilters,
        IReadOnlySet<FacetKey>? uniformScopeTags = null, IReadOnlyList<string>? folderNames = null)
    {
        if (RespectCustomDisplayName && !string.IsNullOrWhiteSpace(wallpaper.CustomDisplayName))
            return wallpaper.CustomDisplayName;

        string baseTitle = wallpaper.DisplayName;
        if (string.IsNullOrWhiteSpace(baseTitle))
            return UiText.Get("未命名壁纸");

        if (Mode == WallpaperDisplayPrefixMode.Off)
            return baseTitle;

        var kinds = KindsFor(context);
        if (kinds.Length == 0)
            return baseTitle;

        string normalizedBase = SkipTitleMatches ? TextKey.Normalize(baseTitle) : "";
        string normalizedFolderNames = SkipCurrentFolderFacets && folderNames is { Count: > 0 }
            ? TextKey.Normalize(string.Join(' ', folderNames))
            : "";
        HashSet<FacetKind>? folderKinds = SkipCurrentFolderFacets && folderFilters.Count > 0
            ? folderFilters.Select(filter => filter.Kind).ToHashSet()
            : null;

        var parts = new List<string>();
        var seenLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kind in kinds)
        {
            if (folderKinds?.Contains(kind) == true) continue;
            var labels = new List<string>();
            foreach (var tag in tags)
            {
                if (tag.Key.Kind != kind || tag.Key.Id.Length == 0) continue;
                if (SkipTopicWorks && kind == FacetKind.Work
                    && tag.Key.Id.StartsWith("topic-", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (SkipUniformScopeTags && uniformScopeTags?.Contains(tag.Key) == true)
                    continue;

                string label = (tag.NameInWork ?? tag.Name).Trim();
                if (label.Length == 0) continue;
                if (normalizedFolderNames.Length > 0
                    && IsTagAlreadyInTitle(normalizedFolderNames, label, searchAliases: null, checkAliases: false))
                    continue;
                if (SkipTitleMatches && IsTagAlreadyInTitle(normalizedBase, label, tag.SearchAliases, SkipAliasMatches))
                    continue;
                if (seenLabels.Add(label))
                    labels.Add(label);
            }

            if (labels.Count > 0)
                parts.Add(string.Join("、", labels));
        }

        if (parts.Count == 0)
            return baseTitle;

        string effectiveSeparator = Format == WallpaperPrefixFormat.Separator
            ? Separator
            : (string.IsNullOrEmpty(Separator) ? " · " : Separator);
        string joined = string.Join(effectiveSeparator, parts);
        string trimmedBase = baseTitle.TrimStart();

        return Format switch
        {
            WallpaperPrefixFormat.FullwidthBrackets => $"【{joined}】{trimmedBase}",
            WallpaperPrefixFormat.AsciiBrackets => $"[{joined}] {trimmedBase}",
            _ => $"{joined}{Separator}{trimmedBase}"
        };
    }

    internal static bool IsTagAlreadyInTitle(string normalizedTitle, string label,
        IReadOnlyList<string>? searchAliases, bool checkAliases)
    {
        if (string.IsNullOrEmpty(normalizedTitle)) return false;

        string normalizedLabel = TextKey.Normalize(label);
        if (normalizedLabel.Length > 0 && TextKey.ContainsTerm(normalizedTitle, normalizedLabel))
            return true;

        if (searchAliases is not { Count: > 0 })
            return false;

        foreach (string alias in searchAliases)
        {
            if (string.IsNullOrWhiteSpace(alias)) continue;
            string normalizedAlias = TextKey.Normalize(alias);
            if (normalizedAlias.Length == 0) continue;
            if (!checkAliases && !(normalizedAlias.Length >= 2 && ContainsHan(normalizedAlias)))
                continue;
            if (TextKey.ContainsTerm(normalizedTitle, normalizedAlias))
                return true;
        }
        return false;
    }

    private static bool ContainsHan(string text) =>
        text.Any(c => c is >= '\u3400' and <= '\u9fff');

    private static FacetKind[] NormalizeKinds(FacetKind[]? kinds, FacetKind[] fallback) =>
        kinds is null
            ? [.. fallback]
            : kinds.Where(Enum.IsDefined).Distinct().ToArray();

    private static string NormalizeSeparator(string? separator)
    {
        if (separator is null) return Default.Separator;
        return separator.Length > 16 ? separator[..16] : separator;
    }
}
