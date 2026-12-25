namespace WallArchivist.Services;

internal sealed partial class BilibiliHarvestCoordinator
{
    public void SetItemCleanup(BilibiliHarvestItem item, bool enabled)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper || !item.CanCleanOnBilibili || item.CleanedInSession)
        {
            item.ShouldCleanup = false;
            item.CleanupIntent = CleanupIntent.None;
            return;
        }

        item.CleanupUserTouched = true;
        if (enabled)
        {
            item.ShouldCleanup = true;
            item.CleanupIntent = item.ShouldSubscribe && item.SelectedWorkshopIds.Count > 0
                ? CleanupIntent.AfterSuccessfulSubscription
                : CleanupIntent.ExplicitRemoval;
        }
        else
        {
            item.ShouldCleanup = false;
            item.CleanupIntent = CleanupIntent.ExplicitKeep;
        }
    }

    /// <summary>
    /// V3 unified contract (Astra Section 10.1): toggles removal checkbox with ExplicitKeep tracking.
    /// </summary>
    public WorkbenchMutationResult SetCleanupChecked(string itemKey, bool isChecked)
    {
        var item = FindItemByKey(itemKey);
        if (item is null)
            return new WorkbenchMutationResult(false, itemKey, WorkbenchActionReason.InvalidItem);
        if (item.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper)
            return new WorkbenchMutationResult(false, item.Key, WorkbenchActionReason.IgnoredVideo);
        if (!item.CanCleanOnBilibili)
            return new WorkbenchMutationResult(false, item.Key, WorkbenchActionReason.CannotCleanOnBilibili);
        if (item.CleanedInSession)
            return new WorkbenchMutationResult(false, item.Key, WorkbenchActionReason.AlreadyCleaned);

        var undo = CaptureSingleItemSnapshot(item);
        SetItemCleanup(item, isChecked);
        PushSingleUndo(undo);
        return new WorkbenchMutationResult(true, item.Key, WorkbenchActionReason.None, undo);
    }

    public int SetCleanupForBucket(BilibiliHarvestBucket bucket, bool enabled)
    {
        if (bucket == BilibiliHarvestBucket.IgnoredNonWallpaper)
            return 0;

        int updated = 0;
        BilibiliHarvestItem[] snapshot;
        lock (_itemsSync) snapshot = _items.ToArray();
        foreach (var item in snapshot)
        {
            if (item.Bucket != bucket || !item.CanCleanOnBilibili || item.CleanedInSession) continue;
            SetItemCleanup(item, enabled);
            updated++;
        }
        return updated;
    }

    internal static void NormalizeLegacyCleanupIntent(BilibiliHarvestItem item)
    {
        if (item.ShouldCleanup && item.CleanupIntent == CleanupIntent.None)
        {
            item.CleanupIntent = item.ShouldSubscribe && item.SelectedWorkshopIds.Count > 0
                ? CleanupIntent.AfterSuccessfulSubscription
                : CleanupIntent.ExplicitRemoval;
        }
        else if (!item.ShouldCleanup && item.CleanupUserTouched && item.CleanupIntent == CleanupIntent.None)
        {
            item.CleanupIntent = CleanupIntent.ExplicitKeep;
        }
    }

    /// <summary>
    /// V3 CleanupIntent transition on explicit user candidate selection (Astra Section 06.2):
    /// - ExplicitKeep always stays unchecked.
    /// - When autoCleanupOnSelect is enabled, transitions to AfterSuccessfulSubscription.
    /// - When autoCleanupOnSelect is disabled, NEVER auto-enables removal (preserves existing AfterSuccessfulSubscription).
    /// </summary>
    internal static void TransitionCleanupOnManualSelect(BilibiliHarvestItem item, bool? explicitAutoCleanup)
    {
        if (!CanItemBeCleaned(item))
        {
            ClearCleanupUnconditionally(item);
            return;
        }

        if (item.CleanupIntent == CleanupIntent.ExplicitKeep)
        {
            item.ShouldCleanup = false;
            return;
        }

        bool enableAuto = explicitAutoCleanup ?? false;
        if (enableAuto)
        {
            item.ShouldCleanup = true;
            item.CleanupIntent = CleanupIntent.AfterSuccessfulSubscription;
        }
        else if (item.CleanupIntent == CleanupIntent.AfterSuccessfulSubscription)
        {
            item.ShouldCleanup = true;
        }
    }

    /// <summary>
    /// V3 CleanupIntent transition when the user explicitly deselects the last selected candidate
    /// (Astra Section 06.2): AfterSuccessfulSubscription becomes ExplicitRemoval (kept checked!).
    /// </summary>
    internal static void TransitionCleanupOnUserDeselect(BilibiliHarvestItem item)
    {
        if (!CanItemBeCleaned(item))
        {
            ClearCleanupUnconditionally(item);
            return;
        }

        if (item.ShouldSubscribe && item.SelectedWorkshopIds.Count > 0)
        {
            // Compilation still has at least 1 selected item; keep AfterSuccessfulSubscription intact.
            if (item.CleanupIntent == CleanupIntent.AfterSuccessfulSubscription)
                item.ShouldCleanup = true;
            else if (item.CleanupIntent == CleanupIntent.ExplicitKeep)
                item.ShouldCleanup = false;
            return;
        }

        switch (item.CleanupIntent)
        {
            case CleanupIntent.AfterSuccessfulSubscription:
            case CleanupIntent.ExplicitRemoval:
                item.CleanupIntent = CleanupIntent.ExplicitRemoval;
                item.ShouldCleanup = true;
                break;

            case CleanupIntent.ExplicitKeep:
                item.ShouldCleanup = false;
                break;

            default:
                item.ShouldCleanup = false;
                item.CleanupIntent = CleanupIntent.None;
                break;
        }
    }

    /// <summary>
    /// V3 CleanupIntent transition when a filter hides the user's manual pick (Astra Section 06.2 / 06.4):
    /// preserves original intent verbatim and pauses execution (ShouldCleanup = false) so a filtered-out
    /// pick can NEVER be turned into direct removal.
    /// </summary>
    internal static void TransitionCleanupOnFilterHide(BilibiliHarvestItem item)
    {
        if (!CanItemBeCleaned(item))
        {
            ClearCleanupUnconditionally(item);
            return;
        }

        if (item.CleanupIntent == CleanupIntent.AfterSuccessfulSubscription)
        {
            // Preserve AfterSuccessfulSubscription so relaxing the filter restores both subscription & removal.
            item.ShouldCleanup = false;
        }
        else if (item.CleanupIntent == CleanupIntent.ExplicitKeep)
        {
            item.ShouldCleanup = false;
        }
    }

    /// <summary>
    /// Automatic policy / rescore demotion (NOT a user deselect): clears AfterSuccessfulSubscription
    /// cleanly to None so automated re-ranking never schedules an unintended direct removal.
    /// </summary>
    internal static void TransitionCleanupOnAutomaticUnselect(BilibiliHarvestItem item)
    {
        if (!CanItemBeCleaned(item))
        {
            ClearCleanupUnconditionally(item);
            return;
        }

        if (item.CleanupIntent == CleanupIntent.AfterSuccessfulSubscription)
        {
            item.ShouldCleanup = false;
            item.CleanupIntent = CleanupIntent.None;
        }
        else if (item.CleanupIntent == CleanupIntent.ExplicitKeep)
        {
            item.ShouldCleanup = false;
        }
    }

    internal static void TransitionCleanupOnAutoSelect(BilibiliHarvestItem item, bool autoCleanupOnSelect)
    {
        if (!CanItemBeCleaned(item))
        {
            ClearCleanupUnconditionally(item);
            return;
        }

        if (item.CleanupIntent == CleanupIntent.ExplicitKeep)
        {
            item.ShouldCleanup = false;
            return;
        }

        if (item.CleanupIntent == CleanupIntent.AfterSuccessfulSubscription)
        {
            item.ShouldCleanup = true;
            return;
        }

        if (autoCleanupOnSelect && !item.CleanupUserTouched && item.CleanupIntent != CleanupIntent.ExplicitRemoval)
        {
            item.ShouldCleanup = true;
            item.CleanupIntent = CleanupIntent.AfterSuccessfulSubscription;
        }
    }

    internal static void TransitionCleanupOnSkip(BilibiliHarvestItem item)
    {
        if (!CanItemBeCleaned(item))
        {
            ClearCleanupUnconditionally(item);
            return;
        }

        item.CleanupUserTouched = true;
        item.ShouldCleanup = false;
        item.CleanupIntent = CleanupIntent.ExplicitKeep;
    }

    private static bool CanItemBeCleaned(BilibiliHarvestItem item) =>
        item.Bucket != BilibiliHarvestBucket.IgnoredNonWallpaper
        && item.CanCleanOnBilibili
        && !item.CleanedInSession;

    private static void ClearCleanupUnconditionally(BilibiliHarvestItem item)
    {
        item.ShouldCleanup = false;
        item.CleanupIntent = CleanupIntent.None;
    }
}
