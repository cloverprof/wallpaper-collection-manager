using System.Globalization;
using System.Text.RegularExpressions;

namespace WallArchivist.Services;

internal enum CandidateExclusionReasonKind
{
    AlreadyOwned,
    AlreadySubscribed,
    TitleConflict,
    UnverifiedCover,
    BelowMinVisual,
    TypeNotAllowed,
    UnknownType,
    BelowMinResolution,
    UnknownResolution,
    BelowMinSize,
    AboveMaxSize,
    UnknownSize,
    BelowMinSubscribers,
    UnknownSubscribers
}

internal enum CandidateRankReasonKind
{
    TrustedDirectId,
    SoleEligible,
    VisualCoreTie,
    HigherSubscribers,
    HigherResolution,
    BetterRating,
    CustomizableTrait,
    PreferredType,
    CraftedScenePreference,
    HigherCoverSimilarity,
    SmallerSize,
    LargerSize,
    CreatorMatch
}

internal sealed record CandidateOwnershipSnapshot(
    IReadOnlySet<ulong> OwnedIds,
    IReadOnlySet<ulong> SubscribedIds)
{
    public static CandidateOwnershipSnapshot Empty { get; } = new(
        new HashSet<ulong>(),
        new HashSet<ulong>());
}

internal sealed record ExcludedCandidate(
    RankedCandidateResult Candidate,
    CandidateExclusionReasonKind PrimaryReason,
    CandidateExclusionReasonKind[] AllReasons,
    string SummaryText);

internal sealed record CandidateRankReason(
    CandidateRankReasonKind Kind,
    string Text);

internal readonly record struct CandidateScoreBreakdown(
    double TotalScore,
    double SubscriberScore,
    double ResolutionScore,
    double RatingScore,
    double CustomizableScore,
    double TypePreferenceScore,
    double MicroScenePenalty,
    bool InVisualCore,
    bool IsTrustedDirectId,
    double? WilsonLowerBound);

internal sealed record CandidateEvaluation(
    RankedCandidateResult[] Eligible,
    ExcludedCandidate[] Excluded,
    ulong? RecommendedId,
    CandidateRankReason[] Reasons)
{
    public IReadOnlyDictionary<ulong, CandidateScoreBreakdown> ScoreBreakdowns { get; init; } =
        new Dictionary<ulong, CandidateScoreBreakdown>();
}

/// <summary>
/// Pure, deterministic, zero-I/O candidate gatekeeper and quality ranker for Bilibili Harvest.
/// Separates match confidence (owned by BilibiliHarvestMatcher) from user subscription preference,
/// never mutating BilibiliHarvestItem.Bucket or touching network/WinUI resources.
/// </summary>
internal static class BilibiliCandidateRanker
{
    public const float VisualEquivalenceBand = 0.04f;
    private const float FloatGateEpsilon = 1e-6f;
    private const double ScoreTieEpsilon = 1e-9;
    private const double WilsonZ = 1.96;

    private static readonly Regex DimensionsRegex = new(
        @"(?<!\d)(\d{3,5})\s*[xX×]\s*(\d{3,5})(?!\d)",
        RegexOptions.Compiled);

    public static CandidateEvaluation Evaluate(
        BilibiliHarvestItem item,
        BilibiliCandidatePolicy policy,
        CandidateOwnershipSnapshot? ownership) =>
        Evaluate(
            item,
            policy,
            ownership?.OwnedIds,
            ownership?.SubscribedIds);

