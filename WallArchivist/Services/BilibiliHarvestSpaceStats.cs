namespace WallArchivist.Services;

internal sealed record PendingSubscriptionSource(
    string ItemKey,
    string? EntryId,
    string VideoTitle,
    BilibiliTabKey Tab,
    string? SourceName);

internal sealed record PendingSubscriptionEntry(
    ulong WorkshopId,
    string Title,
    string NormalizedType,
    long FileSizeBytes,
    bool IsSizeKnown,
    string? Resolution,
    string PreviewUrl,
    int SourceCount,
    PendingSubscriptionSource[] Sources,
    long UpdatedUnix = 0);

internal sealed record TypeSpaceBreakdown(
    string NormalizedType,
    int ItemCount,
    long KnownBytes,
    double ShareOfKnownBytes);

internal sealed record BilibiliSpaceSummary(
    int UniqueItemCount,
    int SceneCount,
    int VideoCount,
    int WebCount,
    int UnknownTypeCount,
    long KnownTotalBytes,
    int UnknownSizeCount,
    double SceneShare,
    double VideoShare,
    double WebShare,
    double UnknownTypeShare,
    TypeSpaceBreakdown[] Breakdowns,
    PendingSubscriptionEntry[] ItemsLargestFirst)
{
    public bool HasUnknownSizes => UnknownSizeCount > 0;

    public static BilibiliSpaceSummary Empty { get; } = new(
        UniqueItemCount: 0,
        SceneCount: 0,
        VideoCount: 0,
        WebCount: 0,
        UnknownTypeCount: 0,
        KnownTotalBytes: 0,
        UnknownSizeCount: 0,
        SceneShare: 0.0,
        VideoShare: 0.0,
        WebShare: 0.0,
        UnknownTypeShare: 0.0,
        Breakdowns: [],
        ItemsLargestFirst: []);
}

/// <summary>
/// Pure, zero-I/O space and wallpaper-type aggregation for the V3 bottom execution bar and
/// largest-first pending subscription drawer (Astra Section 05).
/// Deduplicates strictly by unique Workshop ID and never disguises unknown file sizes as 0.
/// </summary>
internal static class BilibiliHarvestSpaceStats
{
    public static BilibiliSpaceSummary Compute(
        IReadOnlyList<BilibiliHarvestItem> items,
        Func<BilibiliHarvestItem, ulong, bool>? isEligible = null,
        Func<ulong, bool>? isAlreadyOwned = null)
    {
        ArgumentNullException.ThrowIfNull(items);

        var byWorkshopId = new Dictionary<ulong, Accumulator>();

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (!item.ShouldSubscribe || item.SelectedWorkshopIds.Count == 0)
                continue;
            if (item.Bucket is BilibiliHarvestBucket.IgnoredNonWallpaper or BilibiliHarvestBucket.SuspectedFakeCloudOnly)
                continue;

            var tab = MapBucketToTab(item.Bucket);
            string videoTitle = item.Video.Title ?? "";
            string? sourceName = item.Video.SourceName;

            for (int j = 0; j < item.SelectedWorkshopIds.Count; j++)
            {
                ulong wsId = item.SelectedWorkshopIds[j];
                if (wsId == 0) continue;
                if (item.AlreadyOwnedWorkshopIds.Contains(wsId)) continue;
                if (isAlreadyOwned is not null && isAlreadyOwned(wsId)) continue;

                var candidate = FindCandidate(item, wsId);
                if (candidate is null) continue;
                if (isEligible is not null && !isEligible(item, wsId)) continue;

                var entryIds = ResolveEntryIds(item, wsId);
                if (!byWorkshopId.TryGetValue(wsId, out var acc))
                {
                    var ws = candidate.Item;
                    string normType = NormalizeSpaceType(ws.WallpaperType, ws.Tags);
                    acc = new Accumulator(
                        WorkshopId: wsId,
                        Title: ws.Title ?? "",
                        NormalizedType: normType,
                        FileSizeBytes: ws.FileSizeBytes > 0 ? ws.FileSizeBytes : 0L,
                        IsSizeKnown: ws.FileSizeBytes > 0,
                        Resolution: ws.Resolution,
                        PreviewUrl: ws.PreviewUrl ?? "",
                        UpdatedUnix: ws.UpdatedUnix);
                    byWorkshopId[wsId] = acc;
                }
                else
                {
                    if (!acc.IsSizeKnown && candidate.Item.FileSizeBytes > 0)
                    {
                        acc.FileSizeBytes = candidate.Item.FileSizeBytes;
                        acc.IsSizeKnown = true;
                    }
                    if (acc.UpdatedUnix <= 0 && candidate.Item.UpdatedUnix > 0)
                        acc.UpdatedUnix = candidate.Item.UpdatedUnix;
                }

                if (entryIds.Count == 0)
                {
                    if (!acc.ContainsSource(item.Key, null))
                        acc.Sources.Add(new PendingSubscriptionSource(item.Key, null, videoTitle, tab, sourceName));
                }
                else
                {
                    for (int k = 0; k < entryIds.Count; k++)
                    {
                        string entryId = entryIds[k];
                        if (!acc.ContainsSource(item.Key, entryId))
                            acc.Sources.Add(new PendingSubscriptionSource(item.Key, entryId, videoTitle, tab, sourceName));
                    }
                }
            }
        }

