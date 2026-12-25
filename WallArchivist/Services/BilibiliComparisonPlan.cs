namespace WallArchivist.Services;

internal sealed record CandidatePresentation(
    ulong WorkshopId,
    int PoolIndex,
    int DisplayRank,
    RankedCandidateResult Candidate,
    bool IsEligible,
    CandidateExclusionReasonKind[] Reasons,
    string PrimaryExclusionText,
    CandidateDecision Decision,
    bool IsFolded = false);

/// <summary>
/// Unified candidate presentation order with Primary vs Folded grouping:
/// - Drops actual 0% zero-evidence search noise (never drops trusted direct IDs, user picks, AI hints, or compilations).
/// - When trusted direct-link or >= 1 eligible candidate exists: shows them directly and folds remaining low/uncompared
///   candidates (zero preview downloads while folded!).
/// - When 0 candidates pass threshold: shows the top 3–4 closest non-zero candidates directly so the user immediately sees
///   plausible matches, folding only the remaining tail!
/// </summary>
internal sealed record BilibiliComparisonPlan(
    CandidatePresentation[] Items,
    CandidatePresentation[] PrimaryItems,
    CandidatePresentation[] FoldedItems,
    int EligibleCount,
    int ExcludedCount,
    int FirstExcludedIndex,
    int DroppedZeroNoiseCount,
    GroupMetricHighlights Highlights,
    bool HasAnyVotes,
    ulong? RecommendedId,
    CandidateRankReason[] WinnerReasons)
{
    public const int FallbackClosestPrimaryLimit = 4;

    public int TotalCount => Items.Length;
    public bool HasFoldedCandidates => FoldedItems.Length > 0;

    public int FindDisplayRank(ulong workshopId)
    {
        for (int i = 0; i < Items.Length; i++)
        {
            if (Items[i].WorkshopId == workshopId)
                return i;
        }
        return -1;
    }

    public int FindDisplayRankByPoolIndex(int poolIndex)
    {
        for (int i = 0; i < Items.Length; i++)
        {
            if (Items[i].PoolIndex == poolIndex)
                return i;
        }
        return -1;
    }

    public static BilibiliComparisonPlan Build(
        BilibiliHarvestItem item,
        CandidateEvaluation? evaluation,
        IReadOnlySet<ulong>? ownedIds = null,
        IReadOnlySet<ulong>? subscribedIds = null)
    {
        ArgumentNullException.ThrowIfNull(item);

        var pool = item.Candidates;
        if (pool.Count == 0)
        {
            var emptyHl = GroupMetricHighlights.Compute(pool);
            return new BilibiliComparisonPlan(
                Items: [],
                PrimaryItems: [],
                FoldedItems: [],
                EligibleCount: 0,
                ExcludedCount: 0,
                FirstExcludedIndex: -1,
                DroppedZeroNoiseCount: 0,
                Highlights: emptyHl,
                HasAnyVotes: emptyHl.HasAnyVotes,
                RecommendedId: null,
                WinnerReasons: []);
        }

        var poolIndexById = new Dictionary<ulong, int>(pool.Count);
        for (int i = 0; i < pool.Count; i++)
        {
            ulong id = pool[i].Item.Id;
            if (!poolIndexById.ContainsKey(id))
                poolIndexById[id] = i;
        }

        var pinnedIds = new HashSet<ulong>(item.SelectedWorkshopIds);
        if (item.ManualWorkshopId is { } mid and > 0) pinnedIds.Add(mid);

        bool IsProtected(RankedCandidateResult c)
        {
            if (pinnedIds.Contains(c.Item.Id)) return true;
            if (c.IsExactIdMatch) return true;
            var origin = item.GetCandidateMatchOrigin(c);
            return origin is CandidateMatchOrigin.TrustedDirectId or CandidateMatchOrigin.AiProvidedId or CandidateMatchOrigin.CompilationItem;
        }

        bool IsZeroNoise(RankedCandidateResult c, CandidateDecision decision)
        {
            if (IsProtected(c)) return false;
            if (decision.HardReasons.Contains(CandidateExclusionReasonKind.AlreadyOwned)
                || decision.HardReasons.Contains(CandidateExclusionReasonKind.AlreadySubscribed))
            {
                return false;
            }
            // Drop actual 0% measured visual similarity with no other credible evidence.
            return c.VisualScore.HasValue && c.VisualScore.Value <= 0.005f && !c.IsCreatorMatched;
        }

        var rawPresentations = new List<CandidatePresentation>(pool.Count);
        var seen = new HashSet<ulong>(pool.Count);
        int droppedZeroNoise = 0;

        if (evaluation is not null)
        {
            for (int i = 0; i < evaluation.Eligible.Length; i++)
            {
                var c = evaluation.Eligible[i];
                if (!seen.Add(c.Item.Id)) continue;
                int poolIdx = poolIndexById.GetValueOrDefault(c.Item.Id, -1);
                if (poolIdx < 0) continue;

                var decision = BilibiliCandidateDecision.Evaluate(item, c, excludedInfo: null, ownedIds, subscribedIds);
                if (IsZeroNoise(c, decision)) { droppedZeroNoise++; continue; }
                rawPresentations.Add(new CandidatePresentation(
                    WorkshopId: c.Item.Id,
                    PoolIndex: poolIdx,
                    DisplayRank: rawPresentations.Count,
                    Candidate: c,
                    IsEligible: true,
                    Reasons: [],
                    PrimaryExclusionText: "",
                    Decision: decision));
            }

            for (int i = 0; i < evaluation.Excluded.Length; i++)
            {
                var ex = evaluation.Excluded[i];
                var c = ex.Candidate;
                if (!seen.Add(c.Item.Id)) continue;
                int poolIdx = poolIndexById.GetValueOrDefault(c.Item.Id, -1);
                if (poolIdx < 0) continue;

                var decision = BilibiliCandidateDecision.Evaluate(item, c, ex, ownedIds, subscribedIds);
                if (IsZeroNoise(c, decision)) { droppedZeroNoise++; continue; }
                rawPresentations.Add(new CandidatePresentation(
                    WorkshopId: c.Item.Id,
                    PoolIndex: poolIdx,
                    DisplayRank: rawPresentations.Count,
                    Candidate: c,
                    IsEligible: false,
                    Reasons: ex.AllReasons,
                    PrimaryExclusionText: ex.SummaryText,
                    Decision: decision));
            }
        }

        for (int i = 0; i < pool.Count; i++)
        {
            var c = pool[i];
            if (!seen.Add(c.Item.Id)) continue;
            var decision = BilibiliCandidateDecision.Evaluate(item, c, excludedInfo: null, ownedIds, subscribedIds);
            if (IsZeroNoise(c, decision)) { droppedZeroNoise++; continue; }
            bool isElig = evaluation is null && decision.CanSelectDirectly;
            rawPresentations.Add(new CandidatePresentation(
                WorkshopId: c.Item.Id,
                PoolIndex: i,
                DisplayRank: rawPresentations.Count,
                Candidate: c,
                IsEligible: isElig || evaluation is null,
                Reasons: [],
                PrimaryExclusionText: decision.IsHardBlocked ? decision.PrimaryReasonText : "",
                Decision: decision));
        }

        // Partition into Primary vs Folded!
        var primary = new List<CandidatePresentation>(rawPresentations.Count);
        var folded = new List<CandidatePresentation>(rawPresentations.Count);

        bool hasAnyTrustedDirect = rawPresentations.Any(p =>
            !p.Candidate.HasTitleConflict
            && (p.Candidate.IsExactIdMatch
                || item.GetCandidateMatchOrigin(p.Candidate) is CandidateMatchOrigin.TrustedDirectId or CandidateMatchOrigin.AiProvidedId));
        bool hasAnyEligible = rawPresentations.Any(p => p.IsEligible);

        if (hasAnyTrustedDirect || hasAnyEligible)
        {
            foreach (var p in rawPresentations)
            {
                bool isDirect = !p.Candidate.HasTitleConflict
                    && (p.Candidate.IsExactIdMatch
                        || item.GetCandidateMatchOrigin(p.Candidate) is CandidateMatchOrigin.TrustedDirectId or CandidateMatchOrigin.AiProvidedId);
                bool isPinned = pinnedIds.Contains(p.WorkshopId);
                bool isOwnedOrSub = p.Decision.HardReasons.Contains(CandidateExclusionReasonKind.AlreadyOwned)
                    || p.Decision.HardReasons.Contains(CandidateExclusionReasonKind.AlreadySubscribed);

                // If trusted direct-link exists, keep direct-link, pinned, and visually verified eligible items in Primary;
                // fold uncompared / low-score search noise behind expander (zero eager preview download!).
                bool inPrimary = isPinned || isDirect || isOwnedOrSub
                    || (p.IsEligible && (!hasAnyTrustedDirect || p.Candidate.VisualScore.HasValue));

                if (inPrimary)
                    primary.Add(p with { IsFolded = false });
                else
                    folded.Add(p with { IsFolded = true });
            }
        }
        else
        {
            // 0 passing candidates: show top 3–4 closest non-zero candidates directly (plus any pinned/owned),
            // folding only the rest!
            var ordered = rawPresentations
                .OrderByDescending(p => pinnedIds.Contains(p.WorkshopId))
                .ThenByDescending(p => p.Candidate.VisualScore.HasValue)
                .ThenByDescending(p => p.Candidate.VisualScore ?? -1f)
                .ThenByDescending(p => p.Candidate.CombinedScore)
                .ToList();

            foreach (var p in ordered)
            {
                bool mustShow = pinnedIds.Contains(p.WorkshopId);
                if (mustShow || (primary.Count < FallbackClosestPrimaryLimit && !p.Candidate.HasTitleConflict))
                    primary.Add(p with { IsFolded = false });
                else
                    folded.Add(p with { IsFolded = true });
            }
        }

        // Re-index DisplayRank continuously across Primary + Folded.
        var all = new CandidatePresentation[primary.Count + folded.Count];
        int eligibleCount = 0;
        int excludedCount = 0;
        int firstExcludedIndex = -1;

        for (int i = 0; i < primary.Count; i++)
        {
            var entry = primary[i] with { DisplayRank = i, IsFolded = false };
            primary[i] = entry;
            all[i] = entry;
            if (entry.IsEligible) eligibleCount++;
            else
            {
                if (firstExcludedIndex < 0) firstExcludedIndex = i;
                excludedCount++;
            }
        }

        for (int i = 0; i < folded.Count; i++)
        {
            int rank = primary.Count + i;
            var entry = folded[i] with { DisplayRank = rank, IsFolded = true };
            folded[i] = entry;
            all[rank] = entry;
            if (entry.IsEligible) eligibleCount++;
            else
            {
                if (firstExcludedIndex < 0) firstExcludedIndex = rank;
                excludedCount++;
            }
        }

        // Compute group metric highlights ONLY over Primary valid candidates so unrelated folded noise never skews highlights!
        var highlightPool = primary.Count > 0
            ? primary.Select(p => p.Candidate).ToArray()
            : all.Select(p => p.Candidate).ToArray();
        var highlights = GroupMetricHighlights.Compute(highlightPool);

        return new BilibiliComparisonPlan(
            Items: all,
            PrimaryItems: primary.ToArray(),
            FoldedItems: folded.ToArray(),
            EligibleCount: eligibleCount,
            ExcludedCount: excludedCount,
            FirstExcludedIndex: firstExcludedIndex,
            DroppedZeroNoiseCount: droppedZeroNoise,
            Highlights: highlights,
            HasAnyVotes: highlights.HasAnyVotes,
            RecommendedId: evaluation?.RecommendedId,
            WinnerReasons: evaluation?.Reasons ?? []);
    }
}
