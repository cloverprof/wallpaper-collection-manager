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
        bool redundantWorkTitle = SkipTitleMatches && IsRedundantWorkTitle(normalizedBase, tags);
        bool hasWorkInContext = folderKinds?.Contains(FacetKind.Work) == true;
        bool hasWorkInKinds = kinds.Contains(FacetKind.Work);
        bool canCollapseRedundantWorkTitle = redundantWorkTitle && (hasWorkInContext || hasWorkInKinds);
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
                // When collapsing a pure work-name title in RootSingle, keep the canonical Work label
                // in the prefix so work context isn't lost once the raw boilerplate is stripped.
                bool keepWorkForCollapsedTitle = canCollapseRedundantWorkTitle && kind == FacetKind.Work;
                if (!keepWorkForCollapsedTitle && SkipTitleMatches
                    && IsTagAlreadyInTitle(normalizedBase, label, tag.SearchAliases, SkipAliasMatches))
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
        if (canCollapseRedundantWorkTitle)
        {
            return Format switch
            {
                WallpaperPrefixFormat.FullwidthBrackets => $"【{joined}】",
                WallpaperPrefixFormat.AsciiBrackets => $"[{joined}]",
                _ => joined
            };
        }

        string trimmedBase = baseTitle.TrimStart();

        return Format switch
        {
            WallpaperPrefixFormat.FullwidthBrackets => $"【{joined}】{trimmedBase}",
            WallpaperPrefixFormat.AsciiBrackets => $"[{joined}] {trimmedBase}",
            _ => $"{joined}{Separator}{trimmedBase}"
        };
    }

    private static readonly HashSet<string> RedundantQualityTokens = new(StringComparer.Ordinal)
    {
        "4k", "2k", "8k", "1080p", "1440p", "2160p", "60fps", "120fps",
        "hd", "uhd", "fhd", "hdr", "l2d", "live2d"
    };

    // Detect titles that consist solely of the wallpaper's own work name(s)/aliases plus optional
    // resolution tokens (e.g. "碧蓝航线Azur Laneアズールレーン", "4k 交错战线DAIBLOS COREダイプロスコア").
    internal static bool IsRedundantWorkTitle(string normalizedTitle, IReadOnlyList<ClassificationTag> tags)
    {
        if (string.IsNullOrWhiteSpace(normalizedTitle)) return false;

        var workTerms = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tag in tags)
        {
            if (tag.Key.Kind != FacetKind.Work || tag.Key.Id.Length == 0) continue;
            if (tag.Key.Id.StartsWith("topic-", StringComparison.OrdinalIgnoreCase)) continue;
            AddWorkTerm(workTerms, tag.Name);
            if (tag.SearchAliases is { Count: > 0 } aliases)
                foreach (var alias in aliases) AddWorkTerm(workTerms, alias);
        }
        if (workTerms.Count == 0) return false;

        string remaining = normalizedTitle;
        bool matchedAny = false;
        var orderedTerms = workTerms.OrderByDescending(t => t.Length).ToArray();
        bool changed;
        do
        {
            changed = false;
            for (int i = 0; i < orderedTerms.Length; i++)
            {
                bool replaced;
                (remaining, replaced) = RemoveBoundedTerm(remaining, orderedTerms[i]);
                if (replaced)
                {
                    matchedAny = true;
                    changed = true;
                }
            }
        } while (changed);
        if (!matchedAny) return false;

        foreach (string token in remaining.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!RedundantQualityTokens.Contains(token))
                return false;
        }
        return true;
    }

    private static void AddWorkTerm(HashSet<string> terms, string? raw)
    {
        string norm = TextKey.Normalize(raw);
        if (norm.Length < 2) return;
        // Skip ultra-short ASCII abbreviations (e.g. 2-letter codes) so unrelated words aren't stripped.
        if (norm.Length == 2 && char.IsAsciiLetterOrDigit(norm[0]) && char.IsAsciiLetterOrDigit(norm[1])) return;
        terms.Add(norm);
    }

    private static (string Result, bool Replaced) RemoveBoundedTerm(string text, string term)
    {
        if (term.Length == 0 || !text.Contains(term, StringComparison.Ordinal))
            return (text, false);

        System.Text.StringBuilder? sb = null;
        int cursor = 0;
        bool replaced = false;
        while (cursor <= text.Length - term.Length)
        {
            int at = text.IndexOf(term, cursor, StringComparison.Ordinal);
            if (at < 0) break;
            int end = at + term.Length;
            bool leftOk = !char.IsAsciiLetterOrDigit(term[0]) || at == 0 || !char.IsAsciiLetterOrDigit(text[at - 1]);
            bool rightOk = !char.IsAsciiLetterOrDigit(term[^1]) || end == text.Length || !char.IsAsciiLetterOrDigit(text[end])
                // Allow a CJK+digit work alias (e.g. "棕色尘埃2") to match before a concatenated Latin alias ("BrownDust2").
                || (!char.IsAscii(term[0]) && char.IsAsciiDigit(term[^1]) && char.IsAsciiLetter(text[end]));
            if (leftOk && rightOk)
            {
                sb ??= new System.Text.StringBuilder(text.Length);
                sb.Append(text, cursor, at - cursor);
                sb.Append(' ');
                cursor = end;
                replaced = true;
            }
            else
            {
                sb?.Append(text, cursor, at + 1 - cursor);
                cursor = at + 1;
            }
        }
        if (!replaced) return (text, false);
        sb!.Append(text, cursor, text.Length - cursor);
        return (sb.ToString(), true);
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
            : kinds.Where(ClassificationFolderPath.IsActiveFacetKind).Distinct().ToArray();

    private static string NormalizeSeparator(string? separator)
    {
        if (separator is null) return Default.Separator;
        return separator.Length > 16 ? separator[..16] : separator;
    }
}
