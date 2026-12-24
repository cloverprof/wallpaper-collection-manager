using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class BilibiliCompareUiChecks
{
    public static void Run(Action<bool, string> check)
    {
        TestCoverSizeBreakpoints(check);
        TestTypeLocalization(check);
        TestResolutionNormalization(check);
        TestRatingAndFileSize(check);
        TestMatchBasisPrecedence(check);
        TestTemplateDispatch(check);
        TestPreviewVsSelectedPreservation(check);
        TestSourceSummaryAndCleanupLabel(check);
        TestTabCountsFromSummary(check);
        TestSettingsColorModeAndInlineCleanupBarContracts(check);
        TestR5BScrollStabilityAndStage3CompilationUiContracts(check);
    }

    private static void TestCoverSizeBreakpoints(Action<bool, string> check)
    {
        check(BilibiliCompareViewModel.ResolveCoverSize(920) == new BilibiliCoverSize(128, 72),
            "Cover size below 1080 DIP is 128x72");
        check(BilibiliCompareViewModel.ResolveCoverSize(1079) == new BilibiliCoverSize(128, 72),
            "Cover size at 1079 DIP is 128x72");
        check(BilibiliCompareViewModel.ResolveCoverSize(1080) == new BilibiliCoverSize(144, 81),
            "Cover size at 1080 DIP is 144x81");
        check(BilibiliCompareViewModel.ResolveCoverSize(1159) == new BilibiliCoverSize(144, 81),
            "Cover size at 1159 DIP is 144x81");
        check(BilibiliCompareViewModel.ResolveCoverSize(1160) == new BilibiliCoverSize(160, 90),
            "Cover size at 1160 DIP is 160x90");
        check(BilibiliCompareViewModel.ResolveCoverSize(1440) == new BilibiliCoverSize(160, 90),
            "Cover size at 1440 DIP stays capped at 160x90");
    }

    private static void TestTypeLocalization(Action<bool, string> check)
    {
        check(BilibiliCompareViewModel.LocalizeWallpaperType("scene") == "场景", "scene localizes to 场景");
        check(BilibiliCompareViewModel.LocalizeWallpaperType("Video") == "视频", "Video localizes to 视频");
        check(BilibiliCompareViewModel.LocalizeWallpaperType("WEB") == "网页", "WEB localizes to 网页");
        check(BilibiliCompareViewModel.LocalizeWallpaperType("application") == "应用程序", "application localizes to 应用程序");
        check(BilibiliCompareViewModel.LocalizeWallpaperType("preset") == "预设", "preset localizes to 预设");
        check(BilibiliCompareViewModel.LocalizeWallpaperType(null) == "—", "null type renders em dash");
        check(BilibiliCompareViewModel.LocalizeWallpaperType("unknown_type") == "—", "unknown type renders em dash");
    }

    private static void TestResolutionNormalization(Action<bool, string> check)
    {
        check(BilibiliCompareViewModel.NormalizeResolution(null) == "—", "null resolution renders em dash");
        check(BilibiliCompareViewModel.NormalizeResolution("   ") == "—", "blank resolution renders em dash");
        check(BilibiliCompareViewModel.NormalizeResolution("3840 x 2160") == "4K", "3840x2160 normalizes to 4K");
        check(BilibiliCompareViewModel.NormalizeResolution("2560×1440") == "2K", "2560x1440 normalizes to 2K");
        check(BilibiliCompareViewModel.NormalizeResolution("1920x1080") == "1080p", "1920x1080 normalizes to 1080p");
        check(BilibiliCompareViewModel.NormalizeResolution("1280 x 720") == "720p", "1280x720 normalizes to 720p");
        check(BilibiliCompareViewModel.NormalizeResolution("7680 x 4320") == "8K", "7680x4320 normalizes to 8K");
        check(BilibiliCompareViewModel.NormalizeResolution("Dual 3840 x 1080") == "双屏", "Dual resolution normalizes to 双屏");
        check(BilibiliCompareViewModel.NormalizeResolution("Triple monitor") == "三屏", "Triple resolution normalizes to 三屏");
        check(BilibiliCompareViewModel.NormalizeResolution("3440 x 1440") == "超宽屏", "3440x1440 normalizes to 超宽屏");
        check(BilibiliCompareViewModel.NormalizeResolution("1080 x 1920") == "竖屏", "1080x1920 normalizes to 竖屏");
        check(BilibiliCompareViewModel.NormalizeResolution("1600 x 900") == "1600×900", "non-standard 16:9 keeps exact dimensions");
        check(BilibiliCompareViewModel.NormalizeResolution("Dynamic resolution") == "动态", "Dynamic normalizes to 动态");
    }

    private static void TestRatingAndFileSize(Action<bool, string> check)
    {
        check(BilibiliCompareViewModel.FormatContentRating(WallpaperContentRating.Everyone) == "G", "Everyone -> G");
        check(BilibiliCompareViewModel.FormatContentRating(WallpaperContentRating.Questionable) == "PG-13", "Questionable -> PG-13");
        check(BilibiliCompareViewModel.FormatContentRating(WallpaperContentRating.Mature) == "R-18", "Mature -> R-18");
        check(BilibiliCompareViewModel.FormatContentRating(WallpaperContentRating.Unknown) == "未知", "Unknown -> 未知");

        check(BilibiliCompareViewModel.FormatFileSize(0L) == "—", "0 bytes -> —");
        check(BilibiliCompareViewModel.FormatFileSize(512L) == "1 KB", "512 bytes rounds up to 1 KB");
        check(BilibiliCompareViewModel.FormatFileSize(28L * 1024 * 1024) == "28.0 MB", "28 MiB -> 28.0 MB");
        check(BilibiliCompareViewModel.FormatFileSize((long)(1.5 * 1024 * 1024 * 1024)) == "1.5 GB", "1.5 GiB -> 1.5 GB");
    }

    private static void TestMatchBasisPrecedence(Action<bool, string> check)
    {
        var item = MakeWorkshopItem(1001);

        var nullBasis = BilibiliCompareViewModel.ResolveMatchBasis(null);
        check(nullBasis.Kind == BilibiliMatchBasisKind.Pending && nullBasis.LabelKey == "待确认",
            "Null candidate resolves to Pending");

        var exact = new RankedCandidateResult(item, 1.0f, 0.9f, 0.95f, IsExactIdMatch: true, HasTitleConflict: false, true, ScreenshotMatchConfidence.High, "");
        var exactBasis = BilibiliCompareViewModel.ResolveMatchBasis(exact);
        check(exactBasis.Kind == BilibiliMatchBasisKind.ExactId && exactBasis.LabelKey == "工坊 ID",
            "Exact ID without title conflict resolves to ExactId");

        var conflict = new RankedCandidateResult(item, 0.9f, 0.1f, 0.88f, IsExactIdMatch: true, HasTitleConflict: true, false, ScreenshotMatchConfidence.Review, "");
        var conflictBasis = BilibiliCompareViewModel.ResolveMatchBasis(conflict);
        check(conflictBasis.Kind == BilibiliMatchBasisKind.TitleConflict && conflictBasis.LabelKey == "标题不符",
            "Title conflict takes precedence over Exact ID and visual score");

        var visual = new RankedCandidateResult(item, 0.82f, 0.5f, 0.923f, IsExactIdMatch: false, HasTitleConflict: false, true, ScreenshotMatchConfidence.High, "");
        var visualBasis = BilibiliCompareViewModel.ResolveMatchBasis(visual);
        check(visualBasis.Kind == BilibiliMatchBasisKind.VisualScore && visualBasis.Percent == 92,
            "Visual score resolves to rounded percentage (92%)");

        var pending = new RankedCandidateResult(item, 0.4f, 0.4f, null, IsExactIdMatch: false, HasTitleConflict: false, false, ScreenshotMatchConfidence.Review, "");
        var pendingBasis = BilibiliCompareViewModel.ResolveMatchBasis(pending);
        check(pendingBasis.Kind == BilibiliMatchBasisKind.Pending && pendingBasis.LabelKey == "待确认",
            "No exact ID, no conflict, and no visual score resolves to Pending");
    }

    private static void TestTemplateDispatch(Action<bool, string> check)
    {
        var ignored = MakeHarvestItem("BV1", BilibiliHarvestBucket.IgnoredNonWallpaper);
        check(BilibiliCompareViewModel.ResolveCardTemplate(ignored) == BilibiliCardTemplateKind.Ignored,
            "IgnoredNonWallpaper uses Ignored template (zero image decode)");

        // Astra Section 3B: HighConfidence with 2+ resolved direct IDs uses Compilation template
        var multiDirect = MakeHarvestItem("BV2", BilibiliHarvestBucket.HighConfidence);
        multiDirect.DirectIds = new DirectWorkshopIdExtraction([101, 102], [], true);
        multiDirect.Candidates =
        [
            new RankedCandidateResult(MakeWorkshopItem(101), 1f, 1f, 1f, true, false, true, ScreenshotMatchConfidence.High, ""),
            new RankedCandidateResult(MakeWorkshopItem(102), 1f, 1f, 1f, true, false, true, ScreenshotMatchConfidence.High, "")
        ];
        check(BilibiliCompareViewModel.ResolveCardTemplate(multiDirect) == BilibiliCardTemplateKind.Compilation,
            "HighConfidence item with 2+ resolved direct IDs uses Compilation template");

        // SuspectedCompilation with <2 direct resolved IDs falls back to SourceOnly
        var fakeComp = MakeHarvestItem("BV3", BilibiliHarvestBucket.SuspectedCompilation);
        fakeComp.Candidates =
        [
            new RankedCandidateResult(MakeWorkshopItem(201), 0.5f, 0.5f, 0.5f, false, false, false, ScreenshotMatchConfidence.Review, "")
        ];
        check(BilibiliCompareViewModel.ResolveCardTemplate(fakeComp) == BilibiliCardTemplateKind.SourceOnly,
            "SuspectedCompilation with <2 direct IDs uses SourceOnly template");

        // Cloud-only stays SourceOnly even with low-score candidates or 2+ contextual bare IDs (P1-19)
        var cloudOnly = MakeHarvestItem("BV4", BilibiliHarvestBucket.SuspectedFakeCloudOnly);
        cloudOnly.DirectIds = new DirectWorkshopIdExtraction([], [301, 302], false);
        cloudOnly.Candidates =
        [
            new RankedCandidateResult(MakeWorkshopItem(301), 0.4f, 0.4f, 0.4f, false, false, false, ScreenshotMatchConfidence.Review, ""),
            new RankedCandidateResult(MakeWorkshopItem(302), 0.35f, 0.35f, 0.35f, false, false, false, ScreenshotMatchConfidence.Review, "")
        ];
        check(BilibiliCompareViewModel.GetResolvedDirectCandidateIds(cloudOnly).Count == 0
            && BilibiliCompareViewModel.ResolveCardTemplate(cloudOnly) == BilibiliCardTemplateKind.SourceOnly,
            "P1-19: SuspectedFakeCloudOnly with 2+ contextual bare IDs stays SourceOnly (never Compilation)");

        // Even with 2+ explicit IDs, SuspectedFakeCloudOnly stays SourceOnly before Compilation
        cloudOnly.DirectIds = new DirectWorkshopIdExtraction([301, 302], [], true);
        check(BilibiliCompareViewModel.ResolveCardTemplate(cloudOnly) == BilibiliCardTemplateKind.SourceOnly,
            "P1-19: SuspectedFakeCloudOnly takes precedence over Compilation template");

        // Standard video with multiple search candidates stays Comparison (single-select)
        var normalMulti = MakeHarvestItem("BV5", BilibiliHarvestBucket.NeedsReview);
        normalMulti.Candidates =
        [
            new RankedCandidateResult(MakeWorkshopItem(401), 0.7f, 0.5f, 0.7f, false, false, false, ScreenshotMatchConfidence.Review, ""),
            new RankedCandidateResult(MakeWorkshopItem(402), 0.6f, 0.4f, 0.6f, false, false, false, ScreenshotMatchConfidence.Review, "")
        ];
        check(BilibiliCompareViewModel.ResolveCardTemplate(normalMulti) == BilibiliCardTemplateKind.Comparison,
            "Normal video with multiple search candidates stays Comparison template");
    }

    private static void TestPreviewVsSelectedPreservation(Action<bool, string> check)
    {
        var item = MakeHarvestItem("BV6", BilibiliHarvestBucket.HighConfidence);
        item.Candidates =
        [
            new RankedCandidateResult(MakeWorkshopItem(11), 0.9f, 0.8f, 0.9f, false, false, true, ScreenshotMatchConfidence.High, ""),
            new RankedCandidateResult(MakeWorkshopItem(22), 0.7f, 0.6f, 0.7f, false, false, false, ScreenshotMatchConfidence.Review, ""),
            new RankedCandidateResult(MakeWorkshopItem(33), 0.5f, 0.4f, 0.5f, false, false, false, ScreenshotMatchConfidence.Review, "")
        ];
        item.SelectedWorkshopIds.Add(11);
        item.ShouldSubscribe = true;

        check(BilibiliCompareViewModel.FindSingleSelectedCandidateIndex(item) == 0,
            "Single selected candidate index points to candidate 0");
        check(BilibiliCompareViewModel.IsCandidateSelected(item, 11),
            "Selected candidate 11 reports selected");
        check(!BilibiliCompareViewModel.IsCandidateSelected(item, 22),
            "Previewed candidate 22 does NOT appear selected");

        // Multi-select compilation must return -1 for single selected index
        item.SelectedWorkshopIds.Add(22);
        check(BilibiliCompareViewModel.FindSingleSelectedCandidateIndex(item) == -1,
            "Multi-selected item returns -1 for single selected index");
        check(BilibiliCompareViewModel.IsCandidateSelected(item, 11) && BilibiliCompareViewModel.IsCandidateSelected(item, 22),
            "Multi-selected item preserves both selected IDs");
    }

    private static void TestSourceSummaryAndCleanupLabel(Action<bool, string> check)
    {
        var (emptySum, _) = BilibiliCompareViewModel.FormatSourceSummary(false, []);
        check(emptySum == "未选择来源", "Empty source summary renders 未选择来源");

        var (singleSum, singleTip) = BilibiliCompareViewModel.FormatSourceSummary(true, []);
        check(singleSum == "稍后再看" && singleTip == "稍后再看", "Single Watch Later source summary");

        var (multiSum, multiTip) = BilibiliCompareViewModel.FormatSourceSummary(true, ["壁纸", "动态", "精选"]);
        check(multiSum == "稍后再看 + 3" && multiTip == "稍后再看、壁纸、动态、精选",
            "Multi source summary collapses cleanly with full tooltip");

        check(BilibiliCompareViewModel.GetCleanupLabelKey(BilibiliSourceKind.WatchLater) == "移出稍后再看",
            "WatchLater cleanup label key");
        check(BilibiliCompareViewModel.GetCleanupLabelKey(BilibiliSourceKind.FavoriteFolder) == "移出收藏夹",
            "FavoriteFolder cleanup label key");
    }

    private static void TestTabCountsFromSummary(Action<bool, string> check)
    {
        var s = new BilibiliHarvestAnalysisSummary(
            TotalScanned: 80,
            WallpaperVideosFound: 31,
            IgnoredNonWallpaperCount: 49,
            DirectIdMatchedCount: 3,
            VisualHighConfidenceCount: 1,
            HighConfidenceTotalCount: 4,
            NeedsReviewCount: 2,
            AlreadyOwnedCount: 0,
            SuspectedFakeCloudOnlyCount: 23,
            UnmatchedCount: 2,
            SuspectedCompilationCount: 0,
            SelectedToSubscribeVideoCount: 4,
            UniqueWorkshopIdsToSubscribe: 4,
            SelectedToCleanupVideoCount: 4,
            IsDryRun: true);

        var counts = BilibiliTabCounts.FromSummary(s, cachedHistoryCount: 12);
        check(counts.Get(BilibiliTabKey.HighConfidence) == 4
            && counts.Get(BilibiliTabKey.AlreadyOwned) == 0
            && counts.Get(BilibiliTabKey.NeedsReview) == 2
            && counts.Get(BilibiliTabKey.SuspectedFakeCloudOnly) == 23
            && counts.Get(BilibiliTabKey.SuspectedCompilation) == 0
            && counts.Get(BilibiliTabKey.Unmatched) == 2
            && counts.Get(BilibiliTabKey.IgnoredNonWallpaper) == 49
            && counts.Get(BilibiliTabKey.History) == 12,
            "Tab counts map 1:1 from single BuildSummary pass plus cached history count");
    }

    private static void TestSettingsColorModeAndInlineCleanupBarContracts(Action<bool, string> check)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "WallArchivist", "Assets", "UiText.json")))
            dir = dir.Parent;
        check(dir is not null, "Locate repository root for Settings color mode & inline cleanup bar contracts");
        if (dir is null) return;

        string settingsSrc = File.ReadAllText(Path.Combine(dir.FullName, "WallArchivist", "Views", "MainPage.Settings.cs"));
        check(settingsSrc.Contains("UiText.Get(\"颜色模式\")", StringComparison.Ordinal)
            && settingsSrc.Contains("new ToggleButton", StringComparison.Ordinal)
            && settingsSrc.Contains("UiFlyouts.Decorate(new Flyout", StringComparison.Ordinal)
            && !settingsSrc.Contains("new MenuFlyout", StringComparison.Ordinal)
            && !settingsSrc.Contains("ToolTipService.SetToolTip", StringComparison.Ordinal)
            && settingsSrc.Contains("UiText.Get(\"深色\")", StringComparison.Ordinal)
            && settingsSrc.Contains("ThemePreference.Dark", StringComparison.Ordinal)
            && settingsSrc.Contains("UiText.Get(\"浅色\")", StringComparison.Ordinal)
            && settingsSrc.Contains("ThemePreference.Light", StringComparison.Ordinal)
            && settingsSrc.Contains("UiText.Get(\"跟随系统\")", StringComparison.Ordinal)
            && settingsSrc.Contains("ThemePreference.FollowSystem", StringComparison.Ordinal)
            && settingsSrc.Contains("themes.GetPreference()", StringComparison.Ordinal)
            && settingsSrc.Contains("active.SetPreference(colorValues[index])", StringComparison.Ordinal)
            && settingsSrc.Contains("AppearanceSettings.PersistThemeMode(", StringComparison.Ordinal)
            && settingsSrc.Contains("active.RecordPersisted(", StringComparison.Ordinal),
            "Settings Quick Settings flyout exposes inline 3-segment Color mode ToggleButtons wired to ThemeService + appearance.json with zero MenuFlyout/ToolTips");

        string cardsSrc = File.ReadAllText(Path.Combine(dir.FullName, "WallArchivist", "Views", "BilibiliHarvestWindow.Cards.cs"));
        check(cardsSrc.Contains("SupportsInlineCleanupBar(BilibiliTabKey tab)", StringComparison.Ordinal)
            && cardsSrc.Contains("BilibiliTabKey.SuspectedFakeCloudOnly or BilibiliTabKey.Unmatched", StringComparison.Ordinal)
            && cardsSrc.Contains("UiText.Get(\"全部标为移出\")", StringComparison.Ordinal)
            && cardsSrc.Contains("UiText.Get(\"全部保留\")", StringComparison.Ordinal)
            && cardsSrc.Contains("确认执行", StringComparison.Ordinal)
            && cardsSrc.Contains("历史", StringComparison.Ordinal)
            && cardsSrc.Contains("_coordinator.SetCleanupForBucket(bucket.Value, markForRemoval)", StringComparison.Ordinal)
            && cardsSrc.Contains("UpdateFooterSummary();", StringComparison.Ordinal)
            && cardsSrc.Contains("PersistCheckpointNowIfIdle();", StringComparison.Ordinal),
            "BilibiliHarvestWindow inline cleanup bar targets SuspectedFakeCloudOnly & Unmatched with 1-click mark/keep and checkpoint sync");

        // Verify UiText.json carries exact paired EN translations for new Settings & cleanup-bar labels
        using var stream = typeof(UiText).Assembly.GetManifestResourceStream("WallArchivist.UiText.json");
        check(stream is not null, "Embedded UiText.json resource is present for R4 theme/cleanup labels");
        if (stream is not null)
        {
            using var doc = System.Text.Json.JsonDocument.Parse(stream);
            var en = doc.RootElement.GetProperty("English");
            check(en.GetProperty("颜色模式").GetString() == "Color mode"
                && en.GetProperty("深色（默认）").GetString() == "Dark (default)"
                && en.GetProperty("浅色").GetString() == "Light"
                && en.GetProperty("跟随系统").GetString() == "Follow system"
                && en.GetProperty("全部标为移出").GetString() == "Mark all for removal"
                && en.GetProperty("全部保留").GetString() == "Keep all",
                "UiText.json has exact paired EN/ZH entries for Color mode submenu and Bilibili inline cleanup bar");
        }
    }

    private static void TestR5BScrollStabilityAndStage3CompilationUiContracts(Action<bool, string> check)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "WallArchivist", "Assets", "UiText.json")))
            dir = dir.Parent;
        check(dir is not null, "Locate repository root for R5B scroll stability & Stage 3 compilation UI contracts");
        if (dir is null) return;

        // 1. Scroll jitter elimination contract in XAML: Visible scrollbar + VerticalCacheLength >= 4
        string xamlSrc = File.ReadAllText(Path.Combine(dir.FullName, "WallArchivist", "Views", "BilibiliHarvestWindow.xaml"));
        var cacheMatch = System.Text.RegularExpressions.Regex.Match(xamlSrc, @"x:Name=""CardsRepeater""[^>]*VerticalCacheLength=""(\d+)""");
        int cacheLen = cacheMatch.Success && int.TryParse(cacheMatch.Groups[1].Value, out int parsedCache) ? parsedCache : 0;
        check(xamlSrc.Contains("x:Name=\"CardsScrollViewer\" VerticalScrollBarVisibility=\"Visible\"", StringComparison.Ordinal)
            && cacheLen >= 4,
            $"R5B XAML locks CardsScrollViewer VerticalScrollBarVisibility=Visible and raises CardsRepeater VerticalCacheLength >= 4 (actual={cacheLen})");

        // 2. Comparison.cs Arrange >= 2.0 DIP debounce + ViewportWidth pass-1 measurement + Stage 3 Prioritize/Expand UI
        string compSrc = File.ReadAllText(Path.Combine(dir.FullName, "WallArchivist", "Views", "BilibiliHarvestWindow.Comparison.cs"));
        check(compSrc.Contains("Math.Abs(width - lastWidth) < 2.0", StringComparison.Ordinal)
            && compSrc.Contains("hasArranged", StringComparison.Ordinal)
            && compSrc.Contains("ResolveComparisonBodyWidth()", StringComparison.Ordinal)
            && compSrc.Contains("CardsScrollViewer.ViewportWidth", StringComparison.Ordinal),
            "R5B Comparison.cs computes pass-1 body width from CardsScrollViewer.ViewportWidth and guards Arrange with >= 2.0 DIP threshold");

        check(compSrc.Contains("OnCompilationActionClicked(ctrl)", StringComparison.Ordinal)
            && compSrc.Contains("PrioritizeCompilationItem(item)", StringComparison.Ordinal)
            && compSrc.Contains("UiText.Get(\"优先搜索\")", StringComparison.Ordinal)
            && compSrc.Contains("UiText.Get(\"立即搜索\")", StringComparison.Ordinal)
            && compSrc.Contains("UiText.Get(\"正在搜索…\")", StringComparison.Ordinal)
            && compSrc.Contains("UiText.Get(\"未在工坊找到匹配条目\")", StringComparison.Ordinal)
            && compSrc.Contains("展开 {candCount} 张壁纸", StringComparison.Ordinal),
            "R5B Comparison.cs renders Stage 3 compilation queue states, click-to-prioritize action, and expand-N-wallpapers transition");

        // 3. Cards.cs fixed single-line text height so async FillAuthorAsync never mutates row height
        string cardsSrc = File.ReadAllText(Path.Combine(dir.FullName, "WallArchivist", "Views", "BilibiliHarvestWindow.Cards.cs"));
        check(cardsSrc.Contains("LineStackingStrategy.BlockLineHeight", StringComparison.Ordinal)
            && cardsSrc.Contains("Height = lineHeight", StringComparison.Ordinal)
            && cardsSrc.Contains("LineHeight = lineHeight", StringComparison.Ordinal),
            "R5B Cards.cs locks single-line Height/LineHeight on CreateSpecText so async author updates never shift row height");

        // 4. BilibiliHarvestWindow.xaml.cs auto-start & clean teardown contract
        string winSrc = File.ReadAllText(Path.Combine(dir.FullName, "WallArchivist", "Views", "BilibiliHarvestWindow.xaml.cs"));
        int startCalls = System.Text.RegularExpressions.Regex.Matches(winSrc, @"StartBackgroundCompilationQueue\(").Count;
        int cancelCalls = System.Text.RegularExpressions.Regex.Matches(winSrc, @"CancelBackgroundCompilationQueue\(\)").Count;
        check(startCalls >= 5
            && cancelCalls >= 4
            && winSrc.Contains("RunBackgroundCompilationQueueAsync", StringComparison.Ordinal)
            && winSrc.Contains("ScheduleBackgroundCheckpointFlush(isComplete: _scanCompletedCleanly)", StringComparison.Ordinal),
            $"R5B BilibiliHarvestWindow.xaml.cs auto-starts Stage 3 on scan/resume/import/restore, flushes checkpoint per compilation, and tears down cleanly (starts={startCalls}, cancels={cancelCalls})");

        // 5. UiText.json exact paired EN/ZH entries for all new Stage 3 strings
        using var stream = typeof(UiText).Assembly.GetManifestResourceStream("WallArchivist.UiText.json");
        check(stream is not null, "Embedded UiText.json resource is present for R5B Stage 3 labels");
        if (stream is not null)
        {
            using var doc = System.Text.Json.JsonDocument.Parse(stream);
            var en = doc.RootElement.GetProperty("English");
            check(en.GetProperty("优先搜索").GetString() == "Prioritize"
                && en.GetProperty("立即搜索").GetString() == "Search now"
                && en.GetProperty("正在搜索…").GetString() == "Searching…"
                && en.GetProperty("已置顶优先").GetString() == "Prioritized"
                && en.GetProperty("查看清单").GetString() == "View list"
                && en.GetProperty("未在工坊找到匹配条目").GetString() == "No matching Workshop items found"
                && en.GetProperty("等待后台搜索 {0} 张壁纸…").GetString() == "Queued to search {0} wallpapers…"
                && en.GetProperty("已置顶，即将优先搜索 {0} 张壁纸…").GetString() == "Prioritized — searching {0} wallpapers next…"
                && en.GetProperty("正在搜索 {0} 张壁纸…").GetString() == "Searching {0} wallpapers…"
                && en.GetProperty("展开 {0} 张壁纸").GetString() == "Expand {0} wallpapers"
                && en.GetProperty("合集 · {0} 张壁纸 · 已选 {1} 项").GetString() == "Compilation · {0} wallpapers · {1} selected"
                && en.GetProperty("已匹配 {0} 张工坊壁纸（可展开勾选订阅）").GetString() == "Matched {0} Workshop wallpapers (expand to select)"
                && en.GetProperty("合集条目「{0}」工坊匹配").GetString() == "Workshop match for compilation item \"{0}\"",
                "UiText.json has exact paired EN/ZH entries for all 13 Stage 3 compilation strings");
        }
    }

    private static BilibiliHarvestItem MakeHarvestItem(string bvid, BilibiliHarvestBucket bucket) => new()
    {
        Key = bvid,
        Bucket = bucket,
        Video = new BilibiliVideoItem(
            Aid: 12345,
            Bvid: bvid,
            Title: "Test Video",
            CoverUrl: "https://i0.hdslb.com/test.jpg",
            Description: "",
            PinnedComment: null,
            Tags: [],
            CategoryName: "计算机技术",
            OwnerName: "Tester",
            OwnerMid: 999,
            DurationSeconds: 30,
            SourceKind: BilibiliSourceKind.WatchLater,
            SourceName: "稍后再看",
            FavoriteMediaId: null)
    };

    private static WorkshopRemoteItem MakeWorkshopItem(ulong id) => new(
        Id: id,
        Title: $"WS {id}",
        CleanDescription: "",
        OwnerSteamId: 0,
        CreatedUnix: 0,
        UpdatedUnix: 0,
        FileSizeBytes: 28L * 1024 * 1024,
        VotesUp: 90,
        VotesDown: 10,
        Score: 0.9f,
        Subscriptions: 1000,
        Favorites: 200,
        Tags: [],
        PreviewUrl: "https://steamusercontent.com/test.jpg",
        Rating: WallpaperContentRating.Everyone,
        WallpaperType: "Scene",
        Resolution: "3840 x 2160",
        SourceHint: null,
        IsSubscribedOnSteam: false,
        IsInstalledOnSteam: false);
}
