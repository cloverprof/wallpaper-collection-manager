namespace WallArchivist.Services;

internal enum WorkshopQueueEntryState
{
    Queued,
    Subscribing,
    Downloading,
    Pending,
    Installed,
    Failed
}

/// <summary>
/// Pure-.NET queue entry state used live by <c>WorkshopBrowserWindow.Queue.cs</c>.
/// </summary>
internal class WorkshopQueueEntry
{
    public required ulong Id { get; init; }
    public required string Title { get; init; }
    public required long EstimatedBytes { get; init; }
    public WorkshopQueueEntryState State { get; set; } = WorkshopQueueEntryState.Queued;
    public ulong BytesDownloaded { get; set; }
    public ulong BytesTotal { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorText { get; set; }
    public DateTimeOffset? ActiveSinceUtc { get; set; }
    public DateTimeOffset LastProgressUtc { get; set; } = DateTimeOffset.UtcNow;
    public ulong LastObservedBytes { get; set; }
    public bool IsStalled { get; set; }
    public double ProgressPercent => BytesTotal > 0 ? Math.Clamp(BytesDownloaded * 100.0 / BytesTotal, 0, 100) : 0;
}

internal readonly record struct WorkshopQueuePollOutcome(
    bool AnyCompleted,
    int StalledCount);

internal readonly record struct WorkshopDiskBudgetSummary(
    int SelectedCount,
    long TotalBytes,
    bool HasUnknownSize,
    bool ExceedsFreeSpace,
    double UsageRatio);

/// <summary>
/// Pure-.NET live download queue state transitions used directly by <c>WorkshopBrowserWindow.Queue.cs</c>
/// and <c>WorkshopBrowserWindow.Dock.cs</c>: idempotent deduplication, chunked batch submission,
/// collection expansion tracking, polling/stall detection, retry, clear-done, and disk budget math.
/// </summary>
internal static class WorkshopBrowserQueueLogic
{
    public static int Enqueue<TEntry>(
        IList<TEntry> entries,
        IDictionary<ulong, TEntry> idIndex,
        IReadOnlyList<WorkshopBrowseItem> items,
        Func<ulong, string, long, TEntry> createEntry,
        out string? firstTitle) where TEntry : WorkshopQueueEntry
    {
        int added = 0;
        firstTitle = null;
        foreach (var bi in items)
        {
            if (bi.Id == 0 || idIndex.ContainsKey(bi.Id)) continue;
            string title = string.IsNullOrWhiteSpace(bi.Title) ? $"#{bi.Id}" : bi.Title;
            firstTitle ??= title;
            var entry = createEntry(bi.Id, title, Math.Max(0, bi.Item.FileSizeBytes));
            idIndex.Add(bi.Id, entry);
            entries.Add(entry);
            added++;
        }
        return added;
    }

    public static ulong[] TakeNextSubmissionBatch<TEntry>(
        IList<TEntry> entries,
        int maxBatchSize,
        DateTimeOffset now) where TEntry : WorkshopQueueEntry
    {
        int cap = Math.Clamp(maxBatchSize, 1, LiveWorkshopBrowserGateway.MaxSubscribeChunkSize);
        var ids = new List<ulong>(cap);
        for (int i = 0; i < entries.Count && ids.Count < cap; i++)
        {
            var e = entries[i];
            if (e.State != WorkshopQueueEntryState.Queued) continue;
            e.State = WorkshopQueueEntryState.Subscribing;
            e.ErrorCode = null;
            e.ErrorText = null;
            e.IsStalled = false;
            e.ActiveSinceUtc = now;
            e.LastProgressUtc = now;
            ids.Add(e.Id);
        }
        return ids.ToArray();
    }

