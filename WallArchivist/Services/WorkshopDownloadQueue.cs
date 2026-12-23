using System.IO;

namespace WallArchivist.Services;

internal enum WorkshopQueueItemStatus
{
    Queued,
    Submitting,
    Downloading,
    Completed,
    Failed,
    Cancelled
}

/// <summary>
/// Input request for adding a Workshop item to <see cref="WorkshopDownloadQueue"/>.
/// </summary>
internal sealed record WorkshopQueueEntryRequest(
    ulong WorkshopId,
    string Title = "",
    long EstimatedBytes = 0,
    bool AlreadySubscribed = false,
    bool AutoSetDesktop = false);

/// <summary>
/// Immutable view of a queued/active/completed download item.
/// </summary>
internal sealed record WorkshopQueueItemSnapshot(
    ulong WorkshopId,
    string Title,
    long EstimatedBytes,
    bool AlreadySubscribed,
    bool AutoSetDesktop,
    WorkshopQueueItemStatus Status,
    ulong BytesDownloaded,
    ulong BytesTotal,
    double ProgressPercent,
    int AttemptCount,
    string? FailureReason,
    string? InstalledFolder,
    DateTimeOffset EnqueuedUtc)
{
    public WorkshopQueueItemProjection ToProjection() => Status switch
    {
        WorkshopQueueItemStatus.Downloading or WorkshopQueueItemStatus.Submitting =>
            new(WorkshopItemOwnershipState.Downloading, ProgressPercent),
        WorkshopQueueItemStatus.Queued =>
            new(WorkshopItemOwnershipState.Queued),
        WorkshopQueueItemStatus.Failed =>
            new(WorkshopItemOwnershipState.Failed, FailureReason: FailureReason),
        WorkshopQueueItemStatus.Completed =>
            new(WorkshopItemOwnershipState.InstalledLocally, 100d),
        _ => new(WorkshopItemOwnershipState.NotSubscribed)
    };
}

/// <summary>
/// Testable abstraction over <see cref="DriveInfo"/> for target-disk free-space checks.
/// </summary>
internal interface IDiskSpaceProbe
{
    long? GetAvailableFreeBytes(string path);
}

internal sealed class SystemDriveInfoProbe : IDiskSpaceProbe
{
    public static SystemDriveInfoProbe Instance { get; } = new();

    public long? GetAvailableFreeBytes(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrWhiteSpace(root)) return null;
            var drive = new DriveInfo(root);
            return drive.IsReady ? drive.AvailableFreeSpace : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}

/// <summary>
/// Estimated batch download size and target-disk space verification summary.
/// </summary>
internal sealed record WorkshopDiskSpaceCheck(
    int ItemCount,
    long EstimatedTotalBytes,
    long? AvailableFreeBytes,
    bool HasEnoughSpace,
    bool RequiresLargeBatchConfirmation)
{
    public double EstimatedTotalMegabytes => EstimatedTotalBytes / (1024.0 * 1024.0);
    public double? AvailableFreeMegabytes => AvailableFreeBytes is { } b ? b / (1024.0 * 1024.0) : null;
}

/// <summary>
/// Result returned when attempting to enqueue a batch into <see cref="WorkshopDownloadQueue"/>.
/// </summary>
internal sealed record WorkshopEnqueueResult(
    int EnqueuedCount,
    int DuplicateCount,
    bool RequiresConfirmation,
    WorkshopDiskSpaceCheck DiskCheck,
    string? ConfirmationMessage);

/// <summary>
/// Full immutable queue snapshot for UI rendering and controller ownership sync.
/// </summary>
internal sealed record WorkshopDownloadQueueSnapshot(
    IReadOnlyList<WorkshopQueueItemSnapshot> Items,
    int QueuedCount,
    int ActiveCount,
    int CompletedCount,
    int FailedCount,
    long EstimatedPendingBytes,
    bool IsProcessing,
    int LibraryRefreshCount)
{
    public IReadOnlyDictionary<ulong, WorkshopQueueItemProjection> BuildProjections()
    {
        var dict = new Dictionary<ulong, WorkshopQueueItemProjection>(Items.Count);
        foreach (var item in Items)
        {
            if (item.Status != WorkshopQueueItemStatus.Cancelled)
                dict[item.WorkshopId] = item.ToProjection();
        }
        return dict;
    }
}