    public static CandidateEvaluation Evaluate(
        BilibiliHarvestItem item,
        BilibiliCandidatePolicy policy,
        IReadOnlySet<ulong>? ownedIds = null,
        IReadOnlySet<ulong>? subscribedIds = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(policy);

        var normPolicy = policy.Normalize(BilibiliCandidatePolicy.GetDefaultMinVisualPercent(item.Bucket));
        if (item.Candidates.Count == 0)
        {
            return new CandidateEvaluation([], [], null, []);
        }

        var eligibleEntries = new List<CandidateEntry>(item.Candidates.Count);
        var excludedList = new List<ExcludedCandidate>();

        bool hasTypeRestriction = normPolicy.HasActiveTypeRestriction;
        bool hasAnySizeRule = normPolicy.HasAnySizeRule;
        float minVisualThreshold = normPolicy.MinVisualPercent / 100f;

        for (int i = 0; i < item.Candidates.Count; i++)
        {
            var ranked = item.Candidates[i];
            var ws = ranked.Item;
            var origin = item.GetCandidateMatchOrigin(ranked);
            bool isTrustedDirect = origin == CandidateMatchOrigin.TrustedDirectId;

            var reasons = new List<CandidateExclusionReasonKind>(4);
            string? primarySummary = null;

            bool isOwned = ws.IsInstalledOnSteam
                || (ownedIds is not null && ownedIds.Contains(ws.Id))
                || item.AlreadyOwnedWorkshopIds.Contains(ws.Id);
            bool isSubscribed = !isOwned && (ws.IsSubscribedOnSteam
                || (subscribedIds is not null && subscribedIds.Contains(ws.Id)));

            if (isOwned)
            {
                reasons.Add(CandidateExclusionReasonKind.AlreadyOwned);
                primarySummary = UiText.Get("已拥有");
            }
            else if (isSubscribed)
            {
                reasons.Add(CandidateExclusionReasonKind.AlreadySubscribed);
                primarySummary = UiText.Get("已订阅");
            }

            if (ranked.HasTitleConflict)
            {
                reasons.Add(CandidateExclusionReasonKind.TitleConflict);
                primarySummary ??= UiText.Get("标题不符");
            }

            if (!isTrustedDirect)
            {
                if (!ranked.VisualScore.HasValue)
                {
                    reasons.Add(CandidateExclusionReasonKind.UnverifiedCover);
                    primarySummary ??= UiText.Get("未比对封面 · 可点上方“重比封面”或按 Space 核对");
                }
                else if (normPolicy.MinVisualPercent > 0
                    && ranked.VisualScore.Value + FloatGateEpsilon < minVisualThreshold)
                {
                    reasons.Add(CandidateExclusionReasonKind.BelowMinVisual);
                    string actualPct = FormatVisualPercentForGate(ranked.VisualScore.Value, normPolicy.MinVisualPercent);
                    int minPct = normPolicy.MinVisualPercent;
                    primarySummary ??= UiText.Format($"封面 {actualPct} < {minPct}%");
                }
            }

            string? normalizedType = NormalizeWallpaperType(ws.WallpaperType, ws.Tags);
            if (hasTypeRestriction)
            {
                if (normalizedType is null)
                {
                    reasons.Add(CandidateExclusionReasonKind.UnknownType);
                    primarySummary ??= UiText.Get("类型未知");
                }
                else if (!normPolicy.IsTypeAllowed(normalizedType))
                {
                    reasons.Add(CandidateExclusionReasonKind.TypeNotAllowed);
                    string typeLabel = BilibiliCompareViewModel.LocalizeWallpaperType(normalizedType);
                    primarySummary ??= UiText.Format($"类型不符（{typeLabel}）");
                }
            }

            int? verifiedResHeight = TryGetVerifiedResolutionHeight(ws.Resolution, ws.Tags);
            if (normPolicy.MinResolutionHeight is { } minHeight and > 0)
            {
                if (!verifiedResHeight.HasValue)
                {
                    reasons.Add(CandidateExclusionReasonKind.UnknownResolution);
                    primarySummary ??= UiText.Get("分辨率未验证");
                }
                else if (verifiedResHeight.Value < minHeight)
                {
                    reasons.Add(CandidateExclusionReasonKind.BelowMinResolution);
                    string actualRes = BilibiliCompareViewModel.NormalizeResolution(ws.Resolution);
                    string requiredRes = FormatHeightLabel(minHeight);
                    primarySummary ??= UiText.Format($"分辨率 {actualRes} < {requiredRes}");
                }
            }

            if (hasAnySizeRule)
            {
                if (normalizedType is null)
                {
                    if (!reasons.Contains(CandidateExclusionReasonKind.UnknownType))
                        reasons.Add(CandidateExclusionReasonKind.UnknownType);
                    primarySummary ??= UiText.Get("类型未知");
                }
                else if (normPolicy.TryGetSizeRule(normalizedType, out var sizeRule))
                {
                    if (ws.FileSizeBytes <= 0)
                    {
                        reasons.Add(CandidateExclusionReasonKind.UnknownSize);
                        primarySummary ??= UiText.Get("体积未知");
                    }
                    else
                    {
                        if (sizeRule.MinBytes is { } minBytes and > 0 && ws.FileSizeBytes < minBytes)
                        {
                            reasons.Add(CandidateExclusionReasonKind.BelowMinSize);
                            string typeLabel = BilibiliCompareViewModel.LocalizeWallpaperType(normalizedType);
                            string actualSize = BilibiliCompareViewModel.FormatFileSize(ws.FileSizeBytes);
                            string minSize = BilibiliCompareViewModel.FormatFileSize(minBytes);
                            primarySummary ??= UiText.Format($"{typeLabel} {actualSize} < {minSize}");
                        }
                        if (sizeRule.MaxBytes is { } maxBytes and > 0 && ws.FileSizeBytes > maxBytes)
                        {
                            reasons.Add(CandidateExclusionReasonKind.AboveMaxSize);
                            string typeLabel = BilibiliCompareViewModel.LocalizeWallpaperType(normalizedType);
                            string actualSize = BilibiliCompareViewModel.FormatFileSize(ws.FileSizeBytes);
                            string maxSize = BilibiliCompareViewModel.FormatFileSize(maxBytes);
                            primarySummary ??= UiText.Format($"{typeLabel} {actualSize} > {maxSize}");
                        }
                    }
                }
            }

            bool hasKnownSubs = HasKnownSubscribers(ws);
            if (normPolicy.MinSubscribers is { } minSubs and > 0)
            {
                if (!hasKnownSubs)
                {
                    reasons.Add(CandidateExclusionReasonKind.UnknownSubscribers);
                    primarySummary ??= UiText.Get("订阅数未知");
                }
                else if (ws.Subscriptions < minSubs)
                {
                    reasons.Add(CandidateExclusionReasonKind.BelowMinSubscribers);
                    string actualSubs = BilibiliCompareViewModel.FormatCompactCount(ws.Subscriptions, hasCount: true);
                    string reqSubs = BilibiliCompareViewModel.FormatCompactCount(minSubs, hasCount: true);
                    primarySummary ??= UiText.Format($"订阅 {actualSubs} < {reqSubs}");
                }
            }

            if (reasons.Count > 0)
            {
                excludedList.Add(new ExcludedCandidate(
                    Candidate: ranked,
                    PrimaryReason: reasons[0],
                    AllReasons: reasons.ToArray(),
                    SummaryText: primarySummary ?? UiText.Get("不符合筛选条件")));
                continue;
            }

            eligibleEntries.Add(new CandidateEntry(
                ranked: ranked,
                normalizedType: normalizedType,
                verifiedResHeight: verifiedResHeight,
                hasKnownSubs: hasKnownSubs,
                isTrustedDirectId: isTrustedDirect));
        }

        if (eligibleEntries.Count == 0)
        {
            return new CandidateEvaluation(
                Eligible: [],
                Excluded: excludedList.ToArray(),
                RecommendedId: null,
                Reasons: []);
        }

        // Compute visual core anchor Vmax strictly over eligible non-TrustedDirectId candidates (no chaining!)
        float? vmax = null;
        for (int i = 0; i < eligibleEntries.Count; i++)
        {
            var e = eligibleEntries[i];
            if (e.IsTrustedDirectId || !e.Ranked.VisualScore.HasValue)
                continue;
            float v = e.Ranked.VisualScore.Value;
            if (!vmax.HasValue || v > vmax.Value)
                vmax = v;
        }

        bool anyRatedForWilson = false;
        var breakdowns = new Dictionary<ulong, CandidateScoreBreakdown>(eligibleEntries.Count);

        for (int i = 0; i < eligibleEntries.Count; i++)
        {
            var e = eligibleEntries[i];
            var ws = e.Ranked.Item;

            bool inCore = e.IsTrustedDirectId
                || (vmax.HasValue
                    && e.Ranked.VisualScore.HasValue
                    && e.Ranked.VisualScore.Value + FloatGateEpsilon >= vmax.Value - VisualEquivalenceBand);

            double sScore = e.HasKnownSubs
                ? Math.Min(20.0, 4.0 * Math.Log10(1.0 + ws.Subscriptions))
                : 0.0;

            double rScore = e.VerifiedResHeight switch
            {
                >= 2160 => 4.0,
                >= 1440 => 2.0,
                >= 1080 => 1.0,
                _ => 0.0
            };

            double aScore = ComputeApprovalAdjustment(ws.VotesUp, ws.VotesDown, ws.HasVoteCounts);
            double cScore = ws.IsCustomizable ? 3.0 : 0.0;
            double pScore = MatchesTypePreference(normPolicy.TypePreference, e.NormalizedType) ? 6.0 : 0.0;

            double dPenalty = 0.0;
            if (normPolicy.PreferCraftedScenes
                && string.Equals(e.NormalizedType, "scene", StringComparison.Ordinal)
                && !ws.IsCustomizable
                && !ws.IsAudioResponsive
                && ws.FileSizeBytes > 0)
            {
                double mb = ws.FileSizeBytes / (1024.0 * 1024.0);
                if (mb < 5.0)
                    dPenalty = 1.5 * Math.Max(0.0, 1.0 - mb / 5.0);
            }

            double totalQ = sScore + rScore + aScore + cScore + pScore - dPenalty;
            double? wilson = ComputeWilsonLowerBound(ws.VotesUp, ws.VotesDown, ws.HasVoteCounts);
            if (!e.IsTrustedDirectId && wilson.HasValue)
                anyRatedForWilson = true;

            var bd = new CandidateScoreBreakdown(
                TotalScore: totalQ,
                SubscriberScore: sScore,
                ResolutionScore: rScore,
                RatingScore: aScore,
                CustomizableScore: cScore,
                TypePreferenceScore: pScore,
                MicroScenePenalty: dPenalty,
                InVisualCore: inCore,
                IsTrustedDirectId: e.IsTrustedDirectId,
                WilsonLowerBound: wilson);

            e.Breakdown = bd;
            breakdowns[ws.Id] = bd;
        }

        CandidateSortMode effectiveSort = normPolicy.Sort == CandidateSortMode.WilsonRating && !anyRatedForWilson
            ? CandidateSortMode.Recommended
            : normPolicy.Sort;

        eligibleEntries.Sort((a, b) => CompareEntries(a, b, effectiveSort));

        var sortedEligible = new RankedCandidateResult[eligibleEntries.Count];
        for (int i = 0; i < eligibleEntries.Count; i++)
            sortedEligible[i] = eligibleEntries[i].Ranked;

        ulong? recommendedId = normPolicy.AutoSelectFirst ? sortedEligible[0].Item.Id : null;
        var rankReasons = BuildWinnerReasons(eligibleEntries, normPolicy, effectiveSort, vmax);

        return new CandidateEvaluation(
            Eligible: sortedEligible,
            Excluded: excludedList.ToArray(),
            RecommendedId: recommendedId,
            Reasons: rankReasons)
        {
            ScoreBreakdowns = breakdowns
        };
    }