    public static bool ApplySubscribeResult<TEntry>(
        IList<TEntry> entries,
        IDictionary<ulong, TEntry> idIndex,
        IReadOnlySet<ulong> batchSet,
        WorkshopSubscribeResult result,
        DateTimeOffset now,
        Func<ulong, string, long, TEntry> createEntry) where TEntry : WorkshopQueueEntry
    {
        foreach (var entry in entries)
        {
            if (!batchSet.Contains(entry.Id)) continue;
            if (result.Succeeded.Contains(entry.Id) || result.AlreadySubscribed.Contains(entry.Id))
            {
                entry.State = WorkshopQueueEntryState.Pending;
                entry.ActiveSinceUtc = now;
                entry.LastProgressUtc = now;
                entry.IsStalled = false;
            }
            else if (result.ExpandedCollections > 0
                && !result.Unconfirmed.Contains(entry.Id)
                && !result.NotAttempted.Contains(entry.Id))
            {
                entry.State = WorkshopQueueEntryState.Installed;
                entry.IsStalled = false;
            }
            else if (result.Unconfirmed.Contains(entry.Id) || result.NotAttempted.Contains(entry.Id))
            {
                var unconf = WorkshopDiagnostics.SteamInitFailed("UnconfirmedSubscription");
                entry.State = WorkshopQueueEntryState.Failed;
                entry.ErrorCode = unconf.Code;
                entry.ErrorText = UiText.Format($"[{unconf.Code}] Steam 未确认订阅，请检查 Steam 在线状态。");
            }
            else if (entry.State == WorkshopQueueEntryState.Subscribing)
            {
                var missing = WorkshopDiagnostics.SteamInitFailed("MissingSubscriptionAck");
                entry.State = WorkshopQueueEntryState.Failed;
                entry.ErrorCode = missing.Code;
                entry.ErrorText = UiText.Format($"[{missing.Code}] 未收到 Steam 订阅回执，请重试。");
            }
        }

        // Track expanded collection children that were not individually queued so polling reports their progress.
        if (result.ExpandedCollections > 0)
        {
            foreach (ulong childId in result.Succeeded.Concat(result.AlreadySubscribed))
            {
                if (childId == 0 || idIndex.ContainsKey(childId)) continue;
                var child = createEntry(childId, $"#{childId}", 0);
                child.State = WorkshopQueueEntryState.Pending;
                child.ActiveSinceUtc = now;
                child.LastProgressUtc = now;
                idIndex.Add(childId, child);
                entries.Add(child);
            }
        }

        return entries.Any(e => e.State is WorkshopQueueEntryState.Pending or WorkshopQueueEntryState.Downloading);
    }

    public static void ApplySubscribeFailure<TEntry>(
        IEnumerable<TEntry> entries,
        IReadOnlySet<ulong> batchSet,
        WorkshopDiagnostic diag) where TEntry : WorkshopQueueEntry
    {
        foreach (var entry in entries)
        {
            if (batchSet.Contains(entry.Id) && entry.State == WorkshopQueueEntryState.Subscribing)
            {
                entry.State = WorkshopQueueEntryState.Failed;
                entry.ErrorCode = diag.Code;
                entry.ErrorText = diag.FormatCompactLine();
            }
        }
    }

    public static ulong[] GetTrackablePollIds<TEntry>(IList<TEntry> entries) where TEntry : WorkshopQueueEntry
    {
        var ids = new List<ulong>();
        for (int i = 0; i < entries.Count; i++)
        {
            if (entries[i].State is WorkshopQueueEntryState.Pending or WorkshopQueueEntryState.Downloading)
                ids.Add(entries[i].Id);
        }
        return ids.ToArray();
    }

    public static WorkshopQueuePollOutcome ApplyPollStatuses<TEntry>(
        IEnumerable<TEntry> entries,
        IReadOnlyDictionary<ulong, WorkshopDownloadStatus> statuses,
        DateTimeOffset now) where TEntry : WorkshopQueueEntry
    {
        bool anyCompleted = false;
        int stalledCount = 0;
        foreach (var entry in entries)
        {
            if (!statuses.TryGetValue(entry.Id, out var st)) continue;
            entry.BytesDownloaded = st.BytesDownloaded;
            entry.BytesTotal = st.BytesTotal;
            if (st.IsInstalled && !st.IsDownloading)
            {
                if (entry.State != WorkshopQueueEntryState.Installed)
                    anyCompleted = true;
                entry.State = WorkshopQueueEntryState.Installed;
                entry.IsStalled = false;
                entry.ErrorCode = null;
                entry.ErrorText = null;
            }
            else if (st.IsDownloading)
            {
                entry.State = WorkshopQueueEntryState.Downloading;
                if (st.BytesDownloaded > entry.LastObservedBytes)
                {
                    entry.LastObservedBytes = st.BytesDownloaded;
                    entry.LastProgressUtc = now;
                    entry.IsStalled = false;
                    entry.ErrorCode = null;
                    entry.ErrorText = null;
                }
                else
                {
                    var threshold = st.BytesTotal == 0 ? TimeSpan.FromSeconds(45) : TimeSpan.FromSeconds(60);
                    if ((now - entry.LastProgressUtc) >= threshold)
                    {
                        entry.IsStalled = true;
                        entry.ErrorCode = WorkshopErrorCodes.SteamDownloadStalled;
                        entry.ErrorText = WorkshopDiagnostics.SteamDownloadStalled(1).FormatCompactLine();
                        stalledCount++;
                    }
                }
            }
            else if (st.IsDownloadPending || st.IsSubscribed)
            {
                entry.State = WorkshopQueueEntryState.Pending;
                if ((now - entry.LastProgressUtc) >= TimeSpan.FromSeconds(45))
                {
                    entry.IsStalled = true;
                    entry.ErrorCode = WorkshopErrorCodes.SteamDownloadStalled;
                    entry.ErrorText = WorkshopDiagnostics.SteamDownloadStalled(1).FormatCompactLine();
                    stalledCount++;
                }
            }
        }
        return new WorkshopQueuePollOutcome(anyCompleted, stalledCount);
    }

