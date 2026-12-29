using WallArchivist.Classification;

namespace WallArchivist.Services;

internal readonly record struct LoadedCoverScoreResult(
    int NewlyScoredCount,
    bool RankingChanged,
    bool BucketChanged,
    ulong[] ScoredWorkshopIds);

internal sealed record ComputedItemVisualEvidence(
    string ItemKey,
    BilibiliHarvestItem Item,
    IReadOnlyDictionary<ulong, CoverMatchEvidence> Evidence);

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

    internal static bool HasUncomparedNonDirectCandidate(BilibiliHarvestItem item)
    {
        if (!IsEligibleRescoreTarget(item))
            return false;
        for (int i = 0; i < item.Candidates.Count; i++)
        {
            var c = item.Candidates[i];
            if (!c.VisualScore.HasValue && item.GetCandidateMatchOrigin(c) != CandidateMatchOrigin.TrustedDirectId)
                return true;
        }
        return false;
    }

    private static bool IsUncomparedRescoreTarget(BilibiliHarvestItem i) =>
        IsEligibleRescoreTarget(i)
        && ((i.CoverScorerVersion ?? 1) < BilibiliCoverMatcher.MatcherVersion
            || (i.CoverCalibrationRevision ?? 0) < BilibiliCoverMatcher.CalibrationRevision
            || HasUncomparedNonDirectCandidate(i));

    public int CountUncomparedNonDirectTargets()
    {
        lock (_itemsSync)
        {
            return _items.Count(HasUncomparedNonDirectCandidate);
        }
    }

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

    /// <summary>
    /// Pure read-only off-thread computation for an item whose Bilibili cover and one or more unscored
    /// candidate covers are already loaded/cached in memory. Makes ZERO network calls and performs ZERO
    /// mutations to <paramref name="item"/>; callers apply the result on the UI thread via
    /// <see cref="CommitComputedVisualEvidence"/>.
    /// </summary>
    public async Task<ComputedItemVisualEvidence?> ComputeUncomparedEvidenceFromLoadedCoversAsync(
        BilibiliHarvestItem item,
        CancellationToken ct,
        IReadOnlySet<ulong>? targetWorkshopIds = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!IsEligibleRescoreTarget(item))
            return null;

        ct.ThrowIfCancellationRequested();

        WorkshopRemoteItem[] missingItems;
        string? coverUrl;
        lock (_itemsSync)
        {
            coverUrl = item.Video.CoverUrl;
            missingItems = item.Candidates
                .Where(c => !c.VisualScore.HasValue
                    && item.GetCandidateMatchOrigin(c) != CandidateMatchOrigin.TrustedDirectId
                    && (targetWorkshopIds is null || targetWorkshopIds.Contains(c.Item.Id)))
                .Select(c => c.Item)
                .ToArray();
        }
        if (missingItems.Length == 0)
            return null;

        var sourceFeature = await LoadBiliCoverFeatureAsync(item, allowNetworkFetch: false, ct);
        if (sourceFeature is null)
            return null;

        var candFeatures = await LoadCachedCandidateFeaturesAsync(sourceFeature, missingItems, ct);
        if (candFeatures.Count == 0)
            return null;

        var newEvidence = ComputeCoverEvidence(sourceFeature, candFeatures, coverUrl);
        if (newEvidence.Count == 0)
            return null;

        return new ComputedItemVisualEvidence(item.Key, item, newEvidence);
    }

    /// <summary>
    /// Zero-network auto-scoring convenience wrapper (computes and commits immediately).
    /// UI callers MUST use <see cref="ComputeUncomparedEvidenceFromLoadedCoversAsync"/> off-thread and
    /// <see cref="CommitComputedVisualEvidence"/> on the UI thread.
    /// </summary>
    public async Task<LoadedCoverScoreResult> TryScoreUncomparedFromLoadedCoversAsync(
        BilibiliHarvestItem item,
        CancellationToken ct,
        IReadOnlySet<ulong>? targetWorkshopIds = null)
    {
        var computed = await ComputeUncomparedEvidenceFromLoadedCoversAsync(item, ct, targetWorkshopIds);
        return computed is null
            ? new LoadedCoverScoreResult(0, false, false, [])
            : CommitComputedVisualEvidence(computed);
    }

    /// <summary>
    /// Pure read-only off-thread checkpoint-restore backfill: downloads/extracts ONLY missing
    /// (VisualScore == null, non-direct) candidate covers in priority order and reports immutable
    /// <see cref="ComputedItemVisualEvidence"/> without mutating any <see cref="BilibiliHarvestItem"/>.
    /// UI callers marshal each payload to the UI thread and call <see cref="CommitComputedVisualEvidence"/>.
    /// </summary>
    public async Task<int> ComputeBackfillUncomparedEvidenceAsync(
        string? prioritizedItemKey,
        BilibiliTabKey? prioritizedTab,
        Action<ComputedItemVisualEvidence> onEvidenceReady,
        CancellationToken ct,
        int maxItems = int.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(onEvidenceReady);
        BilibiliHarvestItem[] targets;
        lock (_itemsSync)
        {
            targets = _items
                .Where(HasUncomparedNonDirectCandidate)
                .OrderByDescending(i => !string.IsNullOrWhiteSpace(prioritizedItemKey)
                    && string.Equals(i.Key, prioritizedItemKey, StringComparison.Ordinal))
                .ThenByDescending(i => prioritizedTab.HasValue
                    && BilibiliHarvestSpaceStats.MapBucketToTab(i.Bucket) == prioritizedTab.Value)
                .Take(Math.Max(0, maxItems))
                .ToArray();
        }

        ct.ThrowIfCancellationRequested();
        if (targets.Length == 0)
            return 0;

        int computedCount = 0;

        async Task ProcessTargetAsync(BilibiliHarvestItem item, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var computed = await ComputeSingleItemBackfillEvidenceAsync(item, token);
            if (computed is null)
                return;

            Interlocked.Increment(ref computedCount);
            lock (_callbackSync)
                onEvidenceReady(computed);
        }

        await ProcessTargetAsync(targets[0], ct);

        if (targets.Length > 1)
        {
            await Parallel.ForEachAsync(targets.Skip(1), new ParallelOptions
            {
                MaxDegreeOfParallelism = 2,
                CancellationToken = ct
            }, async (item, token) => await ProcessTargetAsync(item, token));
        }

        return Volatile.Read(ref computedCount);
    }

    /// <summary>
    /// Commits precomputed visual similarity evidence onto <see cref="ComputedItemVisualEvidence.Item"/>.
    /// Must be called on the UI thread in interactive window sessions so <c>SelectedWorkshopIds</c>,
    /// <c>Candidates</c>, and <c>Bucket</c> are never mutated concurrently with UI readers/writers.
    /// </summary>
    public LoadedCoverScoreResult CommitComputedVisualEvidence(ComputedItemVisualEvidence computed)
    {
        ArgumentNullException.ThrowIfNull(computed);
        var item = computed.Item;
        if (!IsEligibleRescoreTarget(item) || computed.Evidence.Count == 0)
            return new LoadedCoverScoreResult(0, false, false, []);

        Dictionary<ulong, CoverMatchEvidence> applicable;
        lock (_itemsSync)
        {
            if (!_items.Contains(item))
                return new LoadedCoverScoreResult(0, false, false, []);

            applicable = new Dictionary<ulong, CoverMatchEvidence>(computed.Evidence.Count);
            for (int i = 0; i < item.Candidates.Count; i++)
            {
                var c = item.Candidates[i];
                if (!c.VisualScore.HasValue
                    && item.GetCandidateMatchOrigin(c) != CandidateMatchOrigin.TrustedDirectId
                    && computed.Evidence.TryGetValue(c.Item.Id, out var ev))
                {
                    applicable[c.Item.Id] = ev;
                }
            }
        }

        if (applicable.Count == 0)
            return new LoadedCoverScoreResult(0, false, false, []);

        var (rankingChanged, bucketChanged) = ApplyIncrementalVisualEvidence(
            item,
            applicable,
            ResolveCreatorNameForRescore,
            stampScorerVersions: !HasRemainingUncomparedAfter(item, applicable));

        return new LoadedCoverScoreResult(
            NewlyScoredCount: applicable.Count,
            RankingChanged: rankingChanged,
            BucketChanged: bucketChanged,
            ScoredWorkshopIds: applicable.Keys.ToArray());
    }

    /// <summary>
    /// Checkpoint-restore auto-backfill convenience wrapper (computes and commits sequentially/synchronously
    /// in headless/test callers). Preserves all existing visual scores, user selections/cleanups,
    /// and global migration version flags.
    /// </summary>
    public async Task<WorkbenchRescoreResult> BackfillUncomparedCoversAsync(
        string? prioritizedItemKey,
        BilibiliTabKey? prioritizedTab,
        Action<BilibiliHarvestItem>? onItemUpdated,
        CancellationToken ct,
        int maxItems = int.MaxValue)
    {
        int totalTargets;
        lock (_itemsSync)
        {
            totalTargets = Math.Min(Math.Max(0, maxItems), _items.Count(HasUncomparedNonDirectCandidate));
        }
        ct.ThrowIfCancellationRequested();
        if (totalTargets == 0)
            return new WorkbenchRescoreResult(0, 0, 0, 0, true, VisualScorerVersion, VisualCalibrationRevision);

        int rescoredItems = 0;
        int updatedRankings = 0;

        await ComputeBackfillUncomparedEvidenceAsync(
            prioritizedItemKey,
            prioritizedTab,
            onEvidenceReady: computed =>
            {
                var commitRes = CommitComputedVisualEvidence(computed);
                if (commitRes.NewlyScoredCount <= 0)
                    return;
                Interlocked.Increment(ref rescoredItems);
                if (commitRes.RankingChanged)
                    Interlocked.Increment(ref updatedRankings);
                onItemUpdated?.Invoke(computed.Item);
            },
            ct,
            maxItems);

        int doneRescored = Volatile.Read(ref rescoredItems);
        int failedItems = Math.Max(0, totalTargets - doneRescored);
        return new WorkbenchRescoreResult(
            TotalTargets: totalTargets,
            RescoredItems: doneRescored,
            UpdatedRankings: Volatile.Read(ref updatedRankings),
            FailedItems: failedItems,
            AllSucceeded: failedItems == 0,
            VisualScorerVersion: VisualScorerVersion,
            VisualCalibrationRevision: VisualCalibrationRevision);
    }

    private async Task<ComputedItemVisualEvidence?> ComputeSingleItemBackfillEvidenceAsync(
        BilibiliHarvestItem item,
        CancellationToken token)
    {
        WorkshopRemoteItem[] missingItems;
        string? coverUrl;
        lock (_itemsSync)
        {
            coverUrl = item.Video.CoverUrl;
            missingItems = item.Candidates
                .Where(c => !c.VisualScore.HasValue
                    && item.GetCandidateMatchOrigin(c) != CandidateMatchOrigin.TrustedDirectId)
                .Select(c => c.Item)
                .ToArray();
        }
        if (missingItems.Length == 0)
            return null;

        var sourceFeature = await LoadBiliCoverFeatureAsync(item, allowNetworkFetch: true, token);
        if (sourceFeature is null)
            return null;

        var candFeatures = await LoadCandidateFeaturesParallelAsync(
            sourceFeature,
            missingItems,
            token,
            maxParallelism: 2);
        if (candFeatures.Count == 0)
            return null;

        var newEvidence = ComputeCoverEvidence(sourceFeature, candFeatures, coverUrl);
        if (newEvidence.Count == 0)
            return null;

        return new ComputedItemVisualEvidence(item.Key, item, newEvidence);
    }

    private bool HasRemainingUncomparedAfter(
        BilibiliHarvestItem item,
        IReadOnlyDictionary<ulong, CoverMatchEvidence> newlyComputed)
    {
        lock (_itemsSync)
        {
            for (int i = 0; i < item.Candidates.Count; i++)
            {
                var c = item.Candidates[i];
                if (item.GetCandidateMatchOrigin(c) == CandidateMatchOrigin.TrustedDirectId)
                    continue;
                if (!c.VisualScore.HasValue && !newlyComputed.ContainsKey(c.Item.Id))
                    return true;
            }
            return false;
        }
    }

    private static CoverMatchEvidence CreatePreservedEvidence(RankedCandidateResult old)
    {
        float v = old.VisualScore ?? 0f;
        return new CoverMatchEvidence(
            VisualScore: v,
            LumaCorrelation: v,
            GradientAgreement: v,
            ChromaAgreement: v,
            SpatialSupport: 1f,
            SourceCoverage: 1f,
            CandidateCoverage: 1f,
            SourceRegion: CoverRegionRect.Full,
            CandidateRegion: CoverRegionRect.Full,
            Kind: CoverMatchKind.FullOverlap,
            SemanticSimilarity: null)
        {
            IsHighConfidenceEligible = old.IsHighConfidenceEligible ?? (v >= BilibiliCoverMatcher.MinScoreForHighConfidence),
            IsAnimatedPreview = old.IsAnimatedPreview
        };
    }

    private (bool RankingChanged, bool BucketChanged) ApplyIncrementalVisualEvidence(
        BilibiliHarvestItem item,
        IReadOnlyDictionary<ulong, CoverMatchEvidence> newEvidence,
        Func<ulong, string?> resolveCreatorName,
        bool stampScorerVersions)
    {
        lock (_itemsSync)
        {
            var mergedEvidence = new Dictionary<ulong, CoverMatchEvidence>(item.Candidates.Count);
            for (int i = 0; i < item.Candidates.Count; i++)
            {
                var old = item.Candidates[i];
                if (newEvidence.TryGetValue(old.Item.Id, out var fresh))
                    mergedEvidence[old.Item.Id] = fresh;
                else if (old.VisualScore.HasValue)
                    mergedEvidence[old.Item.Id] = CreatePreservedEvidence(old);
            }

            var rawItems = item.Candidates.Select(c => c.Item).ToArray();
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
                mergedEvidence,
                exactIds,
                bilibiliOwnerName: item.Video.OwnerName,
                creatorHints: creatorHints,
                getCreatorName: resolveCreatorName);

            item.Candidates = ranking.Candidates.ToArray();
            if (stampScorerVersions)
            {
                item.CoverScorerVersion = BilibiliCoverMatcher.MatcherVersion;
                item.CoverCalibrationRevision = BilibiliCoverMatcher.CalibrationRevision;
            }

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

            bool bucketChanged = oldBucket != item.Bucket;
            bool rankingChanged = bucketChanged
                || !oldOrder.SequenceEqual(item.Candidates.Select(c => c.Item.Id));
            return (rankingChanged, bucketChanged);
        }
    }

    private async Task<(bool Rescored, bool RankingChanged)> RescoreSingleItemCoreAsync(
        BilibiliHarvestItem item,
        Func<ulong, string?> resolveCreatorName,
        CancellationToken token)
    {
        var sourceFeature = await LoadBiliCoverFeatureAsync(item, allowNetworkFetch: true, token);
        if (sourceFeature is null)
            return (false, false);

        WorkshopRemoteItem[] rawItems;
        lock (_itemsSync)
            rawItems = item.Candidates.Select(c => c.Item).ToArray();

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

        var (rankingChanged, _) = ApplyIncrementalVisualEvidence(
            item,
            evidence,
            resolveCreatorName,
            stampScorerVersions: true);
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
