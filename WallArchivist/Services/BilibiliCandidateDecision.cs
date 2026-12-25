namespace WallArchivist.Services;

internal enum CandidateActionKind
{
    Select,
    OverrideSoftLimit,
    BlockedHard
}

internal enum CoverBarState
{
    Eligible,
    BelowThreshold,
    Unverified,
    DirectId
}

internal sealed record CandidateDecision(
    ulong WorkshopId,
    CandidateActionKind Kind,
    CandidateExclusionReasonKind[] SoftReasons,
    CandidateExclusionReasonKind[] HardReasons,
    string PrimaryReasonText)
{
    public bool IsEligible => SoftReasons.Length == 0 && HardReasons.Length == 0;
    public bool CanSelectDirectly => Kind == CandidateActionKind.Select;
    public bool CanOverrideSoft => Kind == CandidateActionKind.OverrideSoftLimit;
    public bool IsHardBlocked => Kind == CandidateActionKind.BlockedHard;
}

internal readonly record struct CoverMetricDisplay(
    CoverBarState BarState,
    string Label,
    string ValueNumber,
    string ValueUnit,
    double FillFraction,
    bool ShowProgressBar,
    string Tooltip);

/// <summary>
/// Unified candidate action/override/cover-bar semantics shared across list cards, Inspector,
/// keyboard shortcuts, batch actions, and execution-time validation (Astra 3.3 &amp; 3.6 + Opus #437 #5).
/// </summary>
internal static class BilibiliCandidateDecision
{
    public static bool IsHardExclusion(CandidateExclusionReasonKind reason) => reason is
        CandidateExclusionReasonKind.AlreadyOwned
        or CandidateExclusionReasonKind.AlreadySubscribed
        or CandidateExclusionReasonKind.TitleConflict;

    public static CandidateDecision Evaluate(
        BilibiliHarvestItem item,
        RankedCandidateResult ranked,
        ExcludedCandidate? excludedInfo,
        IReadOnlySet<ulong>? ownedIds = null,
        IReadOnlySet<ulong>? subscribedIds = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(ranked);

        var ws = ranked.Item;
        if (ws.Id == 0)
            return new CandidateDecision(0, CandidateActionKind.BlockedHard, [], [], UiText.Get("无效工坊 ID"));

        bool bucketBlocked = item.Bucket is BilibiliHarvestBucket.IgnoredNonWallpaper
            or BilibiliHarvestBucket.SuspectedFakeCloudOnly;

        bool isOwned = ws.IsInstalledOnSteam
            || (ownedIds is not null && ownedIds.Contains(ws.Id))
            || item.AlreadyOwnedWorkshopIds.Contains(ws.Id);
        bool isSubscribed = !isOwned && (ws.IsSubscribedOnSteam
            || (subscribedIds is not null && subscribedIds.Contains(ws.Id)));

        var hard = new List<CandidateExclusionReasonKind>(2);
        var soft = new List<CandidateExclusionReasonKind>(4);
        string? primary = excludedInfo?.SummaryText;

        if (isOwned)
        {
            hard.Add(CandidateExclusionReasonKind.AlreadyOwned);
            primary = UiText.Get("已拥有");
        }
        else if (isSubscribed)
        {
            hard.Add(CandidateExclusionReasonKind.AlreadySubscribed);
            primary = UiText.Get("已订阅");
        }

        if (excludedInfo is not null)
        {
            for (int i = 0; i < excludedInfo.AllReasons.Length; i++)
            {
                var r = excludedInfo.AllReasons[i];
                if (IsHardExclusion(r))
                {
                    if (!hard.Contains(r)) hard.Add(r);
                }
                else
                {
                    if (!soft.Contains(r)) soft.Add(r);
                }
            }
        }
        else if (ranked.HasTitleConflict && !hard.Contains(CandidateExclusionReasonKind.TitleConflict))
        {
            hard.Add(CandidateExclusionReasonKind.TitleConflict);
            primary ??= UiText.Get("标题不符");
        }

        if (bucketBlocked)
        {
            string blockedLabel = item.Bucket == BilibiliHarvestBucket.SuspectedFakeCloudOnly
                ? UiText.Get("仅网盘链接，无法订阅")
                : UiText.Get("已忽略");
            return new CandidateDecision(ws.Id, CandidateActionKind.BlockedHard, soft.ToArray(), hard.ToArray(), blockedLabel);
        }

        if (hard.Count > 0)
            return new CandidateDecision(ws.Id, CandidateActionKind.BlockedHard, soft.ToArray(), hard.ToArray(), primary ?? UiText.Get("不可订阅"));

        if (soft.Count > 0)
            return new CandidateDecision(ws.Id, CandidateActionKind.OverrideSoftLimit, soft.ToArray(), [], primary ?? UiText.Get("不符合筛选条件"));

        return new CandidateDecision(ws.Id, CandidateActionKind.Select, [], [], "");
    }