/// <summary>
/// Configuration options for <see cref="WorkshopDownloadQueue"/>.
/// </summary>
internal sealed record WorkshopDownloadQueueOptions
{
    public int ChunkSize { get; init; } = WorkshopDownloadQueue.MaxChunkSize;
    public int LargeBatchConfirmationThreshold { get; init; } = WorkshopDownloadQueue.DefaultLargeBatchThreshold;
    public TimeSpan CompletionRefreshDebounce { get; init; } = TimeSpan.FromSeconds(2);
    public bool ExpandCollections { get; init; }
}

/// <summary>
/// Pure-.NET Workshop download queue orchestrating bounded chunk submission (&lt;= 8 items/chunk)
/// so native Steam lock contention yields between chunks for responsive progress polling and cancellation.
/// </summary>
internal sealed class WorkshopDownloadQueue : IDisposable
{
    public const int MaxChunkSize = 8;
    public const int DefaultLargeBatchThreshold = 50;

    private sealed class MutableQueueItem
    {
        public required ulong WorkshopId { get; init; }
        public required string Title { get; set; }
        public required long EstimatedBytes { get; set; }
        public required bool AlreadySubscribed { get; set; }
        public required bool AutoSetDesktop { get; set; }
        public WorkshopQueueItemStatus Status { get; set; } = WorkshopQueueItemStatus.Queued;
        public ulong BytesDownloaded { get; set; }
        public ulong BytesTotal { get; set; }
        public double ProgressPercent { get; set; }
        public int AttemptCount { get; set; }
        public string? FailureReason { get; set; }
        public string? InstalledFolder { get; set; }
        public DateTimeOffset EnqueuedUtc { get; init; }
        public bool RemovalRequested { get; set; }

        public WorkshopQueueItemSnapshot ToSnapshot() => new(
            WorkshopId,
            Title,
            EstimatedBytes,
            AlreadySubscribed,
            AutoSetDesktop,
            Status,
            BytesDownloaded,
            BytesTotal,
            ProgressPercent,
            AttemptCount,
            FailureReason,
            InstalledFolder,
            EnqueuedUtc);
    }

    private readonly IWorkshopBrowserGateway _gateway;
    private readonly TimeProvider _timeProvider;
    private readonly IDiskSpaceProbe _diskSpaceProbe;
    private readonly Action? _onLibraryRefreshNeeded;
    private readonly Action<ulong, string?>? _onAutoSetDesktopRequested;
    private readonly int _chunkSize;
    private readonly int _largeBatchThreshold;
    private readonly TimeSpan _refreshDebounce;
    private readonly bool _expandCollections;
    private readonly ITimer _refreshTimer;
    private readonly object _gate = new();
    private readonly List<MutableQueueItem> _items = [];
    private readonly Dictionary<ulong, MutableQueueItem> _byId = new();

    private bool _isProcessing;
    private bool _refreshScheduled;
    private int _libraryRefreshCount;
    private volatile bool _disposed;

