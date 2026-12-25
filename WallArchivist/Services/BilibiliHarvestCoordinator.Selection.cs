namespace WallArchivist.Services;

internal sealed partial class BilibiliHarvestCoordinator
{
    public void SetCandidateFilter(WorkshopCandidateFilter? filter)
    {
        _activeFilter = filter ?? WorkshopCandidateFilter.Default;
        BilibiliHarvestItem[] snapshot;
        lock (_itemsSync) snapshot = _items.ToArray();
        foreach (var item in snapshot)
        {
            if (item.SelectedWorkshopIds.Count == 0) continue;
            int removed = item.SelectedWorkshopIds.RemoveAll(id =>
            {
                var cand = item.Candidates.FirstOrDefault(c => c.Item.Id == id);
                return cand is not null && !_activeFilter.Allows(cand.Item);
            });
            if (removed > 0)
            {
                if (item.SelectedWorkshopIds.Count == 0)
                {
                    item.ShouldSubscribe = false;
                    if (item.SelectionIntent == CandidateSelectionIntent.ManualPick)
                    {
                        item.IsManualPickFilteredOut = true;
                        TransitionCleanupOnFilterHide(item);
                    }
                    else
                    {
                        TransitionCleanupOnAutomaticUnselect(item);
                    }
                }
            }
        }
    }

    public bool IsSubscribedInSession(ulong workshopId) =>
        workshopId != 0 && _subscribedThisSession.ContainsKey(workshopId);

    public bool TrySelectCandidate(BilibiliHarvestItem item, ulong? workshopId) =>
        TrySelectCandidate(item, workshopId, autoCleanupOnSelect: null);

