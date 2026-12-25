using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;

namespace WallArchivist.Services;

internal sealed partial class BilibiliHarvestCoordinator
{
    public async Task<BilibiliHarvestAnalysisSummary> ScanWatchLaterAsync(
        BilibiliHarvestOptions options,
        IProgress<string>? progress,
        Action<BilibiliHarvestItem>? onItemUpdated,
        CancellationToken ct)
    {
        progress?.Report(UiText.Get("正在读取稍后再看…"));
        var videos = await _biliClient.GetWatchLaterAsync(ct);
        int limit = options.MaxVideosToScan <= 0 ? int.MaxValue : options.MaxVideosToScan;
        return await AnalyzeVideosAsync(limit == int.MaxValue ? videos.ToArray() : videos.Take(limit).ToArray(), options, progress, onItemUpdated, ct);
    }

    public async Task<BilibiliHarvestAnalysisSummary> ScanFavoriteFolderAsync(
        long mediaId,
        string? folderName,
        BilibiliHarvestOptions options,
        IProgress<string>? progress,
        Action<BilibiliHarvestItem>? onItemUpdated,
        CancellationToken ct)
    {
        int limit = options.MaxVideosToScan <= 0 ? int.MaxValue : options.MaxVideosToScan;
        var collected = new List<BilibiliVideoItem>();
        int page = 1;

        int emptyPagesWithoutRaw = 0;
        while (collected.Count < limit)
        {
            ct.ThrowIfCancellationRequested();
            string folderLabel = folderName ?? mediaId.ToString(CultureInfo.InvariantCulture);
            progress?.Report(UiText.Format($"正在读取收藏夹「{folderLabel}」第 {page} 页…"));
            var batch = await _biliClient.GetFavoriteFolderItemsAsync(mediaId, page, pageSize: 20, ct);

            foreach (var v in batch.Items)
            {
                var normalized = string.IsNullOrWhiteSpace(folderName)
                    ? v
                    : v with { SourceName = folderName, FavoriteMediaId = mediaId };
                collected.Add(normalized);
                if (collected.Count >= limit) break;
            }

            if (!batch.HasMore || batch.RawCount == 0) break;
            if (batch.RawCount < 0 && batch.Items.Count == 0 && ++emptyPagesWithoutRaw >= 50) break;
            if (batch.Items.Count > 0) emptyPagesWithoutRaw = 0;
            page++;
        }

        return await AnalyzeVideosAsync(collected, options, progress, onItemUpdated, ct);
    }

    public async Task<BilibiliHarvestAnalysisSummary> ScanSelectedSourcesAsync(
        bool includeWatchLater,
        IReadOnlyList<BilibiliFavoriteFolder>? favoriteFolders,
        BilibiliHarvestOptions options,
        IProgress<string>? progress,
        Action<BilibiliHarvestItem>? onItemUpdated,
        CancellationToken ct,
        Action<IReadOnlyList<BilibiliVideoItem>>? onQueueFetched = null)
    {
        options ??= new BilibiliHarvestOptions();
        int limit = options.MaxVideosToScan <= 0 ? int.MaxValue : options.MaxVideosToScan;
        var collected = new List<BilibiliVideoItem>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(BilibiliVideoItem v)
        {
            string key = GetVideoKey(v);
            if (collected.Count < limit && seenKeys.Add(key))
                collected.Add(v);
        }

        if (includeWatchLater && collected.Count < limit)
        {
            progress?.Report(UiText.Get("正在读取 B 站「稍后再看」列表…"));
            var wl = await _biliClient.GetWatchLaterAsync(ct);
            foreach (var v in wl) TryAdd(v);
        }

        if (favoriteFolders is { Count: > 0 })
        {
            foreach (var folder in favoriteFolders)
            {
                if (collected.Count >= limit) break;
                int page = 1;
                int emptyPagesWithoutRaw = 0;
                while (collected.Count < limit)
                {
                    ct.ThrowIfCancellationRequested();
                    string folderTitle = folder.Title;
                    progress?.Report(UiText.Format($"正在读取收藏夹「{folderTitle}」第 {page} 页…"));
                    var batch = await _biliClient.GetFavoriteFolderItemsAsync(folder.MediaId, page, pageSize: 20, ct);
                    foreach (var v in batch.Items)
                        TryAdd(v with { SourceName = folder.Title, FavoriteMediaId = folder.MediaId });
                    if (!batch.HasMore || batch.RawCount == 0) break;
                    if (batch.RawCount < 0 && batch.Items.Count == 0 && ++emptyPagesWithoutRaw >= 50) break;
                    if (batch.Items.Count > 0) emptyPagesWithoutRaw = 0;
                    page++;
                }
            }
        }

        var queueSnapshot = collected.ToArray();
        lock (_itemsSync) _pendingVideoQueue = queueSnapshot;
        onQueueFetched?.Invoke(queueSnapshot);

        return await AnalyzeVideosAsync(queueSnapshot, options, progress, onItemUpdated, ct);
    }

