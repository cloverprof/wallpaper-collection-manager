namespace WallArchivist.Services;

internal sealed partial class BilibiliHarvestCoordinator
{
    public CompilationEntry[] EnsureCompilationEntries(BilibiliHarvestItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        lock (_itemsSync)
        {
            if (item.CompilationEntries is { Count: > 0 } existing)
                return existing.ToArray();

            var synthesized = BilibiliCompilationAlternatives.SynthesizeEntries(item);
            if (synthesized.Length > 0)
            {
                for (int i = 0; i < synthesized.Length; i++)
                {
                    if (_compilationAltCache.TryGet(synthesized[i].EntryId, out var cached) && cached is { Length: > 0 })
                    {
                        synthesized[i] = synthesized[i] with
                        {
                            Candidates = cached,
                            LookupState = AlternativeLookupState.Loaded
                        };
                    }
                }
                item.CompilationEntries = synthesized;
            }
            return synthesized;
        }
    }

    private CompilationEntry? UpdateCompilationEntryLocked(
        BilibiliHarvestItem item,
        string entryId,
        Func<CompilationEntry, CompilationEntry> mutate)
    {
        lock (_itemsSync)
        {
            if (item.CompilationEntries is not { Count: > 0 } current)
                return null;
            int idx = -1;
            for (int i = 0; i < current.Count; i++)
            {
                if (string.Equals(current[i].EntryId, entryId, StringComparison.Ordinal))
                {
                    idx = i;
                    break;
                }
            }
            if (idx < 0)
                return null;
            var copy = current.ToArray();
            var updated = mutate(copy[idx]);
            copy[idx] = updated;
            item.CompilationEntries = copy;
            return updated;
        }
    }

    /// <summary>
    /// V3 unified contract (Astra Section 04.2 / 04.3 / 10.1): looks up up to 5 alternative Steam
    /// Workshop versions for a single compilation entry strictly on demand (ZERO Bilibili requests).
    /// Concurrent lookups and interleaved user selections never clobber one another.
    /// </summary>
    public async Task<WorkbenchAlternativeLookupResult> LookupAlternativesAsync(
        string itemKey,
        string entryId,
        CancellationToken ct)
    {
        var item = FindItemByKey(itemKey);
        if (item is null)
        {
            return new WorkbenchAlternativeLookupResult(
                false, itemKey, entryId, AlternativeLookupState.Failed, [], WorkbenchActionReason.InvalidItem);
        }

        _ = EnsureCompilationEntries(item);
        CompilationEntry? initial = UpdateCompilationEntryLocked(item, entryId, e => e);
        if (initial is null)
        {
            return new WorkbenchAlternativeLookupResult(
                false, item.Key, entryId, AlternativeLookupState.Failed, [], WorkbenchActionReason.EntryNotFound);
        }

        string query = !string.IsNullOrWhiteSpace(initial.CleanedQuery)
            ? initial.CleanedQuery!
            : BilibiliTitleCleaner.Clean(initial.RawTitle).CleanedQuery;
        if (query.Length < 2)
            query = initial.RawTitle.Trim();

        if (query.Length < 2)
        {
            var emptyEntry = UpdateCompilationEntryLocked(
                item, entryId, e => e with { LookupState = AlternativeLookupState.Empty });
            return new WorkbenchAlternativeLookupResult(
                true, item.Key, entryId, AlternativeLookupState.Empty, emptyEntry?.Candidates.ToArray() ?? []);
        }

        UpdateCompilationEntryLocked(item, entryId, e => e with { LookupState = AlternativeLookupState.LookingUp });

        try
        {
            var hits = await SearchWithCacheAsync(
                query,
                WorkshopSearchSort.Relevance,
                requiredTypeTag: null,
                WallpaperRatingFilter.All,
                ct);

            RankedCandidateResult[]? storedCandidates = null;
            AlternativeLookupState storedState = AlternativeLookupState.Empty;

            var updated = UpdateCompilationEntryLocked(item, entryId, current =>
            {
                // Always preserve the live SelectedWorkshopId / IsExplicitlySkipped and keep the live selected candidate in the pool.
                var primary = current.SelectedWorkshopId is { } selId
                    ? (current.Candidates.FirstOrDefault(c => c.Item.Id == selId) ?? current.Candidates.FirstOrDefault())
                    : current.Candidates.FirstOrDefault();
                var ranked = BilibiliCompilationAlternatives.RankAlternatives(
                    current.RawTitle,
                    query,
                    hits,
                    primary,
                    BilibiliCompilationAlternatives.MaxAlternativesPerEntry);
                var state = ranked.Length > 0 ? AlternativeLookupState.Loaded : AlternativeLookupState.Empty;
                storedCandidates = ranked;
                storedState = state;
                return current with
                {
                    Candidates = ranked,
                    LookupState = state,
                    CleanedQuery = query
                };
            });

            if (updated is null)
            {
                return new WorkbenchAlternativeLookupResult(
                    false, item.Key, entryId, AlternativeLookupState.Failed, [], WorkbenchActionReason.EntryNotFound);
            }

            if (storedCandidates is { Length: > 0 })
                _compilationAltCache.Set(entryId, storedCandidates);

            return new WorkbenchAlternativeLookupResult(
                true, item.Key, entryId, storedState, storedCandidates ?? []);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            UpdateCompilationEntryLocked(item, entryId, e => e with { LookupState = AlternativeLookupState.NotLookedUp });
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Alternative lookup failed for {item.Key}/{entryId}: {ex.GetType().Name}");
            var failed = UpdateCompilationEntryLocked(item, entryId, e => e with { LookupState = AlternativeLookupState.Failed });
            return new WorkbenchAlternativeLookupResult(
                false, item.Key, entryId, AlternativeLookupState.Failed, failed?.Candidates.ToArray() ?? [], WorkbenchActionReason.LookupFailed);
        }
    }

