using System.Globalization;

namespace WallArchivist.Services;

/// <summary>
/// Split numeric value + secondary unit for Tabular card metric slots so WinUI views
/// render <see cref="Number"/> in Primary/Best ink and <see cref="UnitRunText"/> in Secondary ink
/// without dot-joining or bare unlabeled numbers.
/// </summary>
internal readonly record struct MetricParts(
    string Number,
    string Unit,
    string Tooltip = "")
{
    public static MetricParts Empty { get; } = new("", "", "");

    public bool HasValue => !string.IsNullOrEmpty(Number);

    public string FullText => string.IsNullOrEmpty(Number)
        ? ""
        : string.IsNullOrEmpty(Unit) ? Number : $"{Number} {Unit}";

    /// <summary>Leading-space unit suffix ready for a secondary-ink Run right after <see cref="Number"/>.</summary>
    public string UnitRunText => string.IsNullOrEmpty(Unit) ? "" : " " + Unit;
}

internal enum RatingInkTone
{
    None = 0,
    Mature = 1,
    Adult = 2
}

/// <summary>
/// Inline non-G rating token for card identity lines (no box; G/Safe/Unknown hidden).
/// </summary>
internal readonly record struct RatingTokenParts(string Label, RatingInkTone Tone)
{
    public static RatingTokenParts Empty { get; } = new("", RatingInkTone.None);

    public bool HasValue => Tone != RatingInkTone.None && !string.IsNullOrEmpty(Label);
}

internal enum SizeComparisonPolicy
{
    PreferSmaller = 0,
    PreferLarger = 1,
    AdaptiveSmallGap = 2
}

/// <summary>
/// Pure-C# comparable snapshot of one card/item for group-best highlighting across
/// Bilibili (Compilations, Single-Video, Version Flyout), Workshop, SimilarWallpapers,
/// and RandomPickDeck.
/// </summary>
internal readonly record struct MetricComparisonItem(
    string Key,
    ulong? Subscriptions = null,
    ulong? FileSizeBytes = null,
    uint VotesUp = 0,
    uint VotesDown = 0,
    bool HasVoteCounts = false,
    float? VisualScore = null);

/// <summary>
/// App-wide Opus-locked comparative metric formatter:
/// - Subs: &lt;10,000 -&gt; "2,455", &gt;=10,000 -&gt; "3.6万" (ZH) / "36K" (EN) + explicit unit ("订阅"/"subs").
/// - Size: always 1 decimal under 1 GB ("7.0 MB", "111.2 MB"), 2 decimals at &gt;=1 GB ("1.24 GB"). Never bare "7M".
/// - Approval: honesty gate of &gt;=10 votes; below 10 votes the card face stays empty while Tooltip still exposes "+up / -down".
/// - Rating: inline non-G ink token only (G/Everyone hidden).
/// </summary>
internal static class MetricFormat
{
    public const ulong MinApprovalVotes = 10;

    private const ulong OneKb = 1024UL;
    private const ulong OneMb = 1024UL * 1024UL;
    private const ulong OneGb = 1024UL * 1024UL * 1024UL;
    private const ulong OneTb = 1024UL * 1024UL * 1024UL * 1024UL;

    public static string SubsNumber(ulong count, bool? hasCount = null, bool? englishOverride = null)
    {
        if (hasCount == false || (hasCount is null && count == 0))
            return "";

        bool en = englishOverride ?? UiText.IsEnglish;
        if (count < 10_000UL)
            return count.ToString("N0", CultureInfo.InvariantCulture);

        if (en)
        {
            if (count >= 999_950_000UL)
                return FormatCompactDecimal(count / 1_000_000_000.0) + "B";
            if (count >= 999_950UL)
                return FormatCompactDecimal(count / 1_000_000.0) + "M";
            return FormatCompactDecimal(count / 1_000.0) + "K";
        }

        if (count >= 99_999_500UL)
            return FormatCompactDecimal(count / 100_000_000.0) + "亿";
        return FormatCompactDecimal(count / 10_000.0) + "万";
    }

