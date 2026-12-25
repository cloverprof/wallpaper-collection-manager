using System.Globalization;
using System.Text.RegularExpressions;
using WallArchivist.Classification;

namespace WallArchivist.Services;

internal readonly record struct BilibiliCoverSize(double Width, double Height);

internal enum BilibiliMatchBasisKind
{
    ExactId,
    TitleConflict,
    VisualScore,
    Pending
}

internal readonly record struct BilibiliMatchBasis(
    BilibiliMatchBasisKind Kind,
    int? Percent,
    string LabelKey);

internal enum BilibiliCardTemplateKind
{
    Comparison,
    Compilation,
    SourceOnly,
    Ignored
}

internal enum ComparisonSelectionMode
{
    Single,
    Multiple,
    ReadOnly
}

internal enum CandidateAvailability
{
    Available,
    Owned,
    Subscribed,
    FilteredOut,
    Busy
}

[Flags]
internal enum WorkshopTrait
{
    None = 0,
    Customizable = 1 << 0,
    AudioResponsive = 1 << 1,
    Approved = 1 << 2,
    MediaIntegration = 1 << 3,
    Hdr = 1 << 4,
    PuppetWarp = 1 << 5,
    CorsairICue = 1 << 6,
    RazerChroma = 1 << 7
}

internal readonly record struct WorkshopVoteSummary(
    string CompactText,
    string FullText,
    bool IsRated,
    int? ApprovalPercent,
    ulong TotalVotes);

internal enum V3CleanupLabelMode
{
    RemoveAfterSingleSubscription,
    RemoveAfterAllCompilationSubscriptions,
    RemoveWithoutSubscription,
    KeepWithoutSubscription,
    SelectedKeepAfterSubscription
}

internal enum BilibiliTabKey
{
    HighConfidence,
    AlreadyOwned,
    NeedsReview,
    SuspectedFakeCloudOnly,
    SuspectedCompilation,
    Unmatched,
    IgnoredNonWallpaper,
    History
}

internal readonly record struct BilibiliTabCounts(
    int HighConfidence,
    int AlreadyOwned,
    int NeedsReview,
    int SuspectedFakeCloudOnly,
    int SuspectedCompilation,
    int Unmatched,
    int IgnoredNonWallpaper,
    int History)
{
    public int Get(BilibiliTabKey tab) => tab switch
    {
        BilibiliTabKey.HighConfidence => HighConfidence,
        BilibiliTabKey.AlreadyOwned => AlreadyOwned,
        BilibiliTabKey.NeedsReview => NeedsReview,
        BilibiliTabKey.SuspectedFakeCloudOnly => SuspectedFakeCloudOnly,
        BilibiliTabKey.SuspectedCompilation => SuspectedCompilation,
        BilibiliTabKey.Unmatched => Unmatched,
        BilibiliTabKey.IgnoredNonWallpaper => IgnoredNonWallpaper,
        BilibiliTabKey.History => History,
        _ => 0
    };

    public static BilibiliTabCounts FromSummary(BilibiliHarvestAnalysisSummary s, int cachedHistoryCount) => new(
        HighConfidence: s.HighConfidenceTotalCount,
        AlreadyOwned: s.AlreadyOwnedCount,
        NeedsReview: s.NeedsReviewCount,
        SuspectedFakeCloudOnly: s.SuspectedFakeCloudOnlyCount,
        SuspectedCompilation: s.SuspectedCompilationCount,
        Unmatched: s.UnmatchedCount,
        IgnoredNonWallpaper: s.IgnoredNonWallpaperCount,
        History: Math.Max(0, cachedHistoryCount));
}

/// <summary>
/// Pure presentation and layout helpers for the redesigned Bilibili comparison UI (Task 21).
/// Free of WinUI dependencies so every formatting, breakpoint, template-selection, and
/// preview-vs-selection rule is directly unit-tested in WallArchivist.ClassificationChecks.
/// </summary>
internal static class BilibiliCompareViewModel
{
    private static readonly Regex DimensionsPattern = new(
        @"(?<!\d)(\d{3,5})\s*[xX×]\s*(\d{3,5})(?!\d)",
        RegexOptions.Compiled);