    /// <summary>
    /// V3 unified contract (Astra Section 04.2 / 04.3 / 10.1): selects or clears the Workshop version
    /// for a single compilation entry and keeps item-level SelectedWorkshopIds + CleanupIntent synced.
    /// </summary>
    public WorkbenchMutationResult SelectCompilationVersion(string itemKey, string entryId, ulong? workshopId)
    {
        var item = FindItemByKey(itemKey);
        if (item is null)
            return new WorkbenchMutationResult(false, itemKey, WorkbenchActionReason.InvalidItem);
        if (item.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper)
            return new WorkbenchMutationResult(false, item.Key, WorkbenchActionReason.IgnoredVideo);

        _ = EnsureCompilationEntries(item);
        BucketSelectionItemSnapshot undo;
        lock (_itemsSync)
        {
            if (item.CompilationEntries is not { Count: > 0 } current)
                return new WorkbenchMutationResult(false, item.Key, WorkbenchActionReason.EntryNotFound);

            var entries = current.ToArray();
            int idx = Array.FindIndex(entries, e => string.Equals(e.EntryId, entryId, StringComparison.Ordinal));
            if (idx < 0)
                return new WorkbenchMutationResult(false, item.Key, WorkbenchActionReason.EntryNotFound);

            undo = CaptureSingleItemSnapshot(item);
            NormalizeLegacyCleanupIntent(item);

            var entry = entries[idx];
            if (workshopId is null or 0UL)
            {
                entries[idx] = entry with { SelectedWorkshopId = null };
                item.CompilationEntries = entries;
                SyncCompilationSelectionToItem(item, entries, isSelectionAction: false, autoCleanupOnSelect: false);
            }
            else
            {
                var chosen = entry.Candidates.FirstOrDefault(c => c.Item.Id == workshopId.Value);
                if (chosen is null)
                    return new WorkbenchMutationResult(false, item.Key, WorkbenchActionReason.InvalidCandidate);
                if (item.AlreadyOwnedWorkshopIds.Contains(workshopId.Value) || IsOwned(chosen.Item))
                    return new WorkbenchMutationResult(false, item.Key, WorkbenchActionReason.AlreadyOwned);
                if (chosen.HasTitleConflict)
                    return new WorkbenchMutationResult(false, item.Key, WorkbenchActionReason.TitleConflict);

                entries[idx] = entry with { SelectedWorkshopId = workshopId.Value, IsExplicitlySkipped = false };
                item.CompilationEntries = entries;

                // Ensure chosen alternative version is present in item.Candidates for execution & legacy views.
                if (item.Candidates.All(c => c.Item.Id != workshopId.Value))
                {
                    var merged = item.Candidates.ToList();
                    merged.Add(chosen);
                    item.Candidates = merged.ToArray();
                    item.CandidateMatchOrigins.TryAdd(workshopId.Value, CandidateMatchOrigin.CompilationItem);
                }

                item.ActiveWorkshopId = workshopId.Value;
                SyncCompilationSelectionToItem(item, entries, isSelectionAction: true, autoCleanupOnSelect: _activePreferences.AutoCleanupOnSelect);
            }
        }

        PushSingleUndo(undo);
        return new WorkbenchMutationResult(true, item.Key, WorkbenchActionReason.None, undo);
    }

