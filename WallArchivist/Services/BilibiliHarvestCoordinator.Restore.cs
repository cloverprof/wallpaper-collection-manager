namespace WallArchivist.Services;

internal sealed partial class BilibiliHarvestCoordinator
{
    public void RestoreFromCheckpoint(BilibiliHarvestCheckpoint checkpoint)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        if (checkpoint.PreferencesSnapshot is not null)
            _activePreferences = checkpoint.PreferencesSnapshot.Normalize();

        var restored = new List<BilibiliHarvestItem>(checkpoint.AnalyzedItems.Length);
        int ignored = 0;
        foreach (var snap in checkpoint.AnalyzedItems)
        {
            var item = BilibiliHarvestCheckpointStore.FromSnapshot(snap);
            if (item.CompilationEntries is null
                && (item.Bucket == BilibiliHarvestBucket.SuspectedCompilation
                    || item.DirectIds.ExplicitIds.Length >= 2))
            {
                var synthesized = BilibiliCompilationAlternatives.SynthesizeEntries(item);
                if (synthesized.Length > 0)
                    item.CompilationEntries = synthesized;
            }
            restored.Add(item);
            if (item.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper)
                ignored++;
            if (item.SubscribedInSession)
            {
                foreach (ulong id in item.SelectedWorkshopIds)
                    _subscribedThisSession[id] = 1;
            }
        }

        var queue = checkpoint.PendingVideoQueue ?? [];
        int total = Math.Max(Math.Max(checkpoint.TotalQueuedVideos, queue.Length), restored.Count);
        int wpDone = Math.Max(0, restored.Count - ignored);
        int wpTotal = Math.Max(wpDone, total - ignored);

        lock (_itemsSync)
        {
            _items.Clear();
            _items.AddRange(restored);
            _pendingVideoQueue = queue;
        }
        lock (_undoSync) _undoStack.Clear();