    public static double? ComputeWilsonLowerBound(uint votesUp, uint votesDown, bool? hasVoteCounts)
    {
        ulong n = (ulong)votesUp + votesDown;
        if (hasVoteCounts == false || n == 0)
            return null;

        double nd = n;
        double p = votesUp / nd;
        const double z2 = WilsonZ * WilsonZ;
        double denom = 1.0 + z2 / nd;
        double center = p + z2 / (2.0 * nd);
        double half = WilsonZ * Math.Sqrt((p * (1.0 - p)) / nd + z2 / (4.0 * nd * nd));
        return Math.Clamp((center - half) / denom, 0.0, 1.0);
    }

    public static double ComputeApprovalAdjustment(uint votesUp, uint votesDown, bool? hasVoteCounts)
    {
        ulong total = (ulong)votesUp + votesDown;
        if (hasVoteCounts == false || total == 0)
            return 0.0;

        double smoothed = (votesUp + 15.0 * 0.92) / (total + 15.0);
        return Math.Clamp(20.0 * (smoothed - 0.92), -6.0, 1.6);
    }

    public static bool HasKnownSubscribers(WorkshopRemoteItem item) =>
        item.HasSubscriptionCount == true
        || (item.HasSubscriptionCount is null && item.Subscriptions > 0);

