using System;
using System.Collections.Generic;

namespace WallArchivist.Services;

/// <summary>
/// Shared Reciprocal Rank Fusion (RRF), metric comparers, and record hydration scoring
/// used by both <see cref="WorkshopMultiAliasSearchCoordinator"/> and
/// <see cref="WorkshopMultiCreatorSearchCoordinator"/> (§3.5).
/// </summary>
internal static class WorkshopResultMerge
{
    public const double RrfConstantK = 20.0;
    public const double PrimaryQueryWeight = 1.2;
    public const double SecondaryQueryWeight = 1.0;

    public static double ComputeRrfContribution(int zeroBasedRank, double weight = SecondaryQueryWeight) =>
        weight / (RrfConstantK + zeroBasedRank + 1.0);

    public static int CompareByMetric(WorkshopRemoteItem a, WorkshopRemoteItem b, WorkshopBrowseSort sort) => sort switch
    {
        WorkshopBrowseSort.MostSubscribed => b.Subscriptions.CompareTo(a.Subscriptions),
        WorkshopBrowseSort.MostFavorited => b.Favorites.CompareTo(a.Favorites),
        WorkshopBrowseSort.TopRated => CompareTopRated(a, b),
        WorkshopBrowseSort.MostRecent => b.CreatedUnix.CompareTo(a.CreatedUnix),
        WorkshopBrowseSort.LastUpdated => b.UpdatedUnix.CompareTo(a.UpdatedUnix),
        _ => 0
    };

    public static int CompareTopRated(WorkshopRemoteItem a, WorkshopRemoteItem b)
    {
        int scoreCmp = b.Score.CompareTo(a.Score);
        if (scoreCmp != 0) return scoreCmp;
        return b.VotesUp.CompareTo(a.VotesUp);
    }

    public static int CompareWithRrfTieBreak(
        WorkshopBrowseItem a,
        double rrfA,
        WorkshopBrowseItem b,
        double rrfB,
        WorkshopBrowseSort sort)
    {
        int metricCmp = CompareByMetric(a.Item, b.Item, sort);
        if (metricCmp != 0) return metricCmp;

        int rrfCmp = rrfB.CompareTo(rrfA);
        if (rrfCmp != 0) return rrfCmp;

        int subCmp = b.Item.Subscriptions.CompareTo(a.Item.Subscriptions);
        if (subCmp != 0) return subCmp;

        return a.Id.CompareTo(b.Id);
    }

    public static bool IsRicherRecord(WorkshopBrowseItem candidate, WorkshopBrowseItem existing) =>
        HydrationScore(candidate) > HydrationScore(existing);

    public static int HydrationScore(WorkshopBrowseItem item)
    {
        int score = 0;
        if (!string.IsNullOrWhiteSpace(item.Item.PreviewUrl)) score += 2;
        if (!string.IsNullOrWhiteSpace(item.CreatorName)) score += 2;
        if (item.Item.Tags is { Length: > 0 }) score += Math.Min(4, item.Item.Tags.Length);
        if (!string.IsNullOrWhiteSpace(item.Item.CleanDescription)) score += 1;
        if (item.Item.Subscriptions > 0) score += 1;
        if (item.Item.Favorites > 0) score += 1;
        if (item.Item.CreatedUnix > 0) score += 1;
        return score;
    }

    public static bool UsesMetricSort(WorkshopBrowseSort sort) => sort is
        WorkshopBrowseSort.MostSubscribed
        or WorkshopBrowseSort.MostFavorited
        or WorkshopBrowseSort.TopRated
        or WorkshopBrowseSort.MostRecent
        or WorkshopBrowseSort.LastUpdated;

    /// <summary>
    /// Fair round-robin interleave across per-author ranked lists (deduplicated by item ID).
    /// </summary>
    public static List<WorkshopBrowseItem> RoundRobinInterleave(IReadOnlyList<IReadOnlyList<WorkshopBrowseItem>> buckets)
    {
        int totalCap = 0;
        int maxLen = 0;
        for (int b = 0; b < buckets.Count; b++)
        {
            int count = buckets[b].Count;
            totalCap += count;
            if (count > maxLen) maxLen = count;
        }

        var result = new List<WorkshopBrowseItem>(totalCap);
        var seen = new HashSet<ulong>(totalCap);
        for (int rank = 0; rank < maxLen; rank++)
        {
            for (int b = 0; b < buckets.Count; b++)
            {
                var bucket = buckets[b];
                if (rank >= bucket.Count) continue;
                var item = bucket[rank];
                if (seen.Add(item.Id))
                    result.Add(item);
            }
        }
        return result;
    }

    public static WorkshopBrowsePage EnforceRatingFilter(WorkshopBrowsePage page, WallpaperRatingFilter filter)
    {
        if (page.Items.Count == 0) return page;
        bool allAllowed = true;
        for (int i = 0; i < page.Items.Count; i++)
        {
            if (!filter.Allows(page.Items[i].Item.Rating))
            {
                allAllowed = false;
                break;
            }
        }
        if (allAllowed) return page;

        var filtered = new List<WorkshopBrowseItem>(page.Items.Count);
        for (int i = 0; i < page.Items.Count; i++)
        {
            if (filter.Allows(page.Items[i].Item.Rating))
                filtered.Add(page.Items[i]);
        }
        return page with { Items = filtered.ToArray(), IsClientFiltered = true };
    }
}