    public async Task<BilibiliHarvestAnalysisSummary> AnalyzeVideosAsync(
        IReadOnlyList<BilibiliVideoItem> videos,
        BilibiliHarvestOptions options,
        IProgress<string>? progress,
        Action<BilibiliHarvestItem>? onItemUpdated,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(videos);
        options ??= new BilibiliHarvestOptions();
        ClearUndoHistory();
        if (options.CandidateFilter is not null)
            _activeFilter = options.CandidateFilter;
        _lastScanWasDryRun = options.IsDryRun;
        VisualScorerVersion = BilibiliCoverMatcher.MatcherVersion;
        VisualCalibrationRevision = BilibiliCoverMatcher.CalibrationRevision;

        int total = videos.Count;
        var resultSlots = new BilibiliHarvestItem?[total];
        var prelimClasses = new BilibiliVideoClassification[total];
        var wallpaperOwnerMids = new HashSet<long>();
        var wallpaperCandidates = new List<PreclassifiedVideo>();
        var shortTagProbeIndices = new List<int>();
        var batchDirectIds = new List<ulong>();
        var batchDirectIdSeen = new HashSet<ulong>();
        BilibiliHarvestItem? lastIgnoredItem = null;
        int ignoredCount = 0;

        for (int i = 0; i < total; i++)
        {
            ct.ThrowIfCancellationRequested();
            var video = videos[i];
            var prelimClass = BilibiliHarvestMatcher.ClassifyVideoSource(video);
            prelimClasses[i] = prelimClass;
            if (prelimClass != BilibiliVideoClassification.IgnoredNonWallpaper
                && video.OwnerMid > 0
                && BilibiliHarvestMatcher.HasStrongWallpaperIndicator(video))
            {
                wallpaperOwnerMids.Add(video.OwnerMid);
            }
        }

        for (int i = 0; i < total; i++)
        {
            ct.ThrowIfCancellationRequested();
            var video = videos[i];
            var prelimClass = prelimClasses[i];
            if (prelimClass == BilibiliVideoClassification.IgnoredNonWallpaper)
            {
                if (wallpaperOwnerMids.Contains(video.OwnerMid)
                    && BilibiliHarvestMatcher.IsEligibleForSameUpBoost(video))
                {
                    prelimClass = BilibiliVideoClassification.GenuineSingleWallpaper;
                    prelimClasses[i] = prelimClass;
                }
                else
                {
                    if (options.FetchDetailsAndPinnedComments
                        && shortTagProbeIndices.Count < MaxShortTagProbesPerScan
                        && BilibiliHarvestMatcher.IsEligibleForShortTagProbe(video))
                    {
                        shortTagProbeIndices.Add(i);
                    }
                    var ignoredItem = CreateIgnoredHarvestItem(video);
                    resultSlots[i] = ignoredItem;
                    lastIgnoredItem = ignoredItem;
                    ignoredCount++;
                    continue;
                }
            }

            var initialDirectIds = BilibiliHarvestMatcher.ExtractDirectWorkshopIds(video);
            var initialFake = BilibiliHarvestMatcher.DetectFakeOrCloudShare(video);
            wallpaperCandidates.Add(new PreclassifiedVideo(i, video, prelimClass, initialDirectIds, initialFake));

            foreach (ulong id in initialDirectIds.AllIds)
            {
                if (id > 0 && !_idCache.ContainsKey(id) && batchDirectIdSeen.Add(id))
                    batchDirectIds.Add(id);
            }
        }

        if (shortTagProbeIndices.Count > 0)
        {
            var promotedFromProbe = new ConcurrentBag<(int Index, BilibiliVideoItem EnrichedVideo)>();
            await Parallel.ForEachAsync(shortTagProbeIndices, new ParallelOptions
            {
                MaxDegreeOfParallelism = 2,
                CancellationToken = ct
            }, async (idx, token) =>
            {
                var orig = videos[idx];
                try
                {
                    using var probeCts = CreateStepTimeoutCts(token);
                    var detail = await _biliClient.GetVideoDetailAsync(orig.Bvid, probeCts.Token);
                    if (detail is not null && BilibiliHarvestMatcher.HasWallpaperTagSignal(detail.Tags))
                        promotedFromProbe.Add((idx, MergeVideoDetail(orig, detail)));
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    System.Diagnostics.Debug.WriteLine($"Short tag probe skipped for {orig.Bvid}: {ex.GetType().Name}");
                }
            });

            if (!promotedFromProbe.IsEmpty)
            {
                foreach (var (idx, enrichedProbe) in promotedFromProbe.OrderBy(p => p.Index))
                {
                    resultSlots[idx] = null;
                    ignoredCount = Math.Max(0, ignoredCount - 1);
                    var pClass = BilibiliHarvestMatcher.ClassifyVideoSource(enrichedProbe);
                    if (pClass == BilibiliVideoClassification.IgnoredNonWallpaper)
                        pClass = BilibiliVideoClassification.GenuineSingleWallpaper;
                    var pDirectIds = BilibiliHarvestMatcher.ExtractDirectWorkshopIds(enrichedProbe);
                    var pFake = BilibiliHarvestMatcher.DetectFakeOrCloudShare(enrichedProbe);
                    wallpaperCandidates.Add(new PreclassifiedVideo(idx, enrichedProbe, pClass, pDirectIds, pFake));
                    foreach (ulong id in pDirectIds.AllIds)
                    {
                        if (id > 0 && !_idCache.ContainsKey(id) && batchDirectIdSeen.Add(id))
                            batchDirectIds.Add(id);
                    }
                }
                wallpaperCandidates.Sort((a, b) => a.Index.CompareTo(b.Index));
                lastIgnoredItem = null;
                for (int i = total - 1; i >= 0; i--)
                {
                    if (resultSlots[i] is { Bucket: BilibiliHarvestBucket.IgnoredNonWallpaper } ign)
                    {
                        lastIgnoredItem = ign;
                        break;
                    }
                }
            }
        }

        int wpCount = wallpaperCandidates.Count;
        _currentScanTotal = total;
        _currentIgnoredCount = ignoredCount;
        _currentWallpaperTotal = wpCount;
        _currentWallpaperCompleted = 0;
        _currentScanCompleted = ignoredCount;

        lock (_itemsSync)
        {
            _pendingVideoQueue = videos as BilibiliVideoItem[] ?? videos.ToArray();
            _items.Clear();
            if (ignoredCount > 0)
            {
                for (int i = 0; i < total; i++)
                {
                    if (resultSlots[i] is { } pre)
                        _items.Add(pre);
                }
            }
        }

        if (wpCount == 0)
        {
            if (ignoredCount > 0)
            {
                progress?.Report(UiText.Format($"已跳过 {ignoredCount} 条普通视频，未发现壁纸视频。"));
                if (lastIgnoredItem is not null)
                    onItemUpdated?.Invoke(lastIgnoredItem);
            }
            return BuildSummary(options.IsDryRun);
        }

        if (ignoredCount > 0)
        {
            progress?.Report(UiText.Format($"已跳过 {ignoredCount} 条普通视频，正在匹配 {wpCount} 条壁纸视频 (0/{wpCount})…"));
            if (lastIgnoredItem is not null)
                onItemUpdated?.Invoke(lastIgnoredItem);
        }
        else
        {
            progress?.Report(UiText.Format($"正在匹配 {wpCount} 条壁纸视频 (0/{wpCount})…"));
        }

        if (batchDirectIds.Count > 0)
            await QueryIdsWithCacheAsync(batchDirectIds, expandCollections: true, ct);

        await PreBatchStage1SearchesAsync(wallpaperCandidates, options, ct);

        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(MaxVideoConcurrency, 1, 10),
            CancellationToken = ct
        };

