using System.Net;
using System.Net.Http;

namespace WallArchivist.Services;

/// <summary>
/// Pure-.NET bounded parallel multi-alias Steam Workshop search coordinator.
/// Fans out at most <see cref="MaxParallelAliases"/> (default 3, hard cap 4) sub-queries through
/// <see cref="IWorkshopBrowserGateway.BrowseAsync"/>, deduplicates by <see cref="WorkshopBrowseItem.Id"/>,
/// merges via Reciprocal Rank Fusion (RRF) or metric sort, enforces <see cref="WallpaperRatingFilter"/>,
/// and degrades safely under HTTP 429 rate-limits or native <c>ISteamUGC</c> circuit fallback.
/// </summary>
internal sealed class WorkshopMultiAliasSearchCoordinator
{
    public const int DefaultParallelAliases = 3;
    public const int MaxParallelAliases = WorkshopAliasIndex.MaxSearchTerms;
    public const int DefaultMaxDegreeOfParallelism = 3;
    public const int NativeCircuitMaxAliases = 2;
    public const double RrfConstantK = WorkshopResultMerge.RrfConstantK;
    public const double PrimaryQueryWeight = WorkshopResultMerge.PrimaryQueryWeight;
    public const double AliasQueryWeight = WorkshopResultMerge.SecondaryQueryWeight;

    private readonly IWorkshopBrowserGateway _gateway;
    private readonly Func<bool> _isHttpRateLimited;
    private readonly Func<bool> _isHttpCircuitOpen;

    private sealed class MergedCandidate
    {
        public WorkshopBrowseItem Item;
        public double RrfScore;
        public int PrimarySucceededIndex;
        public readonly List<string> MatchedAliases;

        public MergedCandidate(WorkshopBrowseItem item, double initialScore, string alias)
        {
            Item = item;
            RrfScore = initialScore;
            MatchedAliases = new List<string>(2) { alias };
        }
    }

    private sealed record SubQueryOutcome(
        int AliasIndex,
        string AliasTerm,
        WorkshopBrowsePage? Page,
        Exception? Error,
        bool IsRateLimit);