        if (byWorkshopId.Count == 0)
            return BilibiliSpaceSummary.Empty;

        int sceneCount = 0, videoCount = 0, webCount = 0, unknownTypeCount = 0;
        long sceneBytes = 0, videoBytes = 0, webBytes = 0, unknownTypeBytes = 0;
        long knownTotalBytes = 0;
        int unknownSizeCount = 0;

        var entries = new List<PendingSubscriptionEntry>(byWorkshopId.Count);
        foreach (var acc in byWorkshopId.Values)
        {
            if (acc.IsSizeKnown)
                knownTotalBytes += acc.FileSizeBytes;
            else
                unknownSizeCount++;

            switch (acc.NormalizedType)
            {
                case "scene":
                    sceneCount++;
                    sceneBytes += acc.FileSizeBytes;
                    break;
                case "video":
                    videoCount++;
                    videoBytes += acc.FileSizeBytes;
                    break;
                case "web":
                    webCount++;
                    webBytes += acc.FileSizeBytes;
                    break;
                default:
                    unknownTypeCount++;
                    unknownTypeBytes += acc.FileSizeBytes;
                    break;
            }

            entries.Add(new PendingSubscriptionEntry(
                WorkshopId: acc.WorkshopId,
                Title: acc.Title,
                NormalizedType: acc.NormalizedType,
                FileSizeBytes: acc.FileSizeBytes,
                IsSizeKnown: acc.IsSizeKnown,
                Resolution: acc.Resolution,
                PreviewUrl: acc.PreviewUrl,
                SourceCount: acc.Sources.Count,
                Sources: acc.Sources.ToArray(),
                UpdatedUnix: acc.UpdatedUnix));
        }

        // Known sizes sorted largest-first; unknown sizes always sort after known sizes (never disguised as 0).
        entries.Sort((a, b) =>
        {
            int cmp = b.IsSizeKnown.CompareTo(a.IsSizeKnown);
            if (cmp != 0) return cmp;
            if (a.IsSizeKnown)
            {
                cmp = b.FileSizeBytes.CompareTo(a.FileSizeBytes);
                if (cmp != 0) return cmp;
            }
            cmp = b.SourceCount.CompareTo(a.SourceCount);
            if (cmp != 0) return cmp;
            return a.WorkshopId.CompareTo(b.WorkshopId);
        });

        double Share(long bytes) => knownTotalBytes > 0 ? bytes / (double)knownTotalBytes : 0.0;
        double sceneShare = Share(sceneBytes);
        double videoShare = Share(videoBytes);
        double webShare = Share(webBytes);
        double unknownShare = Share(unknownTypeBytes);

        var breakdowns = new List<TypeSpaceBreakdown>(4);
        if (sceneCount > 0) breakdowns.Add(new("scene", sceneCount, sceneBytes, sceneShare));
        if (videoCount > 0) breakdowns.Add(new("video", videoCount, videoBytes, videoShare));
        if (webCount > 0) breakdowns.Add(new("web", webCount, webBytes, webShare));
        if (unknownTypeCount > 0) breakdowns.Add(new("other", unknownTypeCount, unknownTypeBytes, unknownShare));