    public static MetricParts Subs(ulong count, bool? hasCount = null, bool? englishOverride = null)
    {
        string num = SubsNumber(count, hasCount, englishOverride);
        if (string.IsNullOrEmpty(num))
            return MetricParts.Empty;

        bool en = englishOverride ?? UiText.IsEnglish;
        string unit = en ? "subs" : "订阅";
        string tip = $"{count.ToString("N0", CultureInfo.InvariantCulture)} {unit}";
        return new MetricParts(num, unit, tip);
    }

    public static MetricParts Size(long bytes) =>
        bytes <= 0 ? MetricParts.Empty : Size((ulong)bytes);

    public static MetricParts Size(ulong bytes)
    {
        if (bytes == 0)
            return MetricParts.Empty;

        if (bytes < OneMb)
        {
            ulong kb = Math.Max(1UL, (ulong)Math.Round(bytes / (double)OneKb, MidpointRounding.AwayFromZero));
            if (kb >= 1024UL)
                return new MetricParts("1.0", "MB");
            return new MetricParts(kb.ToString("N0", CultureInfo.InvariantCulture), "KB");
        }

        if (bytes < OneGb)
        {
            double mb = bytes / (double)OneMb;
            if (mb >= 1023.95)
                return new MetricParts("1.00", "GB");
            return new MetricParts(mb.ToString("0.0", CultureInfo.InvariantCulture), "MB");
        }

        if (bytes < OneTb)
        {
            double gb = bytes / (double)OneGb;
            if (gb >= 1023.995)
                return new MetricParts("1.00", "TB");
            return new MetricParts(gb.ToString("0.00", CultureInfo.InvariantCulture), "GB");
        }

        double tb = bytes / (double)OneTb;
        return new MetricParts(tb.ToString("0.00", CultureInfo.InvariantCulture), "TB");
    }

    /// <summary>
    /// Formats Steam Workshop approval with the locked &gt;=10 vote honesty gate.
    /// When &lt;10 votes, returns an empty card face (<see cref="MetricParts.HasValue"/> == false)
    /// while preserving "+up / -down" in <see cref="MetricParts.Tooltip"/> when total &gt; 0.
    /// </summary>
    public static MetricParts Approval(
        uint votesUp,
        uint votesDown,
        bool? hasVoteCounts = null,
        bool? englishOverride = null)
    {
        ulong total = (ulong)votesUp + votesDown;
        if (hasVoteCounts == false || total == 0)
            return MetricParts.Empty;

        if (total < MinApprovalVotes)
        {
            string smallTip = $"+{votesUp.ToString("N0", CultureInfo.InvariantCulture)} / -{votesDown.ToString("N0", CultureInfo.InvariantCulture)}";
            return new MetricParts("", "", smallTip);
        }

        int pct = Math.Clamp((int)Math.Round(votesUp * 100.0 / total, MidpointRounding.AwayFromZero), 0, 100);
        bool en = englishOverride ?? UiText.IsEnglish;
        string unit = en ? "positive" : "好评";
        string tooltip = englishOverride is null
            ? UiText.Format($"{pct}% 好评（+{votesUp:N0} / -{votesDown:N0}）")
            : en
                ? $"{pct}% positive (+{votesUp.ToString("N0", CultureInfo.InvariantCulture)} / -{votesDown.ToString("N0", CultureInfo.InvariantCulture)})"
                : $"{pct}% 好评（+{votesUp.ToString("N0", CultureInfo.InvariantCulture)} / -{votesDown.ToString("N0", CultureInfo.InvariantCulture)}）";
        return new MetricParts($"{pct}%", unit, tooltip);
    }

    public static RatingTokenParts RatingToken(ArchiveRating rating, RatingLabelMode? modeOverride = null)
    {
        var mode = modeOverride ?? RatingLabels.Mode;
        return rating switch
        {
            ArchiveRating.Mild => new RatingTokenParts(RatingLabels.Badge(rating, mode), RatingInkTone.Mature),
            ArchiveRating.Nsfw or ArchiveRating.Adult => new RatingTokenParts(RatingLabels.Badge(rating, mode), RatingInkTone.Adult),
            _ => RatingTokenParts.Empty
        };
    }