    public static bool AreAllReasonsCoveredByOverride(
        IReadOnlyList<CandidateExclusionReasonKind> currentReasons,
        IReadOnlyCollection<CandidateExclusionReasonKind>? grantedSoftOverrides)
    {
        if (currentReasons.Count == 0)
            return true;
        if (grantedSoftOverrides is null || grantedSoftOverrides.Count == 0)
            return false;

        for (int i = 0; i < currentReasons.Count; i++)
        {
            var r = currentReasons[i];
            if (IsHardExclusion(r))
                return false;
            if (!grantedSoftOverrides.Contains(r))
                return false;
        }
        return true;
    }

    public static string FormatOverrideStatusText(IReadOnlyCollection<CandidateExclusionReasonKind>? softReasons)
    {
        if (softReasons is null || softReasons.Count == 0)
            return UiText.Get("已手选");

        bool cover = softReasons.Any(r => r is CandidateExclusionReasonKind.BelowMinVisual or CandidateExclusionReasonKind.UnverifiedCover);
        bool size = softReasons.Any(r => r is CandidateExclusionReasonKind.BelowMinSize or CandidateExclusionReasonKind.AboveMaxSize or CandidateExclusionReasonKind.UnknownSize);
        bool type = softReasons.Any(r => r is CandidateExclusionReasonKind.TypeNotAllowed or CandidateExclusionReasonKind.UnknownType);
        bool res = softReasons.Any(r => r is CandidateExclusionReasonKind.BelowMinResolution or CandidateExclusionReasonKind.UnknownResolution);
        bool subs = softReasons.Any(r => r is CandidateExclusionReasonKind.BelowMinSubscribers or CandidateExclusionReasonKind.UnknownSubscribers);

        int categories = (cover ? 1 : 0) + (size ? 1 : 0) + (type ? 1 : 0) + (res ? 1 : 0) + (subs ? 1 : 0);
        if (categories == 1)
        {
            if (cover) return UiText.Get("已手动选择（低于相似度）");
            if (size) return UiText.Get("已手动选择（超出体积限制）");
            if (type) return UiText.Get("已手动选择（非筛选类型）");
            if (res) return UiText.Get("已手动选择（低于分辨率）");
            if (subs) return UiText.Get("已手动选择（低于订阅数）");
        }
        return UiText.Get("已手动选择（忽略筛选）");
    }

    /// <summary>
    /// Unified cover similarity bar semantics (Astra 3.6 + Opus #437 #1):
    /// - Threshold text moves into label ("封面 · 需 60%") so the 96 DIP metric column never wraps.
    /// - Direct ID match without visual score shows NO fake full progress bar.
    /// - Eligible visual score shows green 3 DIP bar; below threshold shows amber 3 DIP bar.
    /// - Unverified cover shows NO bar and secondary text.
    /// </summary>
    public static CoverMetricDisplay FormatCoverMetric(
        RankedCandidateResult ranked,
        int minVisualPercent,
        CandidateMatchOrigin origin)
    {
        bool isTrustedDirect = origin == CandidateMatchOrigin.TrustedDirectId && !ranked.HasTitleConflict;
        string coverLabel = UiText.Get("封面");

        if (isTrustedDirect && !ranked.VisualScore.HasValue)
        {
            return new CoverMetricDisplay(
                CoverBarState.DirectId,
                coverLabel,
                UiText.Get("工坊直链"),
                "",
                0.0,
                ShowProgressBar: false,
                Tooltip: UiText.Get("来自视频明确提供的工坊 ID（未计算封面相似度）"));
        }

        if (!ranked.VisualScore.HasValue)
        {
            return new CoverMetricDisplay(
                CoverBarState.Unverified,
                coverLabel,
                UiText.Get("未验证"),
                "",
                0.0,
                ShowProgressBar: false,
                Tooltip: UiText.Get("尚未计算封面相似度"));
        }

        float score = Math.Clamp(ranked.VisualScore.Value, 0f, 1f);
        bool belowGate = !isTrustedDirect
            && minVisualPercent > 0
            && score + 1e-6f < minVisualPercent / 100f;

        string pctText = BilibiliCandidateRanker.FormatVisualPercentForGate(score, minVisualPercent);
        string numOnly = pctText.EndsWith('%') ? pctText[..^1] : pctText;
        string unit = pctText.EndsWith('%') ? "%" : "";

        if (belowGate)
        {
            string label = UiText.Format($"封面 · 需 {minVisualPercent}%");
            string tip = UiText.Format($"封面相似度 {pctText}，低于当前 {minVisualPercent}% 的要求");
            if (ranked.IsCreatorMatched)
                tip += "\n" + UiText.Get("作者吻合");
            return new CoverMetricDisplay(
                CoverBarState.BelowThreshold,
                label,
                numOnly,
                unit,
                score,
                ShowProgressBar: true,
                Tooltip: tip);
        }

        string okTip = isTrustedDirect
            ? UiText.Format($"工坊直链 · 封面相似度 {pctText}")
            : UiText.Format($"封面相似度 {pctText}");
        if (ranked.IsCreatorMatched)
            okTip += "\n" + UiText.Get("作者吻合");
        if (ranked.HasTitleConflict)
            okTip += "\n" + UiText.Get("标题不符");

        return new CoverMetricDisplay(
            ranked.HasTitleConflict ? CoverBarState.BelowThreshold : CoverBarState.Eligible,
            coverLabel,
            numOnly,
            unit,
            score,
            ShowProgressBar: true,
            Tooltip: okTip);
    }
}