        return new BilibiliSpaceSummary(
            UniqueItemCount: entries.Count,
            SceneCount: sceneCount,
            VideoCount: videoCount,
            WebCount: webCount,
            UnknownTypeCount: unknownTypeCount,
            KnownTotalBytes: knownTotalBytes,
            UnknownSizeCount: unknownSizeCount,
            SceneShare: sceneShare,
            VideoShare: videoShare,
            WebShare: webShare,
            UnknownTypeShare: unknownShare,
            Breakdowns: breakdowns.ToArray(),
            ItemsLargestFirst: entries.ToArray());
    }

    internal static BilibiliTabKey MapBucketToTab(BilibiliHarvestBucket bucket) => bucket switch
    {
        BilibiliHarvestBucket.HighConfidence => BilibiliTabKey.HighConfidence,
        BilibiliHarvestBucket.AlreadyOwned => BilibiliTabKey.AlreadyOwned,
        BilibiliHarvestBucket.NeedsReview => BilibiliTabKey.NeedsReview,
        BilibiliHarvestBucket.SuspectedFakeCloudOnly => BilibiliTabKey.SuspectedFakeCloudOnly,
        BilibiliHarvestBucket.SuspectedCompilation => BilibiliTabKey.SuspectedCompilation,
        BilibiliHarvestBucket.Unmatched => BilibiliTabKey.Unmatched,
        BilibiliHarvestBucket.IgnoredNonWallpaper => BilibiliTabKey.IgnoredNonWallpaper,
        _ => BilibiliTabKey.Unmatched
    };

    private static string NormalizeSpaceType(string? rawType, IReadOnlyList<string>? tags)
    {
        string? normalized = BilibiliCandidateRanker.NormalizeWallpaperType(rawType, tags);
        return normalized is "scene" or "video" or "web" ? normalized : "other";
    }

    private static RankedCandidateResult? FindCandidate(BilibiliHarvestItem item, ulong workshopId)
    {
        if (item.CompilationEntries is { Count: > 0 })
        {
            for (int i = 0; i < item.CompilationEntries.Count; i++)
            {
                var entry = item.CompilationEntries[i];
                for (int j = 0; j < entry.Candidates.Count; j++)
                {
                    if (entry.Candidates[j].Item.Id == workshopId)
                        return entry.Candidates[j];
                }
            }
        }

        for (int i = 0; i < item.Candidates.Count; i++)
        {
            if (item.Candidates[i].Item.Id == workshopId)
                return item.Candidates[i];
        }
        return null;
    }

    private static List<string> ResolveEntryIds(BilibiliHarvestItem item, ulong workshopId)
    {
        var ids = new List<string>();
        if (item.CompilationEntries is not { Count: > 0 })
            return ids;
        for (int i = 0; i < item.CompilationEntries.Count; i++)
        {
            var entry = item.CompilationEntries[i];
            if (entry.SelectedWorkshopId == workshopId)
                ids.Add(entry.EntryId);
        }
        return ids;
    }

    private sealed class Accumulator(
        ulong WorkshopId,
        string Title,
        string NormalizedType,
        long FileSizeBytes,
        bool IsSizeKnown,
        string? Resolution,
        string PreviewUrl,
        long UpdatedUnix)
    {
        public ulong WorkshopId { get; } = WorkshopId;
        public string Title { get; } = Title;
        public string NormalizedType { get; } = NormalizedType;
        public long FileSizeBytes { get; set; } = FileSizeBytes;
        public bool IsSizeKnown { get; set; } = IsSizeKnown;
        public string? Resolution { get; } = Resolution;
        public string PreviewUrl { get; } = PreviewUrl;
        public long UpdatedUnix { get; set; } = UpdatedUnix;
        public List<PendingSubscriptionSource> Sources { get; } = [];

        public bool ContainsSource(string itemKey, string? entryId)
        {
            for (int i = 0; i < Sources.Count; i++)
            {
                if (string.Equals(Sources[i].ItemKey, itemKey, StringComparison.Ordinal)
                    && string.Equals(Sources[i].EntryId, entryId, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }
    }
}
