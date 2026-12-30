using System.Globalization;
using System.Text.RegularExpressions;
using WallArchivist.Services;

namespace WallArchivist.Classification;

internal enum SearchField
{
    Any,
    Type,
    Rating,
    Work,
    Character,
    Author,
    Scenery,
    Tag,
    Group,
    WorkshopId,
    State,
    Size,
    ColorTone,
    Brightness,
    Complexity,
    StyleScale,
    ObjectElement
}

internal enum SizeCompareOp
{
    None,
    Greater,
    GreaterOrEqual,
    Less,
    LessOrEqual
}

internal sealed record SearchClause(
    bool Negated,
    SearchField Field,
    string RawValue,
    string NormalizedValue,
    long? SizeBytes = null,
    SizeCompareOp SizeOp = SizeCompareOp.None)
{
    public int Branch { get; init; }
    public bool IsVariant { get; init; }
    public bool NeedsWordBoundary => (IsVariant || Alternatives.Length > 0)
        && NormalizedValue.Length is 2 or 3 && char.IsAsciiLetter(NormalizedValue[0]);

    private readonly bool _rawEqualsNormalized = string.Equals(RawValue, NormalizedValue, StringComparison.OrdinalIgnoreCase);

    public bool Contains(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        bool checkOrdinal = !NeedsWordBoundary;
        if (checkOrdinal && text.Contains(RawValue, StringComparison.OrdinalIgnoreCase))
            return true;
        return TextKey.ContainsNormalized(text, NormalizedValue, NeedsWordBoundary,
            skipOrdinalFastCheck: checkOrdinal && _rawEqualsNormalized);
    }

    public SearchClause[] Alternatives { get; init; } = [];
    public SearchClause[] OriginalWords { get; init; } = [];
    public ArchiveRating? Rating { get; } = Field == SearchField.Rating
        ? WallpaperContentRatings.ParseArchiveRatingAlias(RawValue) : null;
}

internal readonly record struct WallpaperSearchContext(
    WallpaperInfo Wallpaper,
    ClassificationIndex? Index,
    IReadOnlyList<string> Preferences,
    Func<string, string> PreferenceKey,
    bool HasManualOverride,
    bool IsWorkshopFavorite,
    bool IsApproved,
    long DiskBytes,
    bool HasThemeCache = false,
    bool HasThemeOverride = false,
    VisualStyleEntry? VisualStyle = null,
    VisualObjectEntry? VisualObject = null);