        try
        {
            await Parallel.ForEachAsync(wallpaperCandidates, parallelOptions, async (entry, token) =>
            {
                token.ThrowIfCancellationRequested();
                var item = await AnalyzeSingleVideoAsync(entry.Video, aiHint: null, options, token, entry);

                lock (_callbackSync)
                {
                    token.ThrowIfCancellationRequested();
                    lock (_itemsSync)
                    {
                        resultSlots[entry.Index] = item;
                        _items.Add(item);
                    }
                    int doneWp = Interlocked.Increment(ref _currentWallpaperCompleted);
                    Interlocked.Increment(ref _currentScanCompleted);

                    string shortTitle24 = TruncateLabel(entry.Video.Title, 24);
                    string shortTitle28 = TruncateLabel(entry.Video.Title, 28);
                    string statusText = ignoredCount > 0
                        ? UiText.Format($"已跳过 {ignoredCount} 条普通视频，正在匹配 {wpCount} 条壁纸视频 ({doneWp}/{wpCount})：{shortTitle24}")
                        : UiText.Format($"正在匹配壁纸视频 ({doneWp}/{wpCount})：{shortTitle28}");
                    progress?.Report(statusText);
                    onItemUpdated?.Invoke(item);
                }
            });
        }
        finally
        {
            lock (_itemsSync)
            {
                _items.Clear();
                for (int i = 0; i < total; i++)
                {
                    if (resultSlots[i] is { } completed)
                        _items.Add(completed);
                }
            }
        }