    private static void SyncCompilationSelectionToItem(
        BilibiliHarvestItem item,
        CompilationEntry[] entries,
        bool isSelectionAction,
        bool autoCleanupOnSelect)
    {
        var deduped = new List<ulong>(entries.Length);
        var seen = new HashSet<ulong>();
        for (int i = 0; i < entries.Length; i++)
        {
            if (entries[i].SelectedWorkshopId is { } id and > 0 && seen.Add(id))
                deduped.Add(id);
        }

        item.SelectedWorkshopIds.Clear();
        item.SelectedWorkshopIds.AddRange(deduped);
        item.ShouldSubscribe = deduped.Count > 0;
        item.SubscribedInSession = false;
        item.SelectionIntent = deduped.Count > 0
            ? CandidateSelectionIntent.ManualPick
            : CandidateSelectionIntent.ManualNone;
        item.ManualWorkshopId = deduped.Count > 0 ? deduped[0] : null;
        item.IsManualPickFilteredOut = false;

        if (isSelectionAction && deduped.Count > 0)
            TransitionCleanupOnManualSelect(item, explicitAutoCleanup: autoCleanupOnSelect);
        else
            TransitionCleanupOnUserDeselect(item);
    }

    public Task<bool> ResolveCompilationItemAsync(BilibiliHarvestItem item, CancellationToken ct) =>
        ResolveCompilationItemAsync(item, options: null, ct);

    public async Task<bool> ResolveCompilationItemAsync(
        BilibiliHarvestItem item,
        BilibiliHarvestOptions? options,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(item);
        ct.ThrowIfCancellationRequested();

        if (item.ParsedCompilationItems is not { Length: > 0 })
        {
            if (!item.CleanupUserTouched && item.CleanupIntent == CleanupIntent.None)
                item.ShouldCleanup = false;
            item.CompilationResolved = true;
            if (item.Candidates.Count == 0)
                item.StatusNote = UiText.Get("未在工坊找到匹配条目");
            return false;
        }

        options ??= new BilibiliHarvestOptions();
        const string? requiredTypeTag = null;

        var parsedEntries = new List<(string RawTitle, string Query)>(Math.Min(item.ParsedCompilationItems.Length, MaxCompilationItemsPerVideo));
        var seenRawTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var uncachedQueries = new List<string>();
        var seenUncachedQueries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string raw in item.ParsedCompilationItems)
        {
            string trimmed = (raw ?? "").Trim();
            if (trimmed.Length < 2 || !seenRawTitles.Add(trimmed))
                continue;

            string cleaned = BilibiliTitleCleaner.Clean(trimmed).CleanedQuery;
            string query = cleaned.Length >= 2 ? cleaned : trimmed;
            parsedEntries.Add((trimmed, query));

            string cacheKey = $"{options.Sort}|{requiredTypeTag ?? ""}|{(int)options.RatingFilter}|{query}";
            if (!_searchCache.ContainsKey(cacheKey) && seenUncachedQueries.Add(query))
                uncachedQueries.Add(query);

            if (parsedEntries.Count >= MaxCompilationItemsPerVideo)
                break;
        }