internal sealed class WallpaperSearchQuery
{
    private static readonly Regex WorkshopUrlRegex = new(
        @"(?:steamcommunity\.com/sharedfiles/filedetails/\?[^\s]*\bid=)(\d{6,14})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static readonly Regex SizeSpecRegex = new(
        @"^(>=|<=|>|<)?\s*(\d+(?:\.\d+)?)\s*(b|kb|k|mb|m|gb|g)?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    public static WallpaperSearchQuery Empty { get; } = new([]);

    public IReadOnlyList<SearchClause> Clauses { get; }
    public bool IsEmpty => Clauses.Count == 0;
    public bool NeedsThemeState { get; }
    public bool UsesVisualStyle { get; }
    public bool UsesVisualObject { get; }
    public bool UsesPreferences { get; }
    public bool UsesManualOverride { get; }
    public bool UsesApproved { get; }
    public bool UsesDiskSize { get; }
    public bool UsesWorkshopFavorite { get; }

    private WallpaperSearchQuery(IReadOnlyList<SearchClause> clauses)
    {
        Clauses = clauses;
        for (int i = 0; i < clauses.Count; i++)
        {
            var field = clauses[i].Field;
            if (field is SearchField.Any or SearchField.Group)
            {
                UsesPreferences = true;
                continue;
            }
            if (field == SearchField.Size)
            {
                UsesDiskSize = true;
                continue;
            }
            if (field is SearchField.ColorTone or SearchField.Brightness or SearchField.Complexity
                or SearchField.StyleScale)
            {
                UsesVisualStyle = true;
                continue;
            }
            if (field == SearchField.ObjectElement)
            {
                UsesVisualObject = true;
                continue;
            }
            if (field != SearchField.State) continue;
            string v = clauses[i].RawValue.Trim().ToLowerInvariant();
            if (v is "cached" or "themecache" or "已缓存" or "主题缓存" or "themed" or "themeoverride" or "已调主题" or "自定义主题")
                NeedsThemeState = true;
            else if (v is "manual" or "edited" or "override" or "手动" or "手动改过")
                UsesManualOverride = true;
            else if (v is "approved" or "trophy" or "精选")
                UsesApproved = true;
            else if (v is "fav" or "favorite" or "favorites" or "收藏" or "已收藏")
                UsesWorkshopFavorite = true;
        }
    }

    public static WallpaperSearchQuery Parse(string? raw, ClassificationRules? rules = null, bool expandAliases = true)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Empty;
        var clauses = new List<SearchClause>();
        int branch = 0;
        foreach (var tokens in SearchSyntax.Branches(raw))
        {
            for (int i = 0; i < tokens.Length; i++)
            {
                string token = tokens[i];
                if (!TryParseClause(token.Replace("\"", ""), out var clause)) continue;
                if (expandAliases && clause.Field is SearchField.Any or SearchField.Work or SearchField.Character)
                {
                    int length = !clause.Negated && clause.Field == SearchField.Any && !token.Contains('"')
                        ? WorkshopAliasIndex.SpanLength(tokens, i) : 1;
                    for (; length > 0; length--)
                    {
                        string text = length == 1 ? clause.RawValue : string.Join(" ", tokens, i, length);
                        if (text.Length < 2 || text.All(char.IsAsciiDigit)) continue;
                        var entity = WorkshopAliasIndex.Shared.ResolveEntity(text, rules,
                            allowToken: length == 1 && !token.Contains('"'));
                        if (!entity.HasSuggestions) continue;
                        var words = length == 1 ? [] : tokens[i..(i + length)].Select(word =>
                            new SearchClause(false, SearchField.Any, word, TextKey.Normalize(word))).ToArray();
                        clause = clause with
                        {
                            RawValue = text,
                            NormalizedValue = entity.NormalizedQuery,
                            OriginalWords = words,
                            Alternatives = entity.Aliases
                                .Select(a => new SearchClause(false, clause.Field, a.DisplayText, a.NormalizedKey) { IsVariant = true }).ToArray()
                        };
                        i += length - 1;
                        break;
                    }
                }
                clauses.Add(clause with { Branch = branch });
            }
            branch++;
        }
        return clauses.Count == 0 ? Empty : new WallpaperSearchQuery(clauses.ToArray());
    }

    public bool Matches(in WallpaperSearchContext ctx)
    {
        // Clauses in one branch are ANDed. A failed clause skips directly to the next branch.
        int i = 0;
        while (i < Clauses.Count)
        {
            var clause = Clauses[i++];
            if (MatchesAnySpelling(clause, ctx) == clause.Negated)
            {
                while (i < Clauses.Count && Clauses[i].Branch == clause.Branch) i++;
                if (i == Clauses.Count) return false;
            }
            else if (i == Clauses.Count || Clauses[i].Branch != clause.Branch) return true;
        }
        return true;
    }

    private static bool MatchesAnySpelling(SearchClause clause, in WallpaperSearchContext ctx)
    {
        if (MatchClause(clause, ctx)) return true;
        foreach (var variant in clause.Alternatives)
            if (MatchClause(variant, ctx)) return true;
        foreach (var word in clause.OriginalWords)
            if (!MatchClause(word, ctx)) return false;
        return clause.OriginalWords.Length > 0;
    }

