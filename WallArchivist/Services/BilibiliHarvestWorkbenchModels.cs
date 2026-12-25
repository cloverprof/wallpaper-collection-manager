namespace WallArchivist.Services;

internal enum WorkbenchSelectionMode
{
    Normal,
    SoftOverride,
    Recommended
}

internal enum WorkbenchActionReason
{
    None,
    InvalidItem,
    InvalidCandidate,
    EntryNotFound,
    HardBlocked,
    AlreadyOwned,
    TitleConflict,
    IgnoredVideo,
    CloudOnlyVideo,
    CannotCleanOnBilibili,
    AlreadyCleaned,
    EmptyUndoStack,
    LookupFailed
}

internal enum WorkbenchUndoKind
{
    None,
    SingleItem,
    BucketBatch,
    CompoundBatch
}

internal sealed record WorkbenchScope(
    BilibiliTabKey Tab,
    string? SearchQuery = null,
    IReadOnlyList<string>? ItemKeys = null);

internal sealed record WorkbenchMutationResult(
    bool Succeeded,
    string ItemKey,
    WorkbenchActionReason Reason,
    BucketSelectionItemSnapshot? UndoSnapshot = null);

internal sealed record WorkbenchCompoundMutationResult(
    bool Succeeded,
    int AffectedItemCount,
    long UndoOperationId);

internal sealed record WorkbenchUndoResult(
    bool Succeeded,
    WorkbenchUndoKind Kind,
    int RestoredItemCount);

internal sealed record WorkbenchLookupProgress(
    int Completed,
    int Total,
    int Succeeded,
    int Failed,
    string? CurrentItemKey);

internal sealed record WorkbenchLookupResult(
    int Requested,
    int Succeeded,
    int Failed,
    string[] FailedItemKeys,
    BucketSelectionUndoSnapshot? UndoSnapshot);

internal sealed record WorkbenchAlternativeLookupResult(
    bool Succeeded,
    string ItemKey,
    string EntryId,
    AlternativeLookupState State,
    RankedCandidateResult[] Candidates,
    WorkbenchActionReason Reason = WorkbenchActionReason.None);

internal sealed record WorkbenchRescoreProgress(
    int Completed,
    int Total,
    int Rescored,
    int Failed,
    string? CurrentItemKey);

internal sealed record WorkbenchRescoreResult(
    int TotalTargets,
    int RescoredItems,
    int UpdatedRankings,
    int FailedItems,
    bool AllSucceeded,
    int VisualScorerVersion,
    int VisualCalibrationRevision);

/// <summary>
/// Read-only workspace view snapshot consumed by Track B (Astra Section 10.1).
/// Contains only enums, IDs, scores, counts, and raw metadata — UI owns localization.
/// </summary>
internal sealed record WorkbenchWorkspaceSnapshot(
    string ItemKey,
    BilibiliTabKey Tab,
    BilibiliHarvestBucket Bucket,
    BilibiliVideoItem Video,
    RankedCandidateResult[] Candidates,
    CandidateEvaluation Evaluation,
    CompilationEntry[] CompilationEntries,
    ulong[] SelectedWorkshopIds,
    ulong? ActiveWorkshopId,
    CandidateSelectionIntent SelectionIntent,
    CleanupIntent CleanupIntent,
    bool ShouldSubscribe,
    bool ShouldCleanup,
    bool IsManualPickFilteredOut,
    bool IsSkipped,
    bool CanCleanOnBilibili,
    bool SubscribedInSession,
    bool CleanedInSession,
    string[] CloudLinks,
    int? CoverScorerVersion,
    int? CoverCalibrationRevision,
    bool NeedsCoverRescore,
    bool NeedsCalibrationRescore,
    V3CleanupLabelMode CleanupLabelMode);

internal sealed record WorkbenchExecutionSummary(
    int PendingSubscriptionCount,
    int PendingRemovalVideoCount,
    int RemoveAfterSubscribeVideoCount,
    int DirectRemovalVideoCount,
    int KeptVideoCount,
    BilibiliSpaceSummary SpaceSummary,
    bool CanExecute);

internal sealed record BilibiliExecutionPlanItemSnapshot(
    string ItemKey,
    BilibiliHarvestBucket Bucket,
    ulong[] WorkshopIdsToSubscribe,
    bool ShouldCleanup,
    CleanupIntent CleanupIntent);

internal sealed record BilibiliExecutionPlanSnapshot(
    DateTimeOffset CapturedUtc,
    WorkbenchExecutionSummary Summary,
    BilibiliExecutionPlanItemSnapshot[] Items,
    bool HasFakeCloudCleanup,
    bool HasAlreadyOwnedCleanup);

internal sealed record PendingRemovalEntry(
    string ItemKey,
    BilibiliTabKey Tab,
    string Title,
    string? CoverUrl,
    string SourceName,
    BilibiliSourceKind SourceKind,
    CleanupIntent CleanupIntent,
    bool SubscribedInSession,
    bool IsAfterSubscribe,
    string ReasonText);

internal sealed record BilibiliDownloadProgressSnapshot(
    int TotalCount,
    int InstalledCount,
    int DownloadingCount,
    int PendingCount,
    ulong TotalBytesDownloaded,
    bool IsComplete,
    bool IsStalled,
    bool ProgressAdvanced,
    ulong[] RemainingIds);

internal static class BilibiliDownloadProgressTracker
{
    internal static readonly TimeSpan DefaultStallThreshold = TimeSpan.FromSeconds(25);

    public static BilibiliDownloadProgressSnapshot Evaluate(
        IReadOnlyList<ulong> trackedIds,
        IReadOnlyDictionary<ulong, WorkshopDownloadStatus> statuses,
        int previousInstalledCount,
        ulong previousTotalBytes,
        TimeSpan idleDuration,
        TimeSpan? stallThreshold = null)
    {
        ArgumentNullException.ThrowIfNull(trackedIds);
        ArgumentNullException.ThrowIfNull(statuses);

        int total = trackedIds.Count;
        if (total == 0)
            return new BilibiliDownloadProgressSnapshot(0, 0, 0, 0, 0, true, false, false, []);

        int installed = 0;
        int downloading = 0;
        int pending = 0;
        ulong totalBytes = 0;
        var remaining = new List<ulong>(total);

        for (int i = 0; i < total; i++)
        {
            ulong id = trackedIds[i];
            if (statuses.TryGetValue(id, out var st))
            {
                totalBytes += st.BytesDownloaded;
                if (st.IsInstalled && !st.IsDownloading && !st.IsDownloadPending)
                {
                    installed++;
                }
                else if (st.IsDownloading)
                {
                    downloading++;
                    remaining.Add(id);
                }
                else
                {
                    pending++;
                    remaining.Add(id);
                }
            }
            else
            {
                pending++;
                remaining.Add(id);
            }
        }

        bool isComplete = installed >= total;
        bool advanced = installed > previousInstalledCount || totalBytes > previousTotalBytes;
        TimeSpan threshold = stallThreshold ?? DefaultStallThreshold;
        bool isStalled = !isComplete && !advanced && idleDuration >= threshold;

        return new BilibiliDownloadProgressSnapshot(
            TotalCount: total,
            InstalledCount: installed,
            DownloadingCount: downloading,
            PendingCount: pending,
            TotalBytesDownloaded: totalBytes,
            IsComplete: isComplete,
            IsStalled: isStalled,
            ProgressAdvanced: advanced,
            RemainingIds: remaining.ToArray());
    }
}
