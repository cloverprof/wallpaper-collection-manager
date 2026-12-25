namespace WallArchivist.Services;

internal sealed record DuplicateWallpaperPeerSelection(
    BilibiliHarvestItem Peer,
    ulong PeerWorkshopId,
    bool HasDifferentWorkshopId);

internal sealed partial class BilibiliHarvestCoordinator
{
    private const int DuplicatePeerTopCandidateCount = 6;
    private const float DuplicatePeerSharedVisualThreshold = 0.80f;
    private const float DuplicatePeerTopOneVisualThreshold = 0.85f;
    private const int DuplicatePeerMinSharedIds = 2;

    /// <summary>
    /// Returns all non-ignored, non-compilation peer items that represent the same wallpaper as
    /// <paramref name="itemKey"/> (top-6 candidates with VisualScore &gt;= 0.80 share &gt;= 2 Workshop IDs,
    /// OR identical Top-1 Workshop ID with VisualScore &gt;= 0.85 on both).
    /// </summary>
    public BilibiliHarvestItem[] GetDuplicateWallpaperPeers(string itemKey)
    {
        if (string.IsNullOrWhiteSpace(itemKey))
            return [];

        lock (_itemsSync)
        {
            var target = FindItemByKeyUnlocked(itemKey);
            if (target is null || !IsDuplicatePeerEligible(target))
                return [];

            return GetDuplicateWallpaperPeersUnlocked(target);
        }
    }

    /// <summary>
    /// Returns the first duplicate-wallpaper peer that currently has a selected Workshop ID
    /// (preferring a conflicting peer that selected a different Workshop ID than <paramref name="itemKey"/>),
    /// or <see langword="null"/> when no duplicate peer is selected.
    /// </summary>
    public DuplicateWallpaperPeerSelection? GetSelectedDuplicatePeer(string itemKey)
    {
        if (string.IsNullOrWhiteSpace(itemKey))
            return null;

        lock (_itemsSync)
        {
            var target = FindItemByKeyUnlocked(itemKey);
            if (target is null || !IsDuplicatePeerEligible(target))
                return null;

            return GetSelectedDuplicatePeerUnlocked(target);
        }
    }

    private BilibiliHarvestItem? FindItemByKeyUnlocked(string itemKey)
    {
        for (int i = 0; i < _items.Count; i++)
        {
            if (string.Equals(_items[i].Key, itemKey, StringComparison.Ordinal))
                return _items[i];
        }
        return null;
    }

    private BilibiliHarvestItem[] GetDuplicateWallpaperPeersUnlocked(BilibiliHarvestItem target)
    {
        if (!IsDuplicatePeerEligible(target))
            return [];

        List<BilibiliHarvestItem>? peers = null;
        for (int i = 0; i < _items.Count; i++)
        {
            var other = _items[i];
            if (AreDuplicateWallpaperPeers(target, other))
            {
                peers ??= new List<BilibiliHarvestItem>(2);
                peers.Add(other);
            }
        }
        return peers is null ? [] : peers.ToArray();
    }

    private DuplicateWallpaperPeerSelection? GetSelectedDuplicatePeerUnlocked(BilibiliHarvestItem target)
    {
        if (!IsDuplicatePeerEligible(target))
            return null;

        bool selfHasSelection = target.ShouldSubscribe && target.SelectedWorkshopIds.Count > 0;
        DuplicateWallpaperPeerSelection? sameOrUnselectedPeer = null;

        for (int i = 0; i < _items.Count; i++)
        {
            var other = _items[i];
            if (!other.ShouldSubscribe || other.SelectedWorkshopIds.Count == 0)
                continue;
            if (!AreDuplicateWallpaperPeers(target, other))
                continue;

            ulong peerWsId = other.SelectedWorkshopIds[0];
            bool different = selfHasSelection && !target.SelectedWorkshopIds.Contains(peerWsId);
            if (different)
                return new DuplicateWallpaperPeerSelection(other, peerWsId, HasDifferentWorkshopId: true);

            sameOrUnselectedPeer ??= new DuplicateWallpaperPeerSelection(other, peerWsId, HasDifferentWorkshopId: false);
        }

        return sameOrUnselectedPeer;
    }

    private static bool IsDuplicatePeerEligible(BilibiliHarvestItem item) =>
        item.Bucket is not (BilibiliHarvestBucket.IgnoredNonWallpaper or BilibiliHarvestBucket.SuspectedCompilation)
        && item.Candidates.Count > 0;

    internal static bool AreDuplicateWallpaperPeers(BilibiliHarvestItem a, BilibiliHarvestItem b)
    {
        if (ReferenceEquals(a, b) || string.Equals(a.Key, b.Key, StringComparison.Ordinal))
            return false;
        if (!IsDuplicatePeerEligible(a) || !IsDuplicatePeerEligible(b))
            return false;

        var topA = a.Candidates[0];
        var topB = b.Candidates[0];
        if (topA.Item.Id != 0
            && topA.Item.Id == topB.Item.Id
            && topA.VisualScore >= DuplicatePeerTopOneVisualThreshold
            && topB.VisualScore >= DuplicatePeerTopOneVisualThreshold)
        {
            return true;
        }

        int limA = Math.Min(DuplicatePeerTopCandidateCount, a.Candidates.Count);
        int limB = Math.Min(DuplicatePeerTopCandidateCount, b.Candidates.Count);

        int sharedCount = 0;
        ulong firstMatchedId = 0;
        for (int i = 0; i < limA; i++)
        {
            var ca = a.Candidates[i];
            if (ca.Item.Id == 0 || ca.VisualScore is not >= DuplicatePeerSharedVisualThreshold)
                continue;

            ulong idA = ca.Item.Id;
            if (sharedCount == 1 && idA == firstMatchedId)
                continue;

            for (int j = 0; j < limB; j++)
            {
                var cb = b.Candidates[j];
                if (cb.Item.Id == idA && cb.VisualScore >= DuplicatePeerSharedVisualThreshold)
                {
                    sharedCount++;
                    if (sharedCount >= DuplicatePeerMinSharedIds)
                        return true;
                    firstMatchedId = idA;
                    break;
                }
            }
        }

        return false;
    }
}