    private static bool MatchClause(SearchClause clause, in WallpaperSearchContext ctx)
    {
        var wp = ctx.Wallpaper;
        string? path = wp.ProjectJsonPath;
        var index = ctx.Index;

        switch (clause.Field)
        {
            case SearchField.Any:
            {
                bool indexedSameText = index is not null && path is not null
                    && index.HasSameRawTitleAndAlias(path, wp.Title, wp.Alias);
                if (indexedSameText)
                {
                    if (!clause.NeedsWordBoundary && wp.Title is { Length: > 0 } rawTitle
                        && rawTitle.Contains(clause.RawValue, StringComparison.OrdinalIgnoreCase))
                        return true;
                    if (wp.DisplayNameOverride is { Length: > 0 } displayOverride && clause.Contains(displayOverride))
                        return true;
                    if (wp.WorkshopId is { Length: > 0 } wid && wid.Contains(clause.RawValue, StringComparison.OrdinalIgnoreCase))
                        return true;
                    if (clause.NormalizedValue.Length == 0) return false;
                    if (index!.MatchesText(path!, clause.NormalizedValue, clause.NeedsWordBoundary))
                        return true;
                    if (!clause.NeedsWordBoundary)
                    {
                        if (TextKey.HasCompactPunctuation(wp.Title)
                            && TextKey.ContainsNormalized(wp.Title, clause.NormalizedValue, word: false, skipOrdinalFastCheck: true))
                            return true;
                        if (TextKey.HasCompactPunctuation(wp.Alias)
                            && TextKey.ContainsNormalized(wp.Alias, clause.NormalizedValue, word: false, skipOrdinalFastCheck: false))
                            return true;
                    }
                }
                else
                {
                    if (clause.Contains(wp.Title) || clause.Contains(wp.CustomDisplayName)) return true;
                    if (wp.WorkshopId is { Length: > 0 } wid && wid.Contains(clause.RawValue, StringComparison.OrdinalIgnoreCase)) return true;
                    if (clause.NormalizedValue.Length == 0) return false;
                    if (index is not null && path is not null && index.MatchesText(path, clause.NormalizedValue, clause.NeedsWordBoundary)) return true;
                }
                for (int i = 0; i < ctx.Preferences.Count; i++)
                {
                    string pref = ctx.Preferences[i];
                    if (clause.Contains(pref) || clause.Contains(ctx.PreferenceKey(pref)))
                        return true;
                }
                return false;
            }
            case SearchField.Type:
            {
                var wpType = wp.WallpaperType.AsSpan().Trim();
                if (wpType.IsEmpty) return clause.RawValue == "unknown";
                return wpType.Contains(clause.RawValue, StringComparison.OrdinalIgnoreCase);
            }
            case SearchField.Rating:
                return clause.Rating is { } wanted && MatchesRatingFilter(wp.EffectiveArchiveRating, wanted);
            case SearchField.WorkshopId:
            {
                string id = wp.WorkshopId ?? "";
                return id.Length > 0 && (string.Equals(id, clause.RawValue, StringComparison.OrdinalIgnoreCase)
                    || id.Contains(clause.RawValue, StringComparison.OrdinalIgnoreCase));
            }
            case SearchField.Work:
                return MatchFacet(index, path, FacetKind.Work, clause);
            case SearchField.Character:
                return MatchFacet(index, path, FacetKind.Character, clause);
            case SearchField.Author:
                return MatchFacet(index, path, FacetKind.Author, clause)
                    || clause.Contains(wp.ProjectAuthor);
            case SearchField.Scenery:
                return MatchFacet(index, path, FacetKind.Scenery, clause);
            case SearchField.ObjectElement:
                return MatchObjectFacet(ctx, clause);
            case SearchField.Tag:
                return MatchFacet(index, path, FacetKind.WorkshopTag, clause)
                    || MatchFacet(index, path, FacetKind.Custom, clause)
                    || MatchFacet(index, path, FacetKind.Scenery, clause)
                    || MatchFacet(index, path, FacetKind.ObjectElement, clause)
                    || MatchFacet(index, path, FacetKind.Work, clause)
                    || MatchFacet(index, path, FacetKind.Character, clause);
            case SearchField.Group:
                return MatchesGroup(wp.Groups, clause) || MatchesGroup(ctx.Preferences, clause);
            case SearchField.State:
                return MatchState(clause.RawValue, ctx);
            case SearchField.Size:
            {
                if (clause.SizeBytes is not { } target || ctx.DiskBytes <= 0) return false;
                return clause.SizeOp switch
                {
                    SizeCompareOp.Greater => ctx.DiskBytes > target,
                    SizeCompareOp.GreaterOrEqual => ctx.DiskBytes >= target,
                    SizeCompareOp.Less => ctx.DiskBytes < target,
                    SizeCompareOp.LessOrEqual => ctx.DiskBytes <= target,
                    _ => ctx.DiskBytes >= target
                };
            }
            case SearchField.ColorTone:
                return MatchVisualFacet(ctx, FacetKind.ColorTone, clause);
            case SearchField.Brightness:
                return MatchVisualFacet(ctx, FacetKind.Brightness, clause);
            case SearchField.Complexity:
                return MatchVisualFacet(ctx, FacetKind.Complexity, clause);
            case SearchField.StyleScale:
                return MatchVisualFacet(ctx, FacetKind.StyleScale, clause);
            default:
                return false;
        }
    }

