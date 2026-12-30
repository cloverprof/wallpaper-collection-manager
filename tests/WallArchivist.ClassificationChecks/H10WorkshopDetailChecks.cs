using System;
using System.IO;
using System.Text.RegularExpressions;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class H10WorkshopDetailChecks
{
    public static void Run(Action<bool, string> check)
    {
        var repoRoot = CheckTestHelpers.FindRepoDirectory("WallArchivist", "Views", "WorkshopBrowserWindow.Detail.cs");
        check(repoRoot is not null, "H10 Workshop Detail: locate repository root");
        if (repoRoot is null) return;

        string viewsDir = Path.Combine(repoRoot.FullName, "WallArchivist", "Views");
        string detailCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Detail.cs"));
        string mediaCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Media.cs"));
        string coverCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.CoverLoader.cs"));
        string filtersCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Filters.cs"));

        CheckApprovalHonestyGate(check);
        CheckPreviewUrlAssetMatching(check);
        CheckDetailBlackPreviewFix(detailCs, mediaCs, coverCs, check);
        CheckOpusV4DetailAndFiltersPolish(detailCs, filtersCs, check);
        CheckWorkshopPageSummaryFormatting(check);
        CheckZeroStaticDependencyObjects(detailCs, mediaCs, coverCs, filtersCs, check);
    }

    private static void CheckApprovalHonestyGate(Action<bool, string> check)
    {
        var zeroZh = WorkshopDetailFormatting.FormatApproval(0, 0, hasVoteCounts: true, englishOverride: false);
        var zeroEn = WorkshopDetailFormatting.FormatApproval(0, 0, hasVoteCounts: true, englishOverride: true);
        var nineZh = WorkshopDetailFormatting.FormatApproval(9, 0, hasVoteCounts: true, englishOverride: false);
        var fiveNegZh = WorkshopDetailFormatting.FormatApproval(0, 5, hasVoteCounts: true, englishOverride: false);
        var unknownVotes = WorkshopDetailFormatting.FormatApproval(50, 2, hasVoteCounts: false, englishOverride: false);
        var tenZh = WorkshopDetailFormatting.FormatApproval(9, 1, hasVoteCounts: true, englishOverride: false);
        var tenEn = WorkshopDetailFormatting.FormatApproval(9, 1, hasVoteCounts: true, englishOverride: true);
        var tenNegZh = WorkshopDetailFormatting.FormatApproval(0, 10, hasVoteCounts: true, englishOverride: false);

        check(zeroZh.IsInsufficient && zeroZh.Text == "评价不足" && !zeroZh.Text.Contains("0%", StringComparison.Ordinal) && zeroZh.Tooltip == ""
            && zeroEn.IsInsufficient && zeroEn.Text == "Not enough votes" && !zeroEn.Text.Contains("0%", StringComparison.Ordinal)
            && nineZh.IsInsufficient && nineZh.Text == "评价不足" && !nineZh.Text.Contains("100%", StringComparison.Ordinal) && nineZh.Tooltip == "+9 / -0"
            && fiveNegZh.IsInsufficient && fiveNegZh.Text == "评价不足" && !fiveNegZh.Text.Contains("0%", StringComparison.Ordinal) && fiveNegZh.Tooltip == "+0 / -5"
            && unknownVotes.IsInsufficient && unknownVotes.Text == "评价不足",
            "H10 Approval Gate: VoteCount < 10 or missing counts suppress 0%/100% and render 评价不足 / Not enough votes");

        check(!tenZh.IsInsufficient && tenZh.Text == "90% 好评（+9 / -1）"
            && !tenEn.IsInsufficient && tenEn.Text == "90% positive (+9 / -1)"
            && !tenNegZh.IsInsufficient && tenNegZh.Text == "0% 好评（+0 / -10）",
            "H10 Approval Gate: VoteCount >= 10 renders full approval percentage and vote breakdown in ZH/EN");
    }

    private static void CheckPreviewUrlAssetMatching(Action<bool, string> check)
    {
        const string baseUrl = "https://images.steamusercontent.com/ugc/12345/ABCDEF/";
        string cardUrl = baseUrl + "?imw=512&imh=512&ima=fit&impolicy=Letterbox&imcolor=%23000000&letterbox=false";
        string detailUrl = baseUrl + "?imw=1280&imh=1280&ima=fit&impolicy=Letterbox&imcolor=%23000000&letterbox=false";
        string otherUrl = "https://images.steamusercontent.com/ugc/99999/OTHER/?imw=512&imh=512";

        check(WorkshopDetailFormatting.AreSamePreviewAsset(baseUrl, cardUrl)
            && WorkshopDetailFormatting.AreSamePreviewAsset(cardUrl, detailUrl)
            && !WorkshopDetailFormatting.AreSamePreviewAsset(cardUrl, otherUrl)
            && !WorkshopDetailFormatting.AreSamePreviewAsset(null, cardUrl)
            && !WorkshopDetailFormatting.AreSamePreviewAsset("", detailUrl),
            "H10 Detail Preview: Resize-query-agnostic URL matcher prevents redundant enrichment hero reloads");
    }

    private static void CheckDetailBlackPreviewFix(
        string detailCs,
        string mediaCs,
        string coverCs,
        Action<bool, string> check)
    {
        string showMediaBody = CheckTestHelpers.ExtractMethodBody(mediaCs, "private void ShowDetailMedia(");
        string selectBody = CheckTestHelpers.ExtractMethodBody(mediaCs, "private void SelectPreview(");
        string loadHeroBody = CheckTestHelpers.ExtractMethodBody(mediaCs, "private async Task LoadDetailHeroAsync(");
        string decodeBody = CheckTestHelpers.ExtractMethodBody(mediaCs, "private async Task<WriteableBitmap?> DecodeDetailStillWriteableBitmapAsync(");
        string releaseBody = CheckTestHelpers.ExtractMethodBody(detailCs, "private void ReleaseDetailHeroResources()");
        string clearHeroBody = CheckTestHelpers.ExtractMethodBody(detailCs, "private void ClearHeroBitmap()");

        // 1. Instant grid thumbnail handoff before HD network fetch (zero black flash).
        check(showMediaBody.Contains("TryShowCachedGridPreview(detail);", StringComparison.Ordinal)
            && mediaCs.Contains("TryGetCachedCardPreview(detail.Id", StringComparison.Ordinal)
            && mediaCs.Contains("PinDetailHeroCard(detail.Id);", StringComparison.Ordinal)
            && coverCs.Contains("private bool TryGetCachedCardPreview(", StringComparison.Ordinal),
            "H10 Black Preview Fix: Immediately hands off cached/realized grid cover with LRU pin as instant first frame");

        // 2. Replaces BitmapImage(AutoPlay=false) black Frame-0 freeze with off-thread WIC non-blank GIF frame picker -> WriteableBitmap.CopyToBuffer.
        check(!mediaCs.Contains("DecodeStillAsync(", StringComparison.Ordinal)
            && !mediaCs.Contains("new BitmapImage", StringComparison.Ordinal)
            && decodeBody.Contains("DecodeStaticSoftwareBitmapAsync(", StringComparison.Ordinal)
            && decodeBody.Contains("WorkshopPreviewFormatHelper.IsGifBytes(bytes)", StringComparison.Ordinal)
            && decodeBody.Contains("new WriteableBitmap(w, h);", StringComparison.Ordinal)
            && decodeBody.Contains("softBmp.CopyToBuffer(bitmap.PixelBuffer);", StringComparison.Ordinal)
            && decodeBody.Contains("softBmp.Dispose();", StringComparison.Ordinal),
            "H10 Black Preview Fix: Detail hero & thumbnails decode via non-blank GIF frame picker into owned WriteableBitmap (zero Frame-0 black freeze, zero RO_E_CLOSED)");

        // 3. SelectPreview preserves already-painted primary thumbnail while upgrading to HD, and LoadDetailHeroAsync has full fallback ladder.
        check(selectBody.Contains("TryShowCachedGridPreview(active);", StringComparison.Ordinal)
            && selectBody.Contains("else if (_detailHeroItemId != id)", StringComparison.Ordinal)
            && loadHeroBody.Contains("bool alreadyShowingItem = isPrimaryPreview && _detailHeroItemId == id && _detailHeroImage?.Source is not null;", StringComparison.Ordinal)
            && loadHeroBody.Contains("_diskCache is { } diskCache", StringComparison.Ordinal)
            && loadHeroBody.Contains("DownloadCardPreviewAsync(url, token)", StringComparison.Ordinal)
            && loadHeroBody.Contains("UnpinDetailHeroCard();", StringComparison.Ordinal),
            "H10 Black Preview Fix: Preserves instant thumbnail during HD upgrade and falls back to disk cache / 512px card URL on oversize or failure");

        // 4. Clean cancellation, unpinning, and disposal on close/switch/eviction.
        check(releaseBody.Contains("++_heroGeneration;", StringComparison.Ordinal)
            && releaseBody.Contains("_mediaCts?.Cancel();", StringComparison.Ordinal)
            && releaseBody.Contains("_mediaCts?.Dispose();", StringComparison.Ordinal)
            && clearHeroBody.Contains("UnpinDetailHeroCard();", StringComparison.Ordinal)
            && clearHeroBody.Contains("_previewCache?.ClearDetailHero();", StringComparison.Ordinal)
            && coverCs.Contains("UnpinDetailHeroCard();", StringComparison.Ordinal),
            "H10 Black Preview Fix: Cleanly invalidates generation, cancels CTS, unpins borrowed card cover, and clears detail hero cache on close/switch/eviction");
    }

    private static void CheckOpusV4DetailAndFiltersPolish(
        string detailCs,
        string filtersCs,
        Action<bool, string> check)
    {
        string bindBody = CheckTestHelpers.ExtractMethodBody(detailCs, "private void BindDetail(");
        string initBody = CheckTestHelpers.ExtractMethodBody(detailCs, "private void InitializeDetailDrawer()");
        string themeBody = CheckTestHelpers.ExtractMethodBody(detailCs, "private void UpdateDetailDrawerTheme(");
        string resBody = CheckTestHelpers.ExtractMethodBody(filtersCs, "private Border BuildResolutionSection()");

        // 1. Detail approval uses WorkshopDetailFormatting with TextSecondary when insufficient (zero 0% 好评 at 0 votes).
        check(bindBody.Contains("WorkshopDetailFormatting.FormatApproval(item.VotesUp, item.VotesDown, item.HasVoteCounts)", StringComparison.Ordinal)
            && bindBody.Contains("approvalDisplay.IsInsufficient ? _textSecondaryBrush : null", StringComparison.Ordinal)
            && !bindBody.Contains("item.ApprovalPercent}% 好评", StringComparison.Ordinal),
            "H10 V4 Detail: 口碑 tile uses WorkshopDetailFormatting with TextSecondary fallback (zero 0% 好评 on <10 votes)");

        // 2. Orphan half-row 年龄分级 tile eliminated via 2-column symmetric span.
        check(bindBody.Contains("SpanTrailingOddCell(_detailStatsHost);", StringComparison.Ordinal)
            && detailCs.Contains("Grid.SetColumnSpan(last, 2);", StringComparison.Ordinal),
            "H10 V4 Detail: Trailing odd stat tile (年龄分级) spans 2 columns symmetrically (zero orphan half-row tile)");

        // 3. Description 24px bottom fade mask above CTA dock.
        check(initBody.Contains("Padding = new Thickness(12, 12, 12, 28)", StringComparison.Ordinal)
            && initBody.Contains("_detailScrollFadeMask = new Border { Height = 24,", StringComparison.Ordinal)
            && initBody.Contains("IsHitTestVisible = false,", StringComparison.Ordinal)
            && initBody.Contains("Background = _detailScrollFadeBrush,", StringComparison.Ordinal)
            && themeBody.Contains("_detailScrollFadeBrush.GradientStops[0].Color =", StringComparison.Ordinal)
            && themeBody.Contains("_detailScrollFadeBrush.GradientStops[1].Color =", StringComparison.Ordinal)
            && detailCs.Contains("private void UpdateDetailScrollFadeVisibility()", StringComparison.Ordinal),
            "H10 V4 Detail: 24px bottom gradient fade mask softens description cutoff above CTA dock across Dark/Light/HC");

        // 4. Orphan half-row 动态分辨率 filter chip eliminated via 2-column symmetric span.
        check(resBody.Contains("if (i == items.Length - 1 && items.Length % 2 == 1)", StringComparison.Ordinal)
            && resBody.Contains("Grid.SetColumnSpan(tb, 2);", StringComparison.Ordinal),
            "H10 V4 Filters: Trailing odd resolution chip (动态分辨率) spans 2 columns symmetrically (zero orphan half-row chip)");
    }

    private static void CheckWorkshopPageSummaryFormatting(Action<bool, string> check)
    {
        static WorkshopBrowseItem MakeItem(ulong id, string title, long bytes, bool installed = false) =>
            WorkshopBrowseItem.FromRemoteItem(new WorkshopRemoteItem(
                id, title, "", 76561198000000001UL, 1700000000, 1700000100, bytes,
                10, 1, 0.9f, 100, 50, ["scene"], "", WallpaperContentRating.Everyone, "scene", "1920 x 1080", null,
                installed, installed));

        var items = new[]
        {
            MakeItem(1, "A", 10_000_000),
            MakeItem(2, "B", 10_000_000, installed: true),
            MakeItem(3, "C", 10_000_000),
            MakeItem(4, "D", 500_000_000)
        };

        var resInstalled = WorkshopBrowseSessionHelper.FilterVisibleItemsWithCounts(
            items, WallpaperRatingFilter.All, hideLocallyInstalled: true, id => id == 3, sizeFilter: null);
        check(resInstalled.Visible.Count == 2 && resInstalled.HiddenInstalledCount == 2 && resInstalled.HiddenOtherCount == 0,
            "Workshop Page Summary: FilterVisibleItemsWithCounts counts hidden locally/Steam-installed items separately");

        var resBoth = WorkshopBrowseSessionHelper.FilterVisibleItemsWithCounts(
            items, WallpaperRatingFilter.All, hideLocallyInstalled: true, id => id == 3,
            new WorkshopFileSizeFilter(null, 100L * 1024 * 1024));
        check(resBoth.Visible.Count == 1 && resBoth.HiddenInstalledCount == 2 && resBoth.HiddenOtherCount == 1,
            "Workshop Page Summary: FilterVisibleItemsWithCounts separates hidden installed vs size/rating filtered counts");

        string headerInstalled = WorkshopBrowseSessionHelper.FormatResultSummary(28, 30, 123456, 2, 0, "Web SSR", 30, hasLocalFilter: true);
        string footerInstalled = WorkshopBrowseSessionHelper.FormatPageEndSummary(1, "1000+", 28, 2, 0, "Web SSR", 30);
        string footerCleanNative = WorkshopBrowseSessionHelper.FormatPageEndSummary(2, "50", 50, 0, 0, "Steam 本地", 50);
        string tooltipInstalled = WorkshopBrowseSessionHelper.FormatResultSummaryTooltip("Web SSR", 30, 2, 0);

        check(headerInstalled.Contains("本页 28 项", StringComparison.Ordinal)
            && headerInstalled.Contains("已隐藏 2 项库中已有", StringComparison.Ordinal)
            && headerInstalled.Contains("每页最多 30 项", StringComparison.Ordinal)
            && footerInstalled.Contains("已隐藏 2 项库中已有", StringComparison.Ordinal)
            && footerInstalled.Contains("Web SSR 每页最多 30 项", StringComparison.Ordinal)
            && footerCleanNative.Contains("Steam 本地 每页最多 50 项", StringComparison.Ordinal)
            && tooltipInstalled.Contains("当前通道每页最多拉取 30 项", StringComparison.Ordinal),
            "Workshop Page Summary: Header, footer, and tooltip explicitly display hidden-in-library count and channel max per page");
    }

    private static void CheckZeroStaticDependencyObjects(
        string detailCs,
        string mediaCs,
        string coverCs,
        string filtersCs,
        Action<bool, string> check)
    {
        static bool HasStaticDo(string src) => Regex.IsMatch(
            src,
            @"\bstatic\s+(?:readonly\s+)?(?:SolidColorBrush|LinearGradientBrush|AcrylicBrush|Brush|DependencyObject|BitmapImage|WriteableBitmap|Image)\b");

        check(!HasStaticDo(detailCs) && !HasStaticDo(mediaCs) && !HasStaticDo(coverCs) && !HasStaticDo(filtersCs),
            "H10 Guard: Zero static DependencyObject/Brush/Image fields across Detail/Media/CoverLoader/Filters");
    }
}