    public WorkshopDownloadQueue(
        IWorkshopBrowserGateway gateway,
        TimeProvider? timeProvider = null,
        IDiskSpaceProbe? diskSpaceProbe = null,
        Action? onLibraryRefreshNeeded = null,
        Action<ulong, string?>? onAutoSetDesktopRequested = null,
        WorkshopDownloadQueueOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        _gateway = gateway;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _diskSpaceProbe = diskSpaceProbe ?? SystemDriveInfoProbe.Instance;
        _onLibraryRefreshNeeded = onLibraryRefreshNeeded;
        _onAutoSetDesktopRequested = onAutoSetDesktopRequested;

        var opts = options ?? new WorkshopDownloadQueueOptions();
        _chunkSize = Math.Clamp(opts.ChunkSize, 1, MaxChunkSize);
        _largeBatchThreshold = Math.Max(1, opts.LargeBatchConfirmationThreshold);
        _refreshDebounce = opts.CompletionRefreshDebounce > TimeSpan.Zero
            ? opts.CompletionRefreshDebounce
            : TimeSpan.FromSeconds(2);
        _expandCollections = opts.ExpandCollections;
        _refreshTimer = _timeProvider.CreateTimer(OnRefreshTimerFired, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public event Action<WorkshopDownloadQueueSnapshot>? StateChanged;

    public int ChunkSize => _chunkSize;
    public int LargeBatchThreshold => _largeBatchThreshold;

    public WorkshopDiskSpaceCheck EstimateDiskSpace(IEnumerable<WorkshopQueueEntryRequest> items, string? targetDrivePath)
    {
        ArgumentNullException.ThrowIfNull(items);
        var seen = new HashSet<ulong>();
        long totalBytes = 0;
        foreach (var req in items)
        {
            if (req.WorkshopId == 0 || !seen.Add(req.WorkshopId)) continue;
            if (req.EstimatedBytes > 0) totalBytes += req.EstimatedBytes;
        }

        long? freeBytes = string.IsNullOrWhiteSpace(targetDrivePath)
            ? null
            : _diskSpaceProbe.GetAvailableFreeBytes(targetDrivePath);
        bool hasEnough = freeBytes is null || freeBytes.Value >= totalBytes;
        return new WorkshopDiskSpaceCheck(
            ItemCount: seen.Count,
            EstimatedTotalBytes: totalBytes,
            AvailableFreeBytes: freeBytes,
            HasEnoughSpace: hasEnough,
            RequiresLargeBatchConfirmation: seen.Count > _largeBatchThreshold);
    }

    public WorkshopEnqueueResult Enqueue(
        IEnumerable<WorkshopQueueEntryRequest> requests,
        bool confirmLargeBatch = false,
        string? targetDrivePath = null)
    {
        ArgumentNullException.ThrowIfNull(requests);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var distinctRequests = new List<WorkshopQueueEntryRequest>();
        var batchSeen = new HashSet<ulong>();
        int duplicates = 0;

        lock (_gate)
        {
            foreach (var req in requests)
            {
                if (req.WorkshopId == 0) continue;
                if (!batchSeen.Add(req.WorkshopId))
                {
                    duplicates++;
                    continue;
                }

                if (_byId.TryGetValue(req.WorkshopId, out var existing)
                    && existing.Status is WorkshopQueueItemStatus.Queued
                        or WorkshopQueueItemStatus.Submitting
                        or WorkshopQueueItemStatus.Downloading
                        or WorkshopQueueItemStatus.Completed)
                {
                    duplicates++;
                    continue;
                }

                distinctRequests.Add(req);
            }
        }

        var diskCheck = EstimateDiskSpace(distinctRequests, targetDrivePath);
        if (distinctRequests.Count > _largeBatchThreshold && !confirmLargeBatch)
        {
            string freeText = diskCheck.AvailableFreeMegabytes is { } freeMb
                ? $"{freeMb:0.#} MB free"
                : "free disk space unknown";
            return new WorkshopEnqueueResult(
                EnqueuedCount: 0,
                DuplicateCount: duplicates,
                RequiresConfirmation: true,
                DiskCheck: diskCheck,
                ConfirmationMessage: $"Batch contains {distinctRequests.Count} items (>{_largeBatchThreshold}) estimating {diskCheck.EstimatedTotalMegabytes:0.#} MB ({freeText}). Confirm to enqueue.");
        }

        int enqueued = 0;
        DateTimeOffset now = _timeProvider.GetUtcNow();
        lock (_gate)
        {
            foreach (var req in distinctRequests)
            {
                if (_byId.TryGetValue(req.WorkshopId, out var existing))
                {
                    // Re-activate previously failed/cancelled entries idempotently in place.
                    if (existing.Status is WorkshopQueueItemStatus.Failed or WorkshopQueueItemStatus.Cancelled)
                    {
                        existing.Title = string.IsNullOrWhiteSpace(req.Title) ? existing.Title : req.Title.Trim();
                        existing.EstimatedBytes = Math.Max(0, req.EstimatedBytes);
                        existing.AlreadySubscribed = req.AlreadySubscribed;
                        existing.AutoSetDesktop = req.AutoSetDesktop;
                        existing.Status = WorkshopQueueItemStatus.Queued;
                        existing.FailureReason = null;
                        existing.ProgressPercent = 0;
                        existing.BytesDownloaded = 0;
                        existing.BytesTotal = 0;
                        existing.RemovalRequested = false;
                        enqueued++;
                    }
                    else
                    {
                        duplicates++;
                    }
                    continue;
                }

                var item = new MutableQueueItem
                {
                    WorkshopId = req.WorkshopId,
                    Title = string.IsNullOrWhiteSpace(req.Title) ? req.WorkshopId.ToString() : req.Title.Trim(),
                    EstimatedBytes = Math.Max(0, req.EstimatedBytes),
                    AlreadySubscribed = req.AlreadySubscribed,
                    AutoSetDesktop = req.AutoSetDesktop,
                    Status = WorkshopQueueItemStatus.Queued,
                    EnqueuedUtc = now
                };
                _items.Add(item);
                _byId[item.WorkshopId] = item;
                enqueued++;
            }
        }

        if (enqueued > 0)
            RaiseStateChanged();

        return new WorkshopEnqueueResult(enqueued, duplicates, false, diskCheck, null);
    }

    public bool MoveUp(ulong workshopId)
    {
        bool moved = false;
        lock (_gate)
        {
            if (!_byId.TryGetValue(workshopId, out var item) || item.Status != WorkshopQueueItemStatus.Queued)
                return false;

            int idx = _items.IndexOf(item);
            if (idx <= 0) return false;

            for (int i = idx - 1; i >= 0; i--)
            {
                if (_items[i].Status == WorkshopQueueItemStatus.Queued)
                {
                    _items[idx] = _items[i];
                    _items[i] = item;
                    moved = true;
                    break;
                }
            }
        }

        if (moved) RaiseStateChanged();
        return moved;
    }

    public bool Remove(ulong workshopId)
    {
        bool changed = false;
        lock (_gate)
        {
            if (!_byId.TryGetValue(workshopId, out var item))
                return false;

            if (item.Status is WorkshopQueueItemStatus.Submitting or WorkshopQueueItemStatus.Downloading)
            {
                item.RemovalRequested = true;
                item.Status = WorkshopQueueItemStatus.Cancelled;
                changed = true;
            }
            else
            {
                _items.Remove(item);
                _byId.Remove(workshopId);
                changed = true;
            }
        }

        if (changed) RaiseStateChanged();
        return changed;
    }

    public bool Retry(ulong workshopId)
    {
        bool changed = false;
        lock (_gate)
        {
            if (!_byId.TryGetValue(workshopId, out var item))
                return false;
            if (item.Status is not (WorkshopQueueItemStatus.Failed or WorkshopQueueItemStatus.Cancelled))
                return false;

            item.Status = WorkshopQueueItemStatus.Queued;
            item.FailureReason = null;
            item.BytesDownloaded = 0;
            item.BytesTotal = 0;
            item.ProgressPercent = 0;
            item.RemovalRequested = false;
            changed = true;
        }

        if (changed) RaiseStateChanged();
        return changed;
    }

    public void ClearFinished()
    {
        bool changed = false;
        lock (_gate)
        {
            for (int i = _items.Count - 1; i >= 0; i--)
            {
                var item = _items[i];
                if (item.Status is WorkshopQueueItemStatus.Completed or WorkshopQueueItemStatus.Cancelled)
                {
                    _byId.Remove(item.WorkshopId);
                    _items.RemoveAt(i);
                    changed = true;
                }
            }
        }

        if (changed) RaiseStateChanged();
    }

    /// <summary>
    /// Submits queued items in bounded chunks (&lt;= 8 items/chunk), releasing locks and invoking
    /// progress polling between chunks so UI polling and cancellation remain responsive.
    /// </summary>
    public async Task RunUntilQueueSubmittedAsync(
        Func<CancellationToken, Task>? betweenChunkCallback = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_gate)
        {
            if (_isProcessing) return;
            _isProcessing = true;
        }
        RaiseStateChanged();

        try
        {
            while (!_disposed && !ct.IsCancellationRequested)
            {
                ulong[] chunkIds;
                lock (_gate)
                {
                    var nextChunk = _items
                        .Where(static i => i.Status == WorkshopQueueItemStatus.Queued && !i.RemovalRequested)
                        .Take(_chunkSize)
                        .ToArray();
                    if (nextChunk.Length == 0)
                        break;

                    chunkIds = new ulong[nextChunk.Length];
                    for (int i = 0; i < nextChunk.Length; i++)
                    {
                        nextChunk[i].Status = WorkshopQueueItemStatus.Submitting;
                        nextChunk[i].AttemptCount++;
                        chunkIds[i] = nextChunk[i].WorkshopId;
                    }
                }

                RaiseStateChanged();

                try
                {
                    // Pass chunkSize <= 8 with NO queue lock held across the gateway call.
                    var result = await _gateway.SubscribeChunkedAsync(
                        chunkIds,
                        expandCollections: _expandCollections,
                        triggerDownload: true,
                        chunkSize: _chunkSize,
                        progress: null,
                        ct).ConfigureAwait(false);

                    ApplySubscribeChunkResult(chunkIds, result);
                }
                catch (OperationCanceledException)
                {
                    RevertSubmittingOnCancel(chunkIds);
                    break;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    MarkChunkFailed(chunkIds, WorkshopDiagnostics.Classify(ex).FormatCompactLine());
                }

                RaiseStateChanged();

                if (ct.IsCancellationRequested || _disposed)
                    break;

                // Inter-chunk gap: poll active downloads (no lock held!) and let callers inspect state.
                await PollActiveDownloadsAsync(ct).ConfigureAwait(false);
                if (betweenChunkCallback is not null)
                    await betweenChunkCallback(ct).ConfigureAwait(false);
            }
        }
        finally
        {
            lock (_gate)
                _isProcessing = false;
            RaiseStateChanged();
        }
    }

    /// <summary>
    /// Polls active downloads outside any submission lock and debounces library refresh notifications
    /// across a 2-second window when downloads complete.
    /// </summary>
    public async Task PollActiveDownloadsAsync(CancellationToken ct = default)
    {
        if (_disposed || ct.IsCancellationRequested)
            return;

        ulong[] activeIds;
        lock (_gate)
        {
            activeIds = _items
                .Where(static i => i.Status == WorkshopQueueItemStatus.Downloading && !i.RemovalRequested)
                .Select(static i => i.WorkshopId)
                .ToArray();
        }

        if (activeIds.Length == 0)
            return;

        IReadOnlyDictionary<ulong, WorkshopDownloadStatus> statuses;
        try
        {
            statuses = await _gateway.GetDownloadStatusesAsync(activeIds, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Workshop download poll skipped: {ex.GetType().Name}: {ex.Message}");
            return;
        }

        var newlyCompleted = new List<(ulong Id, string? Folder, bool AutoSetDesktop)>();
        bool anyChanged = false;

        lock (_gate)
        {
            foreach (ulong id in activeIds)
            {
                if (!statuses.TryGetValue(id, out var st) || !_byId.TryGetValue(id, out var item))
                    continue;

                if (item.RemovalRequested || item.Status == WorkshopQueueItemStatus.Cancelled)
                    continue;

                if (st.IsInstalled && !st.IsDownloading)
                {
                    item.Status = WorkshopQueueItemStatus.Completed;
                    item.BytesDownloaded = st.BytesTotal > 0 ? st.BytesTotal : st.BytesDownloaded;
                    item.BytesTotal = st.BytesTotal;
                    item.ProgressPercent = 100d;
                    item.InstalledFolder = st.InstalledFolder;
                    newlyCompleted.Add((item.WorkshopId, st.InstalledFolder, item.AutoSetDesktop));
                    anyChanged = true;
                }
                else
                {
                    double pct = st.BytesTotal > 0
                        ? Math.Clamp(st.BytesDownloaded * 100.0 / st.BytesTotal, 0d, 99.9d)
                        : 0d;
                    if (item.BytesDownloaded != st.BytesDownloaded
                        || item.BytesTotal != st.BytesTotal
                        || Math.Abs(item.ProgressPercent - pct) >= 0.05d)
                    {
                        item.BytesDownloaded = st.BytesDownloaded;
                        item.BytesTotal = st.BytesTotal;
                        item.ProgressPercent = pct;
                        anyChanged = true;
                    }
                }
            }

            if (newlyCompleted.Count > 0 && !_disposed)
            {
                _refreshScheduled = true;
                _refreshTimer.Change(_refreshDebounce, Timeout.InfiniteTimeSpan);
            }
        }

        if (anyChanged)
            RaiseStateChanged();

        foreach (var done in newlyCompleted)
        {
            if (done.AutoSetDesktop)
                _onAutoSetDesktopRequested?.Invoke(done.Id, done.Folder);
        }
    }

    public WorkshopDownloadQueueSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            int queued = 0, active = 0, completed = 0, failed = 0;
            long pendingBytes = 0;
            var list = new WorkshopQueueItemSnapshot[_items.Count];

            for (int i = 0; i < _items.Count; i++)
            {
                var snap = _items[i].ToSnapshot();
                list[i] = snap;
                switch (snap.Status)
                {
                    case WorkshopQueueItemStatus.Queued:
                        queued++;
                        pendingBytes += snap.EstimatedBytes;
                        break;
                    case WorkshopQueueItemStatus.Submitting:
                    case WorkshopQueueItemStatus.Downloading:
                        active++;
                        pendingBytes += snap.EstimatedBytes;
                        break;
                    case WorkshopQueueItemStatus.Completed:
                        completed++;
                        break;
                    case WorkshopQueueItemStatus.Failed:
                        failed++;
                        break;
                }
            }

            return new WorkshopDownloadQueueSnapshot(
                Items: list,
                QueuedCount: queued,
                ActiveCount: active,
                CompletedCount: completed,
                FailedCount: failed,
                EstimatedPendingBytes: pendingBytes,
                IsProcessing: _isProcessing,
                LibraryRefreshCount: _libraryRefreshCount);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _refreshTimer.Dispose();
    }

    private void ApplySubscribeChunkResult(ulong[] chunkIds, WorkshopSubscribeResult result)
    {
        bool expandedAny = _expandCollections && result.ExpandedCollections > 0;
        DateTimeOffset now = _timeProvider.GetUtcNow();

        lock (_gate)
        {
            var chunkSet = chunkIds.ToHashSet();

            foreach (ulong id in chunkIds)
            {
                if (!_byId.TryGetValue(id, out var item)) continue;
                if (item.RemovalRequested || item.Status == WorkshopQueueItemStatus.Cancelled) continue;

                if (result.Succeeded.Contains(id)
                    || result.AlreadySubscribed.Contains(id)
                    || result.DownloadTriggered.Contains(id))
                {
                    item.Status = WorkshopQueueItemStatus.Downloading;
                    item.FailureReason = null;
                }
                else if (result.Unconfirmed.Contains(id))
                {
                    item.Status = WorkshopQueueItemStatus.Failed;
                    item.FailureReason = $"[{WorkshopErrorCodes.SteamInitFailed}] Steam did not confirm subscription.";
                }
                else if (result.NotAttempted.Contains(id))
                {
                    item.Status = WorkshopQueueItemStatus.Queued;
                }
                else if (expandedAny)
                {
                    // Expanded collection container IDs are replaced by their child item IDs in result sets.
                    item.Status = WorkshopQueueItemStatus.Completed;
                    item.ProgressPercent = 100d;
                    item.FailureReason = null;
                }
                else
                {
                    item.Status = WorkshopQueueItemStatus.Failed;
                    item.FailureReason = $"[{WorkshopErrorCodes.SteamInitFailed}] Subscription status was not returned.";
                }
            }

            if (expandedAny)
            {
                foreach (ulong childId in result.Succeeded.Concat(result.AlreadySubscribed).Concat(result.DownloadTriggered))
                {
                    if (childId == 0 || chunkSet.Contains(childId)) continue;
                    TrackExpandedChildLocked(childId, WorkshopQueueItemStatus.Downloading, null, now);
                }
                foreach (ulong childId in result.Unconfirmed)
                {
                    if (childId == 0 || chunkSet.Contains(childId)) continue;
                    TrackExpandedChildLocked(childId, WorkshopQueueItemStatus.Failed, "Steam did not confirm subscription.", now);
                }
            }
        }
    }

    private void TrackExpandedChildLocked(ulong childId, WorkshopQueueItemStatus status, string? failureReason, DateTimeOffset now)
    {
        if (_byId.TryGetValue(childId, out var existing))
        {
            if (existing.RemovalRequested || existing.Status == WorkshopQueueItemStatus.Completed)
                return;
            existing.Status = status;
            existing.FailureReason = failureReason;
            return;
        }

        var child = new MutableQueueItem
        {
            WorkshopId = childId,
            Title = childId.ToString(),
            EstimatedBytes = 0,
            AlreadySubscribed = false,
            AutoSetDesktop = false,
            Status = status,
            FailureReason = failureReason,
            EnqueuedUtc = now
        };
        _items.Add(child);
        _byId[childId] = child;
    }

    private void RevertSubmittingOnCancel(ulong[] chunkIds)
    {
        lock (_gate)
        {
            foreach (ulong id in chunkIds)
            {
                if (!_byId.TryGetValue(id, out var item)) continue;
                if (item.Status == WorkshopQueueItemStatus.Submitting)
                    item.Status = item.RemovalRequested ? WorkshopQueueItemStatus.Cancelled : WorkshopQueueItemStatus.Queued;
            }
        }
    }

    private void MarkChunkFailed(ulong[] chunkIds, string message)
    {
        lock (_gate)
        {
            foreach (ulong id in chunkIds)
            {
                if (!_byId.TryGetValue(id, out var item)) continue;
                if (item.Status == WorkshopQueueItemStatus.Submitting)
                {
                    item.Status = WorkshopQueueItemStatus.Failed;
                    item.FailureReason = string.IsNullOrWhiteSpace(message) ? "Subscription request failed." : message;
                }
            }
        }
    }

    private void OnRefreshTimerFired(object? state)
    {
        if (_disposed) return;
        bool shouldInvoke = false;
        lock (_gate)
        {
            if (_refreshScheduled && !_disposed)
            {
                _refreshScheduled = false;
                _libraryRefreshCount++;
                shouldInvoke = true;
            }
        }

        if (shouldInvoke)
            _onLibraryRefreshNeeded?.Invoke();
    }

    private void RaiseStateChanged()
    {
        if (_disposed) return;
        StateChanged?.Invoke(GetSnapshot());
    }
}
