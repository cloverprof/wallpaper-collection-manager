using System.Globalization;
using System.IO;
using WallArchivist.Classification;

namespace WallArchivist.Services;

internal enum SimilarGroupMatchSummary
{
    FullFrame = 0,
    CroppedOrFramed = 1,
    Mixed = 2
}

internal sealed record SimilarMemberSnapshot(
    string Key,
    ulong WorkshopId,
    string DisplayName,
    string? WallpaperType,
    ArchiveRating Rating,
    int PreviewWidth,
    int PreviewHeight,
    long DiskBytes,
    uint LocalModifiedUnix,
    string CategorySummary,
    string[] References,
    bool IsFavorite,
    bool IsApproved,
    string? ProjectJsonPath,
    string? PreviewPath);

internal sealed record SimilarGroupDiffFlags(
    bool SizeDiff,
    bool TypeDiff,
    bool RatingDiff,
    bool ResolutionDiff,
    bool ModifiedDiff,
    bool CategoryDiff)
{
    internal bool Any => SizeDiff || TypeDiff || RatingDiff || ResolutionDiff || ModifiedDiff || CategoryDiff;
}

internal sealed record SimilarMemberMetrics(
    bool IsLargestSize,
    bool IsSmallestSize,
    bool IsHighestResolution,
    bool IsLowestResolution,
    bool IsNewestModified,
    bool IsOldestModified,
    int OtherUnsubscribableCount,
    long EstimatedBytesSavedIfKeepThis);

internal sealed record SimilarGroupComparison(
    SimilarGroupDiffFlags Diffs,
    SimilarMemberMetrics[] Members);

internal sealed record SimilarKeepOnlyPlan(
    SimilarMemberSnapshot KeepMember,
    SimilarMemberSnapshot[] ToUnsubscribe,
    int SkippedLocalCount,
    string[] ReferencedWarnings,
    long EstimatedBytesFreed)
{
    internal bool CanExecute => ToUnsubscribe.Length > 0;
}

internal sealed record SimilarGroupState<TMember>(
    List<TMember> Members,
    SimilarGroupMatchSummary MatchSummary);

internal sealed record SimilarPruneResult(
    int RemovedMembers,
    int RemovedGroups,
    int NextIndex);

internal static class SimilarWallpaperCompareModel
{
    internal static SimilarGroupComparison Analyze(IReadOnlyList<SimilarMemberSnapshot> members)
    {
        if (members.Count == 0)
        {
            return new SimilarGroupComparison(
                new SimilarGroupDiffFlags(false, false, false, false, false, false),
                []);
        }

        // Size min/max: only badge/diff when >= 2 distinct displayed sizes exist (suppresses false
        // 最大/最小 when two cards round to the exact same formatted string such as "15.7 MB").
        long minSize = long.MaxValue;
        long maxSize = long.MinValue;
        string minSizeFormatted = "";
        string maxSizeFormatted = "";
        var distinctFormattedSizes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in members)
        {
            if (m.DiskBytes > 0)
            {
                string formatted = MetricFormat.Size(m.DiskBytes).FullText;
                distinctFormattedSizes.Add(formatted);
                if (m.DiskBytes < minSize)
                {
                    minSize = m.DiskBytes;
                    minSizeFormatted = formatted;
                }
                if (m.DiskBytes > maxSize)
                {
                    maxSize = m.DiskBytes;
                    maxSizeFormatted = formatted;
                }
            }
        }
        bool hasSizeMinMax = distinctFormattedSizes.Count >= 2
            && !string.Equals(minSizeFormatted, maxSizeFormatted, StringComparison.Ordinal);
        bool hasUnknownSize = members.Any(m => m.DiskBytes <= 0);
        bool sizeDiff = hasSizeMinMax || (distinctFormattedSizes.Count == 1 && hasUnknownSize);

        // Resolution min/max: compare pixel area when >= 2 distinct known dimensions exist.
        long minPixels = long.MaxValue;
        long maxPixels = long.MinValue;
        var distinctAreas = new HashSet<long>();
        var distinctDims = new HashSet<(int W, int H)>();
        foreach (var m in members)
        {
            if (m.PreviewWidth > 0 && m.PreviewHeight > 0)
            {
                long area = (long)m.PreviewWidth * m.PreviewHeight;
                distinctAreas.Add(area);
                distinctDims.Add((m.PreviewWidth, m.PreviewHeight));
                if (area < minPixels) minPixels = area;
                if (area > maxPixels) maxPixels = area;
            }
        }
        bool hasResMinMax = distinctAreas.Count >= 2;
        bool hasUnknownRes = members.Any(m => m.PreviewWidth <= 0 || m.PreviewHeight <= 0);
        bool resolutionDiff = distinctDims.Count >= 2 || (distinctDims.Count == 1 && hasUnknownRes);

