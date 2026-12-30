using System.Globalization;

namespace WallArchivist.Services;

internal enum SizeHighlightMode
{
    None,
    PreferLargerSmallGap,
    PreferSmallerLargeGap
}

internal readonly record struct FormattedMetricValue(
    string Number,
    string Unit,
    string FullText,
    string Tooltip,
    bool IsHighlighted);

internal readonly record struct MetricVoteDisplay(
    bool ShowRow,
    bool IsRated,
    string Number,
    string Unit,
    string Tooltip);

/// <summary>
/// Pure group-level metric highlight calculator over the ENTIRE candidate pool of a video
/// (never page-local so paging never flips highlights). Zero arrow/star symbols — highlights use
/// accent color + SemiBold with clear explanatory ToolTips (no unverified quality claims).
/// </summary>
internal sealed record GroupMetricHighlights(
    IReadOnlySet<ulong> BestSubscriptionIds,
    IReadOnlySet<ulong> BestApprovalIds,
    IReadOnlySet<ulong> BestVisualIds,
    IReadOnlySet<ulong> BestSizeIds,
    SizeHighlightMode SizeMode,
    ulong MinSizeBytes,
    ulong MaxSizeBytes,
    bool HasAnyVotes)
{
    public const long SmallGapMaxDiffBytes = 2L * 1024 * 1024;
    public const uint SmallGapDefaultPercent = 15;
    public const uint SmallGapSmallFilePercent = 20;

    private const float VisualTieEpsilon = 1e-5f;

    public static GroupMetricHighlights Empty { get; } = new(
        new HashSet<ulong>(),
        new HashSet<ulong>(),
        new HashSet<ulong>(),
        new HashSet<ulong>(),
        SizeHighlightMode.None,
        0,
        0,
        false);

    public bool IsBestSubscriptions(ulong workshopId) => BestSubscriptionIds.Contains(workshopId);
    public bool IsBestApproval(ulong workshopId) => BestApprovalIds.Contains(workshopId);
    public bool IsBestVisual(ulong workshopId) => BestVisualIds.Contains(workshopId);
    public bool IsBestSize(ulong workshopId) => BestSizeIds.Contains(workshopId);

    public string GetSizeTooltip(ulong workshopId, ulong fileSizeBytes)
    {
        if (fileSizeBytes == 0)
            return UiText.Get("体积未知");
        string sizeStr = MetricFormat.Size(fileSizeBytes).FullText;
        if (!BestSizeIds.Contains(workshopId) || SizeMode == SizeHighlightMode.None || MaxSizeBytes <= MinSizeBytes)
            return sizeStr;

        ulong diff = MaxSizeBytes - MinSizeBytes;
        string diffStr = MetricFormat.Size(diff).FullText;
        return SizeMode == SizeHighlightMode.PreferLargerSmallGap
            ? UiText.Format($"体积接近，按偏好选较大版本（多占 {diffStr}）")
            : UiText.Format($"本组最小，节省 {diffStr}");
    }

    public static bool IsSmallSizeGap(ulong minBytes, ulong maxBytes)
    {
        if (minBytes == 0 || maxBytes <= minBytes)
            return false;
        ulong diff = maxBytes - minBytes;
        if ((UInt128)diff * 100 <= (UInt128)minBytes * SmallGapDefaultPercent)
            return true;
        return diff <= SmallGapMaxDiffBytes
            && (UInt128)diff * 100 <= (UInt128)minBytes * SmallGapSmallFilePercent;
    }

    public static GroupMetricHighlights Compute(IReadOnlyList<RankedCandidateResult> candidates)
    {
        if (candidates is null || candidates.Count == 0)
            return Empty;

        var bestSubs = ComputeBestSubscriptions(candidates);
        var (bestApproval, hasAnyVotes) = ComputeBestApproval(candidates);
        var bestVisual = ComputeBestVisual(candidates);
        var (bestSize, sizeMode, minSize, maxSize) = ComputeBestSize(candidates);

        return new GroupMetricHighlights(
            bestSubs,
            bestApproval,
            bestVisual,
            bestSize,
            sizeMode,
            minSize,
            maxSize,
            hasAnyVotes);
    }

    private static HashSet<ulong> ComputeBestSubscriptions(IReadOnlyList<RankedCandidateResult> candidates)
    {
        bool hasAny = false;
        ulong min = 0;
        ulong max = 0;

        for (int i = 0; i < candidates.Count; i++)
        {
            var ws = candidates[i].Item;
            if (ws.Id == 0 || !BilibiliCandidateRanker.HasKnownSubscribers(ws))
                continue;
            if (!hasAny)
            {
                min = max = ws.Subscriptions;
                hasAny = true;
            }
            else
            {
                if (ws.Subscriptions < min) min = ws.Subscriptions;
                if (ws.Subscriptions > max) max = ws.Subscriptions;
            }
        }

        var result = new HashSet<ulong>();
        if (!hasAny || min == max)
            return result;

        for (int i = 0; i < candidates.Count; i++)
        {
            var ws = candidates[i].Item;
            if (ws.Id != 0 && BilibiliCandidateRanker.HasKnownSubscribers(ws) && ws.Subscriptions == max)
                result.Add(ws.Id);
        }
        return result;
    }

    private static (HashSet<ulong> BestIds, bool HasAnyVotes) ComputeBestApproval(IReadOnlyList<RankedCandidateResult> candidates)
    {
        bool hasAnyVotes = false;
        bool hasAnyRated = false;
        uint minUp = 0;
        ulong minTotal = 1;
        uint maxUp = 0;
        ulong maxTotal = 1;

        for (int i = 0; i < candidates.Count; i++)
        {
            var ws = candidates[i].Item;
            if (ws.Id == 0) continue;
            ulong total = (ulong)ws.VotesUp + ws.VotesDown;
            if (ws.HasVoteCounts == true || total > 0)
                hasAnyVotes = true;
            if (ws.HasVoteCounts == false || total == 0)
                continue;

            if (!hasAnyRated)
            {
                minUp = maxUp = ws.VotesUp;
                minTotal = maxTotal = total;
                hasAnyRated = true;
            }
            else
            {
                if (CompareRatio(ws.VotesUp, total, minUp, minTotal) < 0)
                {
                    minUp = ws.VotesUp;
                    minTotal = total;
                }
                if (CompareRatio(ws.VotesUp, total, maxUp, maxTotal) > 0)
                {
                    maxUp = ws.VotesUp;
                    maxTotal = total;
                }
            }
        }

        var result = new HashSet<ulong>();
        if (!hasAnyRated || CompareRatio(minUp, minTotal, maxUp, maxTotal) == 0)
            return (result, hasAnyVotes);

        for (int i = 0; i < candidates.Count; i++)
        {
            var ws = candidates[i].Item;
            if (ws.Id == 0 || ws.HasVoteCounts == false) continue;
            ulong total = (ulong)ws.VotesUp + ws.VotesDown;
            if (total == 0) continue;
            if (CompareRatio(ws.VotesUp, total, maxUp, maxTotal) == 0)
                result.Add(ws.Id);
        }
        return (result, hasAnyVotes);
    }

    private static int CompareRatio(uint upA, ulong totalA, uint upB, ulong totalB)
    {
        UInt128 lhs = (UInt128)upA * totalB;
        UInt128 rhs = (UInt128)upB * totalA;
        return lhs.CompareTo(rhs);
    }

    private static HashSet<ulong> ComputeBestVisual(IReadOnlyList<RankedCandidateResult> candidates)
    {
        bool hasAny = false;
        float min = 0f;
        float max = 0f;

        for (int i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            if (c.Item.Id == 0 || !c.VisualScore.HasValue)
                continue;
            float v = Math.Clamp(c.VisualScore.Value, 0f, 1f);
            if (!hasAny)
            {
                min = max = v;
                hasAny = true;
            }
            else
            {
                if (v < min) min = v;
                if (v > max) max = v;
            }
        }

        var result = new HashSet<ulong>();
        if (!hasAny || max - min <= VisualTieEpsilon)
            return result;

        for (int i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            if (c.Item.Id == 0 || !c.VisualScore.HasValue) continue;
            float v = Math.Clamp(c.VisualScore.Value, 0f, 1f);
            if (max - v <= VisualTieEpsilon)
                result.Add(c.Item.Id);
        }
        return result;
    }

    private static (HashSet<ulong> BestIds, SizeHighlightMode Mode, ulong MinBytes, ulong MaxBytes) ComputeBestSize(
        IReadOnlyList<RankedCandidateResult> candidates)
    {
        bool hasAny = false;
        ulong min = 0;
        ulong max = 0;

        for (int i = 0; i < candidates.Count; i++)
        {
            var ws = candidates[i].Item;
            if (ws.Id == 0 || ws.FileSizeBytes <= 0)
                continue;
            ulong b = (ulong)ws.FileSizeBytes;
            if (!hasAny)
            {
                min = max = b;
                hasAny = true;
            }
            else
            {
                if (b < min) min = b;
                if (b > max) max = b;
            }
        }

        var result = new HashSet<ulong>();
        if (!hasAny || min == max)
            return (result, SizeHighlightMode.None, min, max);

        string minFormatted = MetricFormat.Size(min).FullText;
        string maxFormatted = MetricFormat.Size(max).FullText;
        if (string.Equals(minFormatted, maxFormatted, StringComparison.Ordinal))
            return (result, SizeHighlightMode.None, min, max);

        bool smallGap = IsSmallSizeGap(min, max);
        var mode = smallGap ? SizeHighlightMode.PreferLargerSmallGap : SizeHighlightMode.PreferSmallerLargeGap;
        string targetFormatted = smallGap ? maxFormatted : minFormatted;

        for (int i = 0; i < candidates.Count; i++)
        {
            var ws = candidates[i].Item;
            if (ws.Id != 0 && ws.FileSizeBytes > 0
                && string.Equals(MetricFormat.Size((ulong)ws.FileSizeBytes).FullText, targetFormatted, StringComparison.Ordinal))
            {
                result.Add(ws.Id);
            }
        }
        return (result, mode, min, max);
    }

    public static (string Number, string Unit) FormatSizeSplit(long bytes) =>
        bytes <= 0 ? ("—", "") : FormatSizeSplit((ulong)bytes);

    public static (string Number, string Unit) FormatSizeSplit(ulong bytes)
    {
        if (bytes == 0)
            return ("—", "");
        if (bytes >= 1024UL * 1024 * 1024)
            return ((bytes / (1024.0 * 1024.0 * 1024.0)).ToString("0.0", CultureInfo.InvariantCulture).TrimEnd('0').TrimEnd('.'), " GB");
        if (bytes >= 1024UL * 1024)
        {
            double mb = bytes / (1024.0 * 1024.0);
            string num = mb >= 100 ? mb.ToString("0.#", CultureInfo.InvariantCulture) : mb.ToString("0.0", CultureInfo.InvariantCulture);
            if (num.EndsWith(".0", StringComparison.Ordinal))
                num = num[..^2];
            return (num, " MB");
        }
        return (Math.Max(1UL, bytes / 1024UL).ToString("N0", CultureInfo.InvariantCulture), " KB");
    }

    /// <summary>
    /// Formats the compact approval cell for the 96 DIP metric column per Astra 3.5:
    /// - Entire group has no reliable votes -> ShowRow = false (eliminates wall of "暂无评价")
    /// - Candidate missing votes while others have votes -> "—"
    /// - Confirmed 0 votes -> "0 票"
    /// - 1-4 votes -> "{up}/{total} 好评" (Number="3/4", Unit=" 好评")
    /// - >=5 votes -> "{pct}%" (ToolTip includes exact vote count &amp; percentage)
    /// </summary>
    public static MetricVoteDisplay FormatMetricVote(
        uint votesUp,
        uint votesDown,
        bool? hasVoteCounts,
        bool groupHasAnyVotes,
        bool? englishOverride = null)
    {
        if (!groupHasAnyVotes)
            return new MetricVoteDisplay(false, false, "", "", "");

        bool en = englishOverride ?? UiText.IsEnglish;
        ulong total = (ulong)votesUp + votesDown;
        if (hasVoteCounts == false || (hasVoteCounts is null && total == 0))
        {
            string missingTip = en ? "No vote count fetched yet" : UiText.Get("暂未获取评价票数");
            return new MetricVoteDisplay(true, false, "—", "", missingTip);
        }

        if (total == 0)
        {
            string unit = en ? " votes" : " 票";
            string tip = en ? "0 votes yet" : UiText.Get("暂无评价票数");
            return new MetricVoteDisplay(true, false, "0", unit, tip);
        }

        int pct = Math.Clamp((int)Math.Round(votesUp * 100.0 / total), 0, 100);
        if (total < 5)
        {
            string unit = en ? " pos" : " 好评";
            string tip = en
                ? $"{votesUp}/{total} positive ({pct}%, small sample)"
                : UiText.Format($"{votesUp}/{total} 好评（样本较少）");
            return new MetricVoteDisplay(true, true, $"{votesUp}/{total}", unit, tip);
        }

        string fullTip = en
            ? $"{pct}% positive ({total:N0} votes)"
            : UiText.Format($"{pct}% 好评（共 {total:N0} 票）");
        return new MetricVoteDisplay(true, true, $"{pct}", "%", fullTip);
    }
}
