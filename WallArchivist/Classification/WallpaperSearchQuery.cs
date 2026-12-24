using System.Globalization;
using System.Text;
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
    Mood,
    StyleScale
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
    SizeCompareOp SizeOp = SizeCompareOp.None);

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
    VisualStyleEntry? VisualStyle = null);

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

    private WallpaperSearchQuery(IReadOnlyList<SearchClause> clauses)
    {
        Clauses = clauses;
        for (int i = 0; i < clauses.Count; i++)
        {
            var field = clauses[i].Field;
            if (field is SearchField.ColorTone or SearchField.Brightness or SearchField.Complexity
                or SearchField.Mood or SearchField.StyleScale)
            {
                UsesVisualStyle = true;
                continue;
            }
            if (field != SearchField.State) continue;
            string v = clauses[i].RawValue.Trim().ToLowerInvariant();
            if (v is "cached" or "themecache" or "已缓存" or "主题缓存" or "themed" or "themeoverride" or "已调主题" or "自定义主题")
                NeedsThemeState = true;
        }
    }

    public static WallpaperSearchQuery Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Empty;

        var tokens = Tokenize(raw);
        if (tokens.Count == 0) return Empty;

        var clauses = new List<SearchClause>(tokens.Count);
        foreach (string token in tokens)
        {
            if (TryParseClause(token, out var clause))
                clauses.Add(clause);
        }
        return clauses.Count == 0 ? Empty : new WallpaperSearchQuery(clauses);
    }

    public bool Matches(in WallpaperSearchContext ctx)
    {
        foreach (var clause in Clauses)
        {
            bool hit = MatchClause(clause, ctx);
            if (clause.Negated ? hit : !hit) return false;
        }
        return true;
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
                if (wp.Title?.Contains(clause.RawValue, StringComparison.OrdinalIgnoreCase) == true) return true;
                if (wp.CustomDisplayName?.Contains(clause.RawValue, StringComparison.OrdinalIgnoreCase) == true) return true;
                if (wp.WorkshopId is { Length: > 0 } wid && wid.Contains(clause.RawValue, StringComparison.OrdinalIgnoreCase)) return true;
                if (clause.NormalizedValue.Length == 0) return false;
                if (index is not null && path is not null && index.Matches(path, [], clause.NormalizedValue)) return true;
                if (TextKey.Normalize(wp.CustomDisplayName).Contains(clause.NormalizedValue, StringComparison.Ordinal)) return true;
                foreach (var pref in ctx.Preferences)
                {
                    if (TextKey.Normalize(pref).Contains(clause.NormalizedValue, StringComparison.Ordinal)
                        || ctx.PreferenceKey(pref).Contains(clause.NormalizedValue, StringComparison.Ordinal))
                        return true;
                }
                return false;
            }
            case SearchField.Type:
            {
                string canonical = NormalizeTypeAlias(clause.RawValue);
                string wpType = (wp.WallpaperType ?? "").Trim().ToLowerInvariant();
                if (wpType.Length == 0) return canonical == "unknown";
                return wpType == canonical || wpType.Contains(canonical, StringComparison.OrdinalIgnoreCase);
            }
            case SearchField.Rating:
            {
                var wanted = ParseRatingAlias(clause.RawValue);
                return wanted is not null && wp.EffectiveRating == wanted.Value;
            }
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
                    || (wp.ProjectAuthor?.Contains(clause.RawValue, StringComparison.OrdinalIgnoreCase) == true);
            case SearchField.Scenery:
                return MatchFacet(index, path, FacetKind.Scenery, clause);
            case SearchField.Tag:
                return MatchFacet(index, path, FacetKind.WorkshopTag, clause)
                    || MatchFacet(index, path, FacetKind.Custom, clause)
                    || MatchFacet(index, path, FacetKind.Scenery, clause)
                    || MatchFacet(index, path, FacetKind.Work, clause)
                    || MatchFacet(index, path, FacetKind.Character, clause);
            case SearchField.Group:
            {
                if (wp.Groups is { Count: > 0 } groups
                    && groups.Any(g => g.Contains(clause.RawValue, StringComparison.OrdinalIgnoreCase)
                        || (clause.NormalizedValue.Length > 0 && TextKey.Normalize(g).Contains(clause.NormalizedValue, StringComparison.Ordinal))))
                    return true;
                return ctx.Preferences.Any(p => p.Contains(clause.RawValue, StringComparison.OrdinalIgnoreCase)
                    || (clause.NormalizedValue.Length > 0 && TextKey.Normalize(p).Contains(clause.NormalizedValue, StringComparison.Ordinal)));
            }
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
            case SearchField.Mood:
                return MatchVisualFacet(ctx, FacetKind.Mood, clause);
            case SearchField.StyleScale:
                return MatchVisualFacet(ctx, FacetKind.StyleScale, clause);
            default:
                return false;
        }
    }

    private static bool MatchVisualFacet(in WallpaperSearchContext ctx, FacetKind kind, SearchClause clause)
    {
        if (ctx.VisualStyle is { } style && style.MatchesFacet(kind, clause.RawValue, clause.NormalizedValue))
            return true;
        return MatchFacet(ctx.Index, ctx.Wallpaper.ProjectJsonPath, kind, clause);
    }

    private static bool MatchFacet(ClassificationIndex? index, string? path, FacetKind kind, SearchClause clause)
    {
        if (index is null || path is null) return false;
        var tags = index.GetTags(path);
        foreach (var tag in tags)
        {
            if (tag.Key.Kind != kind || tag.Key.Id.Length == 0) continue;
            if (tag.Name.Contains(clause.RawValue, StringComparison.OrdinalIgnoreCase)
                || tag.Key.Id.Contains(clause.RawValue, StringComparison.OrdinalIgnoreCase))
                return true;
            if (clause.NormalizedValue.Length > 0)
            {
                if (TextKey.Normalize(tag.Name).Contains(clause.NormalizedValue, StringComparison.Ordinal))
                    return true;
                if (tag.SearchAliases is { Count: > 0 })
                {
                    foreach (var alias in tag.SearchAliases)
                    {
                        if (alias.Contains(clause.NormalizedValue, StringComparison.Ordinal))
                            return true;
                    }
                }
            }
        }
        return false;
    }

    private static bool MatchState(string raw, in WallpaperSearchContext ctx)
    {
        string key = raw.Trim().ToLowerInvariant();
        return key switch
        {
            "fav" or "favorite" or "favorites" or "收藏" or "已收藏" =>
                ctx.Wallpaper.IsFavorite || ctx.IsWorkshopFavorite,
            "unclassified" or "unknown" or "nowork" or "未分类" or "未归类" or "待确认" =>
                ctx.Index is null || ctx.Wallpaper.ProjectJsonPath is not { Length: > 0 } p
                || !ctx.Index.GetTags(p).Any(t => t.Key.Kind == FacetKind.Work && t.Key.Id.Length > 0),
            "missing-char" or "missingchar" or "nochar" or "缺角色" =>
                ctx.Index is not null && ctx.Wallpaper.ProjectJsonPath is { Length: > 0 } p2
                && ctx.Index.IsMissingCharacter(p2, null),
            "manual" or "edited" or "override" or "手动" or "手动改过" =>
                ctx.HasManualOverride,
            "approved" or "trophy" or "精选" =>
                ctx.IsApproved,
            "r18" or "mature" or "nsfw" or "成人" =>
                ctx.Wallpaper.EffectiveRating == WallpaperContentRating.Mature,
            "g" or "everyone" or "safe" or "大众" =>
                ctx.Wallpaper.EffectiveRating == WallpaperContentRating.Everyone,
            "cached" or "themecache" or "已缓存" or "主题缓存" =>
                ctx.HasThemeCache,
            "themed" or "themeoverride" or "已调主题" or "自定义主题" =>
                ctx.HasThemeOverride,
            _ => false
        };
    }

    private static List<string> Tokenize(string raw)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        bool inQuotes = false;

        for (int i = 0; i < raw.Length; i++)
        {
            char ch = raw[i];
            if (ch == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }
            if (!inQuotes && char.IsWhiteSpace(ch))
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }
                continue;
            }
            current.Append(ch);
        }
        if (current.Length > 0) tokens.Add(current.ToString());
        return tokens;
    }

    private static bool TryParseClause(string token, out SearchClause clause)
    {
        clause = default!;
        if (string.IsNullOrWhiteSpace(token)) return false;

        bool negated = false;
        string work = token;
        if (work.Length > 1 && work[0] == '-')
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
                clause = new SearchClause(negated, field, value, TextKey.Normalize(value));
                return true;
            }
        }

        // Shorthand exclusions / quick rating/type tokens when negated like -r18 / -video
        if (negated)
        {
            string lower = work.ToLowerInvariant();
            if (lower is "r18" or "mature" or "nsfw" or "pg13" or "questionable")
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
            "tag" or "标签" => SearchField.Tag,
            "group" or "分组" => SearchField.Group,
            "id" or "wid" or "工坊" => SearchField.WorkshopId,
            "is" or "has" or "状态" => SearchField.State,
            "size" or "大小" => SearchField.Size,
            "tone" or "color" or "colortone" or "色调" or "颜色" => SearchField.ColorTone,
            "brightness" or "luma" or "light" or "明暗" or "亮度" => SearchField.Brightness,
            "complexity" or "detail" or "繁简" or "复杂度" or "细节" => SearchField.Complexity,
            "mood" or "vibe" or "氛围" or "情绪" or "感觉" => SearchField.Mood,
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

    private static WallpaperContentRating? ParseRatingAlias(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "g" or "everyone" or "safe" or "大众" or "大众级" => WallpaperContentRating.Everyone,
        "pg13" or "pg-13" or "questionable" or "家长指导" => WallpaperContentRating.Questionable,
        "r18" or "r-18" or "mature" or "nsfw" or "成人" or "限制级" => WallpaperContentRating.Mature,
        "unknown" or "未知" => WallpaperContentRating.Unknown,
        _ => null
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