    private static readonly Regex MultiSpacePattern = new(
        @"\s{2,}|\t",
        RegexOptions.Compiled);

    /// <summary>
    /// Responsive equal 16:9 cover frame dimensions based on Root.ActualWidth DIP breakpoints:
    ///   &lt; 1080      → 128 × 72
    ///   1080–1159   → 144 × 81
    ///   ≥ 1160      → 160 × 90
    /// </summary>
    public static BilibiliCoverSize ResolveCoverSize(double rootWidthDip)
    {
        if (rootWidthDip < 1080)
            return new BilibiliCoverSize(128, 72);
        if (rootWidthDip < 1160)
            return new BilibiliCoverSize(144, 81);
        return new BilibiliCoverSize(160, 90);
    }

    // Allow for the source controls, column gutters and 152 DIP of data per candidate.
    public static (bool Top, int Columns, int CoverHeight) ComparisonLayout(double innerWidth, int count)
    {
        int columns = Math.Clamp(count, 1, 6);
        bool top = innerWidth < 216 + columns * 180;
        if (top && innerWidth < columns * 164 - 8)
            columns = (columns + 1) / 2;
        double cell = (innerWidth - (top ? 0 : 216) + 8) / columns - 8;
        return (top, columns, (int)Math.Clamp((cell - 12) * 9 / 16, 78, 126));
    }

    public static string LocalizeWallpaperType(string? rawType) => (rawType ?? "").Trim().ToLowerInvariant() switch
    {
        "scene" => UiText.Get("场景"),
        "video" => UiText.Get("视频"),
        "web" => UiText.Get("网页"),
        "application" => UiText.Get("应用程序"),
        "preset" => UiText.Get("预设"),
        _ => "—"
    };

