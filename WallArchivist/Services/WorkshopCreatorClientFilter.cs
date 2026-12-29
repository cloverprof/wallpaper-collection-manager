using System;
using System.Collections.Generic;
using WallArchivist.Classification;

namespace WallArchivist.Services;

/// <summary>
/// Fast zero-LINQ, zero-regex client-side filter for creator listings (§3.4).
/// Normalizes each item's title, tags, and short description once per page off the UI thread,
/// and evaluates rating, keyword/alias/work-character OR terms, -excluded terms, types,
/// resolutions, include/exclude tags, dates, and file sizes.
/// </summary>
internal static class WorkshopCreatorClientFilter
{
    public sealed class CompiledFilter
    {
        public WallpaperRatingFilter RatingFilter { get; }
        public string[] NormalizedMatchTerms { get; }
        public string[] NormalizedExcludedTerms { get; }
        public string[] WallpaperTypes { get; }
        public string[] RequiredTags { get; }
        public string[] ExcludedTags { get; }
        public WorkshopResolutionFilter? Resolution { get; }
        public WorkshopFileSizeFilter? FileSize { get; }
        public WorkshopDateRange? CreatedRange { get; }
        public WorkshopDateRange? UpdatedRange { get; }
        public bool VerifyMatchTerms { get; }

        public CompiledFilter(
            WorkshopSearchQuery query,
            IReadOnlyList<string>? clientMatchTerms,
            bool verifyMatchTerms)
        {
            RatingFilter = query.RatingFilter;
            VerifyMatchTerms = verifyMatchTerms;
            NormalizedMatchTerms = NormalizeDistinct(clientMatchTerms);
            NormalizedExcludedTerms = NormalizeDistinct(query.ExcludedTerms);
            WallpaperTypes = TrimDistinct(query.WallpaperTypes);
            RequiredTags = TrimDistinct(query.RequiredTags);
            ExcludedTags = TrimDistinct(query.ExcludedTags);
            Resolution = query.Resolution is { IsEmpty: false } r ? r : null;
            FileSize = query.FileSize is { IsRestricted: true } fs ? fs : null;
            CreatedRange = query.CreatedRange is { IsRestricted: true } cr ? cr : null;
            UpdatedRange = query.UpdatedRange is { IsRestricted: true } ur ? ur : null;
        }
    }

    public static CompiledFilter Compile(
        WorkshopSearchQuery query,
        IReadOnlyList<string>? clientMatchTerms,
        bool verifyMatchTerms)
    {
        ArgumentNullException.ThrowIfNull(query);
        return new CompiledFilter(query, clientMatchTerms, verifyMatchTerms);
    }

    public static List<WorkshopBrowseItem> FilterPage(
        IReadOnlyList<WorkshopBrowseItem> items,
        CompiledFilter filter)
    {
        int count = items.Count;
        var matched = new List<WorkshopBrowseItem>(count);
        if (count == 0) return matched;

        bool needNormalizedHaystack =
            (filter.VerifyMatchTerms && filter.NormalizedMatchTerms.Length > 0)
            || filter.NormalizedExcludedTerms.Length > 0;

        string[]? haystacks = needNormalizedHaystack ? BuildNormalizedHaystacks(items) : null;

        for (int i = 0; i < count; i++)
        {
            var bi = items[i];
            var item = bi.Item;

            // Rating is ALWAYS enforced client-side.
            if (!filter.RatingFilter.Allows(item.Rating))
                continue;

            if (filter.FileSize is not null && item.FileSizeBytes > 0 && !filter.FileSize.Matches(item.FileSizeBytes))
                continue;

            if (filter.CreatedRange is not null && !filter.CreatedRange.Matches(item.CreatedUnix))
                continue;

            if (filter.UpdatedRange is not null && !filter.UpdatedRange.Matches(item.UpdatedUnix))
                continue;

            if (filter.WallpaperTypes.Length > 0 && !MatchesAnyType(item, filter.WallpaperTypes))
                continue;

            if (filter.Resolution is not null && !MatchesResolution(item, filter.Resolution))
                continue;

            if (filter.RequiredTags.Length > 0 && !MatchesAllTags(item.Tags, filter.RequiredTags))
                continue;

            if (filter.ExcludedTags.Length > 0 && MatchesAnyTag(item.Tags, filter.ExcludedTags))
                continue;

            if (haystacks is not null)
            {
                string haystack = haystacks[i];
                if (filter.NormalizedExcludedTerms.Length > 0 && ContainsAnyTerm(haystack, filter.NormalizedExcludedTerms))
                    continue;

                if (filter.VerifyMatchTerms && filter.NormalizedMatchTerms.Length > 0
                    && !ContainsAnyTerm(haystack, filter.NormalizedMatchTerms))
                {
                    continue;
                }
            }

            matched.Add(bi);
        }

        return matched;
    }

