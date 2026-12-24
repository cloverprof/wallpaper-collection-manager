namespace WallArchivist.Services;

internal sealed record CandidatePresentation(
    ulong WorkshopId,
    int PoolIndex,
    int DisplayRank,
    RankedCandidateResult Candidate,
    bool IsEligible,
    CandidateExclusionReasonKind[] Reasons,
    string PrimaryExclusionText,
    CandidateDecision Decision);

/// <summary>
/// Unified full-candidate presentation order for a video row (Astra 3.1).
/// Eligible candidates come first, followed immediately by excluded candidates in one continuous
/// browseable sequence — NEVER truncating with DisplayLimit or hiding behind a blank empty state.
/// </summary>
internal sealed record BilibiliComparisonPlan(
    CandidatePresentation[] Items,
    int EligibleCount,
    int ExcludedCount,
    int FirstExcludedIndex,
    GroupMetricHighlights Highlights,
    bool HasAnyVotes,
    ulong? RecommendedId,
    CandidateRankReason[] WinnerReasons)
{
    public int TotalCount => Items.Length;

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
        var highlights = GroupMetricHighlights.Compute(pool);
        if (pool.Count == 0)
        {
            return new BilibiliComparisonPlan(
                Items: [],
                EligibleCount: 0,
                ExcludedCount: 0,
                FirstExcludedIndex: -1,
                Highlights: highlights,
                HasAnyVotes: highlights.HasAnyVotes,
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

        var presentations = new List<CandidatePresentation>(pool.Count);
        var seen = new HashSet<ulong>(pool.Count);
        int eligibleCount = 0;
        int excludedCount = 0;
        int firstExcludedIndex = -1;

        if (evaluation is not null)
        {
            for (int i = 0; i < evaluation.Eligible.Length; i++)
            {
                var c = evaluation.Eligible[i];
                if (!seen.Add(c.Item.Id)) continue;
                int poolIdx = poolIndexById.GetValueOrDefault(c.Item.Id, -1);
                if (poolIdx < 0) continue;

                var decision = BilibiliCandidateDecision.Evaluate(item, c, excludedInfo: null, ownedIds, subscribedIds);
                presentations.Add(new CandidatePresentation(
                    WorkshopId: c.Item.Id,
                    PoolIndex: poolIdx,
                    DisplayRank: presentations.Count,
                    Candidate: c,
                    IsEligible: true,
                    Reasons: [],
                    PrimaryExclusionText: "",
                    Decision: decision));
                eligibleCount++;
            }

            for (int i = 0; i < evaluation.Excluded.Length; i++)
            {
                var ex = evaluation.Excluded[i];
                var c = ex.Candidate;
                if (!seen.Add(c.Item.Id)) continue;
                int poolIdx = poolIndexById.GetValueOrDefault(c.Item.Id, -1);
                if (poolIdx < 0) continue;

                if (firstExcludedIndex < 0)
                    firstExcludedIndex = presentations.Count;

                var decision = BilibiliCandidateDecision.Evaluate(item, c, ex, ownedIds, subscribedIds);
                presentations.Add(new CandidatePresentation(
                    WorkshopId: c.Item.Id,
                    PoolIndex: poolIdx,
                    DisplayRank: presentations.Count,
                    Candidate: c,
                    IsEligible: false,
                    Reasons: ex.AllReasons,
                    PrimaryExclusionText: ex.SummaryText,
                    Decision: decision));
                excludedCount++;
            }
        }

        // Guarantee zero candidates ever disappear silently (e.g. non-ranked tabs or duplicate IDs)
        for (int i = 0; i < pool.Count; i++)
        {
            var c = pool[i];
            if (!seen.Add(c.Item.Id)) continue;
            var decision = BilibiliCandidateDecision.Evaluate(item, c, excludedInfo: null, ownedIds, subscribedIds);
            bool isElig = evaluation is null && decision.CanSelectDirectly;
            if (!isElig && firstExcludedIndex < 0 && evaluation is not null)
                firstExcludedIndex = presentations.Count;

            presentations.Add(new CandidatePresentation(
                WorkshopId: c.Item.Id,
                PoolIndex: i,
                DisplayRank: presentations.Count,
                Candidate: c,
                IsEligible: isElig || evaluation is null,
                Reasons: [],
                PrimaryExclusionText: decision.IsHardBlocked ? decision.PrimaryReasonText : "",
                Decision: decision));
            if (isElig || evaluation is null) eligibleCount++;
            else excludedCount++;
        }

        return new BilibiliComparisonPlan(
            Items: presentations.ToArray(),
            EligibleCount: eligibleCount,
            ExcludedCount: excludedCount,
            FirstExcludedIndex: firstExcludedIndex,
            Highlights: highlights,
            HasAnyVotes: highlights.HasAnyVotes,
            RecommendedId: evaluation?.RecommendedId,
            WinnerReasons: evaluation?.Reasons ?? []);
    }
}