    public static string? NormalizeWallpaperType(string? wallpaperType, IReadOnlyList<string>? tags)
    {
        string raw = (wallpaperType ?? "").Trim().ToLowerInvariant();
        if (raw is "scene" or "video" or "web" or "application")
            return raw;

        if (tags is { Count: > 0 })
        {
            for (int i = 0; i < tags.Count; i++)
            {
                string t = (tags[i] ?? "").Trim().ToLowerInvariant();
                if (t is "scene" or "video" or "web" or "application")
                    return t;
            }
        }
        return null;
    }

    /// <summary>
    /// Parses verified Steam Workshop resolution height strictly from Steam metadata tags.
    /// Never infers from Bilibili video titles and never treats "Dynamic" as 4K.
    /// </summary>
    public static int? TryGetVerifiedResolutionHeight(string? resolution, IReadOnlyList<string>? tags)
    {
        int? fromField = ParseSingleResolutionTag(resolution);
        if (fromField.HasValue)
            return fromField;

        if (tags is { Count: > 0 })
        {
            int? best = null;
            for (int i = 0; i < tags.Count; i++)
            {
                int? parsed = ParseSingleResolutionTag(tags[i]);
                if (parsed.HasValue && (!best.HasValue || parsed.Value > best.Value))
                    best = parsed.Value;
            }
            return best;
        }
        return null;
    }