    private static bool MatchesGroup(IReadOnlyList<string>? groups, SearchClause clause)
    {
        if (groups is null) return false;
        for (int i = 0; i < groups.Count; i++)
            if (groups[i].Contains(clause.RawValue, StringComparison.OrdinalIgnoreCase)
                || TextKey.ContainsNormalized(groups[i], clause.NormalizedValue)) return true;
        return false;
    }

    private static bool MatchVisualFacet(in WallpaperSearchContext ctx, FacetKind kind, SearchClause clause)
    {
        if (ctx.VisualStyle is { } style && style.MatchesFacet(kind, clause.RawValue, clause.NormalizedValue))
            return true;
        return MatchFacet(ctx.Index, ctx.Wallpaper.ProjectJsonPath, kind, clause);
    }

    private static bool MatchObjectFacet(in WallpaperSearchContext ctx, SearchClause clause)
    {
        // When ClassificationIndex is present, rely on it so manual overrides (additions & removals) are respected.
        if (ctx.Index is not null && ctx.Wallpaper.ProjectJsonPath is not null)
            return MatchFacet(ctx.Index, ctx.Wallpaper.ProjectJsonPath, FacetKind.ObjectElement, clause);
        return ctx.VisualObject is { } obj && obj.MatchesQuery(clause.RawValue, clause.NormalizedValue);
    }

    private static bool MatchFacet(ClassificationIndex? index, string? path, FacetKind kind, SearchClause clause)
    {
        if (index is null || path is null) return false;
        var tags = index.SearchTags(path);
        foreach (var tag in tags)
        {
            if (tag.Key.Kind != kind || tag.Key.Id.Length == 0) continue;
            if (clause.Contains(tag.Name) || clause.Contains(tag.Key.Id)) return true;
            if (clause.NormalizedValue.Length > 0 && tag.SearchAliases is { Count: > 0 } aliases)
            {
                for (int i = 0; i < aliases.Count; i++)
                    if (clause.Contains(aliases[i])) return true;
            }
        }
        return false;
    }

    private static bool MatchesRatingFilter(ArchiveRating actual, ArchiveRating wanted) =>
        RatingLabels.IsWeNative && wanted == ArchiveRating.Adult
            ? actual is ArchiveRating.Nsfw or ArchiveRating.Adult
            : actual == wanted;