        if (parsedEntries.Count == 0)
        {
            if (!item.CleanupUserTouched && item.CleanupIntent == CleanupIntent.None)
                item.ShouldCleanup = false;
            item.CompilationResolved = true;
            if (item.Candidates.Count == 0)
                item.StatusNote = UiText.Get("未在工坊找到匹配条目");
            return false;
        }

        var localBatchResults = new Dictionary<string, IReadOnlyList<WorkshopRemoteItem>>(StringComparer.OrdinalIgnoreCase);
        if (uncachedQueries.Count > 0)
        {
            try
            {
                using var batchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                if (NetworkStepTimeout > TimeSpan.Zero)
                {
                    double batchSecs = Math.Clamp(uncachedQueries.Count * 2.0, Math.Max(12.0, NetworkStepTimeout.TotalSeconds), 35.0);
                    batchCts.CancelAfter(TimeSpan.FromSeconds(batchSecs));
                }

                var grouped = await _workshopGateway.BatchSearchGroupedAsync(
                    uncachedQueries,
                    maxPerQuery: 5,
                    options.Sort,
                    requiredTypeTag,
                    options.RatingFilter,
                    progress: null,
                    batchCts.Token);

                foreach (var (term, rawHits) in grouped)
                {
                    var filtered = rawHits.Where(IsWallpaperEngineItem).Take(5).ToArray();
                    localBatchResults[term] = filtered;
                    string cacheKey = $"{options.Sort}|{requiredTypeTag ?? ""}|{(int)options.RatingFilter}|{term}";
                    if (_searchCache.Count < MaxCachedSearchEntries)
                        _searchCache[cacheKey] = filtered;
                    foreach (var it in filtered)
                        _idCache[it.Id] = it;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"Compilation batch search degraded cleanly for {item.Key}: {ex.GetType().Name}");
            }
        }

        ct.ThrowIfCancellationRequested();

        var resolvedCandidates = new List<RankedCandidateResult>(parsedEntries.Count);
        var builtEntries = new List<CompilationEntry>(parsedEntries.Count);
        var seenWorkshopIds = new HashSet<ulong>();

        for (int entryIdx = 0; entryIdx < parsedEntries.Count; entryIdx++)
        {
            var (rawTitle, query) = parsedEntries[entryIdx];
            string entryId = BilibiliCompilationAlternatives.BuildEntryId(item.Key, entryIdx, rawTitle);
            string cacheKey = $"{options.Sort}|{requiredTypeTag ?? ""}|{(int)options.RatingFilter}|{query}";
            if (!_searchCache.TryGetValue(cacheKey, out var hits)
                && !localBatchResults.TryGetValue(query, out hits))
            {
                builtEntries.Add(new CompilationEntry(entryId, rawTitle, [], null, false, AlternativeLookupState.NotLookedUp) { CleanedQuery = query });
                continue;
            }

            if (hits is not { Count: > 0 })
            {
                builtEntries.Add(new CompilationEntry(entryId, rawTitle, [], null, false, AlternativeLookupState.Empty) { CleanedQuery = query });
                continue;
            }

            var titleAnalysis = ScreenshotTitleCleaner.Analyze(query);
            WorkshopRemoteItem? best = null;
            float bestTitleSim = 0f;
            float bestScore = float.NegativeInfinity;

            for (int i = 0; i < hits.Count; i++)
            {
                var cand = hits[i];
                if (!IsWallpaperEngineItem(cand) || seenWorkshopIds.Contains(cand.Id))
                    continue;

                float titleSim = ScreenshotVisualScorer.ComputeBestTitleSimilarity(
                    query, titleAnalysis.NormalizedText, rawTitle, cand.Title);
                float rankBonus = 0.08f * MathF.Max(0f, 1f - i / 5f);
                float popBonus = MathF.Log10(cand.Subscriptions + 1f) * 0.01f;
                float totalScore = titleSim * 0.85f + rankBonus + popBonus;

                if (totalScore > bestScore)
                {
                    bestScore = totalScore;
                    bestTitleSim = titleSim;
                    best = cand;
                }
            }

            if (best is not null && seenWorkshopIds.Add(best.Id))
            {
                var rc = new RankedCandidateResult(
                    Item: best,
                    CombinedScore: bestTitleSim,
                    TitleScore: bestTitleSim,
                    VisualScore: null,
                    IsExactIdMatch: false,
                    HasTitleConflict: false,
                    PassedSimilarMatcher: bestTitleSim >= 0.45f,
                    Confidence: bestTitleSim >= 0.65f ? ScreenshotMatchConfidence.High : ScreenshotMatchConfidence.Review,
                    EvidenceSummary: UiText.Format($"合集条目「{rawTitle}」工坊匹配"));
                resolvedCandidates.Add(rc);
                builtEntries.Add(new CompilationEntry(entryId, rawTitle, [rc], null, false, AlternativeLookupState.NotLookedUp) { CleanedQuery = query });
            }
            else
            {
                builtEntries.Add(new CompilationEntry(entryId, rawTitle, [], null, false, AlternativeLookupState.Empty) { CleanedQuery = query });
            }
        }