    public static bool ApplyPollFailure<TEntry>(
        IEnumerable<TEntry> entries,
        WorkshopDiagnostic diag,
        ref int consecutiveFailures) where TEntry : WorkshopQueueEntry
    {
        consecutiveFailures++;
        bool fatal = diag.Code is WorkshopErrorCodes.SteamNotRunning
            or WorkshopErrorCodes.SteamNotLoggedIn
            or WorkshopErrorCodes.WeNotInstalled
            or WorkshopErrorCodes.DiskFull;
        if (!fatal && consecutiveFailures < 3)
            return false;

        foreach (var entry in entries)
        {
            if (entry.State is WorkshopQueueEntryState.Pending or WorkshopQueueEntryState.Downloading)
            {
                entry.IsStalled = true;
                entry.ErrorCode = diag.Code;
                entry.ErrorText = diag.FormatCompactLine();
            }
        }
        return true;
    }

    public static int RetryFailedAndStalled<TEntry>(IEnumerable<TEntry> entries, DateTimeOffset now)
        where TEntry : WorkshopQueueEntry
    {
        int count = 0;
        foreach (var entry in entries)
        {
            if (RetrySingle(entry, now)) count++;
        }
        return count;
    }

    public static bool RetrySingle(WorkshopQueueEntry entry, DateTimeOffset now)
    {
        if (entry.State != WorkshopQueueEntryState.Failed && !entry.IsStalled)
            return false;
        entry.State = WorkshopQueueEntryState.Queued;
        entry.IsStalled = false;
        entry.ErrorCode = null;
        entry.ErrorText = null;
        entry.LastProgressUtc = now;
        return true;
    }

    public static int ClearInstalled<TEntry>(
        IList<TEntry> entries,
        IDictionary<ulong, TEntry> idIndex) where TEntry : WorkshopQueueEntry
    {
        int removed = 0;
        for (int i = entries.Count - 1; i >= 0; i--)
        {
            if (entries[i].State == WorkshopQueueEntryState.Installed)
            {
                idIndex.Remove(entries[i].Id);
                entries.RemoveAt(i);
                removed++;
            }
        }
        return removed;
    }

    public static bool MoveUp<TEntry>(IList<TEntry> entries, TEntry entry) where TEntry : WorkshopQueueEntry
    {
        if (entry.State != WorkshopQueueEntryState.Queued) return false;
        int index = entries.IndexOf(entry);
        if (index <= 0) return false;
        if (entries is System.Collections.ObjectModel.ObservableCollection<TEntry> obs)
        {
            obs.Move(index, index - 1);
        }
        else
        {
            var prev = entries[index - 1];
            entries[index - 1] = entry;
            entries[index] = prev;
        }
        return true;
    }

    public static WorkshopDiskBudgetSummary ComputeDiskBudget(
        IEnumerable<WorkshopBrowseItem> selectedItems,
        WallpaperRatingFilter activeFilter,
        long? freeBytes)
    {
        int count = 0;
        long total = 0;
        bool unknown = false;
        foreach (var item in selectedItems)
        {
            if (!activeFilter.Allows(item.Item.Rating)) continue;
            count++;
            long size = item.Item.FileSizeBytes;
            unknown |= size <= 0;
            if (size > 0) total += Math.Min(size, long.MaxValue - total);
        }

        double ratio = freeBytes is { } free
            ? (free == 0 ? 1d : (double)total / free)
            : 0d;
        bool exceeds = count > 0 && freeBytes is { } avail && total > avail;
        return new WorkshopDiskBudgetSummary(count, total, unknown, exceeds, ratio);
    }

    public static bool ShouldClearEntriesOnHide<TEntry>(IEnumerable<TEntry> entries) where TEntry : WorkshopQueueEntry =>
        !entries.Any(e => e.State is WorkshopQueueEntryState.Queued
            or WorkshopQueueEntryState.Subscribing
            or WorkshopQueueEntryState.Downloading
            or WorkshopQueueEntryState.Pending);
}
