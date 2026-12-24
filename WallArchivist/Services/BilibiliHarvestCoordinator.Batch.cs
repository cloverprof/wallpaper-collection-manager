namespace WallArchivist.Services;

internal sealed partial class BilibiliHarvestCoordinator
{
    public BucketBatchActionResult BatchSelectFirstInBucket(
        BilibiliHarvestBucket bucket,
        BilibiliCandidatePolicy policy,
        bool? autoCleanupOnSelect = null) =>
        BatchSelectFirstInBucket(bucket, policy, autoCleanupOnSelect, includeManualRows: true);

    public BucketBatchActionResult BatchSelectFirstInBucket(
        BilibiliHarvestBucket bucket,
        BilibiliCandidatePolicy policy,
        bool? autoCleanupOnSelect,
        bool includeManualRows)
    {
        BilibiliHarvestItem[] bucketItems = SnapshotBucketItems(bucket);
        return BatchSelectFirstOnItems(bucket, bucketItems, policy, autoCleanupOnSelect, includeManualRows);
    }

    /// <summary>
    /// V3 unified contract (Astra Section 10.1): selects recommended candidates for unselected items
    /// inside <paramref name="scope"/> while protecting existing manual picks and explicit rejections.
    /// </summary>
    public BucketBatchActionResult SelectRecommended(WorkbenchScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var items = ResolveScopeItems(scope)
            .Where(i => i.Bucket != BilibiliHarvestBucket.IgnoredNonWallpaper)
            .ToArray();
        var bucket = MapTabToBucket(scope.Tab) ?? BilibiliHarvestBucket.HighConfidence;
        if (items.Length == 0)
            return new BucketBatchActionResult(bucket, 0, 0, 0, 0, 0, new BucketSelectionUndoSnapshot(bucket, []));
        var policy = _activePreferences.GetPolicyForBucket(bucket);
        var result = BatchSelectFirstOnItems(bucket, items, policy, _activePreferences.AutoCleanupOnSelect, includeManualRows: false);
        PushBatchUndo(result.UndoSnapshot);
        return result;
    }

    /// <summary>
    /// V3 unified contract (Astra Section 10.1): clears pending subscriptions in <paramref name="scope"/>
    /// while preserving existing removal intents (AfterSuccessfulSubscription -> ExplicitRemoval).
    /// </summary>
    public BucketBatchActionResult DeselectAll(WorkbenchScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var items = ResolveScopeItems(scope)
            .Where(i => i.Bucket != BilibiliHarvestBucket.IgnoredNonWallpaper)
            .ToArray();
        var bucket = MapTabToBucket(scope.Tab) ?? BilibiliHarvestBucket.HighConfidence;
        if (items.Length == 0)
            return new BucketBatchActionResult(bucket, 0, 0, 0, 0, 0, new BucketSelectionUndoSnapshot(bucket, []));
        var result = BatchClearSubscriptionsOnItems(bucket, items);
        PushBatchUndo(result.UndoSnapshot);
        return result;
    }

    /// <summary>
    /// Unselects all subscriptions across ALL items in <paramref name="bucket"/>, marks them ManualNone,
    /// and preserves removal intent (AfterSuccessfulSubscription -> ExplicitRemoval; ExplicitRemoval stays).
    /// </summary>
    public BucketBatchActionResult BatchClearSubscriptionsInBucket(BilibiliHarvestBucket bucket)
    {
        BilibiliHarvestItem[] bucketItems = SnapshotBucketItems(bucket);
        return BatchClearSubscriptionsOnItems(bucket, bucketItems);
    }

    public BucketBatchActionResult BatchResetAutoInBucket(
        BilibiliHarvestBucket bucket,
        BilibiliCandidatePolicy policy,
        bool? autoCleanupOnSelect = null)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var normPolicy = policy.Normalize(BilibiliCandidatePolicy.GetDefaultMinVisualPercent(bucket));
        bool effectiveAutoCleanup = autoCleanupOnSelect ?? _activePreferences.AutoCleanupOnSelect;

        BilibiliHarvestItem[] bucketItems = SnapshotBucketItems(bucket);
        var undo = CaptureBucketSnapshot(bucket, bucketItems);

        int eligibleItems = 0;
        int selectedVideos = 0;
        int ineligibleItems = 0;
        var uniqueIds = new HashSet<ulong>();