    private static int? ParseSingleResolutionTag(string? rawResolution)
    {
        if (string.IsNullOrWhiteSpace(rawResolution))
            return null;

        string raw = rawResolution.Trim();
        string lower = raw.ToLowerInvariant();

        if (lower.Contains("dynamic", StringComparison.Ordinal)
            || raw.Contains("动态", StringComparison.Ordinal)
            || lower == "other"
            || lower == "other resolution"
            || lower == "standard")
        {
            return null;
        }

        var dim = DimensionsRegex.Match(raw);
        if (dim.Success
            && int.TryParse(dim.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int w)
            && int.TryParse(dim.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int h)
            && w > 0 && h > 0)
        {
            return Math.Min(w, h);
        }

        if (lower is "8k" || lower.Contains("4320p", StringComparison.Ordinal)) return 4320;
        if (lower is "4k" || lower.Contains("2160p", StringComparison.Ordinal)) return 2160;
        if (lower is "2k" || lower.Contains("1440p", StringComparison.Ordinal)) return 1440;
        if (lower is "1080p" || lower.Contains("full hd", StringComparison.Ordinal)) return 1080;
        if (lower is "720p") return 720;

        return null;
    }

    private static bool MatchesTypePreference(CandidateTypePreference pref, string? normalizedType) => pref switch
    {
        CandidateTypePreference.Scene => string.Equals(normalizedType, "scene", StringComparison.Ordinal),
        CandidateTypePreference.Video => string.Equals(normalizedType, "video", StringComparison.Ordinal),
        CandidateTypePreference.Web => string.Equals(normalizedType, "web", StringComparison.Ordinal),
        _ => false
    };

    private static int CompareEntries(CandidateEntry a, CandidateEntry b, CandidateSortMode mode)
    {
        // TrustedDirectId always pins first in every sort mode
        int cmp = b.IsTrustedDirectId.CompareTo(a.IsTrustedDirectId);
        if (cmp != 0) return cmp;

        switch (mode)
        {
            case CandidateSortMode.Recommended:
                cmp = CompareRecommended(a, b);
                break;

            case CandidateSortMode.Subscribers:
                cmp = b.HasKnownSubs.CompareTo(a.HasKnownSubs);
                if (cmp == 0 && a.HasKnownSubs)
                    cmp = b.Ranked.Item.Subscriptions.CompareTo(a.Ranked.Item.Subscriptions);
                if (cmp == 0) cmp = CompareDoubleDesc(a.Breakdown.TypePreferenceScore, b.Breakdown.TypePreferenceScore);
                if (cmp == 0) cmp = CompareDoubleDesc(a.Breakdown.TotalScore, b.Breakdown.TotalScore);
                break;

            case CandidateSortMode.WilsonRating:
                bool aRated = a.Breakdown.WilsonLowerBound.HasValue;
                bool bRated = b.Breakdown.WilsonLowerBound.HasValue;
                cmp = bRated.CompareTo(aRated);
                if (cmp == 0)
                {
                    cmp = aRated
                        ? CompareDoubleDesc(a.Breakdown.WilsonLowerBound!.Value, b.Breakdown.WilsonLowerBound!.Value)
                        : CompareRecommended(a, b);
                }
                if (cmp == 0) cmp = CompareDoubleDesc(a.Breakdown.TypePreferenceScore, b.Breakdown.TypePreferenceScore);
                if (cmp == 0) cmp = CompareDoubleDesc(a.Breakdown.TotalScore, b.Breakdown.TotalScore);
                break;

            case CandidateSortMode.SizeAscending:
                bool aKnownSize = a.Ranked.Item.FileSizeBytes > 0;
                bool bKnownSize = b.Ranked.Item.FileSizeBytes > 0;
                cmp = bKnownSize.CompareTo(aKnownSize);
                if (cmp == 0 && aKnownSize)
                    cmp = a.Ranked.Item.FileSizeBytes.CompareTo(b.Ranked.Item.FileSizeBytes);
                if (cmp == 0) cmp = CompareDoubleDesc(a.Breakdown.TypePreferenceScore, b.Breakdown.TypePreferenceScore);
                if (cmp == 0) cmp = CompareDoubleDesc(a.Breakdown.TotalScore, b.Breakdown.TotalScore);
                break;

            case CandidateSortMode.SizeDescending:
                bool aKnownDesc = a.Ranked.Item.FileSizeBytes > 0;
                bool bKnownDesc = b.Ranked.Item.FileSizeBytes > 0;
                cmp = bKnownDesc.CompareTo(aKnownDesc);
                if (cmp == 0 && aKnownDesc)
                    cmp = b.Ranked.Item.FileSizeBytes.CompareTo(a.Ranked.Item.FileSizeBytes);
                if (cmp == 0) cmp = CompareDoubleDesc(a.Breakdown.TypePreferenceScore, b.Breakdown.TypePreferenceScore);
                if (cmp == 0) cmp = CompareDoubleDesc(a.Breakdown.TotalScore, b.Breakdown.TotalScore);
                break;

            case CandidateSortMode.CoverSimilarity:
                bool aHasVis = a.Ranked.VisualScore.HasValue;
                bool bHasVis = b.Ranked.VisualScore.HasValue;
                cmp = bHasVis.CompareTo(aHasVis);
                if (cmp == 0 && aHasVis)
                    cmp = b.Ranked.VisualScore!.Value.CompareTo(a.Ranked.VisualScore!.Value);
                if (cmp == 0) cmp = CompareDoubleDesc(a.Breakdown.TypePreferenceScore, b.Breakdown.TypePreferenceScore);
                if (cmp == 0) cmp = CompareDoubleDesc(a.Breakdown.TotalScore, b.Breakdown.TotalScore);
                break;
        }

        if (cmp != 0) return cmp;
        return CompareTieBreakers(a.Ranked, b.Ranked);
    }