    public static RatingTokenParts WorkshopRatingToken(WallpaperContentRating rating) => rating switch
    {
        WallpaperContentRating.Questionable => new RatingTokenParts(RatingLabels.WorkshopBadge(rating), RatingInkTone.Mature),
        WallpaperContentRating.Mature => new RatingTokenParts(RatingLabels.WorkshopBadge(rating), RatingInkTone.Adult),
        _ => RatingTokenParts.Empty
    };

    private static string FormatCompactDecimal(double value) =>
        value.ToString("0.#", CultureInfo.InvariantCulture);
}

/// <summary>
/// Pure-C# group-best metric highlight evaluator usable across Bilibili Compilations,
/// Single-Video candidates, Version Flyout, Workshop, SimilarWallpapers, and RandomPickDeck.
/// Enforces: &gt;=2 distinct known values to highlight (full-group ties produce 0 highlights),
/// &gt;=10 vote honesty gate on approval winners, and exact Opus tooltip copy.
/// </summary>
internal sealed record MetricComparisonGroup(
    IReadOnlySet<string> BestSubscriptionKeys,
    IReadOnlySet<string> BestApprovalKeys,
    IReadOnlySet<string> BestSizeKeys,
    IReadOnlySet<string> BestVisualKeys,
    SizeHighlightMode SizeMode,
    ulong MinSizeBytes,
    ulong MaxSizeBytes)
{
    private const float VisualTieEpsilon = 1e-5f;

    public static MetricComparisonGroup Empty { get; } = new(
        new HashSet<string>(StringComparer.Ordinal),
        new HashSet<string>(StringComparer.Ordinal),
        new HashSet<string>(StringComparer.Ordinal),
        new HashSet<string>(StringComparer.Ordinal),
        SizeHighlightMode.None,
        0,
        0);

    public bool IsBestSubscriptions(string? key) => !string.IsNullOrEmpty(key) && BestSubscriptionKeys.Contains(key);
    public bool IsBestApproval(string? key) => !string.IsNullOrEmpty(key) && BestApprovalKeys.Contains(key);
    public bool IsBestSize(string? key) => !string.IsNullOrEmpty(key) && BestSizeKeys.Contains(key);
    public bool IsBestVisual(string? key) => !string.IsNullOrEmpty(key) && BestVisualKeys.Contains(key);

    public string GetSubscriptionTooltip(string? key, ulong subscriptions, bool? hasCount = null, bool? englishOverride = null)
    {
        if (IsBestSubscriptions(key))
        {
            if (englishOverride is { } en)
                return en ? "Most subscribed in this group" : "本组订阅最多";
            return UiText.Get("本组订阅最多");
        }
        return MetricFormat.Subs(subscriptions, hasCount, englishOverride).Tooltip;
    }

    public string GetApprovalTooltip(
        string? key,
        uint votesUp,
        uint votesDown,
        bool? hasVoteCounts = null,
        bool? englishOverride = null)
    {
        var baseTip = MetricFormat.Approval(votesUp, votesDown, hasVoteCounts, englishOverride).Tooltip;
        if (!IsBestApproval(key))
            return baseTip;

        string bestLabel = englishOverride is { } en
            ? (en ? "Highest positive rate in group" : "本组好评率最高")
            : UiText.Get("本组好评率最高");
        return string.IsNullOrEmpty(baseTip) ? bestLabel : $"{bestLabel} · {baseTip}";
    }

    public string GetSizeTooltip(string? key, ulong fileSizeBytes, bool? englishOverride = null)
    {
        if (fileSizeBytes == 0)
            return "";

        string sizeText = MetricFormat.Size(fileSizeBytes).FullText;
        if (!IsBestSize(key) || SizeMode == SizeHighlightMode.None || MaxSizeBytes <= MinSizeBytes)
            return sizeText;

        string diffStr = MetricFormat.Size(MaxSizeBytes - MinSizeBytes).FullText;
        if (SizeMode == SizeHighlightMode.PreferLargerSmallGap)
        {
            if (englishOverride is { } en)
                return en
                    ? $"Close size — larger variant preferred (+{diffStr})"
                    : $"体积接近，按偏好选较大版本（多占 {diffStr}）";
            return UiText.Format($"体积接近，按偏好选较大版本（多占 {diffStr}）");
        }

        if (englishOverride is { } enSmall)
            return enSmall
                ? $"Smallest in group, saves {diffStr}"
                : $"本组最小，节省 {diffStr}";
        return UiText.Format($"本组最小，节省 {diffStr}");
    }

    public static MetricComparisonGroup Compute(
        IReadOnlyList<MetricComparisonItem>? items,
        SizeComparisonPolicy sizePolicy = SizeComparisonPolicy.PreferSmaller)
    {
        if (items is null || items.Count < 2)
            return Empty;

        var bestSubs = ComputeBestSubscriptions(items);
        var bestApproval = ComputeBestApproval(items);
        var (bestSize, sizeMode, minSize, maxSize) = ComputeBestSize(items, sizePolicy);
        var bestVisual = ComputeBestVisual(items);

        return new MetricComparisonGroup(
            bestSubs,
            bestApproval,
            bestSize,
            bestVisual,
            sizeMode,
            minSize,
            maxSize);
    }

    public static MetricComparisonGroup ComputeFromCandidates(
        IReadOnlyList<RankedCandidateResult>? candidates,
        SizeComparisonPolicy sizePolicy = SizeComparisonPolicy.PreferSmaller)
    {
        if (candidates is null || candidates.Count < 2)
            return Empty;

        var items = new MetricComparisonItem[candidates.Count];
        for (int i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            var ws = c.Item;
            items[i] = new MetricComparisonItem(
                Key: ws.Id > 0 ? ws.Id.ToString(CultureInfo.InvariantCulture) : "",
                Subscriptions: BilibiliCandidateRanker.HasKnownSubscribers(ws) ? ws.Subscriptions : null,
                FileSizeBytes: ws.FileSizeBytes > 0 ? (ulong)ws.FileSizeBytes : null,
                VotesUp: ws.VotesUp,
                VotesDown: ws.VotesDown,
                HasVoteCounts: ws.HasVoteCounts ?? ((ulong)ws.VotesUp + ws.VotesDown > 0),
                VisualScore: c.VisualScore);
        }
        return Compute(items, sizePolicy);
    }

    private static HashSet<string> ComputeBestSubscriptions(IReadOnlyList<MetricComparisonItem> items)
    {
        bool hasAny = false;
        ulong min = 0;
        ulong max = 0;

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (string.IsNullOrEmpty(item.Key) || !item.Subscriptions.HasValue)
                continue;
            ulong s = item.Subscriptions.Value;
            if (!hasAny)
            {
                min = max = s;
                hasAny = true;
            }
            else
            {
                if (s < min) min = s;
                if (s > max) max = s;
            }
        }

        var result = new HashSet<string>(StringComparer.Ordinal);
        if (!hasAny || min == max)
            return result;

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (!string.IsNullOrEmpty(item.Key) && item.Subscriptions == max)
                result.Add(item.Key);
        }
        return result;
    }

    private static HashSet<string> ComputeBestApproval(IReadOnlyList<MetricComparisonItem> items)
    {
        bool hasAny = false;
        uint minUp = 0;
        ulong minTotal = 1;
        uint maxUp = 0;
        ulong maxTotal = 1;

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (string.IsNullOrEmpty(item.Key) || !item.HasVoteCounts)
                continue;
            ulong total = (ulong)item.VotesUp + item.VotesDown;
            if (total < MetricFormat.MinApprovalVotes)
                continue;

            if (!hasAny)
            {
                minUp = maxUp = item.VotesUp;
                minTotal = maxTotal = total;
                hasAny = true;
            }
            else
            {
                if (CompareRatio(item.VotesUp, total, minUp, minTotal) < 0)
                {
                    minUp = item.VotesUp;
                    minTotal = total;
                }
                if (CompareRatio(item.VotesUp, total, maxUp, maxTotal) > 0)
                {
                    maxUp = item.VotesUp;
                    maxTotal = total;
                }
            }
        }

        var result = new HashSet<string>(StringComparer.Ordinal);
        if (!hasAny || CompareRatio(minUp, minTotal, maxUp, maxTotal) == 0)
            return result;

        int minPct = FormatRoundedApprovalPercent(minUp, minTotal);
        int maxPct = FormatRoundedApprovalPercent(maxUp, maxTotal);
        if (minPct == maxPct)
            return result;

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (string.IsNullOrEmpty(item.Key) || !item.HasVoteCounts)
                continue;
            ulong total = (ulong)item.VotesUp + item.VotesDown;
            if (total < MetricFormat.MinApprovalVotes)
                continue;
            if (FormatRoundedApprovalPercent(item.VotesUp, total) == maxPct)
                result.Add(item.Key);
        }
        return result;
    }

    private static int FormatRoundedApprovalPercent(uint votesUp, ulong total) =>
        Math.Clamp((int)Math.Round(votesUp * 100.0 / total, MidpointRounding.AwayFromZero), 0, 100);

    private static (HashSet<string> BestKeys, SizeHighlightMode Mode, ulong MinBytes, ulong MaxBytes) ComputeBestSize(
        IReadOnlyList<MetricComparisonItem> items,
        SizeComparisonPolicy policy)
    {
        bool hasAny = false;
        ulong min = 0;
        ulong max = 0;

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (string.IsNullOrEmpty(item.Key) || item.FileSizeBytes is not { } b || b == 0)
                continue;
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

        var result = new HashSet<string>(StringComparer.Ordinal);
        if (!hasAny || min == max)
            return (result, SizeHighlightMode.None, min, max);

        string minFormatted = MetricFormat.Size(min).FullText;
        string maxFormatted = MetricFormat.Size(max).FullText;
        if (string.Equals(minFormatted, maxFormatted, StringComparison.Ordinal))
            return (result, SizeHighlightMode.None, min, max);

        SizeHighlightMode mode = policy switch
        {
            SizeComparisonPolicy.PreferLarger => SizeHighlightMode.PreferLargerSmallGap,
            SizeComparisonPolicy.AdaptiveSmallGap => GroupMetricHighlights.IsSmallSizeGap(min, max)
                ? SizeHighlightMode.PreferLargerSmallGap
                : SizeHighlightMode.PreferSmallerLargeGap,
            _ => SizeHighlightMode.PreferSmallerLargeGap
        };

        string targetFormatted = mode == SizeHighlightMode.PreferLargerSmallGap ? maxFormatted : minFormatted;
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (!string.IsNullOrEmpty(item.Key) && item.FileSizeBytes is { } b && b > 0
                && string.Equals(MetricFormat.Size(b).FullText, targetFormatted, StringComparison.Ordinal))
            {
                result.Add(item.Key);
            }
        }
        return (result, mode, min, max);
    }

    private static HashSet<string> ComputeBestVisual(IReadOnlyList<MetricComparisonItem> items)
    {
        bool hasAny = false;
        float min = 0f;
        float max = 0f;

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (string.IsNullOrEmpty(item.Key) || !item.VisualScore.HasValue)
                continue;
            float v = Math.Clamp(item.VisualScore.Value, 0f, 1f);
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

        var result = new HashSet<string>(StringComparer.Ordinal);
        if (!hasAny || max - min <= VisualTieEpsilon)
            return result;

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (string.IsNullOrEmpty(item.Key) || !item.VisualScore.HasValue)
                continue;
            float v = Math.Clamp(item.VisualScore.Value, 0f, 1f);
            if (max - v <= VisualTieEpsilon)
                result.Add(item.Key);
        }
        return result;
    }

    private static int CompareRatio(uint upA, ulong totalA, uint upB, ulong totalB)
    {
        UInt128 lhs = (UInt128)upA * totalB;
        UInt128 rhs = (UInt128)upB * totalA;
        return lhs.CompareTo(rhs);
    }
}