    private static string[] BuildNormalizedHaystacks(IReadOnlyList<WorkshopBrowseItem> items)
    {
        var result = new string[items.Count];
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i].Item;
            string title = item.Title ?? "";
            string desc = item.CleanDescription ?? "";
            string tagsJoined = item.Tags is { Length: > 0 } ? string.Join(' ', item.Tags) : "";
            string combined = tagsJoined.Length > 0
                ? (desc.Length > 0 ? $"{title} {tagsJoined} {desc}" : $"{title} {tagsJoined}")
                : (desc.Length > 0 ? $"{title} {desc}" : title);
            result[i] = TextKey.Normalize(combined);
        }
        return result;
    }

    private static bool ContainsAnyTerm(string normalizedHaystack, string[] normalizedTerms)
    {
        if (normalizedHaystack.Length == 0) return false;
        for (int i = 0; i < normalizedTerms.Length; i++)
        {
            if (normalizedHaystack.Contains(normalizedTerms[i], StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static bool MatchesAnyType(WorkshopRemoteItem item, string[] types)
    {
        string? wt = item.WallpaperType;
        for (int i = 0; i < types.Length; i++)
        {
            string wanted = types[i];
            if (!string.IsNullOrWhiteSpace(wt) && string.Equals(wt, wanted, StringComparison.OrdinalIgnoreCase))
                return true;
            if (HasTag(item.Tags, wanted))
                return true;
        }
        return false;
    }

    private static bool MatchesResolution(WorkshopRemoteItem item, WorkshopResolutionFilter res)
    {
        bool anyConstraint = false;
        if (res.Tags.Count > 0)
        {
            anyConstraint = true;
            for (int i = 0; i < res.Tags.Count; i++)
            {
                string tag = res.Tags[i];
                if (!string.IsNullOrWhiteSpace(item.Resolution) && string.Equals(item.Resolution, tag, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (HasTag(item.Tags, tag))
                    return true;
            }
        }
        if (res.IncludeDynamic)
        {
            anyConstraint = true;
            if (HasTag(item.Tags, "Dynamic resolution")) return true;
        }
        if (res.IncludeMultiMonitor)
        {
            anyConstraint = true;
            if (HasTag(item.Tags, "Dual Monitor") || HasTag(item.Tags, "Triple Monitor") || HasTag(item.Tags, "Multi Monitor"))
                return true;
        }
        if (res.IncludePortrait)
        {
            anyConstraint = true;
            if (HasTag(item.Tags, "Portrait")) return true;
        }
        return !anyConstraint;
    }

    private static bool MatchesAllTags(string[]? itemTags, string[] required)
    {
        for (int i = 0; i < required.Length; i++)
        {
            if (!HasTag(itemTags, required[i]))
                return false;
        }
        return true;
    }

    private static bool MatchesAnyTag(string[]? itemTags, string[] excluded)
    {
        for (int i = 0; i < excluded.Length; i++)
        {
            if (HasTag(itemTags, excluded[i]))
                return true;
        }
        return false;
    }

    private static bool HasTag(string[]? tags, string target)
    {
        if (tags is null || tags.Length == 0) return false;
        for (int i = 0; i < tags.Length; i++)
        {
            if (string.Equals(tags[i], target, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string[] NormalizeDistinct(IReadOnlyList<string>? rawTerms)
    {
        if (rawTerms is null || rawTerms.Count == 0) return [];
        var list = new List<string>(rawTerms.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < rawTerms.Count; i++)
        {
            string norm = TextKey.Normalize(rawTerms[i]);
            if (norm.Length > 0 && seen.Add(norm))
                list.Add(norm);
        }
        return list.ToArray();
    }

    private static string[] TrimDistinct(IReadOnlyList<string>? rawValues)
    {
        if (rawValues is null || rawValues.Count == 0) return [];
        var list = new List<string>(rawValues.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < rawValues.Count; i++)
        {
            string trimmed = (rawValues[i] ?? "").Trim();
            if (trimmed.Length > 0 && seen.Add(trimmed))
                list.Add(trimmed);
        }
        return list.ToArray();
    }
}
