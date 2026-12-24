namespace WallArchivist.Services;

internal sealed partial class BilibiliHarvestCoordinator
{
    /// <summary>
    /// Executes user-confirmed Steam subscriptions and optional Bilibili Watch Later / Favorite cleanup.
    /// STRICTLY enforces Dry-Run zero-mutation, ExplicitKeep protection, failed/partial compilation
    /// protection, and NEVER touches IgnoredNonWallpaper videos.
    /// </summary>
    public async Task<BilibiliHarvestExecutionResult> ExecuteConfirmedActionsAsync(
        BilibiliExecutionOptions execOptions,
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

        if (execOptions.IsDryRun)
        {
            return new BilibiliHarvestExecutionResult(
                WasDryRun: true,
                SubscribeResult: emptySub,
                CleanedWatchLaterCount: 0,
                CleanedFavoriteCount: 0,
                CleanupFailedCount: 0,
                SkippedCleanupCount: snapshot.Count(i => i.ShouldCleanup),
                RecordedHistory: [],
                Errors: []);
        }

        var errors = new List<string>();

        var idsToSubscribe = new List<ulong>();
        var idSeen = new HashSet<ulong>();
        foreach (var item in snapshot)
        {
            if (item.Bucket is BilibiliHarvestBucket.IgnoredNonWallpaper or BilibiliHarvestBucket.SuspectedFakeCloudOnly)
                continue;
            if (!item.ShouldSubscribe || item.SelectedWorkshopIds.Count == 0)
                continue;

            foreach (ulong id in item.SelectedWorkshopIds)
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
            if (item.ShouldSubscribe && item.SelectedWorkshopIds.Count > 0
                && item.SelectedWorkshopIds.All(id =>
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
        var historyBatch = new List<BilibiliCleanupHistoryEntry>();

        try
        {
            foreach (var item in snapshot)
            {
                ct.ThrowIfCancellationRequested();
                if (!item.ShouldCleanup || item.CleanedInSession) continue;

                if (item.CleanupIntent == CleanupIntent.ExplicitKeep)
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
                if (item.CleanupIntent == CleanupIntent.AfterSuccessfulSubscription
                    && !(item.ShouldSubscribe && item.SelectedWorkshopIds.Count > 0 && item.SubscribedInSession))
                {
                    skippedCleanup++;
                    string skipTitle = TruncateLabel(item.Video.Title, 24);
                    errors.Add(UiText.Format($"跳过清理「{skipTitle}」：Steam 订阅尚未确认成功。"));
                    continue;
                }
                if (item.ShouldSubscribe && item.SelectedWorkshopIds.Count > 0 && !item.SubscribedInSession)
                {
                    skippedCleanup++;
                    string skipTitle = TruncateLabel(item.Video.Title, 24);
                    errors.Add(UiText.Format($"跳过清理「{skipTitle}」：Steam 订阅尚未确认成功。"));
                    continue;
                }

                string cleanTitle = TruncateLabel(item.Video.Title, 28);
                progress?.Report(UiText.Format($"正在安全清理：{cleanTitle}"));

                BilibiliCleanupResult cleanResult;
                string actionLabel;
                try
                {
                    if (item.Video.SourceKind == BilibiliSourceKind.WatchLater)
                    {
                        cleanResult = await _biliClient.RemoveFromWatchLaterAsync(item.Video.Aid, ct);
                        actionLabel = item.Bucket == BilibiliHarvestBucket.SuspectedFakeCloudOnly
                            ? "RemoveWatchLater(FakeCloudShare)"
                            : item.Bucket == BilibiliHarvestBucket.AlreadyOwned
                                ? "RemoveWatchLater(AlreadyOwned)"
                                : "RemoveWatchLater(Subscribed)";
                    }
                    else if (item.Video.SourceKind == BilibiliSourceKind.FavoriteFolder && item.Video.FavoriteMediaId is { } mediaId)
                    {
                        cleanResult = await _biliClient.RemoveFromFavoriteFolderAsync(item.Video.Aid, mediaId, ct);
                        actionLabel = item.Bucket == BilibiliHarvestBucket.SuspectedFakeCloudOnly
                            ? "RemoveFavorite(FakeCloudShare)"
                            : item.Bucket == BilibiliHarvestBucket.AlreadyOwned
                                ? "RemoveFavorite(AlreadyOwned)"
                                : "RemoveFavorite(Subscribed)";
                    }
                    else
                    {
                        skippedCleanup++;
                        continue;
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