        await HydrateShortlistedVoteCountsAsync(onItemUpdated, ct);
        return BuildSummary(options.IsDryRun);
    }

    public async Task<BilibiliHarvestAnalysisSummary> ResumeScanAsync(
        IReadOnlyList<BilibiliVideoItem> pendingVideoQueue,
        BilibiliHarvestOptions options,
        IProgress<string>? progress,
        Action<BilibiliHarvestItem>? onItemUpdated,
        CancellationToken ct)
    {
        options ??= new BilibiliHarvestOptions();
        if (options.CandidateFilter is not null)
            _activeFilter = options.CandidateFilter;
        _lastScanWasDryRun = options.IsDryRun;

        BilibiliVideoItem[] queue;
        BilibiliHarvestItem[] existingSnapshot;
        lock (_itemsSync)
        {
            queue = pendingVideoQueue is { Count: > 0 }
                ? (pendingVideoQueue as BilibiliVideoItem[] ?? pendingVideoQueue.ToArray())
                : _pendingVideoQueue;
            _pendingVideoQueue = queue;
            existingSnapshot = _items.ToArray();
        }

        var existingByKey = new Dictionary<string, BilibiliHarvestItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var existing in existingSnapshot)
            existingByKey.TryAdd(existing.Key, existing);

        int queueCount = queue.Length;
        var resultSlots = new BilibiliHarvestItem?[queueCount];
        var usedExistingKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var remainingWallpaperCandidates = new List<PreclassifiedVideo>();
        var batchDirectIds = new List<ulong>();
        var batchDirectIdSeen = new HashSet<ulong>();
        var newlyIgnored = new List<BilibiliHarvestItem>();

        var wallpaperOwnerMids = new HashSet<long>();
        foreach (var existing in existingSnapshot)
        {
            if (existing.Bucket != BilibiliHarvestBucket.IgnoredNonWallpaper
                && existing.Video.OwnerMid > 0
                && BilibiliHarvestMatcher.HasStrongWallpaperIndicator(existing.Video))
            {
                wallpaperOwnerMids.Add(existing.Video.OwnerMid);
            }
        }
        for (int i = 0; i < queueCount; i++)
        {
            var v = queue[i];
            if (v.OwnerMid > 0 && BilibiliHarvestMatcher.HasStrongWallpaperIndicator(v))
                wallpaperOwnerMids.Add(v.OwnerMid);
        }

        int alreadyDoneCount = 0;
        int alreadyDoneWallpapers = 0;
        int ignoredCount = 0;

        for (int i = 0; i < queueCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            var video = queue[i];
            string key = GetVideoKey(video);

            if (existingByKey.TryGetValue(key, out var existing))
            {
                resultSlots[i] = existing;
                usedExistingKeys.Add(key);
                alreadyDoneCount++;
                if (existing.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper)
                    ignoredCount++;
                else
                    alreadyDoneWallpapers++;
                continue;
            }

            var prelimClass = BilibiliHarvestMatcher.ClassifyVideoSource(video);
            if (prelimClass == BilibiliVideoClassification.IgnoredNonWallpaper)
            {
                if (wallpaperOwnerMids.Contains(video.OwnerMid)
                    && BilibiliHarvestMatcher.IsEligibleForSameUpBoost(video))
                {
                    prelimClass = BilibiliVideoClassification.GenuineSingleWallpaper;
                }
                else
                {
                    var ignoredItem = CreateIgnoredHarvestItem(video);
                    resultSlots[i] = ignoredItem;
                    newlyIgnored.Add(ignoredItem);
                    ignoredCount++;
                    continue;
                }
            }

            var initialDirectIds = BilibiliHarvestMatcher.ExtractDirectWorkshopIds(video);
            var initialFake = BilibiliHarvestMatcher.DetectFakeOrCloudShare(video);
            remainingWallpaperCandidates.Add(new PreclassifiedVideo(i, video, prelimClass, initialDirectIds, initialFake));

            foreach (ulong id in initialDirectIds.AllIds)
            {
                if (id > 0 && !_idCache.ContainsKey(id) && batchDirectIdSeen.Add(id))
                    batchDirectIds.Add(id);
            }
        }

        var extraExisting = existingSnapshot.Where(x => !usedExistingKeys.Contains(x.Key)).ToList();
        foreach (var extra in extraExisting)
        {
            if (extra.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper) ignoredCount++;
            else alreadyDoneWallpapers++;
        }

        int total = queueCount + extraExisting.Count;
        int wpTotal = alreadyDoneWallpapers + remainingWallpaperCandidates.Count;
        _currentScanTotal = total;
        _currentIgnoredCount = ignoredCount;
        _currentWallpaperTotal = wpTotal;
        _currentWallpaperCompleted = alreadyDoneWallpapers;
        _currentScanCompleted = alreadyDoneCount + extraExisting.Count + newlyIgnored.Count;

        if (newlyIgnored.Count > 0)
        {
            lock (_itemsSync)
            {
                foreach (var ign in newlyIgnored)
                    _items.Add(ign);
            }
            onItemUpdated?.Invoke(newlyIgnored[^1]);
        }

        if (remainingWallpaperCandidates.Count == 0)
        {
            lock (_itemsSync)
            {
                _items.Clear();
                for (int i = 0; i < queueCount; i++)
                {
                    if (resultSlots[i] is { } completed)
                        _items.Add(completed);
                }
                _items.AddRange(extraExisting);
            }
            return BuildSummary(options.IsDryRun);
        }

        int remainingWpCount = remainingWallpaperCandidates.Count;
        progress?.Report(UiText.Format($"继续扫描剩余 {remainingWpCount} 条壁纸视频 ({alreadyDoneWallpapers}/{wpTotal})…"));

        if (batchDirectIds.Count > 0)
            await QueryIdsWithCacheAsync(batchDirectIds, expandCollections: true, ct);

        await PreBatchStage1SearchesAsync(remainingWallpaperCandidates, options, ct);

        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(MaxVideoConcurrency, 1, 10),
            CancellationToken = ct
        };

        try
        {
            await Parallel.ForEachAsync(remainingWallpaperCandidates, parallelOptions, async (entry, token) =>
            {
                token.ThrowIfCancellationRequested();
                var item = await AnalyzeSingleVideoAsync(entry.Video, aiHint: null, options, token, entry);

                lock (_callbackSync)
                {
                    token.ThrowIfCancellationRequested();
                    lock (_itemsSync)
                    {
                        resultSlots[entry.Index] = item;
                        _items.Add(item);
                    }
                    int doneWp = Interlocked.Increment(ref _currentWallpaperCompleted);
                    Interlocked.Increment(ref _currentScanCompleted);

                    string shortTitle24 = TruncateLabel(entry.Video.Title, 24);
                    string shortTitle28 = TruncateLabel(entry.Video.Title, 28);
                    string statusText = ignoredCount > 0
                        ? UiText.Format($"已跳过 {ignoredCount} 条普通视频，正在匹配 {wpTotal} 条壁纸视频 ({doneWp}/{wpTotal})：{shortTitle24}")
                        : UiText.Format($"正在匹配壁纸视频 ({doneWp}/{wpTotal})：{shortTitle28}");
                    progress?.Report(statusText);
                    onItemUpdated?.Invoke(item);
                }
            });
        }
        finally
        {
            lock (_itemsSync)
            {
                _items.Clear();
                for (int i = 0; i < queueCount; i++)
                {
                    if (resultSlots[i] is { } completed)
                        _items.Add(completed);
                }
                _items.AddRange(extraExisting);
            }
        }

        await HydrateShortlistedVoteCountsAsync(onItemUpdated, ct);
        return BuildSummary(options.IsDryRun);
    }

    public async Task<(BilibiliAiImportResult ImportInfo, BilibiliHarvestAnalysisSummary Summary)> ImportAiHarvestJsonAsync(
        string rawJsonOrClipboard,
        BilibiliHarvestOptions options,
        IProgress<string>? progress,
        Action<BilibiliHarvestItem>? onItemUpdated,
        CancellationToken ct)
    {
        options ??= new BilibiliHarvestOptions();
        ClearUndoHistory();
        if (options.CandidateFilter is not null)
            _activeFilter = options.CandidateFilter;
        _lastScanWasDryRun = options.IsDryRun;
        VisualScorerVersion = BilibiliCoverMatcher.MatcherVersion;
        VisualCalibrationRevision = BilibiliCoverMatcher.CalibrationRevision;

        var imported = BilibiliAiBridge.ImportAiHarvestJson(rawJsonOrClipboard);
        int total = imported.Entries.Count;
        var resultSlots = new BilibiliHarvestItem?[total];

        lock (_itemsSync) _items.Clear();
        _currentScanTotal = total;
        _currentScanCompleted = 0;
        _currentWallpaperTotal = total;
        _currentWallpaperCompleted = 0;
        _currentIgnoredCount = 0;

        if (total == 0)
            return (imported, BuildSummary(options.IsDryRun));

        var batchDirectIds = new List<ulong>();
        var batchDirectIdSeen = new HashSet<ulong>();
        var indexedEntries = new (int Index, BilibiliAiHarvestEntry Entry, BilibiliVideoItem Video)[total];

        for (int i = 0; i < total; i++)
        {
            var entry = imported.Entries[i];
            var video = new BilibiliVideoItem(
                Aid: entry.Aid,
                Bvid: entry.Bvid,
                Title: entry.Title,
                CoverUrl: entry.CoverUrl,
                Description: entry.Description ?? "",
                PinnedComment: entry.PinnedComment,
                Tags: [],
                CategoryName: "",
                OwnerName: "",
                OwnerMid: 0,
                DurationSeconds: 0,
                SourceKind: entry.SourceType,
                SourceName: entry.SourceName,
                FavoriteMediaId: entry.MediaId);

            indexedEntries[i] = (i, entry, video);

            foreach (ulong id in entry.WorkshopIds)
            {
                if (id > 0 && !_idCache.ContainsKey(id) && batchDirectIdSeen.Add(id))
                    batchDirectIds.Add(id);
            }
            foreach (ulong id in BilibiliHarvestMatcher.ExtractDirectWorkshopIds(video).AllIds)
            {
                if (id > 0 && !_idCache.ContainsKey(id) && batchDirectIdSeen.Add(id))
                    batchDirectIds.Add(id);
            }
        }

        lock (_itemsSync)
            _pendingVideoQueue = indexedEntries.Select(x => x.Video).ToArray();

        if (batchDirectIds.Count > 0)
            await QueryIdsWithCacheAsync(batchDirectIds, expandCollections: true, ct);

        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(MaxVideoConcurrency, 1, 10),
            CancellationToken = ct
        };

        try
        {
            await Parallel.ForEachAsync(indexedEntries, parallelOptions, async (row, token) =>
            {
                token.ThrowIfCancellationRequested();
                var item = await AnalyzeSingleVideoAsync(row.Video, aiHint: row.Entry, options, token);

                lock (_callbackSync)
                {
                    token.ThrowIfCancellationRequested();
                    lock (_itemsSync)
                    {
                        resultSlots[row.Index] = item;
                        _items.Add(item);
                    }
                    int done = Interlocked.Increment(ref _currentScanCompleted);
                    Interlocked.Increment(ref _currentWallpaperCompleted);
                    string shortTitle = TruncateLabel(row.Entry.Title, 28);
                    progress?.Report(UiText.Format($"正在核验 AI 导入条目 ({done}/{total})：{shortTitle}"));
                    onItemUpdated?.Invoke(item);
                }
            });
        }
        finally
        {
            lock (_itemsSync)
            {
                _items.Clear();
                for (int i = 0; i < total; i++)
                {
                    if (resultSlots[i] is { } completed)
                        _items.Add(completed);
                }
            }
        }

        return (imported, BuildSummary(options.IsDryRun));
    }

    public async Task ReSearchItemAsync(
        BilibiliHarvestItem item,
        string manualQuery,
        BilibiliHarvestOptions options,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper) return;

        string q = (manualQuery ?? "").Trim();
        if (q.Length == 0) return;

        var coverFeature = await LoadBiliCoverFeatureAsync(item, allowNetworkFetch: true, ct);
        var collected = new List<WorkshopRemoteItem>();
        var collectedIds = new HashSet<ulong>();
        var exactIds = new HashSet<ulong>();

        var extracted = BilibiliHarvestMatcher.ExtractDirectWorkshopIdsFromTexts(q);
        var manualExplicitList = new List<ulong>(extracted.ExplicitIds);
        var manualExplicitSeen = new HashSet<ulong>(extracted.ExplicitIds);
        foreach (Match m in ManualBareWorkshopIdRegex.Matches(q))
        {
            if (ulong.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong bareId)
                && bareId >= 100_000_000UL && bareId <= 99_999_999_999UL && bareId != WallpaperEngineAppId
                && manualExplicitSeen.Add(bareId))
            {
                manualExplicitList.Add(bareId);
            }
        }
        ulong[] manualLookupIds = manualExplicitList.Concat(extracted.AllIds).Distinct().ToArray();
        if (manualLookupIds.Length > 0)
        {
            var foundById = await QueryIdsWithCacheAsync(manualLookupIds, expandCollections: true, ct);
            foreach (var w in foundById)
            {
                if (collectedIds.Add(w.Id))
                {
                    collected.Add(w);
                    if (IsExplicitMatchOrCollectionChild(w.Id, manualExplicitList))
                        exactIds.Add(w.Id);
                }
            }
        }

        if (collected.Count == 0)
        {
            var hits = await SearchWithCacheAsync(q, options.Sort, requiredTypeTag: null, options.RatingFilter, ct);
            foreach (var w in hits.Take(12))
            {
                if (collectedIds.Add(w.Id))
                    collected.Add(w);
            }
        }

        // Empty search result MUST NOT clear existing candidates, user picks, or ExplicitKeep!
        if (collected.Count == 0)
            return;

        RankedCandidateResult[] existingCandidates;
        HashSet<ulong> pinnedIds;
        bool hasUserDecision;
        lock (_itemsSync)
        {
            existingCandidates = item.Candidates.ToArray();
            pinnedIds = new HashSet<ulong>(item.SelectedWorkshopIds);
            if (item.ManualWorkshopId is { } mid and > 0) pinnedIds.Add(mid);
            hasUserDecision = item.SelectionIntent != CandidateSelectionIntent.Auto
                || item.CleanupIntent is CleanupIntent.ExplicitKeep or CleanupIntent.ExplicitRemoval
                || item.CleanupUserTouched;
        }

        var existingById = existingCandidates.ToDictionary(c => c.Item.Id);
        var existingRawToMerge = new List<WorkshopRemoteItem>(collected.Count + existingCandidates.Length);
        var mergeRawSeen = new HashSet<ulong>();
        foreach (var w in collected)
        {
            if (mergeRawSeen.Add(w.Id)) existingRawToMerge.Add(w);
        }
        foreach (var old in existingCandidates)
        {
            if (mergeRawSeen.Add(old.Item.Id)) existingRawToMerge.Add(old.Item);
        }

        var allExactIds = new HashSet<ulong>(exactIds);
        foreach (ulong oldExact in item.DirectIds.ExplicitIds)
            allExactIds.Add(oldExact);

        var analysis = ScreenshotTitleCleaner.Analyze(q);
        var toScore = SelectCandidatesForVisualScoring(
            collected,
            alreadyLoadedIds: new Dictionary<ulong, CoverFeatureProfile>(),
            primaryQuery: analysis.CleanedQuery,
            normalizedTitle: analysis.NormalizedText,
            activeQueryTerm: q,
            bilibiliOwnerName: item.Video.OwnerName,
            creatorHints: null,
            getCreatorName: null,
            maxVisualCandidates: MaxVisualCandidatesPerVideo,
            alreadyScoredCount: 0,
            maxTotalVisualBudget: MaxVisualCandidatesPerVideo);
        var candFeatures = await LoadCandidateFeaturesParallelAsync(coverFeature, toScore, ct);
        var evidence = ComputeCoverEvidence(coverFeature, candFeatures, item.Video.CoverUrl);
        var ranking = ScreenshotVisualScorer.RankCandidatesWithEvidence(analysis, existingRawToMerge, evidence, allExactIds);

        var directResolved = allExactIds.Count > 0
            ? existingRawToMerge.Where(c => allExactIds.Contains(c.Id)).ToArray()
            : Array.Empty<WorkshopRemoteItem>();

        int requestedCap = options.MaxCandidatesPerVideo <= 0
            ? MaxRetainedCandidatesPerVideo
            : Math.Clamp(options.MaxCandidatesPerVideo, 3, MaxRetainedCandidatesPerVideo);
        int cap = Math.Max(requestedCap, Math.Max(directResolved.Length, pinnedIds.Count));

        var mergedList = new List<RankedCandidateResult>(cap);
        var mergedIds = new HashSet<ulong>();

        foreach (ulong pid in pinnedIds)
        {
            if (!mergedIds.Add(pid)) continue;
            var rankedMatch = ranking.Candidates.FirstOrDefault(c => c.Item.Id == pid);
            if (rankedMatch is not null)
            {
                if (existingById.TryGetValue(pid, out var prev) && prev.VisualScore.HasValue && !rankedMatch.VisualScore.HasValue)
                    mergedList.Add(prev);
                else
                    mergedList.Add(rankedMatch);
            }
            else if (existingById.TryGetValue(pid, out var prev))
            {
                mergedList.Add(prev);
            }
        }

        foreach (var cand in ranking.Candidates)
        {
            if (mergedList.Count >= cap) break;
            if (!mergedIds.Add(cand.Item.Id)) continue;
            if (existingById.TryGetValue(cand.Item.Id, out var prev) && prev.VisualScore.HasValue && !cand.VisualScore.HasValue)
                mergedList.Add(prev);
            else
                mergedList.Add(cand);
        }

        var prevOrigins = item.CandidateMatchOrigins;
        item.Candidates = mergedList.ToArray();
        item.CoverScorerVersion = BilibiliCoverMatcher.MatcherVersion;
        item.CoverCalibrationRevision = BilibiliCoverMatcher.CalibrationRevision;
        var nextOrigins = BuildMatchOriginMap(
            item.Candidates,
            trustedDirectIds: allExactIds,
            aiProvidedIds: null,
            contextualBarePromotedIds: null,
            isCompilation: false);
        foreach (var kv in prevOrigins)
            nextOrigins.TryAdd(kv.Key, kv.Value);
        item.CandidateMatchOrigins = nextOrigins;

        if (directResolved.Length > 0)
        {
            ulong[] resolvedDirectIds = directResolved.Select(d => d.Id).Distinct().ToArray();
            item.DirectIds = new DirectWorkshopIdExtraction(resolvedDirectIds, item.DirectIds.ContextualBareIds, HasExplicitId: true);
            item.MatchedTier = BilibiliMatchTier.Tier1DirectId;
        }
        else if (ranking.Candidates.Count > 0)
        {
            item.MatchedTier = BilibiliMatchTier.Tier2CleanedTitle;
        }

        item.Bucket = BilibiliHarvestMatcher.ClassifyHarvestBucket(
            BilibiliVideoClassification.GenuineSingleWallpaper,
            directResolved,
            item.FakeShare,
            item.Candidates,
            IsOwned);

        if (!hasUserDecision)
        {
            ApplyDefaultSelections(item, directResolved);
        }
        else if (item.CleanupIntent == CleanupIntent.ExplicitKeep)
        {
            item.ShouldCleanup = false;
        }
    }

}