    private const double AnimatedTotalScoreBonus = 0.03;
    private const float AnimatedVisualScoreBonus = 0.03f;

    private static bool QualifiesForAnimatedTieBreak(RankedCandidateResult r) =>
        r.IsAnimatedPreview && r.VisualScore is >= 0.70f && !r.HasTitleConflict;

    private static int CompareRecommended(CandidateEntry a, CandidateEntry b)
    {
        int cmp = b.Breakdown.InVisualCore.CompareTo(a.Breakdown.InVisualCore);
        if (cmp != 0) return cmp;

        if (a.Breakdown.InVisualCore)
        {
            double aTotal = a.Breakdown.TotalScore + (QualifiesForAnimatedTieBreak(a.Ranked) ? AnimatedTotalScoreBonus : 0.0);
            double bTotal = b.Breakdown.TotalScore + (QualifiesForAnimatedTieBreak(b.Ranked) ? AnimatedTotalScoreBonus : 0.0);
            cmp = CompareDoubleDesc(aTotal, bTotal);
            if (cmp != 0) return cmp;
        }
        else
        {
            float av = (a.Ranked.VisualScore ?? -1f) + (QualifiesForAnimatedTieBreak(a.Ranked) ? AnimatedVisualScoreBonus : 0f);
            float bv = (b.Ranked.VisualScore ?? -1f) + (QualifiesForAnimatedTieBreak(b.Ranked) ? AnimatedVisualScoreBonus : 0f);
            cmp = bv.CompareTo(av);
            if (cmp != 0) return cmp;
            double aTotal = a.Breakdown.TotalScore + (QualifiesForAnimatedTieBreak(a.Ranked) ? AnimatedTotalScoreBonus : 0.0);
            double bTotal = b.Breakdown.TotalScore + (QualifiesForAnimatedTieBreak(b.Ranked) ? AnimatedTotalScoreBonus : 0.0);
            cmp = CompareDoubleDesc(aTotal, bTotal);
            if (cmp != 0) return cmp;
        }

        return 0;
    }

    private static int CompareDoubleDesc(double a, double b)
    {
        double diff = b - a;
        if (Math.Abs(diff) <= ScoreTieEpsilon) return 0;
        return diff > 0 ? 1 : -1;
    }

    private static int CompareTieBreakers(RankedCandidateResult a, RankedCandidateResult b)
    {
        int cmp = b.IsCreatorMatched.CompareTo(a.IsCreatorMatched);
        if (cmp != 0) return cmp;

        cmp = b.CombinedScore.CompareTo(a.CombinedScore);
        if (cmp != 0) return cmp;

        float av = a.VisualScore ?? -1f;
        float bv = b.VisualScore ?? -1f;
        cmp = bv.CompareTo(av);
        if (cmp != 0) return cmp;

        cmp = b.Item.Subscriptions.CompareTo(a.Item.Subscriptions);
        if (cmp != 0) return cmp;

        return a.Item.Id.CompareTo(b.Item.Id);
    }