    private static bool MatchState(string raw, in WallpaperSearchContext ctx)
    {
        return raw switch
        {
            "fav" or "favorite" or "favorites" or "收藏" or "已收藏" =>
                ctx.Wallpaper.IsFavorite || ctx.IsWorkshopFavorite,
            "unclassified" or "unknown" or "nowork" or "未分类" or "未归类" or "待确认" =>
                ctx.Index is null || ctx.Wallpaper.ProjectJsonPath is not { Length: > 0 } p
                || !ctx.Index.HasWork(p),
            "missing-char" or "missingchar" or "nochar" or "缺角色" =>
                ctx.Index is not null && ctx.Wallpaper.ProjectJsonPath is { Length: > 0 } p2
                && ctx.Index.IsMissingCharacter(p2, null),
            "manual" or "edited" or "override" or "手动" or "手动改过" =>
                ctx.HasManualOverride,
            "approved" or "trophy" or "精选" =>
                ctx.IsApproved,
            "r18" or "r-18" or "mature" or "adult" or "成人" or "成人级" or "限制级" =>
                MatchesRatingFilter(ctx.Wallpaper.EffectiveArchiveRating, ArchiveRating.Adult),
            "nsfw" or "大尺度" =>
                ctx.Wallpaper.EffectiveArchiveRating == ArchiveRating.Nsfw,
            "mild" or "pg13" or "pg-13" or "r15" or "r-15" or "questionable" or "家长指导" or "家长指导级" or "轻度" =>
                ctx.Wallpaper.EffectiveArchiveRating == ArchiveRating.Mild,
            "rating-edited" or "rating-refined" or "已修正分级" or "分级已修正" =>
                ctx.Wallpaper.IsRatingRefined,
            "g" or "everyone" or "safe" or "大众" or "大众级" or "全年龄" =>
                ctx.Wallpaper.EffectiveArchiveRating == ArchiveRating.Safe,
            "cached" or "themecache" or "已缓存" or "主题缓存" =>
                ctx.HasThemeCache,
            "themed" or "themeoverride" or "已调主题" or "自定义主题" =>
                ctx.HasThemeOverride,
            _ => false
        };
    }

    private static bool TryParseClause(string token, out SearchClause clause)
    {
        clause = default!;
        if (string.IsNullOrWhiteSpace(token)) return false;

        bool negated = false;
        string work = SearchSyntax.NormalizeTokenOperators(token);
        if (SearchSyntax.IsNegative(work))
        {
            negated = true;
            work = work[1..];
        }

        // Direct Steam Workshop URL paste
        var urlMatch = WorkshopUrlRegex.Match(work);
        if (urlMatch.Success)
        {
            string id = urlMatch.Groups[1].Value;
            clause = new SearchClause(negated, SearchField.WorkshopId, id, TextKey.Normalize(id));
            return true;
        }

        int colon = work.IndexOfAny([':', '：']);
        if (colon > 0 && colon < work.Length - 1)
        {
            string prefix = work[..colon].Trim().ToLowerInvariant();
            string value = work[(colon + 1)..].Trim();
            if (value.Length > 0 && TryMapField(prefix, out var field))
            {
                if (field == SearchField.Size)
                {
                    if (TryParseSize(value, out long bytes, out var op))
                    {
                        clause = new SearchClause(negated, SearchField.Size, value, "", bytes, op);
                        return true;
                    }
                    return false;
                }
                if (field == SearchField.Type) value = NormalizeTypeAlias(value);
                if (field == SearchField.State) value = value.ToLowerInvariant();
                clause = new SearchClause(negated, field, value, TextKey.Normalize(value));
                return true;
            }
        }

        // Shorthand exclusions / quick rating/type tokens when negated like -r18 / -video
        if (negated)
        {
            string lower = work.ToLowerInvariant();
            if (WallpaperContentRatings.ParseArchiveRatingAlias(lower) is { } parsedRating
                && parsedRating != ArchiveRating.Unknown)
            {
                clause = new SearchClause(true, SearchField.Rating, lower, lower);
                return true;
            }
            if (lower is "video" or "scene" or "web" or "application" or "preset")
            {
                clause = new SearchClause(true, SearchField.Type, lower, lower);
                return true;
            }
        }

        clause = new SearchClause(negated, SearchField.Any, work, TextKey.Normalize(work));
        return true;
    }

