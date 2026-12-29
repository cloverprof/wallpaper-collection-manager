using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class H3BiliMetricsRailChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckPureFormattersAndHighlights(check);
        CheckStaticBiliViewsContracts(check);
        Console.WriteLine("H3-A Bilibili comparative metrics, rail-docked footer & anti-glare CTA checks passed.");
    }

    private static void CheckPureFormattersAndHighlights(Action<bool, string> check)
    {
        // 1. Line 1 identity spec ("场景 4K", zero middle dots or bare "—")
        string scene4k = BilibiliCompareViewModel.FormatIdentitySpec("scene", "3840 x 2160");
        string videoOnly = BilibiliCompareViewModel.FormatIdentitySpec("video", null);
        string emptySpec = BilibiliCompareViewModel.FormatIdentitySpec(null, null);
        check(!scene4k.Contains('·') && scene4k.EndsWith("4K", StringComparison.Ordinal)
            && !videoOnly.Contains('·') && !videoOnly.Contains('—')
            && emptySpec == "",
            $"H3-A: FormatIdentitySpec omits middle dots and bare dashes ('{scene4k}', '{videoOnly}')");

        // 2. Compilation summary spacing ("共 12 张 · 已选 2 张" in ZH, "2 of 12 selected" in EN)
        string zhSummary = BilibiliCompareViewModel.FormatCompilationSelectionSummary(12, 2, englishOverride: false);
        string enSummary = BilibiliCompareViewModel.FormatCompilationSelectionSummary(12, 2, englishOverride: true);
        check(zhSummary == "共 12 张 · 已选 2 张" && enSummary == "2 of 12 selected",
            $"H3-A: Compilation selection summary uses breathable spacing ('{zhSummary}' / '{enSummary}')");

        // 3. Alternative versions quiet link ("另有 N 个版本 ▾" ONLY when !isOwned && altCount > 1)
        check(BilibiliCompareViewModel.FormatAlternativeVersionsLink(1, isOwned: false, englishOverride: false) == ""
            && BilibiliCompareViewModel.FormatAlternativeVersionsLink(0, isOwned: false, englishOverride: false) == ""
            && BilibiliCompareViewModel.FormatAlternativeVersionsLink(5, isOwned: true, englishOverride: false) == ""
            && BilibiliCompareViewModel.FormatAlternativeVersionsLink(4, isOwned: false, englishOverride: false) == "另有 3 个版本 ▾"
            && BilibiliCompareViewModel.FormatAlternativeVersionsLink(4, isOwned: false, englishOverride: true) == "3 other versions ▾",
            "H3-A: FormatAlternativeVersionsLink hides on owned or <=1 candidates and emits '另有 N 个版本 ▾' otherwise");

        // 4. Rail-docked type breakdown ("场景 2  视频 2  网页 5", no middle dots) & size format
        string zhBreakdown = BilibiliCompareViewModel.FormatRailTypeBreakdown(2, 2, 5, englishOverride: false);
        string enBreakdown = BilibiliCompareViewModel.FormatRailTypeBreakdown(2, 2, 5, englishOverride: true);
        check(zhBreakdown == "场景 2  视频 2  网页 5"
            && enBreakdown == "Scene 2  Video 2  Web 5"
            && !zhBreakdown.Contains('·'),
            $"H3-A: Rail type breakdown omits middle dots ('{zhBreakdown}' / '{enBreakdown}')");

        var emptySpace = BilibiliSpaceSummary.Empty;
        var knownSpace = emptySpace with
        {
            UniqueItemCount = 3,
            SceneCount = 1,
            VideoCount = 1,
            WebCount = 1,
            KnownTotalBytes = (long)Math.Round(351.3 * 1024 * 1024),
            UnknownSizeCount = 0
        };
        var exact7Mb = knownSpace with { KnownTotalBytes = 7L * 1024 * 1024 };
        var partialUnknown = knownSpace with { UnknownSizeCount = 1 };
        check(BilibiliCompareViewModel.FormatRailTotalSize(emptySpace) == ""
            && BilibiliCompareViewModel.FormatRailTotalSize(knownSpace) == "351.3 MB"
            && BilibiliCompareViewModel.FormatRailTotalSize(exact7Mb) == "7.0 MB"
            && BilibiliCompareViewModel.FormatRailTotalSize(partialUnknown) == "351.3 MB+",
            "H3-A: Rail total size uses MetricFormat.Size (1 decimal under 1 GB, never bare 7M)");

        // 5. Layout: sticky 68 DIP footer eliminated & narrow-width rail collapse threshold
        var m1600 = BilibiliComparisonLayout.ComputeV3WindowMetrics(1600, 900);
        check(BilibiliComparisonLayout.V3FooterHeight == 0.0
            && Math.Abs(m1600.BodyHeight - (900.0 - BilibiliComparisonLayout.V3TitleBarHeight)) < 0.01
            && BilibiliComparisonLayout.ShouldCollapseRailAtWidth(960)
            && BilibiliComparisonLayout.ShouldCollapseRailAtWidth(1039)
            && !BilibiliComparisonLayout.ShouldCollapseRailAtWidth(1040)
            && !BilibiliComparisonLayout.ShouldCollapseRailAtWidth(1280),
            "H3-A: Layout reclaims 68 DIP footer height and collapses rail only below 1040 DIP");

        // 6. Compilation group-best highlights & >=10 vote honesty gate
        var c1 = MakeRanked(1001, subs: 36_000, sizeBytes: 111_200_000, votesUp: 940, votesDown: 60, rating: WallpaperContentRating.Everyone);
        var c2 = MakeRanked(1002, subs: 2_455, sizeBytes: 21_000_000, votesUp: 5, votesDown: 0, rating: WallpaperContentRating.Questionable);
        var c3 = MakeRanked(1003, subs: 12_000, sizeBytes: 50_000_000, votesUp: 80, votesDown: 20, rating: WallpaperContentRating.Mature);
        var group = MetricComparisonGroup.ComputeFromCandidates([c1, c2, c3], SizeComparisonPolicy.PreferSmaller);
        check(group.IsBestSubscriptions("1001") && !group.IsBestSubscriptions("1002")
            && group.IsBestApproval("1001") && !group.IsBestApproval("1002")
            && group.IsBestSize("1002") && !group.IsBestSize("1001")
            && group.GetSubscriptionTooltip("1001", 36_000, true, englishOverride: false) == "本组订阅最多"
            && group.GetSizeTooltip("1002", 21_000_000, englishOverride: false).StartsWith("本组最小，节省 ", StringComparison.Ordinal),
            "H3-A: Compilation MetricComparisonGroup picks true winners, gates <10 votes, and formats Opus tooltips");

        var unratedApproval = MetricFormat.Approval(5, 0, hasVoteCounts: true, englishOverride: false);
        check(!unratedApproval.HasValue && unratedApproval.Tooltip == "+5 / -0",
            "H3-A: Approval <10 votes stays empty on card face while preserving '+up / -down' tooltip");
    }

    private static void CheckStaticBiliViewsContracts(Action<bool, string> check)
    {
        string repoRoot = CheckTestHelpers.RequireRepoRoot();
        string viewsDir = Path.Combine(repoRoot, "WallArchivist", "Views");

        // 1. ZERO AccentButtonStyle across ALL BilibiliHarvestWindow* files (all 7 sites -> GlassPrimaryButtonStyle)
        var biliFiles = Directory.EnumerateFiles(viewsDir, "BilibiliHarvestWindow*").OrderBy(f => f).ToArray();
        var accentHits = biliFiles
            .Where(f => File.ReadAllText(f).Contains("AccentButtonStyle", StringComparison.Ordinal))
            .Select(Path.GetFileName)
            .ToArray();
        check(accentHits.Length == 0,
            $"H3-A: Zero AccentButtonStyle remains in BilibiliHarvestWindow* (hits: {string.Join(", ", accentHits)})");

        string xaml = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.xaml"));
        string xamlCs = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.xaml.cs"));
        string compCs = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.Compilation.cs"));
        string cellCs = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.CandidateCell.cs"));
        string execCs = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.ExecutionBar.cs"));
        string themeCs = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.Theme.cs"));
        string filterCs = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.FilterBar.cs"));
        string navCs = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.Navigation.cs"));
        string wheelCs = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.Wheel.cs"));

        // 2. Compilation cards & Version Flyout
        check(!compCs.Contains("找其他版本", StringComparison.Ordinal)
            && !filterCs.Contains("找其他版本", StringComparison.Ordinal)
            && compCs.Contains("MetricComparisonGroup.ComputeFromCandidates", StringComparison.Ordinal)
            && compCs.Contains("new CardMetricSlot(", StringComparison.Ordinal)
            && compCs.Contains("CardMetricSlot.ApplyRatingToken(", StringComparison.Ordinal)
            && compCs.Contains("FormatAlternativeVersionsLink(", StringComparison.Ordinal)
            && compCs.Contains("TextDecorations.Underline", StringComparison.Ordinal)
            && compCs.Contains("GlassCompactButtonStyle", StringComparison.Ordinal)
            && compCs.Contains("GlassPrimaryButtonStyle", StringComparison.Ordinal)
            && compCs.Contains("_glassControlBrushes.MetricBestInk", StringComparison.Ordinal)
            && compCs.Contains("showUnit: false", StringComparison.Ordinal),
            "H3-A: Compilation cards & Version Flyout adopt CardMetricSlot, inline non-G rating ink, quiet alt link, GlassCompact/Primary buttons, and remove '找其他版本'");

        // No 3px proportional bar tracks on compilation or single-video cards
        check(!Regex.IsMatch(compCs, @"Height\s*=\s*3\b")
            && !Regex.IsMatch(cellCs, @"Height\s*=\s*3\b"),
            "H3-A: Zero 3px proportional bar tracks on Compilation or Single-Video cards");

        // 3. Single-Video cards: standard 3 slots, compact 2 slots, inline non-G rating, no space-padded flat string
        check(cellCs.Contains("new CardMetricSlot(", StringComparison.Ordinal)
            && cellCs.Contains("CardMetricSlot.ApplyRatingToken(", StringComparison.Ordinal)
            && cellCs.Contains("FormatIdentitySpec(", StringComparison.Ordinal)
            && cellCs.Contains("card.SubsMetricColumn.Width = new GridLength(0);", StringComparison.Ordinal)
            && cellCs.Contains("GlassCompactButtonStyle", StringComparison.Ordinal)
            && cellCs.Contains("GlassPrimaryButtonStyle", StringComparison.Ordinal)
            && !cellCs.Contains("{typeText} · {sizeStr}   {coverShort}", StringComparison.Ordinal),
            "H3-A: Single-Video cards use 3/2 fixed Tabular slots, inline non-G rating ink, GlassCompact/Primary buttons, and drop compact space-padded string");

        // 4. Sticky 68 DIP FooterCard eliminated; docked into left rail bottom; duplicate rail batch bar pruned; Acrylic pill fallback
        check(!xaml.Contains("x:Name=\"FooterCard\"", StringComparison.Ordinal)
            && !xaml.Contains("x:Name=\"FooterScrim\"", StringComparison.Ordinal)
            && !xaml.Contains("Height=\"68\"", StringComparison.Ordinal)
            && !xaml.Contains("x:Name=\"RailBatchBar\"", StringComparison.Ordinal)
            && !xaml.Contains("BatchSelectGroupButton", StringComparison.Ordinal)
            && !xaml.Contains("BatchDeselectGroupButton", StringComparison.Ordinal)
            && !xaml.Contains("BatchLookupGroupButton", StringComparison.Ordinal)
            && xaml.Contains("x:Name=\"RailExecutionDock\"", StringComparison.Ordinal)
            && xaml.Contains("x:Name=\"RailEmptySelectionText\"", StringComparison.Ordinal)
            && xaml.Contains("x:Name=\"RailExecutionActivePanel\"", StringComparison.Ordinal)
            && xaml.Contains("Style=\"{StaticResource GlassHeroPrimaryButtonStyle}\"", StringComparison.Ordinal)
            && xaml.Contains("x:Name=\"FloatingExecutionPill\"", StringComparison.Ordinal),
            "H3-A: XAML removes 68 DIP FooterCard & duplicate RailBatchBar, docks GlassHeroPrimaryButtonStyle footer into left rail, and adds narrow-width FloatingExecutionPill");

        check(execCs.Contains("UiText.Get(\"尚未选择\")", StringComparison.Ordinal)
            && execCs.Contains("UiText.Get(\"开始订阅\")", StringComparison.Ordinal)
            && execCs.Contains("FormatRailTypeBreakdown(", StringComparison.Ordinal)
            && execCs.Contains("FormatRailTotalSize(", StringComparison.Ordinal)
            && execCs.Contains("IsRailCollapsedForNarrowWidth()", StringComparison.Ordinal)
            && themeCs.Contains("new()", StringComparison.Ordinal)
            && themeCs.Contains("AcrylicBrush _floatingPillAcrylicBrush", StringComparison.Ordinal)
            && xamlCs.Contains("ShouldCollapseRailAtWidth(", StringComparison.Ordinal),
            "H3-A: ExecutionBar collapses to '尚未选择', uses MetricFormat breakdown/size, and gates Acrylic floating pill strictly to narrow collapsed rail");

        // 5. Content header batch lookup + breathable compilation summary + single-line rail wheel title (no orphan wrap)
        check(filterCs.Contains("_tbBatchLookupBtn = CreateGlassGhostButton(UiText.Get(\"批量查找\"))", StringComparison.Ordinal)
            && filterCs.Contains("_compLookupAltsBtn = CreateGlassGhostButton(UiText.Get(\"批量查找\")", StringComparison.Ordinal)
            && filterCs.Contains("FormatCompilationSelectionSummary(", StringComparison.Ordinal)
            && wheelCs.Contains("FormatCompilationSelectionSummary(", StringComparison.Ordinal)
            && wheelCs.Contains("TextWrapping = TextWrapping.NoWrap", StringComparison.Ordinal)
            && !wheelCs.Contains("slot.Title.MaxLines = isSelected ? 2 : 1;", StringComparison.Ordinal)
            && !navCs.Contains("RailBatchBar", StringComparison.Ordinal),
            "H3-A: Batch lookup moved to content header, compilation summary spaced, and rail wheel prevents 1-char orphan title wrap");
    }

    private static RankedCandidateResult MakeRanked(
        ulong id,
        ulong subs,
        long sizeBytes,
        uint votesUp,
        uint votesDown,
        WallpaperContentRating rating)
    {
        var item = new WorkshopRemoteItem(
            Id: id,
            Title: $"Test Wallpaper #{id}",
            CleanDescription: "",
            OwnerSteamId: 76561198000000000UL + id,
            CreatedUnix: 1700000000,
            UpdatedUnix: 1700000000,
            FileSizeBytes: sizeBytes,
            VotesUp: votesUp,
            VotesDown: votesDown,
            Score: 0.9f,
            Subscriptions: subs,
            Favorites: subs / 2,
            Tags: ["Anime"],
            PreviewUrl: "https://example.invalid/preview.jpg",
            Rating: rating,
            WallpaperType: "Scene",
            Resolution: "3840 x 2160",
            SourceHint: null,
            IsSubscribedOnSteam: false,
            IsInstalledOnSteam: false)
        {
            HasSubscriptionCount = true,
            HasVoteCounts = true
        };
        return new RankedCandidateResult(item, 0.95f, 0.95f, 0.9f, false, false, false, ScreenshotMatchConfidence.High, "test");
    }
}