        foreach (var item in bucketItems)
        {
            item.SelectionIntent = CandidateSelectionIntent.Auto;
            item.ManualWorkshopId = null;
            item.IsManualPickFilteredOut = false;
            item.CleanupUserTouched = false;
            if (item.CleanupIntent is CleanupIntent.ExplicitRemoval or CleanupIntent.ExplicitKeep)
            {
                item.CleanupIntent = CleanupIntent.None;
                item.ShouldCleanup = false;
            }

            ApplyPolicyToSingleItem(item, normPolicy, effectiveAutoCleanup, out bool hasAnyEligible);
            if (hasAnyEligible) eligibleItems++;
            else ineligibleItems++;

            if (item.ShouldSubscribe && item.SelectedWorkshopIds.Count > 0)
            {
                selectedVideos++;
                foreach (ulong id in item.SelectedWorkshopIds)
                    uniqueIds.Add(id);
            }
        }

        return new BucketBatchActionResult(
            Bucket: bucket,
            TotalItemsInBucket: bucketItems.Length,
            EligibleItemCount: eligibleItems,
            SelectedVideoCount: selectedVideos,
            UniqueWorkshopIdCount: uniqueIds.Count,
            IneligibleItemCount: ineligibleItems,
            UndoSnapshot: undo);
    }

    /// <summary>
    /// V3 unified contract (Astra Section 04.1 / 10.1): batch Steam-only candidate lookup for items
    /// inside <paramref name="scope"/> missing candidates (zero Bilibili API calls!).
    /// Never overwrites manual picks or explicit rejections, and pushes one undo snapshot.
    /// </summary>
    public async Task<WorkbenchLookupResult> LookupCandidatesAsync(
        WorkbenchScope scope,
        IProgress<WorkbenchLookupProgress>? progress,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var scopeItems = ResolveScopeItems(scope)
            .Where(i => i.Bucket != BilibiliHarvestBucket.IgnoredNonWallpaper)
            .ToArray();

        if (scopeItems.Length == 0)
            return new WorkbenchLookupResult(0, 0, 0, [], null);

        var bucket = MapTabToBucket(scope.Tab) ?? BilibiliHarvestBucket.Unmatched;
        var undo = CaptureBucketSnapshot(bucket, scopeItems);
        var options = new BilibiliHarvestOptions(IsDryRun: true, FetchDetailsAndPinnedComments: false, EnableCoverOcrFallback: false);

        int completed = 0;
        int succeeded = 0;
        int failedCount = 0;
        var failedKeys = new List<string>();
        var failedSync = new object();

        await Parallel.ForEachAsync(scopeItems, new ParallelOptions
        {
            MaxDegreeOfParallelism = 2,
            CancellationToken = ct
        }, async (item, token) =>
        {
            token.ThrowIfCancellationRequested();
            string query = !string.IsNullOrWhiteSpace(item.CleanedTitle.CleanedQuery)
                ? item.CleanedTitle.CleanedQuery
                : (item.Video.Title ?? "");

            bool ok = false;
            try
            {
                if (item.Bucket == BilibiliHarvestBucket.SuspectedCompilation && item.ParsedCompilationItems.Length > 0)
                {
                    ok = await ResolveCompilationItemAsync(item, options, token);
                }
                else if (query.Length >= 2)
                {
                    var hits = await SearchWithCacheAsync(query, options.Sort, requiredTypeTag: null, options.RatingFilter, token);
                    if (hits.Count > 0)
                    {
                        RankedCandidateResult[] existingSnapshot;
                        HashSet<ulong> existingIds;
                        var mergedRaw = new List<WorkshopRemoteItem>();
                        lock (_itemsSync)
                        {
                            existingSnapshot = item.Candidates.ToArray();
                            existingIds = new HashSet<ulong>(existingSnapshot.Select(c => c.Item.Id));
                            mergedRaw.AddRange(existingSnapshot.Select(c => c.Item));
                        }
                        foreach (var h in hits)
                        {
                            if (existingIds.Add(h.Id))
                                mergedRaw.Add(h);
                        }
                        var srcFeature = await LoadBiliCoverFeatureAsync(item, allowNetworkFetch: false, token);
                        var newOnly = mergedRaw.Where(w => existingSnapshot.All(c => c.Item.Id != w.Id))
                            .Take(MaxRetainedCandidatesPerVideo)
                            .ToArray();
                        var candFeatures = srcFeature is not null && newOnly.Length > 0
                            ? await LoadCandidateFeaturesParallelAsync(srcFeature, newOnly, token, maxParallelism: 2)
                            : new Dictionary<ulong, CoverFeatureProfile>();
                        var evidence = ComputeCoverEvidence(srcFeature, candFeatures);
                        var analysis = ScreenshotTitleCleaner.Analyze(query);
                        var ranking = ScreenshotVisualScorer.RankCandidatesWithEvidence(
                            analysis, mergedRaw, evidence, new HashSet<ulong>(item.DirectIds.ExplicitIds));

                        // Append-only under lock: NEVER replay a pre-await snapshot over concurrent user choices/cleanup toggles.
                        lock (_itemsSync)
                        {
                            var merged = new List<RankedCandidateResult>(MaxRetainedCandidatesPerVideo);
                            var mergedIds = new HashSet<ulong>();
                            foreach (var old in item.Candidates)
                            {
                                if (mergedIds.Add(old.Item.Id)) merged.Add(old);
                            }
                            foreach (var ranked in ranking.Candidates)
                            {
                                if (merged.Count >= MaxRetainedCandidatesPerVideo) break;
                                if (mergedIds.Add(ranked.Item.Id))
                                {
                                    merged.Add(ranked);
                                    item.CandidateMatchOrigins.TryAdd(ranked.Item.Id, CandidateMatchOrigin.SearchMatch);
                                }
                            }
                            item.Candidates = merged.ToArray();
                        }
                        ok = true;
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"Batch lookup failed for {item.Key}: {ex.GetType().Name}");
            }

            int failsSnapshot;
            if (ok)
            {
                Interlocked.Increment(ref succeeded);
                failsSnapshot = Volatile.Read(ref failedCount);
            }
            else
            {
                lock (failedSync) failedKeys.Add(item.Key);
                failsSnapshot = Interlocked.Increment(ref failedCount);
            }

            int done = Interlocked.Increment(ref completed);
            progress?.Report(new WorkbenchLookupProgress(done, scopeItems.Length, Volatile.Read(ref succeeded), failsSnapshot, item.Key));
        });

        string[] failedArray;
        lock (failedSync) failedArray = failedKeys.ToArray();
        PushBatchUndo(undo);
        return new WorkbenchLookupResult(scopeItems.Length, succeeded, failedArray.Length, failedArray, undo);
    }

    public int RestoreBucketSelectionSnapshot(BucketSelectionUndoSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var byKey = new Dictionary<string, BilibiliHarvestItem>(StringComparer.Ordinal);
        lock (_itemsSync)
        {
            for (int i = 0; i < _items.Count; i++)
                byKey[_items[i].Key] = _items[i];
        }

        int restored = 0;
        foreach (var entry in snapshot.Items)
        {
            if (!byKey.TryGetValue(entry.ItemKey, out var item))
                continue;
            ApplyItemSnapshot(item, entry);
            restored++;
        }
        return restored;
    }

    private BucketBatchActionResult BatchSelectFirstOnItems(
        BilibiliHarvestBucket bucket,
        BilibiliHarvestItem[] targetItems,
        BilibiliCandidatePolicy policy,
        bool? autoCleanupOnSelect,
        bool includeManualRows)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var normPolicy = policy.Normalize(BilibiliCandidatePolicy.GetDefaultMinVisualPercent(bucket));
        bool effectiveAutoCleanup = autoCleanupOnSelect ?? _activePreferences.AutoCleanupOnSelect;
        var undo = CaptureBucketSnapshot(bucket, targetItems);

        int eligibleItems = 0;
        int selectedVideos = 0;
        int ineligibleItems = 0;
        var uniqueIds = new HashSet<ulong>();

        foreach (var item in targetItems)
        {
            if (item.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper)
                continue;
            if (!includeManualRows && item.SelectionIntent != CandidateSelectionIntent.Auto)
            {
                var curEval = EvaluateItem(item, normPolicy);
                if (curEval.Eligible.Length > 0) eligibleItems++;
                else ineligibleItems++;
                if (item.ShouldSubscribe && item.SelectedWorkshopIds.Count > 0)
                {
                    selectedVideos++;
                    foreach (ulong id in item.SelectedWorkshopIds)
                        uniqueIds.Add(id);
                }
                continue;
            }

            NormalizeLegacyCleanupIntent(item);
            var eval = EvaluateItem(item, normPolicy);

            item.SelectionIntent = CandidateSelectionIntent.Auto;
            item.ManualWorkshopId = null;
            item.IsManualPickFilteredOut = false;
            item.ManualSoftOverrides.Clear();
            item.SelectedWorkshopIds.Clear();

            if (eval.Eligible.Length > 0)
            {
                eligibleItems++;
                if (BilibiliCompareViewModel.ResolveCardTemplate(item) == BilibiliCardTemplateKind.Compilation
                    && item.DirectIds.ExplicitIds.Length >= 2)
                {
                    foreach (var cand in eval.Eligible)
                    {
                        var origin = item.GetCandidateMatchOrigin(cand);
                        if (origin is CandidateMatchOrigin.TrustedDirectId or CandidateMatchOrigin.AiProvidedId)
                        {
                            item.SelectedWorkshopIds.Add(cand.Item.Id);
                            uniqueIds.Add(cand.Item.Id);
                        }
                    }
                    if (item.SelectedWorkshopIds.Count == 0)
                    {
                        ulong topId = eval.Eligible[0].Item.Id;
                        item.SelectedWorkshopIds.Add(topId);
                        uniqueIds.Add(topId);
                    }
                    item.ShouldSubscribe = true;
                    item.SubscribedInSession = false;
                    item.ActiveWorkshopId = item.SelectedWorkshopIds[0];
                    selectedVideos++;
                    TransitionCleanupOnAutoSelect(item, effectiveAutoCleanup);
                }
                else
                {
                    ulong topId = eval.Eligible[0].Item.Id;
                    item.SelectedWorkshopIds.Add(topId);
                    item.ShouldSubscribe = true;
                    item.SubscribedInSession = false;
                    item.ActiveWorkshopId = topId;
                    selectedVideos++;
                    uniqueIds.Add(topId);
                    TransitionCleanupOnAutoSelect(item, effectiveAutoCleanup);
                }
            }
            else
            {
                ineligibleItems++;
                item.ShouldSubscribe = false;
                item.ActiveWorkshopId = item.Candidates.FirstOrDefault()?.Item.Id;
                TransitionCleanupOnAutomaticUnselect(item);
            }
        }

        return new BucketBatchActionResult(
            Bucket: bucket,
            TotalItemsInBucket: targetItems.Length,
            EligibleItemCount: eligibleItems,
            SelectedVideoCount: selectedVideos,
            UniqueWorkshopIdCount: uniqueIds.Count,
            IneligibleItemCount: ineligibleItems,
            UndoSnapshot: undo);
    }

    private static BucketBatchActionResult BatchClearSubscriptionsOnItems(
        BilibiliHarvestBucket bucket,
        BilibiliHarvestItem[] targetItems)
    {
        var undo = CaptureBucketSnapshot(bucket, targetItems);

        foreach (var item in targetItems)
        {
            if (item.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper)
                continue;
            NormalizeLegacyCleanupIntent(item);
            item.SelectedWorkshopIds.Clear();
            if (item.CompilationEntries is { Count: > 0 } entries)
            {
                var updated = new CompilationEntry[entries.Count];
                for (int i = 0; i < entries.Count; i++)
                    updated[i] = entries[i] with { SelectedWorkshopId = null };
                item.CompilationEntries = updated;
            }
            item.ShouldSubscribe = false;
            item.SelectionIntent = CandidateSelectionIntent.ManualNone;
            item.ManualWorkshopId = null;
            item.IsManualPickFilteredOut = false;
            TransitionCleanupOnUserDeselect(item);
        }

        return new BucketBatchActionResult(
            Bucket: bucket,
            TotalItemsInBucket: targetItems.Length,
            EligibleItemCount: 0,
            SelectedVideoCount: 0,
            UniqueWorkshopIdCount: 0,
            IneligibleItemCount: targetItems.Length,
            UndoSnapshot: undo);
    }

    private BilibiliHarvestItem[] SnapshotBucketItems(BilibiliHarvestBucket bucket)
    {
        lock (_itemsSync)
            return _items.Where(i => i.Bucket == bucket).ToArray();
    }

    private static BucketSelectionUndoSnapshot CaptureBucketSnapshot(
        BilibiliHarvestBucket bucket,
        BilibiliHarvestItem[] items)
    {
        var entries = new BucketSelectionItemSnapshot[items.Length];
        for (int i = 0; i < items.Length; i++)
            entries[i] = CaptureSingleItemSnapshot(items[i]);
        return new BucketSelectionUndoSnapshot(bucket, entries);
    }
}
