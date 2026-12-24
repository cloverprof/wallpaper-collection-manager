namespace WallArchivist.Services;

internal sealed partial class BilibiliHarvestCoordinator
{
    private async Task<IReadOnlyList<WorkshopRemoteItem>> QueryIdsWithCacheAsync(
        IReadOnlyList<ulong> ids,
        bool expandCollections,
        CancellationToken ct,
        Action? onTimeout = null)
    {
        var uncached = ids
            .Where(id => id > 0 && !_idCache.ContainsKey(id) && (!expandCollections || !_collectionChildrenCache.ContainsKey(id)))
            .Distinct()
            .ToArray();
        if (uncached.Length > 0)
        {
            try
            {
                using var stepCts = CreateStepTimeoutCts(ct);
                var lookup = await _workshopGateway.QueryByIdsAsync(uncached, expandCollections, progress: null, stepCts.Token);
                var uncachedSet = new HashSet<ulong>(uncached);
                var validReturned = new List<WorkshopRemoteItem>(lookup.Items.Count);
                foreach (var item in lookup.Items)
                {
                    if (IsWallpaperEngineItem(item))
                    {
                        _idCache[item.Id] = item;
                        validReturned.Add(item);
                    }
                    else
                    {
                        _nonWallpaperAppIds[item.Id] = true;
                        _idCache[item.Id] = null;
                    }
                }
                foreach (ulong missing in lookup.UnavailableIds)
                    _idCache.TryAdd(missing, null);

                if (expandCollections)
                {
                    var unresolved = uncached
                        .Where(id => !_idCache.ContainsKey(id) && !_collectionChildrenCache.ContainsKey(id))
                        .ToArray();

                    if (unresolved.Length == 1
                        && (lookup.ExpandedCollections > 0 || validReturned.Any(it => !uncachedSet.Contains(it.Id))))
                    {
                        ulong colId = unresolved[0];
                        ulong[] childIds = validReturned
                            .Where(it => it.Id != colId && (!uncachedSet.Contains(it.Id) || !string.IsNullOrEmpty(it.SourceHint)))
                            .Select(it => it.Id)
                            .Distinct()
                            .ToArray();
                        _collectionChildrenCache[colId] = childIds;
                    }
                    else if (unresolved.Length > 1
                        && (lookup.ExpandedCollections > 0 || validReturned.Any(it => !uncachedSet.Contains(it.Id))))
                    {
                        foreach (ulong colId in unresolved)
                        {
                            using var colCts = CreateStepTimeoutCts(ct);
                            var colLookup = await _workshopGateway.QueryByIdsAsync([colId], expandCollections: true, progress: null, colCts.Token);
                            var childIds = new List<ulong>();
                            foreach (var child in colLookup.Items)
                            {
                                if (IsWallpaperEngineItem(child))
                                {
                                    _idCache[child.Id] = child;
                                    if (child.Id != colId) childIds.Add(child.Id);
                                }
                                else
                                {
                                    _nonWallpaperAppIds[child.Id] = true;
                                    _idCache[child.Id] = null;
                                }
                            }
                            if (childIds.Count > 0)
                                _collectionChildrenCache[colId] = childIds.Distinct().ToArray();
                            else
                                _idCache.TryAdd(colId, null);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
                onTimeout?.Invoke();
                System.Diagnostics.Debug.WriteLine($"Workshop ID query timed out ({uncached.Length} ids)");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"Workshop ID query degraded cleanly: {ex.GetType().Name}");
            }
        }

        var result = new List<WorkshopRemoteItem>();
        var seen = new HashSet<ulong>();
        foreach (ulong id in ids.Distinct())
        {
            if (_idCache.TryGetValue(id, out var found) && found is not null && IsWallpaperEngineItem(found))
            {
                if (seen.Add(found.Id)) result.Add(found);
            }
            else if (expandCollections && _collectionChildrenCache.TryGetValue(id, out var childIds))
            {
                foreach (ulong cid in childIds)
                {
                    if (_idCache.TryGetValue(cid, out var child) && child is not null && IsWallpaperEngineItem(child) && seen.Add(child.Id))
                        result.Add(child);
                }
            }
        }
        return result;
    }

    private async Task PreBatchStage1SearchesAsync(
        IReadOnlyList<PreclassifiedVideo> candidates,
        BilibiliHarvestOptions options,
        CancellationToken ct)
    {
        if (candidates.Count < 2 || !HasCustomBatchSearchGateway())
            return;

        const string? requiredTypeTag = null;
        var queriesToBatch = new List<string>(candidates.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryQueue(string? term)
        {
            string t = (term ?? "").Trim();
            if (t.Length < 2) return;
            string cacheKey = $"{options.Sort}|{requiredTypeTag ?? ""}|{(int)options.RatingFilter}|{t}";
            if (_searchCache.ContainsKey(cacheKey)) return;
            if (seen.Add(t)) queriesToBatch.Add(t);
        }

        foreach (var entry in candidates)
        {
            if (entry.PrelimClass == BilibiliVideoClassification.SuspectedCompilation) continue;
            if (entry.InitialDirectIds.HasExplicitId) continue;
            if (options.FetchDetailsAndPinnedComments
                && entry.Video.SourceKind == BilibiliSourceKind.WatchLater
                && (entry.Video.Description ?? "").Trim().Length >= 240)
            {
                continue;
            }

            var cleaned = BilibiliTitleCleaner.Clean(entry.Video.Title);
            TryQueue(cleaned.CleanedQuery);

            var creatorHints = BilibiliHarvestMatcher.ExtractCreatorHints(entry.Video.Description, entry.Video.PinnedComment);
            if (creatorHints.Length > 0 && !string.IsNullOrWhiteSpace(cleaned.CleanedQuery))
                TryQueue($"{cleaned.FallbackQueries.FirstOrDefault() ?? cleaned.CleanedQuery} {creatorHints[0]}");

            var searchHints = BilibiliHarvestMatcher.ExtractWorkshopSearchHints(entry.Video.Description, entry.Video.PinnedComment);
            if (searchHints.Length > 0)
                TryQueue(searchHints[0]);
        }

        if (queriesToBatch.Count < 2)
            return;

        try
        {
            using var batchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (NetworkStepTimeout > TimeSpan.Zero)
            {
                double batchSecs = Math.Clamp(queriesToBatch.Count * 1.5, Math.Max(15.0, NetworkStepTimeout.TotalSeconds), 45.0);
                batchCts.CancelAfter(TimeSpan.FromSeconds(batchSecs));
            }

            var grouped = await _workshopGateway.BatchSearchGroupedAsync(
                queriesToBatch,
                maxPerQuery: 15,
                options.Sort,
                requiredTypeTag,
                options.RatingFilter,
                progress: null,
                batchCts.Token);

            foreach (var (term, rawItems) in grouped)
            {
                var filtered = rawItems.Where(IsWallpaperEngineItem).Take(15).ToArray();
                string key = $"{options.Sort}|{requiredTypeTag ?? ""}|{(int)options.RatingFilter}|{term}";
                if (_searchCache.Count < MaxCachedSearchEntries)
                    _searchCache[key] = filtered;
                foreach (var it in filtered)
                    _idCache[it.Id] = it;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Stage-1 batch search warmup degraded cleanly: {ex.GetType().Name}");
        }
    }

    private async Task<IReadOnlyList<WorkshopRemoteItem>> SearchWithCacheAsync(
        string term,
        WorkshopSearchSort sort,
        string? requiredTypeTag,
        WallpaperRatingFilter ratingFilter,
        CancellationToken ct,
        Action? onTimeout = null)
    {
        string key = $"{sort}|{requiredTypeTag ?? ""}|{(int)ratingFilter}|{term}";
        if (_searchCache.TryGetValue(key, out var cached))
            return cached;

        try
        {
            using var stepCts = CreateStepTimeoutCts(ct);
            var page = await _workshopGateway.SearchAsync(term, sort, requiredTypeTag, ratingFilter, page: 1, stepCts.Token);
            var items = page.Items.Where(IsWallpaperEngineItem).Take(15).ToArray();
            if (_searchCache.Count < MaxCachedSearchEntries)
                _searchCache[key] = items;
            foreach (var it in items) _idCache[it.Id] = it;
            return items;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            onTimeout?.Invoke();
            System.Diagnostics.Debug.WriteLine($"Workshop search timed out for '{term}'");
            return [];
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Workshop search degraded cleanly for '{term}': {ex.GetType().Name}");
            return [];
        }
    }
}
