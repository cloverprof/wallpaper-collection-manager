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

    /// <summary>
    /// Responsive equal 16:9 cover frame dimensions based on Root.ActualWidth DIP breakpoints:
    ///   &lt; 1080      → 144 × 81
    ///   1080–1159   → 152 × 86
    ///   ≥ 1160      → 160 × 90
    /// </summary>
    public static BilibiliCoverSize ResolveCoverSize(double rootWidthDip)
    {
        if (rootWidthDip < 1080)
            return new BilibiliCoverSize(144, 81);
        if (rootWidthDip < 1160)
            return new BilibiliCoverSize(152, 86);
        return new BilibiliCoverSize(160, 90);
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
    /// - Otherwise → Standard 104px Comparison card
    /// </summary>
    public static BilibiliCardTemplateKind ResolveCardTemplate(BilibiliHarvestItem item)
    {
        if (item.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper)
            return BilibiliCardTemplateKind.Ignored;

        if (item.Bucket == BilibiliHarvestBucket.SuspectedFakeCloudOnly)
            return BilibiliCardTemplateKind.SourceOnly;

        if (GetResolvedDirectCandidateIds(item).Count >= 2)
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
            if (directSet.Contains(cand.Item.Id) && !matched.Contains(cand.Item.Id))
                matched.Add(cand.Item.Id);
        }
        return matched.Count >= 2 ? matched : [];
    }

    /// <summary>
    /// Returns the 0-based candidate index currently selected for single-selection subscription,
    /// or -1 if nothing is selected or multiple Workshop IDs are selected.
    /// Used so flipping candidates (◀ / ▶) only previews and shows "已选第 N 项" instead of
    /// silently overwriting SelectedWorkshopIds.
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
}
