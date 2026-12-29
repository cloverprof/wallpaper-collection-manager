using System.Globalization;
using System.Text.RegularExpressions;

namespace WallArchivist.Services;

internal readonly record struct BilibiliCoverSize(double Width, double Height);

internal enum BilibiliCardTemplateKind
{
    Comparison,
    Compilation,
    SourceOnly,
    Ignored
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
    /// Selects the card template:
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
    /// Compares two Bilibili source selections (Watch Later flag + order-independent set of favorite folder IDs)
    /// so stale scan/checkpoint counts are never attached to a different source selection.
    /// </summary>
    public static bool AreSameSourceScope(
        BilibiliCheckpointSources? left,
        BilibiliCheckpointSources? right)
    {
        if (left is null || right is null) return false;
        if (left.IncludeWatchLater != right.IncludeWatchLater) return false;

        long[] leftIds = left.FavoriteFolderIds ?? [];
        long[] rightIds = right.FavoriteFolderIds ?? [];
        if (leftIds.Length == 0 && rightIds.Length == 0) return true;

        var leftSet = new HashSet<long>(leftIds);
        var rightSet = new HashSet<long>(rightIds);
        return leftSet.SetEquals(rightSet);
    }

    /// <summary>
    /// Formats the top-left source pill text without leaking stale counts from a prior checkpoint or
    /// different source selection. Only appends the item count when the active scanned/restored scope
    /// matches the currently selected sources and <paramref name="scannedTotal"/> &gt; 0.
    /// </summary>
    public static (string PillText, string BaseSummary, string FullTooltip, bool CountMatchesSelection) FormatSourceSummaryPill(
        BilibiliCheckpointSources selectedSources,
        BilibiliCheckpointSources? activeScannedSources,
        int scannedTotal)
    {
        ArgumentNullException.ThrowIfNull(selectedSources);
        var raw = FormatSourceSummary(
            selectedSources.IncludeWatchLater,
            selectedSources.FavoriteFolderTitles ?? []);
        bool matches = scannedTotal > 0 && AreSameSourceScope(selectedSources, activeScannedSources);
        if (!matches)
            return (raw.Summary, raw.Summary, raw.FullTooltip, false);

        string formattedTotal = scannedTotal.ToString("N0", CultureInfo.CurrentCulture);
        string pill = $"{raw.Summary} · {UiText.Format($"{formattedTotal} 条")}";
        return (pill, raw.Summary, raw.FullTooltip, true);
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
    /// Resolves the V3 cleanup checkbox text mode without duplicating state-machine logic in Views.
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
