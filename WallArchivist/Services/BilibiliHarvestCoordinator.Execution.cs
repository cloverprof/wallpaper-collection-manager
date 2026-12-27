namespace WallArchivist.Services;

internal sealed partial class BilibiliHarvestCoordinator
{
    internal TimeSpan CleanupCallSpacing { get; set; } = TimeSpan.FromMilliseconds(350);
    internal TimeSpan CleanupRetryBackoff { get; set; } = TimeSpan.FromMilliseconds(1500);

    internal static bool IsFatalCleanupCode(int code) =>
        code is -101 or -111 or 412 or -412 or -352;

    internal static bool IsAuthExpiredCleanupCode(int code) =>
        code is -101 or -111;

    /// <summary>
    /// Captures an immutable execution snapshot at confirmation time so concurrent background
    /// compilation resolution or state changes can never silently mutate what the user approved.
    /// </summary>
    public BilibiliExecutionPlanSnapshot CaptureExecutionPlanSnapshot()
    {
        BilibiliHarvestItem[] snapshot;
        lock (_itemsSync) snapshot = _items.ToArray();

        var summary = GetExecutionSummary();
        var planItems = new List<BilibiliExecutionPlanItemSnapshot>(snapshot.Length);
        bool hasFakeClean = false;
        bool hasOwnedClean = false;

        foreach (var item in snapshot)
        {
            if (item.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper)
                continue;

            ulong[] subIds = [];
            if (item.ShouldSubscribe && item.SelectedWorkshopIds.Count > 0)
            {
                subIds = item.SelectedWorkshopIds
                    .Where(id => IsSelectedIdEligibleForExecution(item, id))
                    .Distinct()
                    .ToArray();
            }

            bool willClean = item.ShouldCleanup
                && !item.CleanedInSession
                && item.CanCleanOnBilibili
                && item.CleanupIntent != CleanupIntent.ExplicitKeep;

            if (willClean)
            {
                if (item.Bucket == BilibiliHarvestBucket.SuspectedFakeCloudOnly) hasFakeClean = true;
                else if (item.Bucket == BilibiliHarvestBucket.AlreadyOwned) hasOwnedClean = true;
            }

            if (subIds.Length > 0 || willClean)
            {
                planItems.Add(new BilibiliExecutionPlanItemSnapshot(
                    ItemKey: item.Key,
                    Bucket: item.Bucket,
                    WorkshopIdsToSubscribe: subIds,
                    ShouldCleanup: willClean,
                    CleanupIntent: item.CleanupIntent));
            }
        }

        return new BilibiliExecutionPlanSnapshot(
            CapturedUtc: DateTimeOffset.UtcNow,
            Summary: summary,
            Items: planItems.ToArray(),
            HasFakeCloudCleanup: hasFakeClean,
            HasAlreadyOwnedCleanup: hasOwnedClean);
    }

    /// <summary>
    /// Executes user-confirmed Steam subscriptions and optional Bilibili Watch Later / Favorite cleanup.
    /// STRICTLY enforces Dry-Run zero-mutation, ExplicitKeep protection, failed/partial compilation
    /// protection, and NEVER touches IgnoredNonWallpaper videos.
    /// </summary>
    public Task<BilibiliHarvestExecutionResult> ExecuteConfirmedActionsAsync(
        BilibiliExecutionOptions execOptions,
        IProgress<string>? progress,
        CancellationToken ct,
        Action<int>? onSubscribed = null) =>
        ExecuteConfirmedActionsAsync(execOptions, planSnapshot: null, progress, ct, onSubscribed);