        // Modified timestamp min/max: only badge when >= 2 distinct displayed calendar dates exist
        // (prevents false 较新 badge when both cards display the same "yyyy-MM-dd" date).
        uint minModified = uint.MaxValue;
        uint maxModified = 0;
        string minDateFormatted = "";
        string maxDateFormatted = "";
        var distinctDates = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in members)
        {
            if (m.LocalModifiedUnix > 0)
            {
                string formattedDate = FormatModifiedDate(m.LocalModifiedUnix);
                if (formattedDate.Length > 0)
                    distinctDates.Add(formattedDate);
                if (m.LocalModifiedUnix < minModified)
                {
                    minModified = m.LocalModifiedUnix;
                    minDateFormatted = formattedDate;
                }
                if (m.LocalModifiedUnix > maxModified)
                {
                    maxModified = m.LocalModifiedUnix;
                    maxDateFormatted = formattedDate;
                }
            }
        }
        bool hasModMinMax = distinctDates.Count >= 2
            && !string.Equals(minDateFormatted, maxDateFormatted, StringComparison.Ordinal);
        bool hasUnknownMod = members.Any(m => m.LocalModifiedUnix == 0);
        bool modifiedDiff = distinctDates.Count >= 2 || (distinctDates.Count == 1 && hasUnknownMod);

        // Categorical diffs across type, rating, and category/归属.
        bool typeDiff = members
            .Select(m => (m.WallpaperType ?? "").Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .Count() >= 2;
        bool ratingDiff = members
            .Select(m => m.Rating)
            .Distinct()
            .Count() >= 2;
        bool categoryDiff = members
            .Select(m => (m.CategorySummary ?? "").Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count() >= 2;

        var diffs = new SimilarGroupDiffFlags(
            SizeDiff: sizeDiff,
            TypeDiff: typeDiff,
            RatingDiff: ratingDiff,
            ResolutionDiff: resolutionDiff,
            ModifiedDiff: modifiedDiff,
            CategoryDiff: categoryDiff);

        var metrics = new SimilarMemberMetrics[members.Count];
        for (int i = 0; i < members.Count; i++)
        {
            var m = members[i];
            long area = (m.PreviewWidth > 0 && m.PreviewHeight > 0)
                ? (long)m.PreviewWidth * m.PreviewHeight
                : 0;
            string memberSizeFormatted = m.DiskBytes > 0 ? MetricFormat.Size(m.DiskBytes).FullText : "";
            string memberDateFormatted = m.LocalModifiedUnix > 0 ? FormatModifiedDate(m.LocalModifiedUnix) : "";
            var plan = BuildKeepOnlyPlan(members, i);

            metrics[i] = new SimilarMemberMetrics(
                IsLargestSize: hasSizeMinMax && string.Equals(memberSizeFormatted, maxSizeFormatted, StringComparison.Ordinal),
                IsSmallestSize: hasSizeMinMax && string.Equals(memberSizeFormatted, minSizeFormatted, StringComparison.Ordinal),
                IsHighestResolution: hasResMinMax && area == maxPixels,
                IsLowestResolution: hasResMinMax && area == minPixels,
                IsNewestModified: hasModMinMax && string.Equals(memberDateFormatted, maxDateFormatted, StringComparison.Ordinal),
                IsOldestModified: hasModMinMax && string.Equals(memberDateFormatted, minDateFormatted, StringComparison.Ordinal),
                OtherUnsubscribableCount: plan.ToUnsubscribe.Length,
                EstimatedBytesSavedIfKeepThis: plan.EstimatedBytesFreed);
        }

        return new SimilarGroupComparison(diffs, metrics);
    }

    internal static SimilarKeepOnlyPlan BuildKeepOnlyPlan(IReadOnlyList<SimilarMemberSnapshot> members, int keepIndex)
    {
        if (keepIndex < 0 || keepIndex >= members.Count)
            throw new ArgumentOutOfRangeException(nameof(keepIndex));

        var keep = members[keepIndex];
        var toUnsubscribe = new List<SimilarMemberSnapshot>();
        var seenIds = new HashSet<ulong>();
        var warnings = new List<string>();
        var seenWarnings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int skippedLocal = 0;
        long bytesFreed = 0;

        for (int i = 0; i < members.Count; i++)
        {
            if (i == keepIndex) continue;
            var candidate = members[i];

            // Never unsubscribe a duplicate pointing to the exact same project path or Workshop ID as the kept item.
            if (SameItem(keep, candidate))
                continue;

            if (candidate.WorkshopId == 0)
            {
                skippedLocal++;
                continue;
            }

            if (!seenIds.Add(candidate.WorkshopId))
                continue;

            toUnsubscribe.Add(candidate);
            if (candidate.DiskBytes > 0)
                bytesFreed += candidate.DiskBytes;

            foreach (string reference in candidate.References)
            {
                if (!string.IsNullOrWhiteSpace(reference) && seenWarnings.Add(reference))
                    warnings.Add(reference);
            }
        }

        return new SimilarKeepOnlyPlan(
            KeepMember: keep,
            ToUnsubscribe: toUnsubscribe.ToArray(),
            SkippedLocalCount: skippedLocal,
            ReferencedWarnings: warnings.ToArray(),
            EstimatedBytesFreed: bytesFreed);
    }

    internal static SimilarPruneResult PruneRemoved<TMember>(
        List<SimilarGroupState<TMember>> groups,
        Func<TMember, string?> pathSelector,
        Func<TMember, ulong> workshopIdSelector,
        IReadOnlySet<string> removedPaths,
        IReadOnlySet<ulong> removedWorkshopIds,
        int currentIndex)
    {
        int removedMembers = 0;
        foreach (var group in groups)
        {
            removedMembers += group.Members.RemoveAll(item =>
            {
                string? path = pathSelector(item);
                if (!string.IsNullOrWhiteSpace(path) && removedPaths.Contains(path))
                    return true;
                ulong id = workshopIdSelector(item);
                return id != 0 && removedWorkshopIds.Contains(id);
            });
        }

        int removedGroups = groups.RemoveAll(group => group.Members.Count < 2);
        int nextIndex = groups.Count == 0 ? 0 : Math.Clamp(currentIndex, 0, groups.Count - 1);
        return new SimilarPruneResult(removedMembers, removedGroups, nextIndex);
    }

    internal static bool SameItem(SimilarMemberSnapshot left, SimilarMemberSnapshot right)
    {
        if (!string.IsNullOrWhiteSpace(left.ProjectJsonPath)
            && !string.IsNullOrWhiteSpace(right.ProjectJsonPath)
            && string.Equals(left.ProjectJsonPath, right.ProjectJsonPath, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (left.WorkshopId != 0 && left.WorkshopId == right.WorkshopId)
            return true;
        return string.Equals(left.Key, right.Key, StringComparison.OrdinalIgnoreCase);
    }

    internal static string FormatResolutionAndAspect(int width, int height)
    {
        if (width <= 0 || height <= 0) return "";
        double ratio = width / (double)height;
        string aspect = Math.Abs(ratio - 16.0 / 9.0) < 0.06 ? "16:9"
            : Math.Abs(ratio - 16.0 / 10.0) < 0.05 ? "16:10"
            : Math.Abs(ratio - 21.0 / 9.0) < 0.09 ? "21:9"
            : Math.Abs(ratio - 4.0 / 3.0) < 0.05 ? "4:3"
            : Math.Abs(ratio - 1.0) < 0.04 ? "1:1"
            : Math.Abs(ratio - 9.0 / 16.0) < 0.04 ? "9:16"
            : $"{ratio.ToString("0.##", CultureInfo.InvariantCulture)}:1";
        return $"{width}×{height} ({aspect})";
    }

    internal static string FormatModifiedDate(uint unixSeconds)
    {
        if (unixSeconds == 0) return "";
        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(unixSeconds).ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
        catch (ArgumentOutOfRangeException)
        {
            return "";
        }
    }

    internal static string FormatRatingShort(WallpaperContentRating rating) =>
        RatingLabels.WorkshopBadge(rating);

    internal static string FormatArchiveRating(ArchiveRating rating) =>
        rating == ArchiveRating.Unknown ? "" : RatingLabels.Name(rating);

    internal static string BuildCategorySummary(
        IEnumerable<string>? classifiedNames,
        IEnumerable<string>? manualGroups,
        string? legacyCategory,
        int maxItems = 3)
    {
        var parts = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddRange(IEnumerable<string>? source)
        {
            if (source is null) return;
            foreach (string raw in source)
            {
                string trimmed = (raw ?? "").Trim();
                if (trimmed.Length == 0
                    || string.Equals(trimmed, "All", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(trimmed, "Favorites", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (seen.Add(trimmed))
                    parts.Add(trimmed);
            }
        }

        AddRange(classifiedNames);
        AddRange(manualGroups);
        if (!string.IsNullOrWhiteSpace(legacyCategory))
            AddRange([legacyCategory]);

        if (parts.Count == 0) return "";
        if (parts.Count <= maxItems) return string.Join(" / ", parts);
        return $"{string.Join(" / ", parts.Take(maxItems))} +{parts.Count - maxItems}";
    }

    internal static int ComputeColumnCount(int memberCount, double availableWidthDip)
    {
        if (memberCount <= 1 || availableWidthDip < 660) return 1;
        if (memberCount >= 3 && availableWidthDip >= 1020) return 3;
        return 2;
    }

    internal static uint ResolveFileModifiedUnixFallback(string? projectJsonPath, uint existingUnix)
    {
        if (existingUnix > 0) return existingUnix;
        if (string.IsNullOrWhiteSpace(projectJsonPath)) return 0;
        try
        {
            var info = new FileInfo(projectJsonPath);
            if (!info.Exists) return 0;
            long unix = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeSeconds();
            return unix > 0 && unix <= uint.MaxValue ? (uint)unix : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return 0;
        }
    }
}
