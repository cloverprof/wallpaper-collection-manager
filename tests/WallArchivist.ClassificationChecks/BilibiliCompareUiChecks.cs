using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class BilibiliCompareUiChecks
{
    public static void Run(Action<bool, string> check)
    {
        TestTypeLocalization(check);
        TestResolutionNormalization(check);
        TestFileSize(check);
        TestTemplateDispatch(check);
        TestPreviewVsSelectedPreservation(check);
        TestSourceSummary(check);
        TestTabCountsFromSummary(check);
        TestV3WindowTeardownGuards(check);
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

    private static void TestFileSize(Action<bool, string> check)
    {
        check(BilibiliCompareViewModel.FormatFileSize(0L) == "—", "0 bytes -> —");
        check(BilibiliCompareViewModel.FormatFileSize(512L) == "1 KB", "512 bytes rounds up to 1 KB");
        check(BilibiliCompareViewModel.FormatFileSize(28L * 1024 * 1024) == "28.0 MB", "28 MiB -> 28.0 MB");
        check(BilibiliCompareViewModel.FormatFileSize((long)(1.5 * 1024 * 1024 * 1024)) == "1.5 GB", "1.5 GiB -> 1.5 GB");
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

        check(BilibiliCompareViewModel.IsCandidateSelected(item, 11),
            "Selected candidate 11 reports selected");
        check(!BilibiliCompareViewModel.IsCandidateSelected(item, 22),
            "Previewed candidate 22 does NOT appear selected");

        item.SelectedWorkshopIds.Add(22);
        check(BilibiliCompareViewModel.IsCandidateSelected(item, 11) && BilibiliCompareViewModel.IsCandidateSelected(item, 22),
            "Multi-selected item preserves both selected IDs");
    }

    private static void TestSourceSummary(Action<bool, string> check)
    {
        var (emptySum, _) = BilibiliCompareViewModel.FormatSourceSummary(false, []);
        check(emptySum == "未选择来源", "Empty source summary renders 未选择来源");

        var (singleSum, singleTip) = BilibiliCompareViewModel.FormatSourceSummary(true, []);
        check(singleSum == "稍后再看" && singleTip == "稍后再看", "Single Watch Later source summary");

        var (multiSum, multiTip) = BilibiliCompareViewModel.FormatSourceSummary(true, ["壁纸", "动态", "精选"]);
        check(multiSum == "稍后再看 + 3" && multiTip == "稍后再看、壁纸、动态、精选",
            "Multi source summary collapses cleanly with full tooltip");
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

    private static void TestV3WindowTeardownGuards(Action<bool, string> check)
    {
        var dir = CheckTestHelpers.FindRepoDirectory("WallArchivist", "Views", "BilibiliHarvestWindow.xaml.cs");
        check(dir is not null, "Locate repository root for V3 window teardown guards");
        if (dir is null) return;

        string wheelSrc = File.ReadAllText(Path.Combine(dir.FullName, "WallArchivist", "Views", "BilibiliHarvestWindow.Wheel.cs"));
        string winSrc = File.ReadAllText(Path.Combine(dir.FullName, "WallArchivist", "Views", "BilibiliHarvestWindow.xaml.cs"));
        check(wheelSrc.Contains("CompositionTarget.Rendering -= OnWheelCompositionTick;", StringComparison.Ordinal)
            && winSrc.Contains("DisposeWheel();", StringComparison.Ordinal)
            && winSrc.Contains("DisposeImagePipeline();", StringComparison.Ordinal)
            && winSrc.Contains("CancelBackgroundCompilationQueue();", StringComparison.Ordinal),
            "V3 window detaches CompositionTarget.Rendering and cleans up wheel, image pipeline, and compilation queue");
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
