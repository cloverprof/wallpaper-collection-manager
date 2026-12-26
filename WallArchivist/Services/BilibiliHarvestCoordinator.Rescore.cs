using WallArchivist.Classification;

namespace WallArchivist.Services;

internal sealed partial class BilibiliHarvestCoordinator
{
    internal static ulong[] CollectRoundRobinVoteHydrationIds(
        IReadOnlyList<BilibiliHarvestItem> shortlisted,
        int budget = MaxVoteHydrationIds)
    {
        if (shortlisted.Count == 0 || budget <= 0)
            return [];

        int maxDepth = 0;
        for (int i = 0; i < shortlisted.Count; i++)
        {
            int c = shortlisted[i].Candidates.Count;
            if (c > maxDepth) maxDepth = c;
        }
        maxDepth = Math.Min(maxDepth, MaxRetainedCandidatesPerVideo);

        var idsToHydrate = new List<ulong>(Math.Min(budget, shortlisted.Count * 2));
        var seenIds = new HashSet<ulong>();

        for (int rank = 0; rank < maxDepth && idsToHydrate.Count < budget; rank++)
        {
            for (int i = 0; i < shortlisted.Count; i++)
            {
                var cands = shortlisted[i].Candidates;
                if (rank >= cands.Count) continue;
                var cand = cands[rank].Item;
                if (cand.Id != 0 && cand.HasVoteCounts != true && seenIds.Add(cand.Id))
                {
                    idsToHydrate.Add(cand.Id);
                    if (idsToHydrate.Count >= budget) break;
                }
            }
        }

        return idsToHydrate.ToArray();
    }

    public async Task<(int RescoredItems, int UpdatedRankings)> RescoreCoversAsync(
        IProgress<string>? progress,
        Action<BilibiliHarvestItem>? onItemUpdated,
        CancellationToken ct)
    {
        var result = await RescoreCoversCoreAsync(
            textProgress: progress,
            structuredProgress: null,
            onItemUpdated: onItemUpdated,
            onlyOutdated: false,
            ct);
        return (result.RescoredItems, result.UpdatedRankings);
    }

    /// <summary>
    /// V3 unified contract (Astra Section 07.2 / 10.1): structured progress reporting with per-item
    /// scorer/calibration version stamping. Global versions bump on any non-cancelled completion
    /// so dead/404 covers never trap the one-time migration banner in a re-prompt loop.
    /// </summary>
    public Task<WorkbenchRescoreResult> RescoreCoversAsync(
        IProgress<WorkbenchRescoreProgress>? progress,
        CancellationToken ct,
        bool onlyOutdated = true) =>
        RescoreCoversCoreAsync(
            textProgress: null,
            structuredProgress: progress,
            onItemUpdated: null,
            onlyOutdated: onlyOutdated,
            ct);

    private static bool IsEligibleRescoreTarget(BilibiliHarvestItem i) =>
        i.Bucket is not (BilibiliHarvestBucket.IgnoredNonWallpaper or BilibiliHarvestBucket.SuspectedCompilation)
        && i.Candidates.Count > 0;

    private static bool IsOutdatedRescoreTarget(BilibiliHarvestItem i) =>
        IsEligibleRescoreTarget(i)
        && ((i.CoverScorerVersion ?? 1) < BilibiliCoverMatcher.MatcherVersion
            || (i.CoverCalibrationRevision ?? 0) < BilibiliCoverMatcher.CalibrationRevision);

    private static bool IsUncomparedRescoreTarget(BilibiliHarvestItem i) =>
        IsEligibleRescoreTarget(i)
        && ((i.CoverScorerVersion ?? 1) < BilibiliCoverMatcher.MatcherVersion
            || (i.CoverCalibrationRevision ?? 0) < BilibiliCoverMatcher.CalibrationRevision
            || i.Candidates.Any(c => !c.VisualScore.HasValue));

    public int CountEligibleRescoreTargets()
    {
        lock (_itemsSync)
        {
            return _items.Count(IsEligibleRescoreTarget);
        }
    }

    public int CountOutdatedRescoreTargets()
    {
        lock (_itemsSync)
        {
            return _items.Count(IsOutdatedRescoreTarget);
        }
    }

