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
    /// Post-restore reconciliation for untouched auto items (Bug 7): promotes NeedsReview/HighConfidence
    /// items with a high-confidence owned match to AlreadyOwned, and applies default auto-cleanup
    /// to untouched AlreadyOwned, SuspectedFakeCloudOnly, Unmatched, and empty SuspectedCompilation items.
    /// Intentionally kept separate from RestoreFromCheckpoint so unit tests see exact checkpoint state.
    /// </summary>
    public int ReconcileRestoredAutoItems()
    {
        bool autoCleanup = _activePreferences.AutoCleanupOnSelect;
        int reconciled = 0;

        lock (_itemsSync)
        {
            for (int i = 0; i < _items.Count; i++)
            {
                var item = _items[i];
                bool changed = false;

                // Bug 11: promote items trapped in Unmatched / SuspectedFakeCloudOnly / NeedsReview even when
                // the user already manually picked a candidate, without overwriting selection or cleanup state.
                if (item.Bucket is BilibiliHarvestBucket.Unmatched or BilibiliHarvestBucket.SuspectedFakeCloudOnly or BilibiliHarvestBucket.NeedsReview
                    && item.Candidates.Count > 0)
                {
                    var exactIds = new HashSet<ulong>(item.DirectIds.ExplicitIds);
                    for (int c = 0; c < item.Candidates.Count; c++)
                    {
                        if (item.Candidates[c].IsExactIdMatch)
                            exactIds.Add(item.Candidates[c].Item.Id);
                    }
                    var directResolved = item.Candidates
                        .Where(c => exactIds.Contains(c.Item.Id) && !c.HasTitleConflict)
                        .Select(c => c.Item)
                        .ToArray();
                    var effectiveClass = item.SourceClassification == BilibiliVideoClassification.IgnoredNonWallpaper
                        ? BilibiliVideoClassification.GenuineSingleWallpaper
                        : item.SourceClassification;
                    var rebucketed = BilibiliHarvestMatcher.ClassifyHarvestBucket(
                        effectiveClass,
                        directResolved,
                        item.FakeShare,
                        item.Candidates,
                        IsOwned,
                        item.CleanedTitle.CleanedQuery);
                    if (ShouldPromoteBucket(item.Bucket, rebucketed))
                    {
                        item.Bucket = rebucketed;
                        if (rebucketed == BilibiliHarvestBucket.AlreadyOwned)
                        {
                            var ownedHighIds = CollectHighConfidenceOwnedIds(item.Candidates, IsOwned);
                            if (ownedHighIds.Length > 0)
                                item.AlreadyOwnedWorkshopIds = ownedHighIds;
                            else if (IsOwned(item.Candidates[0].Item))
                                item.AlreadyOwnedWorkshopIds = [item.Candidates[0].Item.Id];
                            if (item.SelectionIntent == CandidateSelectionIntent.Auto && item.SelectedWorkshopIds.Count == 0)
                            {
                                item.ShouldSubscribe = false;
                                item.StatusNote = UiText.Get("壁纸已在本地库中，无需重复订阅（可按需勾选清理视频）");
                            }
                        }
                        changed = true;
                    }
                }

                // Bug 7: apply default cleanup only to untouched auto items.
                if (!item.CleanupUserTouched
                    && item.SelectionIntent == CandidateSelectionIntent.Auto
                    && !item.CleanedInSession
                    && item.SelectedWorkshopIds.Count == 0)
                {
                    bool isEmptyCompilation = item.Bucket == BilibiliHarvestBucket.SuspectedCompilation
                        && item.ParsedCompilationItems.Length == 0
                        && item.Candidates.Count == 0;
                    bool eligibleForDefaultCleanup = item.Bucket is BilibiliHarvestBucket.AlreadyOwned
                        or BilibiliHarvestBucket.SuspectedFakeCloudOnly
                        or BilibiliHarvestBucket.Unmatched
                        || isEmptyCompilation;

                    if (eligibleForDefaultCleanup
                        && autoCleanup
                        && item.CleanupIntent == CleanupIntent.None
                        && item.CanCleanOnBilibili
                        && !item.CleanedInSession)
                    {
                        item.ShouldCleanup = true;
                        item.CleanupIntent = CleanupIntent.ExplicitRemoval;
                        changed = true;
                    }
                }

                if (changed)
                    reconciled++;
            }
        }

        return reconciled;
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

    /// <summary>
    /// Unified list of all videos queued for Bilibili Watch Later / Favorite removal across all tabs.
    /// </summary>
    public PendingRemovalEntry[] GetPendingRemovals()
    {
        BilibiliHarvestItem[] snapshot;
        lock (_itemsSync) snapshot = _items.ToArray();

        var list = new List<PendingRemovalEntry>();
        for (int i = 0; i < snapshot.Length; i++)
        {
            var item = snapshot[i];
            if (item.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper
                || !item.ShouldCleanup
                || item.CleanedInSession
                || !item.CanCleanOnBilibili)
            {
                continue;
            }

            bool isRetry = item.SubscribedInSession && item.CleanupIntent == CleanupIntent.AfterSuccessfulSubscription;
            bool isAfterSub = !item.SubscribedInSession
                && item.CleanupIntent == CleanupIntent.AfterSuccessfulSubscription
                && item.ShouldSubscribe
                && item.SelectedWorkshopIds.Count > 0;
            string reasonText = isRetry
                ? UiText.Get("已订阅，待重试移出")
                : isAfterSub
                    ? UiText.Get("订阅成功后移出")
                    : UiText.Get("不订阅，直接移出");

            list.Add(new PendingRemovalEntry(
                ItemKey: item.Key,
                Tab: BilibiliHarvestSpaceStats.MapBucketToTab(item.Bucket),
                Title: string.IsNullOrWhiteSpace(item.Video.Title) ? item.Key : item.Video.Title,
                CoverUrl: item.Video.CoverUrl,
                SourceName: item.Video.SourceName ?? "",
                SourceKind: item.Video.SourceKind,
                CleanupIntent: item.CleanupIntent,
                SubscribedInSession: item.SubscribedInSession,
                IsAfterSubscribe: isAfterSub,
                ReasonText: reasonText));
        }

        return list.ToArray();
    }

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