    /// <summary>
    /// Normalizes a real Steam Workshop resolution tag without ever guessing from Bilibili titles.
    /// </summary>
    public static string NormalizeResolution(string? rawResolution)
    {
        if (string.IsNullOrWhiteSpace(rawResolution))
            return "—";

        string raw = rawResolution.Trim();
        string lower = raw.ToLowerInvariant();

        if (lower.Contains("triple", StringComparison.Ordinal) || raw.Contains("三屏", StringComparison.Ordinal))
            return UiText.Get("三屏");
        if (lower.Contains("dual", StringComparison.Ordinal) || raw.Contains("双屏", StringComparison.Ordinal))
            return UiText.Get("双屏");
        if (lower.Contains("portrait", StringComparison.Ordinal) || raw.Contains("竖屏", StringComparison.Ordinal))
            return UiText.Get("竖屏");
        if (lower.Contains("ultrawide", StringComparison.Ordinal) || raw.Contains("超宽", StringComparison.Ordinal))
            return UiText.Get("超宽屏");
        if (lower.Contains("dynamic", StringComparison.Ordinal) || raw.Contains("动态", StringComparison.Ordinal))
            return UiText.Get("动态");
        if (lower == "other" || raw == "其他" || lower == "other resolution")
            return UiText.Get("其他");

        var match = DimensionsPattern.Match(raw);
        if (match.Success
            && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int w)
            && int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int h)
            && w > 0 && h > 0)
        {
            if (w == 7680 && h == 4320) return "8K";
            if (w == 3840 && h == 2160) return "4K";
            if (w == 2560 && h == 1440) return "2K";
            if (w == 1920 && h == 1080) return "1080p";
            if (w == 1280 && h == 720) return "720p";

            double ratio = (double)w / h;
            if (ratio >= 2.95) return UiText.Get("双屏");
            if (ratio >= 2.15) return UiText.Get("超宽屏");
            if (ratio <= 0.85) return UiText.Get("竖屏");
            return $"{w}×{h}";
        }

        if (lower.Contains("8k", StringComparison.Ordinal)) return "8K";
        if (lower.Contains("4k", StringComparison.Ordinal)) return "4K";
        if (lower.Contains("2k", StringComparison.Ordinal) || lower.Contains("1440p", StringComparison.Ordinal)) return "2K";
        if (lower.Contains("1080p", StringComparison.Ordinal)) return "1080p";
        if (lower.Contains("720p", StringComparison.Ordinal)) return "720p";
        if (lower.Contains("standard", StringComparison.Ordinal)) return UiText.Get("标准");

        return raw.Length <= 12 ? raw : raw[..11] + "…";
    }

    /// <summary>
    /// Matches WorkshopSubscribeDialog.cs:1826-1840 rating labels (G / PG-13 / R-18 / 未知).
    /// </summary>
    public static string FormatContentRating(WallpaperContentRating rating) => rating switch
    {
        WallpaperContentRating.Everyone => "G",
        WallpaperContentRating.Questionable => "PG-13",
        WallpaperContentRating.Mature => "R-18",
        _ => UiText.Get("未知")
    };

    public static string FormatFileSize(long bytes) => bytes <= 0 ? "—" : FormatFileSize((ulong)bytes);

    public static string FormatFileSize(ulong bytes)
    {
        if (bytes == 0) return "—";
        if (bytes >= 1024UL * 1024 * 1024)
            return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.0} GB";
        if (bytes >= 1024UL * 1024)
            return $"{bytes / (1024.0 * 1024.0):0.0} MB";
        return $"{Math.Max(1UL, bytes / 1024UL)} KB";
    }

    /// <summary>
    /// Determines the match basis for the currently previewed candidate (strict precedence per Astra Section 2.5):
    ///   1. IsExactIdMatch &amp;&amp; !HasTitleConflict → ● 工坊 ID
    ///   2. HasTitleConflict                     → ● 标题不符
    ///   3. VisualScore has value                → ● 封面 {pct}%
    ///   4. otherwise                            → ● 待确认
    /// </summary>
    public static BilibiliMatchBasis ResolveMatchBasis(RankedCandidateResult? ranked)
    {
        if (ranked is null)
            return new BilibiliMatchBasis(BilibiliMatchBasisKind.Pending, null, "待确认");

        if (ranked.IsExactIdMatch && !ranked.HasTitleConflict)
            return new BilibiliMatchBasis(BilibiliMatchBasisKind.ExactId, null, "工坊 ID");

        if (ranked.HasTitleConflict)
            return new BilibiliMatchBasis(BilibiliMatchBasisKind.TitleConflict, null, "标题不符");

        if (ranked.VisualScore is { } vs)
        {
            int pct = Math.Clamp((int)MathF.Round(vs * 100f), 0, 100);
            return new BilibiliMatchBasis(BilibiliMatchBasisKind.VisualScore, pct, "封面 {0}%");
        }

        return new BilibiliMatchBasis(BilibiliMatchBasisKind.Pending, null, "待确认");
    }

    /// <summary>
    /// Selects the card template according to Astra Section 3B:
    /// - IgnoredNonWallpaper → slim 36px single-line row (zero image decoding)
    /// - 2+ resolved direct Workshop IDs (even when bucketed as HighConfidence / AlreadyOwned) → Compilation card
    /// - SuspectedFakeCloudOnly / Unmatched / zero-candidate items / 0-1 candidate SuspectedCompilation → SourceOnly card
    /// - Otherwise → Single or multi-candidate comparison card
    /// </summary>
    public static BilibiliCardTemplateKind ResolveCardTemplate(BilibiliHarvestItem item)
    {
        if (item.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper)
            return BilibiliCardTemplateKind.Ignored;

        if (item.Bucket == BilibiliHarvestBucket.SuspectedFakeCloudOnly)
            return BilibiliCardTemplateKind.SourceOnly;

        if (GetResolvedDirectCandidateIds(item).Count >= 2
            || (item.Bucket == BilibiliHarvestBucket.SuspectedCompilation
                && (item.ParsedCompilationItems.Length > 0 || item.Candidates.Count >= 2)))
            return BilibiliCardTemplateKind.Compilation;

        if (item.Candidates.Count == 0)
            return BilibiliCardTemplateKind.SourceOnly;

        if (item.Bucket is BilibiliHarvestBucket.Unmatched
            or BilibiliHarvestBucket.SuspectedCompilation)
        {
            return BilibiliCardTemplateKind.SourceOnly;
        }

        return BilibiliCardTemplateKind.Comparison;
    }

    public static IReadOnlyList<ulong> GetResolvedDirectCandidateIds(BilibiliHarvestItem item)
    {
        var directIds = item.DirectIds.ExplicitIds;
        if (directIds.Length < 2 || item.Candidates.Count < 2)
            return [];

        var directSet = new HashSet<ulong>(directIds);
        var matched = new List<ulong>();
        foreach (var cand in item.Candidates)
        {
            if (directSet.Remove(cand.Item.Id))
                matched.Add(cand.Item.Id);
        }
        return matched.Count >= 2 ? matched : [];
    }

    /// <summary>
    /// Returns the 0-based candidate index currently selected for single-selection subscription,
    /// or -1 if nothing is selected or multiple Workshop IDs are selected.
    /// </summary>
    public static int FindSingleSelectedCandidateIndex(BilibiliHarvestItem item)
    {
        if (!item.ShouldSubscribe || item.SelectedWorkshopIds.Count != 1)
            return -1;
        ulong targetId = item.SelectedWorkshopIds[0];
        for (int i = 0; i < item.Candidates.Count; i++)
        {
            if (item.Candidates[i].Item.Id == targetId)
                return i;
        }
        return -1;
    }

    /// <summary>
    /// Returns whether the previewed candidate matches the item's active subscription selection.
    /// For multi-ID compilations, checks membership in SelectedWorkshopIds.
    /// </summary>
    public static bool IsCandidateSelected(BilibiliHarvestItem item, ulong workshopId) =>
        item.ShouldSubscribe && item.SelectedWorkshopIds.Contains(workshopId);

    /// <summary>
    /// Formats a concise source summary for the collapsed 40 DIP header bar (e.g. "稍后再看 + 3 个收藏夹").
    /// </summary>
    public static (string Summary, string FullTooltip) FormatSourceSummary(
        bool includeWatchLater,
        IReadOnlyList<string> selectedFolderNames)
    {
        var parts = new List<string>();
        if (includeWatchLater)
            parts.Add(UiText.Get("稍后再看"));
        foreach (string name in selectedFolderNames)
        {
            if (!string.IsNullOrWhiteSpace(name))
                parts.Add(name.Trim());
        }

        if (parts.Count == 0)
            return (UiText.Get("未选择来源"), "");
        if (parts.Count == 1)
            return (parts[0], parts[0]);

        string first = parts[0].Length > 12 ? parts[0][..11] + "…" : parts[0];
        string sep = UiText.IsEnglish ? ", " : "、";
        return ($"{first} + {parts.Count - 1}", string.Join(sep, parts));
    }

    /// <summary>
    /// Formats the cleanup checkbox label dynamically from the video's actual source.
    /// </summary>
    public static string GetCleanupLabelKey(BilibiliSourceKind sourceKind) =>
        sourceKind == BilibiliSourceKind.WatchLater ? "移出稍后再看" : "移出收藏夹";

    /// <summary>
    /// Extracts the whitelisted functional Wallpaper Engine traits from raw Workshop tags,
    /// dropping generic genre tags (Anime, Girl, 2D, etc.) so Astra's V2 multi-candidate UI
    /// highlights Customizable / Audio Responsive cleanly without tag soup.
    /// </summary>
    public static WorkshopTrait ResolveFunctionalTraits(IEnumerable<string>? tags)
    {
        if (tags is null) return WorkshopTrait.None;
        WorkshopTrait result = WorkshopTrait.None;
        foreach (string raw in tags)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string norm = raw.Trim();
            if (norm.IndexOf("  ", StringComparison.Ordinal) >= 0 || norm.IndexOf('\t') >= 0)
                norm = MultiSpacePattern.Replace(norm, " ");
            if (norm.Equals("Customizable", StringComparison.OrdinalIgnoreCase)) result |= WorkshopTrait.Customizable;
            else if (norm.Equals("Audio Responsive", StringComparison.OrdinalIgnoreCase)) result |= WorkshopTrait.AudioResponsive;
            else if (norm.Equals("Approved", StringComparison.OrdinalIgnoreCase)) result |= WorkshopTrait.Approved;
            else if (norm.Equals("Media Integration", StringComparison.OrdinalIgnoreCase)) result |= WorkshopTrait.MediaIntegration;
            else if (norm.Equals("HDR", StringComparison.OrdinalIgnoreCase)) result |= WorkshopTrait.Hdr;
            else if (norm.Equals("Puppet Warp", StringComparison.OrdinalIgnoreCase)) result |= WorkshopTrait.PuppetWarp;
            else if (norm.Equals("Corsair iCUE", StringComparison.OrdinalIgnoreCase)) result |= WorkshopTrait.CorsairICue;
            else if (norm.Equals("Razer Chroma", StringComparison.OrdinalIgnoreCase)) result |= WorkshopTrait.RazerChroma;
        }
        return result;
    }

    /// <summary>
    /// Formats subscriber / favorite counts cleanly without fabricating 0 when a stat failed to load.
    /// </summary>
    public static string FormatCompactCount(ulong value, bool? hasCount = null, bool? englishOverride = null)
    {
        if (hasCount == false || (hasCount is null && value == 0))
            return "—";
        bool en = englishOverride ?? UiText.IsEnglish;
        if (en)
        {
            if (value >= 1_000_000_000UL) return $"{value / 1_000_000_000.0:0.#}B";
            if (value >= 1_000_000UL) return $"{value / 1_000_000.0:0.#}M";
            if (value >= 1_000UL) return $"{value / 1_000.0:0.#}K";
            return value.ToString("N0", CultureInfo.InvariantCulture);
        }

        if (value >= 100_000_000UL) return $"{value / 100_000_000.0:0.#}亿";
        if (value >= 10_000UL) return $"{value / 10_000.0:0.#}万";
        return value.ToString("N0", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Honest Steam Workshop rating formatter per Astra V2 Section 3.4:
    /// never falls back to Wilson Score when VotesUp + VotesDown == 0.
    ///   total == 0   -> 暂无评价 / Unrated
    ///   1..9         -> "{up}/{total}"
    ///   >= 10        -> "{pct}% ({total})"
    /// </summary>
    public static WorkshopVoteSummary FormatVoteSummary(
        uint votesUp,
        uint votesDown,
        bool? hasVoteCounts = null,
        bool? englishOverride = null)
    {
        bool en = englishOverride ?? UiText.IsEnglish;
        ulong total = (ulong)votesUp + votesDown;
        if (hasVoteCounts == false || total == 0)
        {
            string unrated = englishOverride is null ? UiText.Get("暂无评价") : en ? "Unrated" : "暂无评价";
            return new WorkshopVoteSummary(unrated, unrated, IsRated: false, ApprovalPercent: null, TotalVotes: 0);
        }

        int pct = Math.Clamp((int)Math.Round(votesUp * 100.0 / total), 0, 100);
        if (total < 10)
        {
            string ratio = $"{votesUp}/{total}";
            string full = englishOverride is null ? UiText.Format($"{votesUp}/{total} 好评")
                : en ? $"{votesUp}/{total} positive" : $"{votesUp}/{total} 好评";
            return new WorkshopVoteSummary(ratio, full, IsRated: true, ApprovalPercent: pct, TotalVotes: total);
        }

        string countStr = FormatCompactCount(total, hasCount: true, englishOverride: en);
        string compact = $"{pct}% ({countStr})";
        string fullText = englishOverride is null ? UiText.Format($"{pct}% 好评（共 {total:N0} 票）")
            : en ? $"{pct}% positive ({total:N0} votes)" : $"{pct}% 好评（共 {total:N0} 票）";
        return new WorkshopVoteSummary(compact, fullText, IsRated: true, ApprovalPercent: pct, TotalVotes: total);
    }

    /// <summary>
    /// Fixed-slot responsive pagination count per Astra Section 4.1:
    /// 3 visible candidate slots when available candidate width >= 3 * 248 + 16 (760 DIP), else 2.
    /// </summary>
    public static int ResolveResponsiveCandidateSlots(double availableCandidateWidthDip) =>
        availableCandidateWidthDip >= 3 * 248 + 16 ? 3 : 2;

    /// <summary>
    /// Formats a candidate's visual similarity percentage near the active threshold with 1 decimal place
    /// (e.g. 59.6% vs 60% gate) so rounding never confuses the user.
    /// </summary>
    public static string FormatVisualScoreNearThreshold(float? visualScore, int minVisualPercent)
    {
        if (!visualScore.HasValue)
            return UiText.Get("未比对封面 · 可点上方“重比封面”或按 Space 核对");
        return BilibiliCandidateRanker.FormatVisualPercentForGate(visualScore.Value, minVisualPercent);
    }

    /// <summary>
    /// Formats a concise tooltip explaining why the top-ranked candidate won.
    /// </summary>
    public static string FormatRankReasonsTooltip(CandidateEvaluation? evaluation)
    {
        if (evaluation is null || evaluation.Reasons.Length == 0)
            return "";
        string sep = UiText.IsEnglish ? "; " : "；";
        return string.Join(sep, evaluation.Reasons.Select(r => r.Text).Where(t => !string.IsNullOrWhiteSpace(t)));
    }

    /// <summary>
    /// Formats a 1-based candidate rank badge (e.g., "#1" / "第 1 项") and page range label (e.g., "1–3 / 10").
    /// </summary>
    public static string FormatCandidatePageRange(int pageStartIndex, int visibleCount, int totalCount)
    {
        if (totalCount <= 0 || visibleCount <= 0)
            return "0 / 0";
        int start = Math.Clamp(pageStartIndex, 0, totalCount - 1) + 1;
        int end = Math.Min(totalCount, start + visibleCount - 1);
        return start == end ? $"{start} / {totalCount}" : $"{start}–{end} / {totalCount}";
    }

    public static string FormatSelectionStatusLabel(BilibiliHarvestItem item, int? displayedOneBasedRank = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.SelectionIntent == CandidateSelectionIntent.ManualNone)
            return UiText.Get("已取消选择");
        if (item.SelectionIntent == CandidateSelectionIntent.ManualPick)
        {
            if (item.IsManualPickFilteredOut)
                return UiText.Get("手选项不符合当前筛选");
            if (displayedOneBasedRank is { } rank and > 0)
                return UiText.Format($"手选 · 第 {rank} 项");
            return UiText.Get("手动指定");
        }
        if (item.ShouldSubscribe && item.SelectedWorkshopIds.Count > 0)
        {
            if (displayedOneBasedRank is { } rank and > 0)
                return UiText.Format($"自动 · 第 {rank} 项");
            return UiText.Get("自动选择");
        }
        return UiText.Get("未选择");
    }

    /// <summary>
    /// Resolves the V3 cleanup checkbox text mode without duplicating state-machine logic in Views (Astra Section 06.3).
    /// </summary>
    public static V3CleanupLabelMode ResolveV3CleanupLabelMode(BilibiliHarvestItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        bool hasSelection = item.ShouldSubscribe && item.SelectedWorkshopIds.Count > 0;
        bool isMulti = item.SelectedWorkshopIds.Count > 1;
        if (hasSelection)
        {
            if (item.CleanupIntent == CleanupIntent.ExplicitKeep || !item.ShouldCleanup)
                return V3CleanupLabelMode.SelectedKeepAfterSubscription;
            return isMulti
                ? V3CleanupLabelMode.RemoveAfterAllCompilationSubscriptions
                : V3CleanupLabelMode.RemoveAfterSingleSubscription;
        }
        return item.CleanupIntent == CleanupIntent.ExplicitRemoval && item.ShouldCleanup
            ? V3CleanupLabelMode.RemoveWithoutSubscription
            : V3CleanupLabelMode.KeepWithoutSubscription;
    }
}