    public int CountUncomparedCoverTargets()
    {
        lock (_itemsSync)
        {
            return _items.Count(IsUncomparedRescoreTarget);
        }
    }

    /// <summary>
    /// Targeted rescore for items that are outdated OR have any candidate with VisualScore == null.
    /// Never touches already-verified items and never alters global migration version flags.
    /// </summary>
    public Task<WorkbenchRescoreResult> RescoreUncomparedCoversAsync(
        IProgress<WorkbenchRescoreProgress>? progress,
        CancellationToken ct) =>
        RescoreTargetsCoreAsync(
            textProgress: null,
            structuredProgress: progress,
            onItemUpdated: null,
            targetPredicate: IsUncomparedRescoreTarget,
            bumpGlobalVersionsOnComplete: false,
            ct);

    /// <summary>
    /// Targeted rescore for a single video's candidates without triggering a full list rescan.
    /// Preserves manual selection &amp; cleanup state while promoting bucket per Bug 11.
    /// </summary>
    public async Task<bool> RescoreSingleItemAsync(BilibiliHarvestItem item, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!IsEligibleRescoreTarget(item))
            return false;

        ct.ThrowIfCancellationRequested();
        var (rescored, _) = await RescoreSingleItemCoreAsync(item, ResolveCreatorNameForRescore, ct);
        return rescored;
    }

    private string? ResolveCreatorNameForRescore(ulong ownerSteamId) =>
        ownerSteamId == 0
            ? null
            : (_workshopGateway.GetCachedAuthorName(ownerSteamId)
               ?? (SteamWorkshopCatalog.TryGetCachedAuthorName(ownerSteamId, out var cached) ? cached : null));

    private Task<WorkbenchRescoreResult> RescoreCoversCoreAsync(
        IProgress<string>? textProgress,
        IProgress<WorkbenchRescoreProgress>? structuredProgress,
        Action<BilibiliHarvestItem>? onItemUpdated,
        bool onlyOutdated,
        CancellationToken ct) =>
        RescoreTargetsCoreAsync(
            textProgress,
            structuredProgress,
            onItemUpdated,
            targetPredicate: onlyOutdated ? IsOutdatedRescoreTarget : IsEligibleRescoreTarget,
            bumpGlobalVersionsOnComplete: true,
            ct);

    private async Task<WorkbenchRescoreResult> RescoreTargetsCoreAsync(
        IProgress<string>? textProgress,
        IProgress<WorkbenchRescoreProgress>? structuredProgress,
        Action<BilibiliHarvestItem>? onItemUpdated,
        Func<BilibiliHarvestItem, bool> targetPredicate,
        bool bumpGlobalVersionsOnComplete,
        CancellationToken ct)
    {
        BilibiliHarvestItem[] targets;
        lock (_itemsSync)
        {
            targets = _items
                .Where(targetPredicate)
                .ToArray();
        }

        ct.ThrowIfCancellationRequested();
        int total = targets.Length;
        if (total == 0)
        {
            if (bumpGlobalVersionsOnComplete)
            {
                VisualScorerVersion = BilibiliCoverMatcher.MatcherVersion;
                VisualCalibrationRevision = BilibiliCoverMatcher.CalibrationRevision;
            }
            return new WorkbenchRescoreResult(0, 0, 0, 0, true, VisualScorerVersion, VisualCalibrationRevision);
        }

        int processed = 0;
        int rescoredItems = 0;
        int updatedRankings = 0;
        int failedItems = 0;

        await Parallel.ForEachAsync(targets, new ParallelOptions
        {
            MaxDegreeOfParallelism = 2,
            CancellationToken = ct
        }, async (item, token) =>
        {
            token.ThrowIfCancellationRequested();
            int seq = Interlocked.Increment(ref processed);
            textProgress?.Report(UiText.Format($"正在重算封面 ({seq}/{total})：{item.Video.Title}"));

            var (rescored, rankingChanged) = await RescoreSingleItemCoreAsync(item, ResolveCreatorNameForRescore, token);
            if (!rescored)
            {
                int fails = Interlocked.Increment(ref failedItems);
                structuredProgress?.Report(new WorkbenchRescoreProgress(seq, total, Volatile.Read(ref rescoredItems), fails, item.Key));
                return;
            }

            int doneRescored = Interlocked.Increment(ref rescoredItems);
            if (rankingChanged)
                Interlocked.Increment(ref updatedRankings);

            structuredProgress?.Report(new WorkbenchRescoreProgress(seq, total, doneRescored, Volatile.Read(ref failedItems), item.Key));

            lock (_callbackSync)
                onItemUpdated?.Invoke(item);
        });

        bool allSucceeded = failedItems == 0;
        if (bumpGlobalVersionsOnComplete && !ct.IsCancellationRequested)
        {
            VisualScorerVersion = BilibiliCoverMatcher.MatcherVersion;
            VisualCalibrationRevision = BilibiliCoverMatcher.CalibrationRevision;
        }

        return new WorkbenchRescoreResult(
            TotalTargets: total,
            RescoredItems: rescoredItems,
            UpdatedRankings: updatedRankings,
            FailedItems: failedItems,
            AllSucceeded: allSucceeded,
            VisualScorerVersion: VisualScorerVersion,
            VisualCalibrationRevision: VisualCalibrationRevision);
    }

    private async Task<(bool Rescored, bool RankingChanged)> RescoreSingleItemCoreAsync(
        BilibiliHarvestItem item,
        Func<ulong, string?> resolveCreatorName,
        CancellationToken token)
    {
        var sourceFeature = await LoadBiliCoverFeatureAsync(item, allowNetworkFetch: true, token);
        if (sourceFeature is null)
            return (false, false);

        var rawItems = item.Candidates.Select(c => c.Item).ToArray();
        var candFeatures = await LoadCandidateFeaturesParallelAsync(
            sourceFeature,
            rawItems,
            token,
            maxParallelism: 2);
        if (candFeatures.Count == 0)
            return (false, false);

        var evidence = ComputeCoverEvidence(sourceFeature, candFeatures, item.Video.CoverUrl);
        if (evidence.Count == 0)
            return (false, false);

        var savedSelection = CaptureSingleItemSnapshot(item);
        var oldBucket = item.Bucket;
        ulong[] oldOrder = item.Candidates.Select(c => c.Item.Id).ToArray();

        var exactIds = new HashSet<ulong>(item.DirectIds.ExplicitIds);
        foreach (var old in item.Candidates)
        {
            if (old.IsExactIdMatch)
                exactIds.Add(old.Item.Id);
        }

        string queryText = !string.IsNullOrWhiteSpace(item.CleanedTitle.CleanedQuery)
            ? item.CleanedTitle.CleanedQuery
            : (item.Video.Title ?? "");
        var analysis = ScreenshotTitleCleaner.Analyze(queryText);
        var creatorHints = BilibiliHarvestMatcher.ExtractCreatorHints(item.Video.Description, item.Video.PinnedComment);

        var ranking = ScreenshotVisualScorer.RankCandidatesWithEvidence(
            analysis,
            rawItems,
            evidence,
            exactIds,
            bilibiliOwnerName: item.Video.OwnerName,
            creatorHints: creatorHints,
            getCreatorName: resolveCreatorName);

        item.Candidates = ranking.Candidates.ToArray();
        item.CoverScorerVersion = BilibiliCoverMatcher.MatcherVersion;
        item.CoverCalibrationRevision = BilibiliCoverMatcher.CalibrationRevision;

        bool hasUserSelection = savedSelection.SelectionIntent is CandidateSelectionIntent.ManualPick or CandidateSelectionIntent.ManualNone
            || savedSelection.ManualSoftOverrides is { Count: > 0 };
        bool hasUserCleanup = savedSelection.CleanupUserTouched
            || savedSelection.CleanupIntent is CleanupIntent.ExplicitRemoval or CleanupIntent.ExplicitKeep;

        var directResolved = item.Candidates
            .Where(c => exactIds.Contains(c.Item.Id) && !c.HasTitleConflict)
            .Select(c => c.Item)
            .ToArray();
        var effectiveClass = item.SourceClassification == BilibiliVideoClassification.IgnoredNonWallpaper
            && item.Bucket != BilibiliHarvestBucket.IgnoredNonWallpaper
            ? BilibiliVideoClassification.GenuineSingleWallpaper
            : item.SourceClassification;
        var rebucketed = BilibiliHarvestMatcher.ClassifyHarvestBucket(
            effectiveClass,
            directResolved,
            item.FakeShare,
            ranking.Candidates,
            IsOwned,
            item.CleanedTitle.CleanedQuery);

        if (hasUserSelection)
        {
            if (ShouldPromoteBucket(item.Bucket, rebucketed))
                item.Bucket = rebucketed;
            ApplyItemSnapshot(item, savedSelection);
        }
        else
        {
            item.Bucket = rebucketed;
            ApplyDefaultSelections(item, directResolved);
            if (hasUserCleanup)
            {
                item.ShouldCleanup = savedSelection.ShouldCleanup;
                item.CleanupIntent = savedSelection.CleanupIntent;
                item.CleanupUserTouched = savedSelection.CleanupUserTouched;
            }
        }

        bool rankingChanged = oldBucket != item.Bucket
            || !oldOrder.SequenceEqual(item.Candidates.Select(c => c.Item.Id));
        return (true, rankingChanged);
    }

    internal static bool ShouldPromoteBucket(BilibiliHarvestBucket current, BilibiliHarvestBucket candidate) =>
        (current is BilibiliHarvestBucket.Unmatched or BilibiliHarvestBucket.SuspectedFakeCloudOnly
            && candidate is BilibiliHarvestBucket.HighConfidence or BilibiliHarvestBucket.AlreadyOwned or BilibiliHarvestBucket.NeedsReview)
        || (current == BilibiliHarvestBucket.NeedsReview
            && candidate is BilibiliHarvestBucket.HighConfidence or BilibiliHarvestBucket.AlreadyOwned);

    private async Task HydrateShortlistedVoteCountsAsync(
        Action<BilibiliHarvestItem>? onItemUpdated,
        CancellationToken ct)
    {
        if (!EnableNativeVoteHydration || ct.IsCancellationRequested || !WorkshopSubscriptions.CanAttemptNativeVoteHydration)
            return;

        BilibiliHarvestItem[] shortlisted;
        lock (_itemsSync)
        {
            shortlisted = _items
                .Where(i => i.Bucket is BilibiliHarvestBucket.HighConfidence
                    or BilibiliHarvestBucket.NeedsReview
                    or BilibiliHarvestBucket.AlreadyOwned
                    && i.Candidates.Count > 0)
                .ToArray();
        }
        if (shortlisted.Length == 0)
            return;

        var idsToHydrate = CollectRoundRobinVoteHydrationIds(shortlisted, MaxVoteHydrationIds);
        if (idsToHydrate.Length == 0)
            return;

        var hydrated = await WorkshopSubscriptions.TryHydrateVoteCountsNativeAsync(
            executable: null,
            idsToHydrate,
            ct);
        if (hydrated.Count == 0)
            return;

        foreach (var item in shortlisted)
        {
            bool changed = false;
            var updatedCandidates = new RankedCandidateResult[item.Candidates.Count];
            for (int i = 0; i < item.Candidates.Count; i++)
            {
                var rc = item.Candidates[i];
                if (rc.Item.HasVoteCounts != true && hydrated.TryGetValue(rc.Item.Id, out var votes))
                {
                    var patchedItem = rc.Item with
                    {
                        VotesUp = votes.VotesUp,
                        VotesDown = votes.VotesDown,
                        Score = votes.Score,
                        HasVoteCounts = true
                    };
                    updatedCandidates[i] = rc with { Item = patchedItem };
                    _idCache[patchedItem.Id] = patchedItem;
                    changed = true;
                }
                else
                {
                    updatedCandidates[i] = rc;
                }
            }

            if (changed)
            {
                item.Candidates = updatedCandidates;
                lock (_callbackSync)
                    onItemUpdated?.Invoke(item);
            }
        }
    }
}