        if (resolvedCandidates.Count > 0
            && EnableNativeVoteHydration
            && !ct.IsCancellationRequested
            && WorkshopSubscriptions.CanAttemptNativeVoteHydration)
        {
            var idsToHydrate = resolvedCandidates
                .Where(c => c.Item.Id != 0 && c.Item.HasVoteCounts != true)
                .Select(c => c.Item.Id)
                .Distinct()
                .Take(MaxVoteHydrationIds)
                .ToArray();

            if (idsToHydrate.Length > 0)
            {
                try
                {
                    var hydrated = await WorkshopSubscriptions.TryHydrateVoteCountsNativeAsync(
                        executable: null,
                        idsToHydrate,
                        ct);

                    if (hydrated.Count > 0)
                    {
                        for (int i = 0; i < resolvedCandidates.Count; i++)
                        {
                            var rc = resolvedCandidates[i];
                            if (rc.Item.HasVoteCounts != true && hydrated.TryGetValue(rc.Item.Id, out var votes))
                            {
                                var patched = rc.Item with
                                {
                                    VotesUp = votes.VotesUp,
                                    VotesDown = votes.VotesDown,
                                    Score = votes.Score,
                                    HasVoteCounts = true
                                };
                                resolvedCandidates[i] = rc with { Item = patched };
                                _idCache[patched.Id] = patched;
                                for (int e = 0; e < builtEntries.Count; e++)
                                {
                                    if (builtEntries[e].Candidates.Count == 1 && builtEntries[e].Candidates[0].Item.Id == patched.Id)
                                        builtEntries[e] = builtEntries[e] with { Candidates = [resolvedCandidates[i]] };
                                }
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    System.Diagnostics.Debug.WriteLine($"Compilation vote hydration skipped for {item.Key}: {ex.GetType().Name}");
                }
            }
        }

        ct.ThrowIfCancellationRequested();

        var ownedIds = new HashSet<ulong>(item.AlreadyOwnedWorkshopIds ?? []);
        foreach (var rc in resolvedCandidates)
        {
            if (IsOwned(rc.Item))
                ownedIds.Add(rc.Item.Id);
        }

        lock (_itemsSync)
        {
            // Merge & preserve any user-made entry selections, skips, or alternative lookups made concurrently!
            var prevEntries = item.CompilationEntries;
            var prevByEntryId = prevEntries is { Count: > 0 }
                ? prevEntries.ToDictionary(e => e.EntryId, StringComparer.Ordinal)
                : new Dictionary<string, CompilationEntry>(StringComparer.Ordinal);
            var prevCandsById = item.Candidates.ToDictionary(c => c.Item.Id);

            var mergedEntries = new CompilationEntry[builtEntries.Count];
            var mergedCandList = new List<RankedCandidateResult>(resolvedCandidates.Count + prevCandsById.Count);
            var mergedCandIds = new HashSet<ulong>();

            for (int i = 0; i < builtEntries.Count; i++)
            {
                var next = builtEntries[i];
                if (prevByEntryId.TryGetValue(next.EntryId, out var prev))
                {
                    var combinedCands = new List<RankedCandidateResult>(next.Candidates.Count + prev.Candidates.Count);
                    var seenEntryIds = new HashSet<ulong>();
                    foreach (var c in prev.Candidates)
                    {
                        if (seenEntryIds.Add(c.Item.Id)) combinedCands.Add(c);
                    }
                    foreach (var c in next.Candidates)
                    {
                        if (seenEntryIds.Add(c.Item.Id)) combinedCands.Add(c);
                    }
                    mergedEntries[i] = next with
                    {
                        Candidates = combinedCands.ToArray(),
                        SelectedWorkshopId = prev.SelectedWorkshopId,
                        IsExplicitlySkipped = prev.IsExplicitlySkipped,
                        LookupState = prev.LookupState == AlternativeLookupState.Loaded ? AlternativeLookupState.Loaded : next.LookupState
                    };
                }
                else
                {
                    mergedEntries[i] = next;
                }

                foreach (var c in mergedEntries[i].Candidates)
                {
                    if (mergedCandIds.Add(c.Item.Id))
                        mergedCandList.Add(c);
                }
            }

            foreach (ulong selId in item.SelectedWorkshopIds)
            {
                if (mergedCandIds.Add(selId) && prevCandsById.TryGetValue(selId, out var keptCand))
                    mergedCandList.Add(keptCand);
            }
            foreach (var rc in resolvedCandidates)
            {
                if (mergedCandIds.Add(rc.Item.Id))
                    mergedCandList.Add(rc);
            }

            item.Candidates = mergedCandList.ToArray();
            item.CompilationEntries = mergedEntries;
            item.CandidateMatchOrigins = BuildMatchOriginMap(
                item.Candidates,
                trustedDirectIds: null,
                aiProvidedIds: null,
                contextualBarePromotedIds: null,
                isCompilation: true);
            item.AlreadyOwnedWorkshopIds = ownedIds.ToArray();
            if (!item.CleanupUserTouched && item.CleanupIntent == CleanupIntent.None)
            {
                item.ShouldCleanup = false;
                item.CleanupIntent = CleanupIntent.None;
            }
            item.CompilationResolved = true;
            item.StatusNote = mergedCandList.Count > 0
                ? UiText.Format($"已匹配 {mergedCandList.Count} 张工坊壁纸（可展开勾选订阅）")
                : UiText.Get("未在工坊找到匹配条目");
        }

        return resolvedCandidates.Count > 0;
    }

    public async Task RunBackgroundCompilationQueueAsync(
        BilibiliCompilationPriorityQueue queue,
        BilibiliHarvestOptions? options,
        Action<BilibiliHarvestItem, CompilationResolveState>? onItemStateChanged,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(queue);
        options ??= new BilibiliHarvestOptions();

        while (!ct.IsCancellationRequested && queue.TryDequeue(out string? key) && key is not null)
        {
            var item = FindItemByKey(key);
            if (item is null || !item.NeedsCompilationResolution)
            {
                queue.CompleteCurrent(key);
                continue;
            }

            onItemStateChanged?.Invoke(item, CompilationResolveState.Resolving);
            try
            {
                await ResolveCompilationItemAsync(item, options, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                queue.CompleteCurrent(key);
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"Background compilation resolve skipped for {key}: {ex.GetType().Name}");
                if (!item.CleanupUserTouched && item.CleanupIntent == CleanupIntent.None)
                    item.ShouldCleanup = false;
                item.CompilationResolved = true;
                if (item.Candidates.Count == 0)
                    item.StatusNote = UiText.Get("未在工坊找到匹配条目");
            }
            finally
            {
                queue.CompleteCurrent(key);
            }

            onItemStateChanged?.Invoke(item, CompilationResolveState.Resolved);
        }
    }
}