    public bool TrySelectCandidate(BilibiliHarvestItem item, ulong? workshopId, bool? autoCleanupOnSelect)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper)
            return false;

        NormalizeLegacyCleanupIntent(item);

        if (workshopId is null)
        {
            item.SelectedWorkshopIds.Clear();
            item.ShouldSubscribe = false;
            item.SelectionIntent = CandidateSelectionIntent.ManualNone;
            item.ManualWorkshopId = null;
            item.IsManualPickFilteredOut = false;
            TransitionCleanupOnUserDeselect(item);
            return true;
        }

        if (!CanSelectCandidate(item, workshopId.Value))
            return false;

        item.SelectedWorkshopIds.Clear();
        item.SelectedWorkshopIds.Add(workshopId.Value);
        item.ShouldSubscribe = true;
        item.SubscribedInSession = false;
        item.SelectionIntent = CandidateSelectionIntent.ManualPick;
        item.ManualWorkshopId = workshopId.Value;
        item.ActiveWorkshopId = workshopId.Value;
        item.IsManualPickFilteredOut = false;
        item.ManualSoftOverrides.Remove(workshopId.Value);
        TransitionCleanupOnManualSelect(item, autoCleanupOnSelect ?? _activePreferences.AutoCleanupOnSelect);
        return true;
    }

    /// <summary>
    /// Direct soft-limit override ("仍选此项") with zero modal confirmation popup.
    /// Per V3 Astra Section 06.2: shares the exact same CleanupIntent state machine as normal
    /// manual picks (defaults to AfterSuccessfulSubscription unless user explicitly kept video).
    /// </summary>
    public bool TrySelectCandidateWithSoftOverride(
        BilibiliHarvestItem item,
        ulong workshopId,
        IReadOnlyCollection<CandidateExclusionReasonKind> softReasons,
        out BucketSelectionItemSnapshot? undoSnapshot)
    {
        ArgumentNullException.ThrowIfNull(item);
        undoSnapshot = null;

        if (workshopId == 0 || item.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper)
        {
            return false;
        }

        var cand = item.Candidates.FirstOrDefault(c => c.Item.Id == workshopId);
        if (cand is null || !CanSelectCandidate(item, workshopId) || cand.HasTitleConflict)
            return false;

        if (softReasons is not null)
        {
            foreach (var r in softReasons)
            {
                if (BilibiliCandidateDecision.IsHardExclusion(r))
                    return false;
            }
        }

        var eval = EvaluateItem(item);
        var excluded = eval.Excluded.FirstOrDefault(e => e.Candidate.Item.Id == workshopId);
        var reasonsToRecord = excluded is not null
            ? excluded.AllReasons
            : (softReasons?.ToArray() ?? []);
        if (reasonsToRecord.Any(BilibiliCandidateDecision.IsHardExclusion))
            return false;

        undoSnapshot = CaptureSingleItemSnapshot(item);
        NormalizeLegacyCleanupIntent(item);

        item.SelectedWorkshopIds.Clear();
        item.SelectedWorkshopIds.Add(workshopId);
        item.ShouldSubscribe = true;
        item.SubscribedInSession = false;
        item.SelectionIntent = CandidateSelectionIntent.ManualPick;
        item.ManualWorkshopId = workshopId;
        item.ActiveWorkshopId = workshopId;
        item.IsManualPickFilteredOut = false;
        if (reasonsToRecord.Length > 0)
            item.ManualSoftOverrides[workshopId] = reasonsToRecord.Distinct().ToArray();
        else
            item.ManualSoftOverrides.Remove(workshopId);

        // Honor user's AutoCleanupOnSelect preference consistently across all manual pick paths.
        TransitionCleanupOnManualSelect(item, explicitAutoCleanup: _activePreferences.AutoCleanupOnSelect);
        PushSingleUndo(undoSnapshot);
        return true;
    }

    public void SelectCandidate(BilibiliHarvestItem item, ulong? workshopId) =>
        TrySelectCandidate(item, workshopId);

    /// <summary>
    /// V3 unified contract (Astra Section 10.1): selects a candidate (normal, soft-override, or recommended).
    /// Always runs through BilibiliCandidateDecision + service-level validation so Inspector, cards,
    /// and keyboard shortcuts share one exact policy and never drop soft-override reasons.
    /// </summary>
    public WorkbenchMutationResult SelectCandidate(
        string itemKey,
        ulong workshopId,
        WorkbenchSelectionMode selectionMode = WorkbenchSelectionMode.Normal)
    {
        var item = FindItemByKey(itemKey);
        if (item is null)
            return new WorkbenchMutationResult(false, itemKey, WorkbenchActionReason.InvalidItem);
        if (item.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper)
            return new WorkbenchMutationResult(false, item.Key, WorkbenchActionReason.IgnoredVideo);

        var eval = EvaluateItem(item);
        if (selectionMode == WorkbenchSelectionMode.Recommended)
        {
            if (eval.RecommendedId is not { } recId)
                return new WorkbenchMutationResult(false, item.Key, WorkbenchActionReason.InvalidCandidate);
            workshopId = recId;
        }

        if (workshopId == 0)
            return new WorkbenchMutationResult(false, item.Key, WorkbenchActionReason.InvalidCandidate);

        var cand = item.Candidates.FirstOrDefault(c => c.Item.Id == workshopId);
        if (cand is null)
            return new WorkbenchMutationResult(false, item.Key, WorkbenchActionReason.InvalidCandidate);

        var excluded = eval.Excluded.FirstOrDefault(e => e.Candidate.Item.Id == workshopId);
        var decision = BilibiliCandidateDecision.Evaluate(item, cand, excluded);
        if (item.AlreadyOwnedWorkshopIds.Contains(workshopId) || IsOwned(cand.Item)
            || decision.HardReasons.Contains(CandidateExclusionReasonKind.AlreadyOwned)
            || decision.HardReasons.Contains(CandidateExclusionReasonKind.AlreadySubscribed))
        {
            return new WorkbenchMutationResult(false, item.Key, WorkbenchActionReason.AlreadyOwned);
        }
        if (cand.HasTitleConflict || decision.HardReasons.Contains(CandidateExclusionReasonKind.TitleConflict))
            return new WorkbenchMutationResult(false, item.Key, WorkbenchActionReason.TitleConflict);
        if (decision.IsHardBlocked)
            return new WorkbenchMutationResult(false, item.Key, WorkbenchActionReason.HardBlocked);

        if (selectionMode == WorkbenchSelectionMode.SoftOverride || decision.CanOverrideSoft)
        {
            var softReasons = excluded?.AllReasons ?? decision.SoftReasons;
            if (!TrySelectCandidateWithSoftOverride(item, workshopId, softReasons, out var snap))
                return new WorkbenchMutationResult(false, item.Key, WorkbenchActionReason.HardBlocked);
            return new WorkbenchMutationResult(true, item.Key, WorkbenchActionReason.None, snap);
        }

        var undo = CaptureSingleItemSnapshot(item);
        if (!TrySelectCandidate(item, workshopId, autoCleanupOnSelect: _activePreferences.AutoCleanupOnSelect))
            return new WorkbenchMutationResult(false, item.Key, WorkbenchActionReason.HardBlocked);

        PushSingleUndo(undo);
        return new WorkbenchMutationResult(true, item.Key, WorkbenchActionReason.None, undo);
    }

    /// <summary>
    /// V3 unified contract (Astra Section 10.1): deselects a candidate without dropping removal intent.
    /// </summary>
    public WorkbenchMutationResult DeselectCandidate(string itemKey, ulong workshopId)
    {
        var item = FindItemByKey(itemKey);
        if (item is null)
            return new WorkbenchMutationResult(false, itemKey, WorkbenchActionReason.InvalidItem);
        if (item.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper)
            return new WorkbenchMutationResult(false, item.Key, WorkbenchActionReason.IgnoredVideo);

        var undo = CaptureSingleItemSnapshot(item);
        NormalizeLegacyCleanupIntent(item);

        bool removed = item.SelectedWorkshopIds.Remove(workshopId);
        if (!removed && workshopId != 0)
            return new WorkbenchMutationResult(false, item.Key, WorkbenchActionReason.InvalidCandidate);

        // Keep compilation entry selections synchronized when a workshop ID is removed via space drawer.
        if (item.CompilationEntries is { Count: > 0 } entries)
        {
            var updated = new CompilationEntry[entries.Count];
            for (int i = 0; i < entries.Count; i++)
            {
                updated[i] = entries[i].SelectedWorkshopId == workshopId
                    ? entries[i] with { SelectedWorkshopId = null }
                    : entries[i];
            }
            item.CompilationEntries = updated;
        }

        item.ShouldSubscribe = item.SelectedWorkshopIds.Count > 0;
        item.SelectionIntent = item.ShouldSubscribe
            ? CandidateSelectionIntent.ManualPick
            : CandidateSelectionIntent.ManualNone;
        item.ManualWorkshopId = item.ShouldSubscribe ? item.SelectedWorkshopIds[0] : null;
        item.IsManualPickFilteredOut = false;
        TransitionCleanupOnUserDeselect(item);
        PushSingleUndo(undo);
        return new WorkbenchMutationResult(true, item.Key, WorkbenchActionReason.None, undo);
    }

    /// <summary>
    /// V3 unified contract (Astra Section 10.1): skips the video and explicitly keeps it in Watch Later / Favorites.
    /// </summary>
    public WorkbenchMutationResult SkipVideo(string itemKey)
    {
        var item = FindItemByKey(itemKey);
        if (item is null)
            return new WorkbenchMutationResult(false, itemKey, WorkbenchActionReason.InvalidItem);
        if (item.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper)
            return new WorkbenchMutationResult(false, item.Key, WorkbenchActionReason.IgnoredVideo);

        var undo = CaptureSingleItemSnapshot(item);
        item.SelectedWorkshopIds.Clear();
        if (item.CompilationEntries is { Count: > 0 } entries)
        {
            var updated = new CompilationEntry[entries.Count];
            for (int i = 0; i < entries.Count; i++)
                updated[i] = entries[i] with { SelectedWorkshopId = null, IsExplicitlySkipped = true };
            item.CompilationEntries = updated;
        }
        item.ShouldSubscribe = false;
        item.SelectionIntent = CandidateSelectionIntent.ManualNone;
        item.ManualWorkshopId = null;
        item.IsManualPickFilteredOut = false;
        TransitionCleanupOnSkip(item);
        PushSingleUndo(undo);
        return new WorkbenchMutationResult(true, item.Key, WorkbenchActionReason.None, undo);
    }

    /// <summary>
    /// Atomically clears any selected Workshop IDs and marks a duplicate-peer video as cleanup-only
    /// with a single undo stack entry.
    /// </summary>
    public WorkbenchMutationResult SetDuplicatePeerCleanupOnly(string itemKey)
    {
        var item = FindItemByKey(itemKey);
        if (item is null)
            return new WorkbenchMutationResult(false, itemKey, WorkbenchActionReason.InvalidItem);
        if (item.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper)
            return new WorkbenchMutationResult(false, item.Key, WorkbenchActionReason.IgnoredVideo);

        var undo = CaptureSingleItemSnapshot(item);
        lock (_itemsSync)
        {
            item.SelectedWorkshopIds.Clear();
            item.ShouldSubscribe = false;
            item.SelectionIntent = CandidateSelectionIntent.ManualNone;
            item.ManualWorkshopId = null;
            item.IsManualPickFilteredOut = false;
            if (item.CompilationEntries is { Count: > 0 } entries)
            {
                var updated = new CompilationEntry[entries.Count];
                for (int i = 0; i < entries.Count; i++)
                    updated[i] = entries[i] with { SelectedWorkshopId = null };
                item.CompilationEntries = updated;
            }
            if (item.CanCleanOnBilibili && !item.CleanedInSession)
            {
                item.ShouldCleanup = true;
                item.CleanupIntent = CleanupIntent.ExplicitRemoval;
                item.CleanupUserTouched = true;
            }
        }

        PushSingleUndo(undo);
        return new WorkbenchMutationResult(true, item.Key, WorkbenchActionReason.None, undo);
    }

    public bool TryToggleCandidate(BilibiliHarvestItem item, ulong id) =>
        TryToggleCandidate(item, id, autoCleanupOnSelect: null);

    public bool TryToggleCandidate(BilibiliHarvestItem item, ulong id, bool? autoCleanupOnSelect)
    {
        ArgumentNullException.ThrowIfNull(item);
        var template = BilibiliCompareViewModel.ResolveCardTemplate(item);
        if (template == BilibiliCardTemplateKind.Comparison)
        {
            if (!item.SelectedWorkshopIds.Contains(id))
                return TrySelectCandidate(item, id, autoCleanupOnSelect);
            return CanSelectCandidate(item, id) && TrySelectCandidate(item, null, autoCleanupOnSelect: false);
        }
        if (template != BilibiliCardTemplateKind.Compilation || !CanSelectCandidate(item, id))
            return false;

        NormalizeLegacyCleanupIntent(item);

        bool removed = item.SelectedWorkshopIds.Remove(id);
        if (!removed)
        {
            item.SelectedWorkshopIds.Add(id);
            item.ActiveWorkshopId = id;
        }
        item.ShouldSubscribe = item.SelectedWorkshopIds.Count > 0;
        item.SubscribedInSession = false;
        item.SelectionIntent = item.ShouldSubscribe
            ? CandidateSelectionIntent.ManualPick
            : CandidateSelectionIntent.ManualNone;
        item.ManualWorkshopId = item.ShouldSubscribe ? item.SelectedWorkshopIds[0] : null;
        item.IsManualPickFilteredOut = false;

        if (item.ShouldSubscribe)
            TransitionCleanupOnManualSelect(item, autoCleanupOnSelect ?? _activePreferences.AutoCleanupOnSelect);
        else
            TransitionCleanupOnUserDeselect(item);
        return true;
    }

    /// <summary>
    /// Removes a pending Workshop subscription across all linked video/compilation sources in a single
    /// atomic compound undo record so 1 undo restores all affected sources and never pops unrelated ops.
    /// Preserves CleanupIntent (AfterSuccessfulSubscription -> ExplicitRemoval) on each affected item.
    /// </summary>
    public WorkbenchCompoundMutationResult RemovePendingSubscriptionAcrossSources(
        ulong workshopId,
        IReadOnlyList<PendingSubscriptionSource> sources)
    {
        if (workshopId == 0 || sources is not { Count: > 0 })
            return new WorkbenchCompoundMutationResult(false, 0, 0);

        var distinctKeys = new List<string>(sources.Count);
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var src in sources)
        {
            if (!string.IsNullOrWhiteSpace(src.ItemKey) && seenKeys.Add(src.ItemKey))
                distinctKeys.Add(src.ItemKey);
        }

        var itemsToMutate = new List<BilibiliHarvestItem>(distinctKeys.Count);
        foreach (string key in distinctKeys)
        {
            var found = FindItemByKey(key);
            if (found is not null && found.Bucket != BilibiliHarvestBucket.IgnoredNonWallpaper)
                itemsToMutate.Add(found);
        }
        if (itemsToMutate.Count == 0)
            return new WorkbenchCompoundMutationResult(false, 0, 0);

        var snapshots = new List<BucketSelectionItemSnapshot>(itemsToMutate.Count);
        int affectedCount = 0;

        lock (_itemsSync)
        {
            foreach (var item in itemsToMutate)
            {
                var snap = CaptureSingleItemSnapshot(item);
                bool changed = false;
                NormalizeLegacyCleanupIntent(item);

                var entryIds = sources
                    .Where(s => string.Equals(s.ItemKey, item.Key, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(s.EntryId))
                    .Select(s => s.EntryId!)
                    .ToHashSet(StringComparer.Ordinal);

                if (item.CompilationEntries is { Count: > 0 } entries)
                {
                    var updated = entries.ToArray();
                    bool entryChanged = false;
                    for (int i = 0; i < updated.Length; i++)
                    {
                        if (updated[i].SelectedWorkshopId == workshopId
                            && (entryIds.Count == 0 || entryIds.Contains(updated[i].EntryId)))
                        {
                            updated[i] = updated[i] with { SelectedWorkshopId = null };
                            entryChanged = true;
                        }
                    }
                    if (entryChanged)
                    {
                        item.CompilationEntries = updated;
                        SyncCompilationSelectionToItem(item, updated, isSelectionAction: false, autoCleanupOnSelect: false);
                        changed = true;
                    }
                }

                if (!changed && item.SelectedWorkshopIds.Remove(workshopId))
                {
                    item.ShouldSubscribe = item.SelectedWorkshopIds.Count > 0;
                    item.SelectionIntent = item.ShouldSubscribe
                        ? CandidateSelectionIntent.ManualPick
                        : CandidateSelectionIntent.ManualNone;
                    item.ManualWorkshopId = item.ShouldSubscribe ? item.SelectedWorkshopIds[0] : null;
                    item.IsManualPickFilteredOut = false;
                    TransitionCleanupOnUserDeselect(item);
                    changed = true;
                }

                if (changed)
                {
                    snapshots.Add(snap);
                    affectedCount++;
                }
            }
        }

        if (affectedCount == 0)
            return new WorkbenchCompoundMutationResult(false, 0, 0);

        var batchSnap = new BucketSelectionUndoSnapshot(itemsToMutate[0].Bucket, snapshots.ToArray());
        long undoId = PushCompoundUndo(batchSnap);
        return new WorkbenchCompoundMutationResult(true, affectedCount, undoId);
    }

    public WorkbenchUndoResult UndoOperationById(long operationId)
    {
        if (operationId <= 0)
            return new WorkbenchUndoResult(false, WorkbenchUndoKind.None, 0);

        UndoEntry entry;
        lock (_undoSync)
        {
            int idx = _undoStack.FindLastIndex(e => e.OperationId == operationId);
            if (idx < 0)
                return new WorkbenchUndoResult(false, WorkbenchUndoKind.None, 0);
            entry = _undoStack[idx];
            _undoStack.RemoveAt(idx);
        }

        return ApplyUndoEntry(entry);
    }

    public WorkbenchUndoResult UndoLastOperation()
    {
        UndoEntry entry;
        lock (_undoSync)
        {
            if (_undoStack.Count == 0)
                return new WorkbenchUndoResult(false, WorkbenchUndoKind.None, 0);
            int last = _undoStack.Count - 1;
            entry = _undoStack[last];
            _undoStack.RemoveAt(last);
        }

        return ApplyUndoEntry(entry);
    }

    private WorkbenchUndoResult ApplyUndoEntry(UndoEntry entry)
    {
        if (entry.Kind == WorkbenchUndoKind.SingleItem && entry.SingleSnapshot is { } single)
        {
            bool ok = RestoreSingleItemSnapshot(single);
            return new WorkbenchUndoResult(ok, WorkbenchUndoKind.SingleItem, ok ? 1 : 0);
        }
        if (entry.Kind is WorkbenchUndoKind.BucketBatch or WorkbenchUndoKind.CompoundBatch && entry.BatchSnapshot is { } batch)
        {
            int count = RestoreBucketSelectionSnapshot(batch);
            return new WorkbenchUndoResult(count > 0, entry.Kind, count);
        }
        return new WorkbenchUndoResult(false, WorkbenchUndoKind.None, 0);
    }

    internal static BucketSelectionItemSnapshot CaptureSingleItemSnapshot(BilibiliHarvestItem item) =>
        new(
            ItemKey: item.Key,
            SelectedWorkshopIds: item.SelectedWorkshopIds.ToArray(),
            ShouldSubscribe: item.ShouldSubscribe,
            ShouldCleanup: item.ShouldCleanup,
            SelectionIntent: item.SelectionIntent,
            ManualWorkshopId: item.ManualWorkshopId,
            ActiveWorkshopId: item.ActiveWorkshopId,
            CleanupIntent: item.CleanupIntent,
            CleanupUserTouched: item.CleanupUserTouched,
            IsManualPickFilteredOut: item.IsManualPickFilteredOut,
            ManualSoftOverrides: item.ManualSoftOverrides.Count > 0
                ? new Dictionary<ulong, CandidateExclusionReasonKind[]>(item.ManualSoftOverrides)
                : null,
            CompilationEntries: item.CompilationEntries is { Count: > 0 }
                ? BilibiliCompilationAlternatives.CompactSnapshots(item.CompilationEntries.ToArray(), stripCandidates: false)
                : null);

    public bool RestoreSingleItemSnapshot(BucketSelectionItemSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        BilibiliHarvestItem? item = FindItemByKey(snapshot.ItemKey);
        if (item is null)
            return false;
        ApplyItemSnapshot(item, snapshot);
        return true;
    }

    private static void ApplyItemSnapshot(BilibiliHarvestItem item, BucketSelectionItemSnapshot entry)
    {
        item.SelectedWorkshopIds.Clear();
        foreach (ulong id in entry.SelectedWorkshopIds)
            item.SelectedWorkshopIds.Add(id);
        item.ShouldSubscribe = entry.ShouldSubscribe;
        item.ShouldCleanup = entry.ShouldCleanup;
        item.SelectionIntent = entry.SelectionIntent;
        item.ManualWorkshopId = entry.ManualWorkshopId;
        item.ActiveWorkshopId = entry.ActiveWorkshopId;
        item.CleanupIntent = entry.CleanupIntent;
        item.CleanupUserTouched = entry.CleanupUserTouched;
        item.IsManualPickFilteredOut = entry.IsManualPickFilteredOut;
        item.ManualSoftOverrides = entry.ManualSoftOverrides is { Count: > 0 }
            ? new Dictionary<ulong, CandidateExclusionReasonKind[]>(entry.ManualSoftOverrides)
            : [];
        if (entry.CompilationEntries is { Length: > 0 } compSnaps)
        {
            if (item.CompilationEntries is { Count: > 0 } existing && existing.Count == compSnaps.Length)
            {
                var restored = new CompilationEntry[existing.Count];
                for (int i = 0; i < existing.Count; i++)
                {
                    restored[i] = existing[i] with
                    {
                        SelectedWorkshopId = compSnaps[i].SelectedWorkshopId,
                        IsExplicitlySkipped = compSnaps[i].IsExplicitlySkipped
                    };
                }
                item.CompilationEntries = restored;
            }
            else
            {
                item.CompilationEntries = compSnaps.Select(BilibiliCompilationAlternatives.FromSnapshot).ToArray();
            }
        }
    }

    private bool CanSelectCandidate(BilibiliHarvestItem item, ulong id) =>
        id != 0
        && item.Bucket != BilibiliHarvestBucket.IgnoredNonWallpaper
        && !item.AlreadyOwnedWorkshopIds.Contains(id)
        && item.Candidates.FirstOrDefault(c => c.Item.Id == id) is { } candidate
        && !candidate.HasTitleConflict
        && _activeFilter.Allows(candidate.Item) && !IsOwned(candidate.Item);

    private bool IsSelectedIdEligibleForExecution(BilibiliHarvestItem item, ulong id)
    {
        if (id == 0 || item.AlreadyOwnedWorkshopIds.Contains(id))
            return false;
        var cand = FindCandidateIncludingCompilation(item, id);
        if (cand is null)
            return false;
        if (IsOwned(cand.Item) || !_activeFilter.Allows(cand.Item) || cand.HasTitleConflict)
            return false;
        return true;
    }

    private static RankedCandidateResult? FindCandidateIncludingCompilation(BilibiliHarvestItem item, ulong id)
    {
        for (int i = 0; i < item.Candidates.Count; i++)
        {
            if (item.Candidates[i].Item.Id == id)
                return item.Candidates[i];
        }
        if (item.CompilationEntries is { Count: > 0 })
        {
            for (int i = 0; i < item.CompilationEntries.Count; i++)
            {
                var entry = item.CompilationEntries[i];
                for (int j = 0; j < entry.Candidates.Count; j++)
                {
                    if (entry.Candidates[j].Item.Id == id)
                        return entry.Candidates[j];
                }
            }
        }
        return null;
    }

    public BucketBatchActionResult ApplyPolicyToBucket(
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

    public CandidateEvaluation ResetItemToAuto(
        BilibiliHarvestItem item,
        BilibiliCandidatePolicy? policyOverride = null,
        bool? autoCleanupOnSelect = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        var policy = (policyOverride ?? _activePreferences.GetPolicyForBucket(item.Bucket))
            .Normalize(BilibiliCandidatePolicy.GetDefaultMinVisualPercent(item.Bucket));
        bool effectiveAutoCleanup = autoCleanupOnSelect ?? _activePreferences.AutoCleanupOnSelect;

        item.SelectionIntent = CandidateSelectionIntent.Auto;
        item.ManualWorkshopId = null;
        item.IsManualPickFilteredOut = false;
        item.ManualSoftOverrides.Clear();
        item.CleanupUserTouched = false;
        if (item.CleanupIntent == CleanupIntent.ExplicitKeep)
        {
            item.CleanupIntent = CleanupIntent.None;
            item.ShouldCleanup = false;
        }

        ApplyPolicyToSingleItem(item, policy, effectiveAutoCleanup, out _);
        return EvaluateItem(item, policy);
    }

    internal bool ApplyActivePolicy(BilibiliHarvestItem item)
    {
        var preferences = _activePreferences;
        if (item.SubscribedInSession || item.CleanedInSession)
            return EvaluateItem(item).Eligible.Length > 0;
        ApplyPolicyToSingleItem(item, preferences.GetPolicyForBucket(item.Bucket), preferences.AutoCleanupOnSelect, out bool eligible);
        return eligible;
    }

    private void ApplyPolicyToSingleItem(
        BilibiliHarvestItem item,
        BilibiliCandidatePolicy normPolicy,
        bool autoCleanupOnSelect,
        out bool hasAnyEligible)
    {
        NormalizeLegacyCleanupIntent(item);
        var eval = EvaluateItem(item, normPolicy);
        hasAnyEligible = eval.Eligible.Length > 0;

        if (BilibiliCompareViewModel.ResolveCardTemplate(item) == BilibiliCardTemplateKind.Compilation)
        {
            ApplyPolicyToCompilationItem(item, eval, normPolicy, autoCleanupOnSelect);
            return;
        }

        switch (item.SelectionIntent)
        {
            case CandidateSelectionIntent.ManualNone:
                item.SelectedWorkshopIds.Clear();
                item.ShouldSubscribe = false;
                item.IsManualPickFilteredOut = false;
                if (!item.ActiveWorkshopId.HasValue || !item.Candidates.Any(c => c.Item.Id == item.ActiveWorkshopId.Value))
                    item.ActiveWorkshopId = eval.Eligible.FirstOrDefault()?.Item.Id ?? item.Candidates.FirstOrDefault()?.Item.Id;
                break;

            case CandidateSelectionIntent.ManualPick:
            {
                ulong manualId = item.ManualWorkshopId ?? item.SelectedWorkshopIds.FirstOrDefault();
                item.ManualWorkshopId = manualId > 0 ? manualId : null;
                bool manualEligible = manualId > 0 && eval.Eligible.Any(c => c.Item.Id == manualId);
                bool softOverrideActive = false;
                if (!manualEligible && manualId > 0
                    && item.ManualSoftOverrides.TryGetValue(manualId, out var granted)
                    && granted is { Length: > 0 })
                {
                    var excluded = eval.Excluded.FirstOrDefault(e => e.Candidate.Item.Id == manualId);
                    if (excluded is not null
                        && BilibiliCandidateDecision.AreAllReasonsCoveredByOverride(excluded.AllReasons, granted))
                    {
                        softOverrideActive = true;
                    }
                }
                if (manualEligible || softOverrideActive)
                {
                    item.SelectedWorkshopIds.Clear();
                    item.SelectedWorkshopIds.Add(manualId);
                    item.ShouldSubscribe = true;
                    item.IsManualPickFilteredOut = false;
                    item.ActiveWorkshopId = manualId;
                    // Restore paused AfterSuccessfulSubscription when filter is relaxed; never override ExplicitKeep or legacy None.
                    if (item.CleanupIntent == CleanupIntent.AfterSuccessfulSubscription)
                        item.ShouldCleanup = CanItemBeCleaned(item);
                    else if (item.CleanupIntent == CleanupIntent.ExplicitKeep)
                        item.ShouldCleanup = false;
                }
                else
                {
                    // Preserve ManualWorkshopId, ManualPick intent, and CleanupIntent verbatim; pause execution!
                    item.SelectedWorkshopIds.Clear();
                    item.ShouldSubscribe = false;
                    item.IsManualPickFilteredOut = manualId > 0;
                    TransitionCleanupOnFilterHide(item);
                }
                break;
            }

            case CandidateSelectionIntent.Auto:
            default:
                item.IsManualPickFilteredOut = false;
                item.SelectedWorkshopIds.Clear();
                if (eval.RecommendedId is { } recId)
                {
                    item.SelectedWorkshopIds.Add(recId);
                    item.ShouldSubscribe = true;
                    item.SubscribedInSession = false;
                    item.ActiveWorkshopId = recId;
                    TransitionCleanupOnAutoSelect(item, autoCleanupOnSelect);
                }
                else
                {
                    item.ShouldSubscribe = false;
                    item.ActiveWorkshopId = eval.Eligible.FirstOrDefault()?.Item.Id ?? item.Candidates.FirstOrDefault()?.Item.Id;
                    TransitionCleanupOnAutomaticUnselect(item);
                }
                break;
        }
    }

    private static void ApplyPolicyToCompilationItem(
        BilibiliHarvestItem item,
        CandidateEvaluation eval,
        BilibiliCandidatePolicy normPolicy,
        bool autoCleanupOnSelect)
    {
        var eligibleSet = new HashSet<ulong>(eval.Eligible.Select(c => c.Item.Id));

        switch (item.SelectionIntent)
        {
            case CandidateSelectionIntent.ManualNone:
                item.SelectedWorkshopIds.Clear();
                SyncCompilationEntriesToSelectedIds(item);
                item.ShouldSubscribe = false;
                item.IsManualPickFilteredOut = false;
                if (!item.ActiveWorkshopId.HasValue || !item.Candidates.Any(c => c.Item.Id == item.ActiveWorkshopId.Value))
                    item.ActiveWorkshopId = eval.Eligible.FirstOrDefault()?.Item.Id ?? item.Candidates.FirstOrDefault()?.Item.Id;
                break;

            case CandidateSelectionIntent.ManualPick:
            {
                var kept = item.SelectedWorkshopIds.Where(id => eligibleSet.Contains(id)).Distinct().ToList();
                if (kept.Count == 0 && item.ManualWorkshopId is { } manualId and > 0 && eligibleSet.Contains(manualId))
                    kept.Add(manualId);

                item.SelectedWorkshopIds.Clear();
                foreach (ulong id in kept)
                    item.SelectedWorkshopIds.Add(id);
                SyncCompilationEntriesToSelectedIds(item);

                if (item.SelectedWorkshopIds.Count > 0)
                {
                    item.ShouldSubscribe = true;
                    item.IsManualPickFilteredOut = false;
                    if (!item.ActiveWorkshopId.HasValue || !item.SelectedWorkshopIds.Contains(item.ActiveWorkshopId.Value))
                        item.ActiveWorkshopId = item.SelectedWorkshopIds[0];
                    if (item.CleanupIntent == CleanupIntent.AfterSuccessfulSubscription)
                        item.ShouldCleanup = CanItemBeCleaned(item);
                    else if (item.CleanupIntent == CleanupIntent.ExplicitKeep)
                        item.ShouldCleanup = false;
                }
                else
                {
                    item.ShouldSubscribe = false;
                    item.IsManualPickFilteredOut = item.ManualWorkshopId is > 0;
                    TransitionCleanupOnFilterHide(item);
                }
                break;
            }

            case CandidateSelectionIntent.Auto:
            default:
                item.IsManualPickFilteredOut = false;
                item.SelectedWorkshopIds.Clear();
                if (normPolicy.AutoSelectFirst && item.DirectIds.ExplicitIds.Length >= 2)
                {
                    foreach (var cand in eval.Eligible)
                    {
                        var origin = item.GetCandidateMatchOrigin(cand);
                        if (origin is CandidateMatchOrigin.TrustedDirectId or CandidateMatchOrigin.AiProvidedId)
                            item.SelectedWorkshopIds.Add(cand.Item.Id);
                    }
                    SyncCompilationEntriesToSelectedIds(item);
                    item.ShouldSubscribe = item.SelectedWorkshopIds.Count > 0;
                    if (item.ShouldSubscribe)
                    {
                        item.SubscribedInSession = false;
                        item.ActiveWorkshopId = item.SelectedWorkshopIds[0];
                        TransitionCleanupOnAutoSelect(item, autoCleanupOnSelect);
                    }
                    else
                    {
                        item.ActiveWorkshopId = eval.Eligible.FirstOrDefault()?.Item.Id ?? item.Candidates.FirstOrDefault()?.Item.Id;
                        TransitionCleanupOnAutomaticUnselect(item);
                    }
                }
                else
                {
                    SyncCompilationEntriesToSelectedIds(item);
                    item.ShouldSubscribe = false;
                    item.ActiveWorkshopId = eval.Eligible.FirstOrDefault()?.Item.Id ?? item.Candidates.FirstOrDefault()?.Item.Id;
                    TransitionCleanupOnAutomaticUnselect(item);
                }
                break;
        }
    }

    internal static void SyncCompilationEntriesToSelectedIds(BilibiliHarvestItem item)
    {
        if (item.CompilationEntries is not { Count: > 0 } entries)
            return;

        var selectedSet = new HashSet<ulong>(item.SelectedWorkshopIds);
        var updated = entries.ToArray();
        bool anyChanged = false;
        for (int i = 0; i < updated.Length; i++)
        {
            var e = updated[i];
            ulong? nextSel = null;
            if (e.SelectedWorkshopId is { } cur && selectedSet.Contains(cur))
            {
                nextSel = cur;
            }
            else if (selectedSet.Count > 0)
            {
                foreach (var c in e.Candidates)
                {
                    if (selectedSet.Contains(c.Item.Id))
                    {
                        nextSel = c.Item.Id;
                        break;
                    }
                }
            }
            if (nextSel != e.SelectedWorkshopId)
            {
                updated[i] = e with { SelectedWorkshopId = nextSel };
                anyChanged = true;
            }
        }
        if (anyChanged)
            item.CompilationEntries = updated;
    }
}