    public WorkshopMultiAliasSearchCoordinator(
        IWorkshopBrowserGateway gateway,
        Func<bool>? isHttpRateLimited = null,
        Func<bool>? isHttpCircuitOpen = null)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        _gateway = gateway;
        _isHttpRateLimited = isHttpRateLimited ?? (static () => WorkshopSubscriptions.IsHttpRateLimited);
        _isHttpCircuitOpen = isHttpCircuitOpen ?? (static () => WorkshopSubscriptions.IsHttpBrowseCircuitOpen);
    }

    /// <summary>
    /// Executes bounded parallel Workshop searches for <paramref name="aliasTerms"/> and returns a single
    /// deduplicated, merged <see cref="WorkshopMultiAliasPage"/>.
    /// </summary>
    public async Task<WorkshopMultiAliasPage> SearchAsync(
        WorkshopSearchQuery baseQuery,
        IReadOnlyList<string> aliasTerms,
        IReadOnlyDictionary<string, string>? cursorsByAlias = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(baseQuery);
        ct.ThrowIfCancellationRequested();

        string[] normalizedTerms = NormalizeTerms(baseQuery.SearchText, aliasTerms);
        bool downgradedForRateLimit = false;
        bool downgradedForNativeCircuit = false;
        int maxParallelism = DefaultMaxDegreeOfParallelism;

        if (_isHttpRateLimited())
        {
            downgradedForRateLimit = normalizedTerms.Length > 1;
            normalizedTerms = normalizedTerms.Length > 0 ? [normalizedTerms[0]] : [""];
            maxParallelism = 1;
        }
        else if (_isHttpCircuitOpen())
        {
            if (normalizedTerms.Length > NativeCircuitMaxAliases)
                normalizedTerms = normalizedTerms[..NativeCircuitMaxAliases];
            downgradedForNativeCircuit = true;
            maxParallelism = 1;
        }

        // Single-term fast path (no fan-out overhead).
        if (normalizedTerms.Length <= 1)
        {
            string term = normalizedTerms.Length == 1 ? normalizedTerms[0] : baseQuery.SearchText;
            string? cursor = cursorsByAlias is not null && cursorsByAlias.TryGetValue(term, out string? c) ? c : baseQuery.Cursor;
            var singleQuery = baseQuery with { SearchText = term, Cursor = cursor };
            var singlePage = await _gateway.BrowseAsync(singleQuery, ct).ConfigureAwait(false);
            var filteredSingle = WorkshopResultMerge.EnforceRatingFilter(singlePage, baseQuery.RatingFilter);
            var matchedMap = new Dictionary<ulong, string[]>(filteredSingle.Items.Count);
            string[] termArr = [term];
            for (int i = 0; i < filteredSingle.Items.Count; i++)
                matchedMap[filteredSingle.Items[i].Id] = termArr;

            IReadOnlyDictionary<string, string>? singleNextCursors = !string.IsNullOrEmpty(filteredSingle.NextCursor)
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [term] = filteredSingle.NextCursor! }
                : null;

            return new WorkshopMultiAliasPage(
                Page: filteredSingle,
                ExecutedTerms: [term],
                FailedTerms: [],
                MatchedAliasesByItemId: matchedMap,
                NextCursorsByAlias: singleNextCursors,
                WasDowngradedForRateLimit: downgradedForRateLimit,
                WasDowngradedForNativeCircuit: downgradedForNativeCircuit,
                HitRateLimitMidFlight: false);
        }

        var outcomes = new SubQueryOutcome[normalizedTerms.Length];
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        int rateLimitTripped = 0;
        WorkshopHttpRateLimitException? capturedRateLimitEx = null;

        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(maxParallelism, 1, DefaultMaxDegreeOfParallelism),
            CancellationToken = linkedCts.Token
        };

        try
        {
            await Parallel.ForEachAsync(
                Enumerable.Range(0, normalizedTerms.Length),
                parallelOptions,
                async (index, token) =>
                {
                    string term = normalizedTerms[index];
                    string? aliasCursor = cursorsByAlias is not null && cursorsByAlias.TryGetValue(term, out string? c)
                        ? c
                        : null;
                    var subQuery = baseQuery with
                    {
                        SearchText = term,
                        Cursor = aliasCursor
                    };

                    try
                    {
                        var page = await _gateway.BrowseAsync(subQuery, token).ConfigureAwait(false);
                        outcomes[index] = new SubQueryOutcome(index, term, page, null, false);
                    }
                    catch (WorkshopHttpRateLimitException rateEx)
                    {
                        Interlocked.CompareExchange(ref capturedRateLimitEx, rateEx, null);
                        Interlocked.Exchange(ref rateLimitTripped, 1);
                        outcomes[index] = new SubQueryOutcome(index, term, null, rateEx, true);
                        try { linkedCts.Cancel(); } catch (ObjectDisposedException) { }
                    }
                    catch (HttpRequestException httpEx) when (httpEx.StatusCode == HttpStatusCode.TooManyRequests)
                    {
                        var wrapped = new WorkshopHttpRateLimitException(TimeSpan.FromSeconds(30), httpEx.Message);
                        Interlocked.CompareExchange(ref capturedRateLimitEx, wrapped, null);
                        Interlocked.Exchange(ref rateLimitTripped, 1);
                        outcomes[index] = new SubQueryOutcome(index, term, null, wrapped, true);
                        try { linkedCts.Cancel(); } catch (ObjectDisposedException) { }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        outcomes[index] = new SubQueryOutcome(index, term, null, ex, false);
                    }
                }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && Volatile.Read(ref rateLimitTripped) != 0)
        {
            // Expected cancellation of sibling sub-queries triggered by mid-flight HTTP 429.
        }

        ct.ThrowIfCancellationRequested();

        // Propagate HTTP 429 rate-limit immediately so UI countdown and circuit-breaker state stay truthful.
        if (Volatile.Read(ref rateLimitTripped) != 0)
            throw capturedRateLimitEx ?? new WorkshopHttpRateLimitException(TimeSpan.FromSeconds(30));

        var succeeded = new List<SubQueryOutcome>(normalizedTerms.Length);
        var failedTerms = new List<string>();
        Exception? firstError = null;

        for (int i = 0; i < outcomes.Length; i++)
        {
            var outcome = outcomes[i];
            if (outcome is null)
            {
                failedTerms.Add(normalizedTerms[i]);
                continue;
            }
            if (outcome.Page is not null)
            {
                succeeded.Add(outcome);
            }
            else
            {
                failedTerms.Add(outcome.AliasTerm);
                firstError ??= outcome.Error;
            }
        }

        if (succeeded.Count == 0)
            throw firstError ?? new HttpRequestException("All multi-alias Workshop sub-queries failed.");

        return MergeOutcomes(
            baseQuery,
            normalizedTerms,
            succeeded,
            failedTerms,
            downgradedForRateLimit,
            downgradedForNativeCircuit);
    }

    private static WorkshopMultiAliasPage MergeOutcomes(
        WorkshopSearchQuery baseQuery,
        string[] executedTerms,
        List<SubQueryOutcome> succeeded,
        List<string> failedTerms,
        bool downgradedForRateLimit,
        bool downgradedForNativeCircuit)
    {
        int estimatedCapacity = 0;
        uint maxSubTotal = 0;
        uint maxSubPageSize = 0;
        WorkshopSearchBackend backend = WorkshopSearchBackend.Unknown;
        WorkshopDowngradeReason combinedReasons = WorkshopDowngradeReason.None;
        bool isClientFiltered = false;
        Dictionary<string, string>? nextCursors = null;

        for (int i = 0; i < succeeded.Count; i++)
        {
            var page = succeeded[i].Page!;
            estimatedCapacity += page.Items.Count;
            if (page.TotalMatching > maxSubTotal) maxSubTotal = page.TotalMatching;
            if (page.EffectivePageSize > maxSubPageSize) maxSubPageSize = page.EffectivePageSize;
            if (backend == WorkshopSearchBackend.Unknown && page.BackendSource != WorkshopSearchBackend.Unknown)
                backend = page.BackendSource;
            combinedReasons |= page.DowngradeReasons;
            if (page.IsClientFiltered) isClientFiltered = true;
            if (!string.IsNullOrEmpty(page.NextCursor))
            {
                nextCursors ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                nextCursors[succeeded[i].AliasTerm] = page.NextCursor!;
            }
        }

        var mergedById = new Dictionary<ulong, MergedCandidate>(estimatedCapacity);
        var singleAliasArrays = new string[succeeded.Count][];
        var ratingFilter = baseQuery.RatingFilter;
        string? firstNextCursor = null;

        if (nextCursors is { Count: > 0 })
        {
            foreach (var v in nextCursors.Values)
            {
                firstNextCursor = v;
                break;
            }
        }

        for (int s = 0; s < succeeded.Count; s++)
        {
            var outcome = succeeded[s];
            singleAliasArrays[s] = [outcome.AliasTerm];
            var items = outcome.Page!.Items;
            double weight = outcome.AliasIndex == 0 ? PrimaryQueryWeight : AliasQueryWeight;

            for (int rankIdx = 0; rankIdx < items.Count; rankIdx++)
            {
                var item = items[rankIdx];
                if (!ratingFilter.Allows(item.Item.Rating))
                    continue;

                double contribution = WorkshopResultMerge.ComputeRrfContribution(rankIdx, weight);
                if (mergedById.TryGetValue(item.Id, out var existing))
                {
                    existing.RrfScore += contribution;
                    if (!ContainsIgnoreCase(existing.MatchedAliases, outcome.AliasTerm))
                        existing.MatchedAliases.Add(outcome.AliasTerm);
                    if (WorkshopResultMerge.IsRicherRecord(item, existing.Item))
                        existing.Item = item;
                }
                else
                {
                    mergedById[item.Id] = new MergedCandidate(item, contribution, outcome.AliasTerm) { PrimarySucceededIndex = s };
                }
            }
        }

        var ordered = SortMergedCandidates(mergedById, baseQuery.Sort);
        var finalItems = new WorkshopBrowseItem[ordered.Count];
        var matchedMap = new Dictionary<ulong, string[]>(ordered.Count);
        for (int i = 0; i < ordered.Count; i++)
        {
            var candidate = ordered[i];
            finalItems[i] = candidate.Item;
            matchedMap[candidate.Item.Id] = candidate.MatchedAliases.Count == 1
                ? singleAliasArrays[candidate.PrimarySucceededIndex]
                : candidate.MatchedAliases.ToArray();
        }

        uint effectivePageSize = maxSubPageSize > 0
            ? maxSubPageSize
            : WorkshopPagination.DefaultPageSizeFor(backend);
        uint reportedTotal = Math.Max(maxSubTotal, (uint)finalItems.Length);

        string? downgradeNotice = null;
        if (failedTerms.Count > 0)
            downgradeNotice = $"Partial multi-alias merge: {succeeded.Count}/{executedTerms.Length} terms succeeded.";
        else if (downgradedForNativeCircuit)
            downgradeNotice = "Native Steam fallback active: limited multi-alias fan-out to 2 sequential terms.";

        var mergedPage = new WorkshopBrowsePage(
            Items: finalItems,
            TotalMatching: reportedTotal,
            Page: baseQuery.NormalizedPage,
            PageSize: effectivePageSize,
            NextCursor: firstNextCursor,
            BackendSource: backend,
            DowngradeNotice: downgradeNotice,
            DowngradeReasons: combinedReasons,
            IsClientFiltered: isClientFiltered,
            UnfilteredPageItemCount: (uint)estimatedCapacity);

        return new WorkshopMultiAliasPage(
            Page: mergedPage,
            ExecutedTerms: executedTerms,
            FailedTerms: failedTerms,
            MatchedAliasesByItemId: matchedMap,
            NextCursorsByAlias: nextCursors,
            WasDowngradedForRateLimit: downgradedForRateLimit,
            WasDowngradedForNativeCircuit: downgradedForNativeCircuit,
            HitRateLimitMidFlight: false);
    }

    private static bool ContainsIgnoreCase(List<string> items, string target)
    {
        for (int i = 0; i < items.Count; i++)
        {
            if (string.Equals(items[i], target, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static List<MergedCandidate> SortMergedCandidates(
        Dictionary<ulong, MergedCandidate> candidates,
        WorkshopBrowseSort sort)
    {
        var list = new List<MergedCandidate>(candidates.Count);
        foreach (var candidate in candidates.Values)
            list.Add(candidate);
        list.Sort((a, b) => WorkshopResultMerge.CompareWithRrfTieBreak(
            a.Item, a.RrfScore, b.Item, b.RrfScore, sort));
        return list;
    }

    private static string[] NormalizeTerms(string baseSearchText, IReadOnlyList<string>? aliasTerms)
    {
        var result = new List<string>(MaxParallelAliases);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (aliasTerms is { Count: > 0 })
        {
            for (int i = 0; i < aliasTerms.Count && result.Count < MaxParallelAliases; i++)
            {
                string t = (aliasTerms[i] ?? "").Trim();
                if (t.Length > 0 && seen.Add(t))
                    result.Add(t);
            }
        }

        if (result.Count == 0)
        {
            string fallback = (baseSearchText ?? "").Trim();
            if (fallback.Length > 0)
                result.Add(fallback);
        }

        return result.ToArray();
    }
}

/// <summary>
/// Result of executing a bounded parallel multi-alias Workshop search and merging/deduplicating pages.
/// </summary>
internal sealed record WorkshopMultiAliasPage(
    WorkshopBrowsePage Page,
    IReadOnlyList<string> ExecutedTerms,
    IReadOnlyList<string> FailedTerms,
    IReadOnlyDictionary<ulong, string[]> MatchedAliasesByItemId,
    IReadOnlyDictionary<string, string>? NextCursorsByAlias,
    bool WasDowngradedForRateLimit,
    bool WasDowngradedForNativeCircuit,
    bool HitRateLimitMidFlight);