        _currentScanTotal = total;
        _currentScanCompleted = restored.Count;
        _currentIgnoredCount = ignored;
        _currentWallpaperTotal = wpTotal;
        _currentWallpaperCompleted = wpDone;
        VisualScorerVersion = checkpoint.VisualScorerVersion ?? 1;
        VisualCalibrationRevision = checkpoint.VisualCalibrationRevision ?? 0;
    }

    /// <summary>
    /// V3 unified contract (Astra Section 10.1): returns a complete read-only workspace snapshot
    /// for the selected video without forcing Track B to derive business rules.
    /// </summary>
    public WorkbenchWorkspaceSnapshot? GetWorkspaceSnapshot(string itemKey)
    {
        var item = FindItemByKey(itemKey);
        if (item is null)
            return null;

        var eval = EvaluateItem(item);
        var entries = item.CompilationEntries is { Count: > 0 } existing
            ? existing.ToArray()
            : (item.Bucket == BilibiliHarvestBucket.SuspectedCompilation || item.DirectIds.ExplicitIds.Length >= 2
                ? EnsureCompilationEntries(item)
                : []);

        int effectiveScorerVer = item.CoverScorerVersion ?? VisualScorerVersion;
        int effectiveCalibRev = item.CoverCalibrationRevision ?? VisualCalibrationRevision;
        bool needsRescore = item.Candidates.Count > 0
            && effectiveScorerVer < BilibiliCoverMatcher.MatcherVersion;
        bool needsCalib = needsRescore
            || (item.Candidates.Count > 0 && effectiveCalibRev < BilibiliCoverMatcher.CalibrationRevision);

        bool isSkipped = item.SelectionIntent == CandidateSelectionIntent.ManualNone
            && item.CleanupIntent == CleanupIntent.ExplicitKeep
            && !item.ShouldSubscribe
            && !item.ShouldCleanup;

        return new WorkbenchWorkspaceSnapshot(
            ItemKey: item.Key,
            Tab: BilibiliHarvestSpaceStats.MapBucketToTab(item.Bucket),
            Bucket: item.Bucket,
            Video: item.Video,
            Candidates: item.Candidates.ToArray(),
            Evaluation: eval,
            CompilationEntries: entries,
            SelectedWorkshopIds: item.SelectedWorkshopIds.ToArray(),
            ActiveWorkshopId: item.ActiveWorkshopId,
            SelectionIntent: item.SelectionIntent,
            CleanupIntent: item.CleanupIntent,
            ShouldSubscribe: item.ShouldSubscribe,
            ShouldCleanup: item.ShouldCleanup,
            IsManualPickFilteredOut: item.IsManualPickFilteredOut,
            IsSkipped: isSkipped,
            CanCleanOnBilibili: item.CanCleanOnBilibili,
            SubscribedInSession: item.SubscribedInSession,
            CleanedInSession: item.CleanedInSession,
            CloudLinks: item.FakeShare.CloudLinks ?? [],
            CoverScorerVersion: effectiveScorerVer,
            CoverCalibrationRevision: effectiveCalibRev,
            NeedsCoverRescore: needsRescore,
            NeedsCalibrationRescore: needsCalib,
            CleanupLabelMode: BilibiliCompareViewModel.ResolveV3CleanupLabelMode(item));
    }

    /// <summary>
    /// V3 unified contract (Astra Section 05 / 10.1): deduplicated pending subscription &amp; removal summary.
    /// </summary>
    public WorkbenchExecutionSummary GetExecutionSummary()
    {
        BilibiliHarvestItem[] snapshot;
        lock (_itemsSync) snapshot = _items.ToArray();

        var space = BilibiliHarvestSpaceStats.Compute(
            snapshot,
            isEligible: IsSelectedIdEligibleForExecution,
            isAlreadyOwned: id => _workshopGateway.IsLocallyInstalled(id) || _subscribedThisSession.ContainsKey(id));

        int removeAfterSub = 0;
        int directRemove = 0;
        int kept = 0;
        var seenVideoKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < snapshot.Length; i++)
        {
            var item = snapshot[i];
            if (!seenVideoKeys.Add(item.Key))
                continue;

            bool willRemove = item.ShouldCleanup && item.CanCleanOnBilibili && !item.CleanedInSession;
            if (!willRemove)
            {
                kept++;
                continue;
            }

            if (item.CleanupIntent == CleanupIntent.AfterSuccessfulSubscription
                && item.ShouldSubscribe
                && item.SelectedWorkshopIds.Count > 0)
            {
                removeAfterSub++;
            }
            else
            {
                directRemove++;
            }
        }

        int pendingRemoval = removeAfterSub + directRemove;
        return new WorkbenchExecutionSummary(
            PendingSubscriptionCount: space.UniqueItemCount,
            PendingRemovalVideoCount: pendingRemoval,
            RemoveAfterSubscribeVideoCount: removeAfterSub,
            DirectRemovalVideoCount: directRemove,
            KeptVideoCount: kept,
            SpaceSummary: space,
            CanExecute: space.UniqueItemCount > 0 || pendingRemoval > 0);
    }

    /// <summary>
    /// V3 unified contract (Astra Section 05.2 / 10.1): unique pending Workshop subscriptions sorted largest-first.
    /// </summary>
    public PendingSubscriptionEntry[] GetPendingSubscriptions() =>
        GetExecutionSummary().SpaceSummary.ItemsLargestFirst;

    public BilibiliTabCounts GetTabCounts(int cachedHistoryCount = 0) =>
        BilibiliTabCounts.FromSummary(BuildSummary(), cachedHistoryCount);

    public BilibiliHarvestItem[] GetFilteredItems(WorkbenchScope scope) =>
        ResolveScopeItems(scope);

    private BilibiliHarvestItem[] ResolveScopeItems(WorkbenchScope scope)
    {
        BilibiliHarvestItem[] snapshot;
        lock (_itemsSync) snapshot = _items.ToArray();

        if (scope.ItemKeys is { Count: > 0 } keys)
        {
            var keySet = new HashSet<string>(keys, StringComparer.Ordinal);
            return snapshot.Where(i => keySet.Contains(i.Key)).ToArray();
        }

        var bucket = MapTabToBucket(scope.Tab);
        if (bucket is null)
            return [];

        string query = (scope.SearchQuery ?? "").Trim();
        return snapshot
            .Where(i => i.Bucket == bucket.Value && MatchesSearchQuery(i, query))
            .ToArray();
    }

    private static BilibiliHarvestBucket? MapTabToBucket(BilibiliTabKey tab) => tab switch
    {
        BilibiliTabKey.HighConfidence => BilibiliHarvestBucket.HighConfidence,
        BilibiliTabKey.AlreadyOwned => BilibiliHarvestBucket.AlreadyOwned,
        BilibiliTabKey.NeedsReview => BilibiliHarvestBucket.NeedsReview,
        BilibiliTabKey.SuspectedFakeCloudOnly => BilibiliHarvestBucket.SuspectedFakeCloudOnly,
        BilibiliTabKey.SuspectedCompilation => BilibiliHarvestBucket.SuspectedCompilation,
        BilibiliTabKey.Unmatched => BilibiliHarvestBucket.Unmatched,
        BilibiliTabKey.IgnoredNonWallpaper => BilibiliHarvestBucket.IgnoredNonWallpaper,
        BilibiliTabKey.History => null,
        _ => null
    };

    private static bool MatchesSearchQuery(BilibiliHarvestItem item, string query)
    {
        if (query.Length == 0) return true;
        return (item.Video.Title?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
            || (item.Video.OwnerName?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
            || (item.Video.Bvid?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);
    }
}