    internal static bool IsKnownFieldPrefix(string? prefix) =>
        !string.IsNullOrWhiteSpace(prefix) && TryMapField(prefix.Trim().ToLowerInvariant(), out _);

    private static bool TryMapField(string prefix, out SearchField field)
    {
        field = prefix switch
        {
            "type" or "类型" => SearchField.Type,
            "rating" or "age" or "分级" => SearchField.Rating,
            "work" or "作品" => SearchField.Work,
            "char" or "character" or "角色" => SearchField.Character,
            "author" or "creator" or "作者" => SearchField.Author,
            "scenery" or "景色" => SearchField.Scenery,
            "obj" or "object" or "objects" or "element" or "elements" or "物体" or "元素" or "物体元素" => SearchField.ObjectElement,
            "tag" or "标签" => SearchField.Tag,
            "group" or "分组" => SearchField.Group,
            "id" or "wid" or "工坊" => SearchField.WorkshopId,
            "is" or "has" or "state" or "状态" => SearchField.State,
            "size" or "大小" => SearchField.Size,
            "tone" or "color" or "colortone" or "色调" or "颜色" => SearchField.ColorTone,
            "brightness" or "luma" or "light" or "明暗" or "亮度" => SearchField.Brightness,
            "complexity" or "detail" or "繁简" or "复杂度" or "细节" => SearchField.Complexity,
            "style" or "scale" or "stylescale" or "场面" or "风格" or "画风" => SearchField.StyleScale,
            _ => SearchField.Any
        };
        return field != SearchField.Any;
    }

    private static string NormalizeTypeAlias(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "video" or "视频" => "video",
        "scene" or "场景" => "scene",
        "web" or "网页" => "web",
        "app" or "application" or "应用" => "application",
        "preset" or "预设" => "preset",
        "image" or "图片" => "image",
        "unknown" or "未知" => "unknown",
        var other => other
    };

    private static bool TryParseSize(string value, out long bytes, out SizeCompareOp op)
    {
        bytes = 0;
        op = SizeCompareOp.None;
        var m = SizeSpecRegex.Match(value.Trim());
        if (!m.Success) return false;
        op = m.Groups[1].Value switch
        {
            ">" => SizeCompareOp.Greater,
            ">=" => SizeCompareOp.GreaterOrEqual,
            "<" => SizeCompareOp.Less,
            "<=" => SizeCompareOp.LessOrEqual,
            _ => SizeCompareOp.GreaterOrEqual
        };
        if (!double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double num) || num < 0)
            return false;
        double mult = m.Groups[3].Value.ToLowerInvariant() switch
        {
            "g" or "gb" => 1024d * 1024d * 1024d,
            "m" or "mb" or "" => 1024d * 1024d,
            "k" or "kb" => 1024d,
            "b" => 1d,
            _ => 1024d * 1024d
        };
        double total = num * mult;
        if (double.IsNaN(total) || double.IsInfinity(total) || total > long.MaxValue) return false;
        bytes = (long)total;
        return true;
    }

    public static string ToggleSyntaxToken(string currentText, string token)
    {
        string normalizedToken = token?.Trim() ?? "";
        string trimmed = currentText?.Trim() ?? "";
        if (normalizedToken.Length == 0) return trimmed;

        var parts = trimmed.Length == 0
            ? new List<string>()
            : trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToList();

        if (normalizedToken.EndsWith(':') || normalizedToken.EndsWith('：'))
        {
            if (parts.Count > 0 && string.Equals(parts[^1], normalizedToken, StringComparison.OrdinalIgnoreCase))
                return string.Join(" ", parts);
            parts.Add(normalizedToken);
            return string.Join(" ", parts);
        }

        int removed = parts.RemoveAll(p => string.Equals(p, normalizedToken, StringComparison.OrdinalIgnoreCase));
        if (removed == 0)
            parts.Add(normalizedToken);

        return string.Join(" ", parts);
    }
}