    private static CandidateRankReason[] BuildWinnerReasons(
        List<CandidateEntry> sorted,
        BilibiliCandidatePolicy policy,
        CandidateSortMode effectiveSort,
        float? vmax)
    {
        var winner = sorted[0];
        var reasons = new List<CandidateRankReason>(4);

        if (winner.IsTrustedDirectId)
        {
            reasons.Add(new CandidateRankReason(
                CandidateRankReasonKind.TrustedDirectId,
                UiText.Get("来自视频明确提供的工坊 ID")));
            return reasons.ToArray();
        }

        if (sorted.Count == 1)
        {
            reasons.Add(new CandidateRankReason(
                CandidateRankReasonKind.SoleEligible,
                UiText.Get("唯一符合当前筛选条件的候选")));
            return reasons.ToArray();
        }

        var runnerUp = sorted[1];

        if (effectiveSort == CandidateSortMode.CoverSimilarity)
        {
            if (winner.Ranked.VisualScore is { } vs)
            {
                int pct = Math.Clamp((int)MathF.Round(vs * 100f), 0, 100);
                reasons.Add(new CandidateRankReason(
                    CandidateRankReasonKind.HigherCoverSimilarity,
                    UiText.Format($"封面相似度最高（{pct}%）")));
            }
        }
        else if (effectiveSort == CandidateSortMode.Subscribers)
        {
            if (winner.HasKnownSubs)
            {
                string wSubs = BilibiliCompareViewModel.FormatCompactCount(winner.Ranked.Item.Subscriptions, hasCount: true);
                string rSubs = BilibiliCompareViewModel.FormatCompactCount(runnerUp.Ranked.Item.Subscriptions, hasCount: runnerUp.HasKnownSubs);
                reasons.Add(new CandidateRankReason(
                    CandidateRankReasonKind.HigherSubscribers,
                    UiText.Format($"订阅数最高（{wSubs}，次选 {rSubs}）")));
            }
        }
        else if (effectiveSort == CandidateSortMode.WilsonRating)
        {
            var voteSum = BilibiliCompareViewModel.FormatVoteSummary(
                winner.Ranked.Item.VotesUp,
                winner.Ranked.Item.VotesDown,
                winner.Ranked.Item.HasVoteCounts);
            if (voteSum.IsRated)
            {
                reasons.Add(new CandidateRankReason(
                    CandidateRankReasonKind.BetterRating,
                    UiText.Format($"好评表现更优（{voteSum.CompactText}）")));
            }
        }
        else if (effectiveSort == CandidateSortMode.SizeAscending)
        {
            if (winner.Ranked.Item.FileSizeBytes > 0)
            {
                string sizeStr = BilibiliCompareViewModel.FormatFileSize(winner.Ranked.Item.FileSizeBytes);
                reasons.Add(new CandidateRankReason(
                    CandidateRankReasonKind.SmallerSize,
                    UiText.Format($"体积最小（{sizeStr}）")));
            }
        }
        else if (effectiveSort == CandidateSortMode.SizeDescending)
        {
            if (winner.Ranked.Item.FileSizeBytes > 0)
            {
                string sizeStr = BilibiliCompareViewModel.FormatFileSize(winner.Ranked.Item.FileSizeBytes);
                reasons.Add(new CandidateRankReason(
                    CandidateRankReasonKind.LargerSize,
                    UiText.Format($"体积最大（{sizeStr}）")));
            }
        }
        else
        {
            // Recommended mode: explain visual core equivalence + deciding quality factors
            if (vmax.HasValue && winner.Ranked.VisualScore is { } wVis)
            {
                int diffPct = Math.Clamp((int)MathF.Round((vmax.Value - wVis) * 100f), 0, 100);
                if (diffPct >= 1)
                {
                    reasons.Add(new CandidateRankReason(
                        CandidateRankReasonKind.VisualCoreTie,
                        UiText.Format($"封面相近（相差 {diffPct}%）")));
                }
            }

            if (winner.Breakdown.TypePreferenceScore > runnerUp.Breakdown.TypePreferenceScore)
            {
                string typeLabel = BilibiliCompareViewModel.LocalizeWallpaperType(winner.NormalizedType);
                reasons.Add(new CandidateRankReason(
                    CandidateRankReasonKind.PreferredType,
                    UiText.Format($"符合偏好类型（{typeLabel}）")));
            }

            if (winner.Breakdown.ResolutionScore > runnerUp.Breakdown.ResolutionScore && winner.VerifiedResHeight is { } h)
            {
                string resLabel = FormatHeightLabel(h);
                reasons.Add(new CandidateRankReason(
                    CandidateRankReasonKind.HigherResolution,
                    UiText.Format($"分辨率更高（{resLabel}）")));
            }

            if (winner.Breakdown.SubscriberScore > runnerUp.Breakdown.SubscriberScore + 0.05 && winner.HasKnownSubs)
            {
                string wSubs = BilibiliCompareViewModel.FormatCompactCount(winner.Ranked.Item.Subscriptions, hasCount: true);
                string rSubs = BilibiliCompareViewModel.FormatCompactCount(runnerUp.Ranked.Item.Subscriptions, hasCount: runnerUp.HasKnownSubs);
                reasons.Add(new CandidateRankReason(
                    CandidateRankReasonKind.HigherSubscribers,
                    UiText.Format($"订阅数更高（{wSubs} vs {rSubs}）")));
            }

            if (winner.Breakdown.CustomizableScore > runnerUp.Breakdown.CustomizableScore)
            {
                reasons.Add(new CandidateRankReason(
                    CandidateRankReasonKind.CustomizableTrait,
                    UiText.Get("支持自定义选项")));
            }

            if (winner.Breakdown.RatingScore > runnerUp.Breakdown.RatingScore + 0.1)
            {
                var voteSum = BilibiliCompareViewModel.FormatVoteSummary(
                    winner.Ranked.Item.VotesUp,
                    winner.Ranked.Item.VotesDown,
                    winner.Ranked.Item.HasVoteCounts);
                if (voteSum.IsRated)
                {
                    reasons.Add(new CandidateRankReason(
                        CandidateRankReasonKind.BetterRating,
                        UiText.Format($"好评表现更优（{voteSum.CompactText}）")));
                }
            }

            if (policy.PreferCraftedScenes && winner.Breakdown.MicroScenePenalty + 0.05 < runnerUp.Breakdown.MicroScenePenalty)
            {
                reasons.Add(new CandidateRankReason(
                    CandidateRankReasonKind.CraftedScenePreference,
                    UiText.Get("优先完整制作的场景壁纸")));
            }
        }

        if (reasons.Count == 0)
        {
            if (winner.Ranked.IsCreatorMatched && !runnerUp.Ranked.IsCreatorMatched)
            {
                reasons.Add(new CandidateRankReason(
                    CandidateRankReasonKind.CreatorMatch,
                    UiText.Get("匹配原视频作者信息")));
            }
            else if (winner.Ranked.VisualScore is { } vs)
            {
                int pct = Math.Clamp((int)MathF.Round(vs * 100f), 0, 100);
                reasons.Add(new CandidateRankReason(
                    CandidateRankReasonKind.HigherCoverSimilarity,
                    UiText.Format($"封面相似度更高（{pct}%）")));
            }
        }

        return reasons.Take(3).ToArray();
    }

    internal static string FormatVisualPercentForGate(float visualScore, int minVisualPercent)
    {
        double pct = Math.Clamp(visualScore * 100.0, 0.0, 100.0);
        if (Math.Abs(pct - minVisualPercent) < 1.0)
            return $"{pct:0.0}%";
        return $"{(int)Math.Round(pct)}%";
    }

    internal static string FormatHeightLabel(int height) => height switch
    {
        >= 4320 => "8K",
        >= 2160 => "4K",
        >= 1440 => "2K",
        >= 1080 => "1080p",
        >= 720 => "720p",
        _ => $"{height}p"
    };

    private sealed class CandidateEntry(
        RankedCandidateResult ranked,
        string? normalizedType,
        int? verifiedResHeight,
        bool hasKnownSubs,
        bool isTrustedDirectId)
    {
        public RankedCandidateResult Ranked { get; } = ranked;
        public string? NormalizedType { get; } = normalizedType;
        public int? VerifiedResHeight { get; } = verifiedResHeight;
        public bool HasKnownSubs { get; } = hasKnownSubs;
        public bool IsTrustedDirectId { get; } = isTrustedDirectId;
        public CandidateScoreBreakdown Breakdown { get; set; }
    }
}