    public async Task<BilibiliHarvestExecutionResult> ExecuteConfirmedActionsAsync(
        BilibiliExecutionOptions execOptions,
        BilibiliExecutionPlanSnapshot? planSnapshot,
        IProgress<string>? progress,
        CancellationToken ct,
        Action<int>? onSubscribed = null)
    {
        execOptions ??= new BilibiliExecutionOptions();

        var emptySub = new WorkshopSubscribeResult(
            new HashSet<ulong>(),
            new HashSet<ulong>(),
            new HashSet<ulong>(),
            new HashSet<ulong>(),
            new HashSet<ulong>());

        BilibiliHarvestItem[] snapshot;
        lock (_itemsSync) snapshot = _items.ToArray();

        Dictionary<string, BilibiliExecutionPlanItemSnapshot>? planByKey = planSnapshot is not null
            ? planSnapshot.Items.ToDictionary(p => p.ItemKey, StringComparer.Ordinal)
            : null;

        if (execOptions.IsDryRun)
        {
            int drySkip = planByKey is not null
                ? planSnapshot!.Items.Count(p => p.ShouldCleanup)
                : snapshot.Count(i => i.ShouldCleanup);
            return new BilibiliHarvestExecutionResult(
                WasDryRun: true,
                SubscribeResult: emptySub,
                CleanedWatchLaterCount: 0,
                CleanedFavoriteCount: 0,
                CleanupFailedCount: 0,
                SkippedCleanupCount: drySkip,
                RecordedHistory: [],
                Errors: []);
        }

        var errors = new List<string>();

        var idsToSubscribe = new List<ulong>();
        var idSeen = new HashSet<ulong>();
        foreach (var item in snapshot)
        {
            if (item.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper)
                continue;

            IReadOnlyList<ulong> candidateIds;
            if (planByKey is not null)
            {
                if (!planByKey.TryGetValue(item.Key, out var planned) || planned.WorkshopIdsToSubscribe.Length == 0)
                    continue;
                candidateIds = planned.WorkshopIdsToSubscribe;
            }
            else
            {
                if (!item.ShouldSubscribe || item.SelectedWorkshopIds.Count == 0)
                    continue;
                candidateIds = item.SelectedWorkshopIds;
            }

            foreach (ulong id in candidateIds)
            {
                if (!IsSelectedIdEligibleForExecution(item, id)) continue;
                if (idSeen.Add(id))
                    idsToSubscribe.Add(id);
            }
        }

        WorkshopSubscribeResult subResult = emptySub;
        if (idsToSubscribe.Count > 0)
        {
            int countToSub = idsToSubscribe.Count;
            progress?.Report(UiText.Format($"正在向 Steam 订阅 {countToSub} 个壁纸…"));
            subResult = await _workshopGateway.SubscribeAsync(
                idsToSubscribe,
                expandCollections: false,
                triggerDownload: execOptions.TriggerSteamDownload,
                progress: null,
                ct);

            foreach (ulong id in subResult.Succeeded.Concat(subResult.AlreadySubscribed).Concat(subResult.DownloadTriggered))
                _subscribedThisSession[id] = 1;

            int subCount = subResult.Succeeded.Union(subResult.DownloadTriggered).Count();
            if (subCount > 0)
                onSubscribed?.Invoke(subCount);
        }

        // Strict all-or-nothing per video: partial compilation failure keeps SubscribedInSession = false!
        foreach (var item in snapshot)
        {
            IReadOnlyList<ulong> requiredIds = planByKey is not null
                ? (planByKey.TryGetValue(item.Key, out var planned) ? planned.WorkshopIdsToSubscribe : Array.Empty<ulong>())
                : (item.ShouldSubscribe ? item.SelectedWorkshopIds : Array.Empty<ulong>());

            if (requiredIds.Count > 0
                && requiredIds.All(id =>
                    FindCandidateIncludingCompilation(item, id) is not null
                    && (_subscribedThisSession.ContainsKey(id) || _workshopGateway.IsLocallyInstalled(id))))
            {
                item.SubscribedInSession = true;
            }
        }

        int cleanedWatchLater = 0;
        int cleanedFav = 0;
        int cleanupFailed = 0;
        int skippedCleanup = 0;
        int cleanupCallsMade = 0;
        var historyBatch = new List<BilibiliCleanupHistoryEntry>();

        bool IsCandidateForCleanup(BilibiliHarvestItem candidate)
        {
            BilibiliExecutionPlanItemSnapshot? planned = null;
            if (planByKey is not null && !planByKey.TryGetValue(candidate.Key, out planned))
                return false;

            bool plannedClean = planned is not null ? planned.ShouldCleanup : candidate.ShouldCleanup;
            if (!plannedClean || candidate.CleanedInSession)
                return false;

            var intent = planned is not null ? planned.CleanupIntent : candidate.CleanupIntent;
            int subCount = planned is not null ? planned.WorkshopIdsToSubscribe.Length : (candidate.ShouldSubscribe ? candidate.SelectedWorkshopIds.Count : 0);

            if (intent == CleanupIntent.ExplicitKeep || candidate.CleanupIntent == CleanupIntent.ExplicitKeep)
                return false;
            if (candidate.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper || !candidate.CanCleanOnBilibili)
                return false;
            if (candidate.Video.SourceKind == BilibiliSourceKind.WatchLater && !execOptions.AllowCleanupWatchLater)
                return false;
            if (candidate.Video.SourceKind == BilibiliSourceKind.FavoriteFolder && !execOptions.AllowCleanupFavorites)
                return false;
            if (candidate.Bucket == BilibiliHarvestBucket.SuspectedFakeCloudOnly && !execOptions.AllowCleanupSuspectedFakeCloudOnly)
                return false;
            if (candidate.Bucket == BilibiliHarvestBucket.AlreadyOwned && !execOptions.AllowCleanupAlreadyOwned)
                return false;
            if ((intent == CleanupIntent.AfterSuccessfulSubscription || subCount > 0) && !candidate.SubscribedInSession)
                return false;

            return candidate.Video.SourceKind == BilibiliSourceKind.WatchLater
                || (candidate.Video.SourceKind == BilibiliSourceKind.FavoriteFolder && candidate.Video.FavoriteMediaId is not null);
        }

        try
        {
            for (int itemIndex = 0; itemIndex < snapshot.Length; itemIndex++)
            {
                var item = snapshot[itemIndex];
                ct.ThrowIfCancellationRequested();
                BilibiliExecutionPlanItemSnapshot? plannedItem = null;
                if (planByKey is not null && !planByKey.TryGetValue(item.Key, out plannedItem))
                    continue;

                bool plannedClean = plannedItem is not null ? plannedItem.ShouldCleanup : item.ShouldCleanup;
                var effectiveIntent = plannedItem is not null ? plannedItem.CleanupIntent : item.CleanupIntent;
                int effectiveSubCount = plannedItem is not null ? plannedItem.WorkshopIdsToSubscribe.Length : (item.ShouldSubscribe ? item.SelectedWorkshopIds.Count : 0);

                if (!plannedClean || item.CleanedInSession) continue;

                if (effectiveIntent == CleanupIntent.ExplicitKeep || item.CleanupIntent == CleanupIntent.ExplicitKeep)
                {
                    skippedCleanup++;
                    continue;
                }

                if (item.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper || !item.CanCleanOnBilibili)
                {
                    skippedCleanup++;
                    continue;
                }

                if (item.Video.SourceKind == BilibiliSourceKind.WatchLater && !execOptions.AllowCleanupWatchLater)
                {
                    skippedCleanup++;
                    continue;
                }
                if (item.Video.SourceKind == BilibiliSourceKind.FavoriteFolder && !execOptions.AllowCleanupFavorites)
                {
                    skippedCleanup++;
                    continue;
                }

                if (item.Bucket == BilibiliHarvestBucket.SuspectedFakeCloudOnly && !execOptions.AllowCleanupSuspectedFakeCloudOnly)
                {
                    skippedCleanup++;
                    continue;
                }
                if (item.Bucket == BilibiliHarvestBucket.AlreadyOwned && !execOptions.AllowCleanupAlreadyOwned)
                {
                    skippedCleanup++;
                    continue;
                }

                // P0 Cleanup Safety Guard: never remove if subscription intent is pending or failed/partial!
                // When retrying a failed Watch Later removal after round 1 already subscribed,
                // effectiveSubCount is 0 while item.SubscribedInSession is true -> allow retry!
                if (effectiveIntent == CleanupIntent.AfterSuccessfulSubscription
                    && !item.SubscribedInSession)
                {
                    skippedCleanup++;
                    string skipTitle = TruncateLabel(item.Video.Title, 24);
                    errors.Add(UiText.Format($"跳过清理「{skipTitle}」：Steam 订阅尚未确认成功。"));
                    continue;
                }
                if (effectiveSubCount > 0 && !item.SubscribedInSession)
                {
                    skippedCleanup++;
                    string skipTitle = TruncateLabel(item.Video.Title, 24);
                    errors.Add(UiText.Format($"跳过清理「{skipTitle}」：Steam 订阅尚未确认成功。"));
                    continue;
                }

                if (item.Video.SourceKind != BilibiliSourceKind.WatchLater
                    && !(item.Video.SourceKind == BilibiliSourceKind.FavoriteFolder && item.Video.FavoriteMediaId is not null))
                {
                    skippedCleanup++;
                    continue;
                }

                string cleanTitle = TruncateLabel(item.Video.Title, 28);
                progress?.Report(UiText.Format($"正在安全清理：{cleanTitle}"));

                string actionLabel = item.Video.SourceKind == BilibiliSourceKind.WatchLater
                    ? (item.Bucket == BilibiliHarvestBucket.SuspectedFakeCloudOnly
                        ? "RemoveWatchLater(FakeCloudShare)"
                        : item.Bucket == BilibiliHarvestBucket.AlreadyOwned
                            ? "RemoveWatchLater(AlreadyOwned)"
                            : "RemoveWatchLater(Subscribed)")
                    : (item.Bucket == BilibiliHarvestBucket.SuspectedFakeCloudOnly
                        ? "RemoveFavorite(FakeCloudShare)"
                        : item.Bucket == BilibiliHarvestBucket.AlreadyOwned
                            ? "RemoveFavorite(AlreadyOwned)"
                            : "RemoveFavorite(Subscribed)");

                Task<BilibiliCleanupResult> InvokeCleanupAsync() =>
                    item.Video.SourceKind == BilibiliSourceKind.WatchLater
                        ? _biliClient.RemoveFromWatchLaterAsync(item.Video.Aid, ct)
                        : _biliClient.RemoveFromFavoriteFolderAsync(item.Video.Aid, item.Video.FavoriteMediaId!.Value, ct);

                if (cleanupCallsMade > 0 && CleanupCallSpacing > TimeSpan.Zero)
                    await Task.Delay(CleanupCallSpacing, ct);

                BilibiliCleanupResult cleanResult;
                bool fatalAbort = false;
                try
                {
                    cleanupCallsMade++;
                    cleanResult = await InvokeCleanupAsync();
                    fatalAbort = !cleanResult.Success && IsFatalCleanupCode(cleanResult.Code);
                    if (!cleanResult.Success && !fatalAbort && !ct.IsCancellationRequested)
                    {
                        if (CleanupRetryBackoff > TimeSpan.Zero)
                            await Task.Delay(CleanupRetryBackoff, ct);
                        cleanResult = await InvokeCleanupAsync();
                        fatalAbort = !cleanResult.Success && IsFatalCleanupCode(cleanResult.Code);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    cleanupFailed++;
                    string failTitle = TruncateLabel(item.Video.Title, 24);
                    errors.Add(UiText.Format($"清理失败「{failTitle}」：{ex.Message}"));
                    continue;
                }

                if (cleanResult.Success)
                {
                    item.CleanedInSession = true;
                    item.ShouldCleanup = false;
                    item.CleanupIntent = CleanupIntent.None;
                    if (item.Video.SourceKind == BilibiliSourceKind.WatchLater) cleanedWatchLater++;
                    else cleanedFav++;

                    ulong[] recordedIds = item.SelectedWorkshopIds.Count > 0
                        ? item.SelectedWorkshopIds.ToArray()
                        : item.AlreadyOwnedWorkshopIds;

                    historyBatch.Add(new BilibiliCleanupHistoryEntry(
                        TimestampUtc: DateTimeOffset.UtcNow,
                        Bvid: item.Video.Bvid,
                        Aid: item.Video.Aid,
                        VideoUrl: item.Video.VideoUrl,
                        Title: item.Video.Title,
                        SourceName: item.Video.SourceName,
                        SourceKind: item.Video.SourceKind,
                        FavoriteMediaId: item.Video.FavoriteMediaId,
                        SubscribedWorkshopIds: recordedIds,
                        Action: actionLabel));
                }
                else if (fatalAbort)
                {
                    cleanupFailed++;
                    int remainingAborted = 0;
                    for (int rest = itemIndex + 1; rest < snapshot.Length; rest++)
                    {
                        if (IsCandidateForCleanup(snapshot[rest]))
                            remainingAborted++;
                    }
                    skippedCleanup += remainingAborted;

                    int abortCode = cleanResult.Code;
                    errors.Add(IsAuthExpiredCleanupCode(abortCode)
                        ? UiText.Format($"B 站登录状态已失效（code={abortCode}），已中止剩余 {remainingAborted} 项清理，请重新扫码登录。")
                        : UiText.Format($"B 站触发风控限流（code={abortCode}），已中止剩余 {remainingAborted} 项清理，请稍后重试。"));
                    break;
                }
                else
                {
                    cleanupFailed++;
                    string failTitle = TruncateLabel(item.Video.Title, 24);
                    errors.Add(UiText.Format($"清理失败「{failTitle}」：{cleanResult.Message}"));
                }
            }
        }
        finally
        {
            if (historyBatch.Count > 0)
            {
                try { _historyStore.AppendEntries(historyBatch); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    errors.Add(UiText.Format($"写入清理历史失败：{ex.Message}"));
                }
            }
        }

        return new BilibiliHarvestExecutionResult(
            WasDryRun: false,
            SubscribeResult: subResult,
            CleanedWatchLaterCount: cleanedWatchLater,
            CleanedFavoriteCount: cleanedFav,
            CleanupFailedCount: cleanupFailed,
            SkippedCleanupCount: skippedCleanup,
            RecordedHistory: historyBatch,
            Errors: errors.ToArray());
    }
}
