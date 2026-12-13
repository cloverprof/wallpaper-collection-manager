using System.Globalization;
using WallArchivist.Services;

internal static class ScreenshotImportChecks
{
    public static void Run(Action<bool, string> check)
    {
        RunCardDetectionChecks(check);
        RunTitleCleaningAndIdChecks(check);
        RunVisualScoringAndCoordinatorChecks(check).GetAwaiter().GetResult();
        Console.WriteLine("Screenshot import checks passed.");
    }

    private static void RunCardDetectionChecks(Action<bool, string> check)
    {
        // 1. Dark-mode 5-column x 3-row grid with header, nav buttons, right floating button & dim UP footer lines
        var (darkImg, dw, dh) = RenderSyntheticGrid(
            cols: 5, rows: 3, cardW: 280, cardH: 158, gapX: 18, gapY: 120,
            marginLeft: 40, marginTop: 150,
            bgR: 23, bgG: 24, bgB: 26,
            addHeaderChrome: true, truncateBottomRow: false);
        var darkDet = ScreenshotCardDetector.Detect(darkImg, dw, dh);
        check(darkDet.IsDarkBackground, "CardDetector identifies dark-mode background");
        check(darkDet.Cards.Count == 15 && darkDet.EstimatedColumns == 5,
            $"CardDetector locates all 15 cards in a 5x3 dark grid without header/button false positives (got {darkDet.Cards.Count}, cols={darkDet.EstimatedColumns})");
        check(darkDet.Cards.All(c => !c.IsTruncated && !c.TitleRect.IsEmpty),
            "Non-truncated cards receive valid below-cover title regions");
        // Verify natural reading order (row-major, left-to-right)
        bool ordered = true;
        for (int i = 1; i < darkDet.Cards.Count; i++)
        {
            var prev = darkDet.Cards[i - 1];
            var cur = darkDet.Cards[i];
            if (cur.RowIndex < prev.RowIndex || (cur.RowIndex == prev.RowIndex && cur.CoverRect.X <= prev.CoverRect.X))
                ordered = false;
        }
        check(ordered, "CardDetector sorts detected cards strictly in top-to-bottom, left-to-right reading order");

        // 2. Light-mode 3-column x 2-row grid (proves layout is NOT hardcoded to 5 columns or dark mode)
        var (lightImg, lw, lh) = RenderSyntheticGrid(
            cols: 3, rows: 2, cardW: 320, cardH: 180, gapX: 24, gapY: 110,
            marginLeft: 32, marginTop: 90,
            bgR: 246, bgG: 247, bgB: 248,
            addHeaderChrome: true, truncateBottomRow: false);
        var lightDet = ScreenshotCardDetector.Detect(lightImg, lw, lh);
        check(!lightDet.IsDarkBackground, "CardDetector identifies light-mode background");
        check(lightDet.Cards.Count == 6 && lightDet.EstimatedColumns == 3,
            $"CardDetector handles 3-column light-mode grid without hardcoded column count (got {lightDet.Cards.Count}, cols={lightDet.EstimatedColumns})");

        // 3. 125% DPI scaled 4-column grid with a bottom-truncated row
        var (truncImg, tw, th) = RenderSyntheticGrid(
            cols: 4, rows: 2, cardW: 350, cardH: 196, gapX: 22, gapY: 130,
            marginLeft: 36, marginTop: 80,
            bgR: 24, bgG: 25, bgB: 28,
            addHeaderChrome: false, truncateBottomRow: true);
        var truncDet = ScreenshotCardDetector.Detect(truncImg, tw, th);
        check(truncDet.Cards.Count == 8 && truncDet.EstimatedColumns == 4,
            $"CardDetector locates 4-column 125%-scale grid including truncated bottom row (got {truncDet.Cards.Count}, cols={truncDet.EstimatedColumns})");
        check(truncDet.Cards.Take(4).All(c => !c.IsTruncated) && truncDet.Cards.Skip(4).All(c => c.IsTruncated),
            "CardDetector marks bottom-edge clipped cards as IsTruncated while keeping intact top row unmarked");

        // 4. Single-cover image fallback (no grid, no title)
        var singleCover = MakePatternArtwork(320, 180, seed: 7);
        var singleDet = ScreenshotCardDetector.Detect(singleCover, 320, 180);
        check(singleDet.Cards.Count == 1 && singleDet.Cards[0].IsSingleImageFallback,
            "CardDetector falls back to a single cover entry when screenshot is a standalone wallpaper image");
    }

    private static void RunTitleCleaningAndIdChecks(Action<bool, string> check)
    {
        // Acceptance table cases
        var c1 = ScreenshotTitleCleaner.Analyze("晨光赴旅 ｜ 【4K】动态壁纸分享");
        check(c1.CleanedQuery == "晨光赴旅" && c1.ExtractedSpecs.Contains("4K") && c1.Suitability == ScreenshotCardSuitability.Normal,
            $"Clean 1: 晨光赴旅 (got '{c1.CleanedQuery}')");

        var c2 = ScreenshotTitleCleaner.Analyze("辉光落羽 ｜ 动态壁纸分享");
        check(c2.CleanedQuery == "辉光落羽" && c2.Suitability == ScreenshotCardSuitability.Normal,
            $"Clean 2: 辉光落羽 (got '{c2.CleanedQuery}')");

        var c3 = ScreenshotTitleCleaner.Analyze("【4K】流萤-携漫天星光而来 ｜ 动态壁纸分享");
        check(c3.CleanedQuery.Contains("流萤") && c3.CleanedQuery.Contains("携漫天星光而来") && !c3.CleanedQuery.Contains("动态壁纸分享"),
            $"Clean 3: preserves 流萤 and 携漫天星光而来 (got '{c3.CleanedQuery}')");

        var c4 = ScreenshotTitleCleaner.Analyze("【PROJECT NEON】GEMINI 动态壁纸 ｜ 2K 60fps 纯代码渲染");
        check(c4.CleanedQuery.Contains("PROJECT NEON") && c4.CleanedQuery.Contains("GEMINI")
            && c4.ExtractedSpecs.Contains("2K") && c4.ExtractedSpecs.Contains("60fps"),
            $"Clean 4: preserves PROJECT NEON and GEMINI and extracts specs (got '{c4.CleanedQuery}')");

        var c5 = ScreenshotTitleCleaner.Analyze("【4k 120帧 动态壁纸】与你共享蔚蓝晴空 -- 22 33");
        check(c5.CleanedQuery.Contains("与你共享蔚蓝晴空") && c5.CleanedQuery.Contains("22 33")
            && c5.ExtractedSpecs.Contains("4K") && c5.ExtractedSpecs.Contains("120帧"),
            $"Clean 5: preserves '22 33' (got '{c5.CleanedQuery}')");

        var c6 = ScreenshotTitleCleaner.Analyze("【Wallpaper】无职转生05！壁纸推荐！");
        check(c6.CleanedQuery == "无职转生05",
            $"Clean 6: preserves '无职转生05' (got '{c6.CleanedQuery}')");

        // Showcase / collection / prompt videos must NEVER auto-select
        var s1 = ScreenshotTitleCleaner.Analyze("[Krea2]个人艺术创作集");
        var s2 = ScreenshotTitleCleaner.Analyze("[Krea2] 个人作品展示集");
        var s3 = ScreenshotTitleCleaner.Analyze("《白垩光》精选提示词展示");
        check(s1.Suitability == ScreenshotCardSuitability.ReviewShowcaseOrCollection
            && s2.Suitability == ScreenshotCardSuitability.ReviewShowcaseOrCollection
            && s3.Suitability == ScreenshotCardSuitability.ReviewShowcaseOrCollection,
            "Portfolio, artwork showcase, and prompt display titles are flagged as ReviewShowcaseOrCollection");

        // Exact Workshop ID priority vs Bilibili/noise exclusion
        var idUrl = ScreenshotTitleCleaner.Analyze("推荐壁纸 https://steamcommunity.com/sharedfiles/filedetails/?id=3262683806 4K 60fps");
        check(idUrl.DetectedWorkshopIds.SequenceEqual([3262683806UL])
            && idUrl.IdSource == ScreenshotIdSourceKind.ExplicitWorkshopUrl
            && idUrl.Suitability == ScreenshotCardSuitability.ExactWorkshopId,
            "Explicit Workshop URL is prioritized as ExactWorkshopId");

        var idLabel = ScreenshotTitleCleaner.Analyze("流萤壁纸 工坊ID：3849613094");
        check(idLabel.DetectedWorkshopIds.SequenceEqual([3849613094UL])
            && idLabel.IdSource == ScreenshotIdSourceKind.ExplicitLabeledId,
            "Explicitly labeled Workshop ID is extracted cleanly");

        var bilibiliNoise = ScreenshotTitleCleaner.Analyze(
            "稍后再看 310 https://www.bilibili.com/video/BV1GeoaYFEcv av987654321 UID:1234567890 播放 3074 时长 03:12 20261213 3840x2160");
        check(bilibiliNoise.DetectedWorkshopIds.Length == 0,
            $"Bilibili URLs, BV/av, UID, play counts, durations, dates, and resolutions are NEVER treated as Workshop IDs (got: {string.Join(",", bilibiliNoise.DetectedWorkshopIds)})");

        // Non-wallpaper ASMR / audio-drama videos in mixed Bilibili watch-later lists must NOT auto-select
        var asmr1 = ScreenshotTitleCleaner.Analyze("ASMR 孤僻转校生太黏人，掏耳低语把我彻底沦陷");
        var asmr2 = ScreenshotTitleCleaner.Analyze("【剧情助眠】女上司的睡前面谈");
        var asmr3 = ScreenshotTitleCleaner.Analyze("【舔耳/男性向/中文音声/助眠】采耳店的特别活动");
        check(asmr1.Suitability == ScreenshotCardSuitability.ReviewShowcaseOrCollection
            && asmr2.Suitability == ScreenshotCardSuitability.ReviewShowcaseOrCollection
            && asmr3.Suitability == ScreenshotCardSuitability.ReviewShowcaseOrCollection,
            "ASMR / audio-drama / sleep-aid videos are flagged non-auto-select");

        // Mixed boilerplate bracket like [krea2_动态壁纸]WHITEFIELD ASCENT cleans to WHITEFIELD ASCENT
        var wf = ScreenshotTitleCleaner.Analyze("[krea2_动态壁纸]WHITEFIELD ASCENT");
        check(wf.CleanedQuery == "WHITEFIELD ASCENT",
            $"Mixed boilerplate prefix bracket cleans cleanly (got '{wf.CleanedQuery}')");
    }

    private static async Task RunVisualScoringAndCoordinatorChecks(Action<bool, string> check)
    {
        // Build two visually distinct wallpaper artworks + badge-overlaid Bilibili versions + 1:1 cropped Workshop preview
        const int w = 256, h = 144;
        byte[] artA = MakePatternArtwork(w, h, seed: 101); // warm crimson/gold left-diagonal composition
        byte[] artB = MakePatternArtwork(w, h, seed: 202); // cool cyan/indigo right-diagonal composition
        byte[] artC = MakePatternArtwork(w, h, seed: 303); // emerald forest horizontal composition

        // Add simulated Bilibili corner badges (4K HDR top-right, play count bottom-left, duration bottom-right)
        byte[] biliCoverA = AddSimulatedBilibiliBadges(artA, w, h);
        byte[] biliCoverB = AddSimulatedBilibiliBadges(artB, w, h);
        // Simulate brightness/gamma shift + 1:1 square center crop on Workshop preview for A
        byte[] workshopPrevA = CropCenterSquareAndShiftBrightness(artA, w, h, brightnessDelta: 12);
        byte[] workshopPrevB = ShiftBrightness(artB, w, h, brightnessDelta: -10);
        byte[] workshopPrevC = artC;

        const string sameTitle = "战双帕弥什Punishing Gray Ravenパニシング：グレイレイヴン";
        var itemA = MakeItem(3000000001UL, sameTitle, "mock://preview/a");
        var itemB = MakeItem(3000000002UL, sameTitle, "mock://preview/b");
        var itemC = MakeItem(3000000003UL, sameTitle, "mock://preview/c");
        var itemExplicit = MakeItem(3262683806UL, "今汐 4K 动态壁纸", "mock://preview/a");
        var itemConflict = MakeItem(3999000111UL, "Completely Different Racing Car Wallpaper", "mock://preview/c");
        var itemInstalled = MakeItem(3000000099UL, "Already Installed Wallpaper", "mock://preview/a");
        var itemShowcase = MakeItem(3000000088UL, "个人艺术创作集", "mock://preview/a");

        var gateway = new MockWorkshopGateway(
            searchResponses: new()
            {
                [sameTitle] = [itemC, itemB, itemA],
                ["Krea2 个人艺术创作集"] = [itemShowcase],
                ["已入库测试壁纸"] = [itemInstalled],
                ["失败测试行"] = [] // triggers simulated exception in gateway
            },
            idResponses: new()
            {
                [itemExplicit.Id] = itemExplicit,
                [itemConflict.Id] = itemConflict
            },
            decodedPreviews: new()
            {
                ["mock://preview/a"] = new(workshopPrevA, h, h),
                ["mock://preview/b"] = new(workshopPrevB, w, h),
                ["mock://preview/c"] = new(workshopPrevC, w, h)
            },
            installedIds: [itemInstalled.Id],
            failOnQuery: "失败测试行");

        var coord = new ScreenshotImportCoordinator(gateway);

        // Batch 1:
        // - Card 1 & Card 2: SAME title ("战双帕弥什..."), DIFFERENT covers (A vs B)
        // - Card 3: Duplicate of Cover A (to verify two sources picking same ID deduplicate to 1 subscribe call!)
        // - Card 4: Showcase/portfolio ("个人艺术创作集") -> must NOT auto-select
        // - Card 5: Mixed input with explicit Workshop URL -> uses QueryByIdsAsync
        // - Card 6: OCR bare candidate ID whose Steam title conflicts with card title -> must NOT auto-select
        // - Card 7: Single-row failure -> must NOT abort other cards
        var batch1 = coord.AppendRecognizedBatch("batch-1",
        [
            (MakeCard(0, w, h), biliCoverA, ScreenshotTitleCleaner.Analyze(sameTitle)),
            (MakeCard(1, w, h), biliCoverB, ScreenshotTitleCleaner.Analyze(sameTitle)),
            (MakeCard(2, w, h), biliCoverA, ScreenshotTitleCleaner.Analyze(sameTitle)),
            (MakeCard(3, w, h), biliCoverA, ScreenshotTitleCleaner.Analyze("[Krea2]个人艺术创作集")),
            (MakeCard(4, w, h), biliCoverA, ScreenshotTitleCleaner.Analyze("今汐 https://steamcommunity.com/sharedfiles/filedetails/?id=3262683806")),
            (MakeCard(5, w, h), biliCoverA, ScreenshotTitleCleaner.Analyze("晨光赴旅 3999000111")),
            (MakeCard(6, w, h), biliCoverA, ScreenshotTitleCleaner.Analyze("失败测试行"))
        ]);

        // Zero Steam calls before user triggers search!
        check(gateway.SearchCallCount == 0 && gateway.QueryByIdCallCount == 0 && gateway.SubscribeCallCount == 0,
            "Zero Steam search or subscribe calls occur during local recognition before user clicks Batch Search");

        await coord.SearchCardsAsync(
            batch1,
            WorkshopSearchSort.Relevance,
            requiredTypeTag: null,
            ratingFilter: WallpaperRatingFilter.Everyone | WallpaperRatingFilter.Questionable | WallpaperRatingFilter.Unknown,
            maxCandidatesPerCard: 5,
            progress: null,
            onCardUpdated: null,
            CancellationToken.None);

        // Shared query cache: sameTitle queried ONCE across Cards 1, 2, 3!
        check(gateway.SearchCallsByTerm.GetValueOrDefault(sameTitle) == 1,
            $"Identical titles share a single Steam query cache hit (calls={gateway.SearchCallsByTerm.GetValueOrDefault(sameTitle)})");

        // Same-title different-cover independent ranking!
        check(batch1[0].Candidates.Count == 3 && batch1[0].Candidates[0].Item.Id == itemA.Id
            && batch1[0].TopConfidence == ScreenshotMatchConfidence.High
            && batch1[0].SelectedCandidateId == itemA.Id,
            $"Same-title Card 1 ranks Cover A (#{batch1[0].Candidates.FirstOrDefault()?.Item.Id}) #1 with High confidence");
        check(batch1[1].Candidates.Count == 3 && batch1[1].Candidates[0].Item.Id == itemB.Id
            && batch1[1].TopConfidence == ScreenshotMatchConfidence.High
            && batch1[1].SelectedCandidateId == itemB.Id,
            $"Same-title Card 2 independently ranks Cover B (#{batch1[1].Candidates.FirstOrDefault()?.Item.Id}) #1 with High confidence");

        // Card 3 also picks itemA -> verify deduplication!
        check(batch1[2].SelectedCandidateId == itemA.Id,
            "Duplicate source Card 3 also selects itemA");

        // Card 4 (showcase/portfolio) MUST remain unselected!
        check(batch1[3].SelectedCandidateId is null && batch1[3].TopConfidence != ScreenshotMatchConfidence.High,
            "Portfolio/showcase card never auto-selects any Workshop item");

        // Card 5 (explicit URL) uses QueryByIdsAsync and matches itemExplicit
        check(batch1[4].SelectedCandidateId == itemExplicit.Id && batch1[4].TopConfidence == ScreenshotMatchConfidence.High,
            "Mixed-input explicit Workshop URL card resolves directly by ID");

        // Card 6 (OCR bare ID with title conflict + different cover) MUST remain unselected with conflict review note!
        check(batch1[5].SelectedCandidateId is null && batch1[5].Candidates.Any(c => c.HasTitleConflict),
            "OCR-extracted bare Workshop ID with conflicting title is flagged for review and left unselected");

        // Card 7 (single-row failure) failed gracefully without breaking Cards 1-6
        check(batch1[6].SearchState == ScreenshotCardSearchState.Failed && !string.IsNullOrEmpty(batch1[6].ErrorMessage),
            "Single-row search failure is isolated to that row");

        // Append Batch 2 (already-installed wallpaper): must preserve Batch 1 selections!
        var batch2 = coord.AppendRecognizedBatch("batch-2",
        [
            (MakeCard(0, w, h), biliCoverA, ScreenshotTitleCleaner.Analyze("已入库测试壁纸"))
        ]);
        await coord.SearchCardsAsync(
            batch2,
            WorkshopSearchSort.Relevance,
            requiredTypeTag: null,
            ratingFilter: WallpaperRatingFilter.All,
            maxCandidatesPerCard: 5,
            progress: null,
            onCardUpdated: null,
            CancellationToken.None);

        check(batch1[0].SelectedCandidateId == itemA.Id && batch1[1].SelectedCandidateId == itemB.Id,
            "Appending and searching a second screenshot batch preserves earlier confirmed selections");
        check(batch2[0].SelectedCandidateId is null,
            "Already-installed high-confidence wallpaper is NOT pre-selected for re-subscription");

        // Verify deduplicated summary counts before confirmation
        var summary = coord.BuildSummary();
        check(summary.SelectedGroups == 4 && summary.UniqueSelectedCount == 3
            && summary.SelectionRefCounts[itemA.Id] == 2
            && summary.AlreadyInstalledOrSubscribedCount == 1
            && summary.WillSubscribeIds.OrderBy(x => x).SequenceEqual([itemA.Id, itemB.Id, itemExplicit.Id]),
            $"Summary deduplicates 4 selected source groups into 3 unique new IDs (groups={summary.SelectedGroups}, unique={summary.UniqueSelectedCount}, willSub={summary.WillSubscribeCount}, owned={summary.AlreadyInstalledOrSubscribedCount})");

        // CRITICAL: Zero subscribe calls BEFORE explicit confirmation!
        check(gateway.SubscribeCallCount == 0,
            "Zero SubscribeAsync requests are sent before user explicitly clicks confirm");

        // Explicit confirmation submits ONLY deduplicated selected unsubscribed IDs
        var subResult = await coord.SubmitConfirmedSelectionAsync(progress: null, CancellationToken.None);
        check(gateway.SubscribeCallCount == 1
            && gateway.LastSubscribedIds.OrderBy(x => x).SequenceEqual([itemA.Id, itemB.Id, itemExplicit.Id])
            && subResult.Succeeded.Count == 3,
            "Explicit confirmation submits exactly 1 batch with deduplicated selected IDs only");

        // Missing cover -> never High confidence (left unselected)
        var noCoverRank = ScreenshotVisualScorer.RankCandidates(
            ScreenshotTitleCleaner.Analyze("晨光赴旅"),
            sourceCover: null,
            [MakeItem(3888000001UL, "晨光赴旅", "mock://none")],
            new Dictionary<ulong, CoverVisualProfile?>());
        check(noCoverRank.RecommendedCandidateId is null && noCoverRank.TopConfidence == ScreenshotMatchConfidence.Review,
            "Missing cover visual comparison leaves candidate unselected for manual review");

        // Close runner-up -> never High confidence (left unselected)
        var closeA = ScreenshotVisualScorer.CreateProfile(artA, w, h);
        var closeRank = ScreenshotVisualScorer.RankCandidates(
            ScreenshotTitleCleaner.Analyze("流萤-携漫天星光而来"),
            closeA,
            [MakeItem(3849613094UL, "流萤-携漫天星光而来", ""), MakeItem(3850441986UL, "流萤-携漫天星光而来", "")],
            new Dictionary<ulong, CoverVisualProfile?> { [3849613094UL] = closeA, [3850441986UL] = closeA });
        check(closeRank.RecommendedCandidateId is null && closeRank.TopConfidence == ScreenshotMatchConfidence.Review,
            "Close/duplicate top-2 candidates leave selection empty for manual review");

        // Cancellation test: pre-canceled token cancels cleanly without throwing unexpected errors or corrupting prior selections
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        bool canceledCleanly = false;
        try
        {
            await coord.SearchCardsAsync(batch1, WorkshopSearchSort.Relevance, null, WallpaperRatingFilter.All, 4, null, null, cts.Token);
        }
        catch (OperationCanceledException)
        {
            canceledCleanly = true;
        }
        check(canceledCleanly && batch1[0].SelectedCandidateId == itemA.Id,
            "Canceling a search aborts cleanly and preserves prior confirmed selections");

        // Type & File-Size Cap filter test (e.g., <= 200 MB and Scene/Web only)
        var hugeVideo = itemA with { Id = 3000000777UL, FileSizeBytes = 260L * 1024 * 1024, WallpaperType = "video" };
        var compactWeb = itemB with { Id = 3000000888UL, FileSizeBytes = 25L * 1024 * 1024, WallpaperType = "web" };
        var sizeFilter = new WorkshopCandidateFilter(
            AllowedTypes: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "web", "scene" },
            MaxFileSizeBytes: 200L * 1024 * 1024);
        check(sizeFilter.IsOverSizeLimit(hugeVideo) && sizeFilter.IsTypeExcluded(hugeVideo) && !sizeFilter.Allows(hugeVideo)
            && sizeFilter.Allows(compactWeb),
            "WorkshopCandidateFilter enforces both 200 MB size cap and Video/Web/Scene type allow-list");

        // Tightening coordinator filter automatically deselects items that exceed the new cap
        coord.SetFilter(new WorkshopCandidateFilter(MaxFileSizeBytes: 5L * 1024 * 1024));
        check(batch1[0].SelectedCandidateId is null && coord.BuildSummary().WillSubscribeCount == 0,
            "Tightening file-size limit deselects over-cap candidates cleanly");
        coord.SetFilter(WorkshopCandidateFilter.Default);

        // Unmatched / failed collage & AI report export test
        var unmatched = ScreenshotUnmatchedCollageExporter.SelectUnmatchedCards(coord.Cards, coord.IsInstalledOrSubscribed);
        check(unmatched.Any(c => c.SearchState == ScreenshotCardSearchState.Failed)
            && !unmatched.Any(c => c.Key == batch2[0].Key),
            "Unmatched selector includes failed/review cards and excludes already-installed high-confidence matches");
        var collage = ScreenshotUnmatchedCollageExporter.BuildCollage(unmatched, maxColumns: 4);
        int expectedCols = Math.Min(unmatched.Count, 4);
        int expectedRows = (unmatched.Count + expectedCols - 1) / expectedCols;
        check(collage is not null
            && collage.TileCount == unmatched.Count
            && collage.Width == expectedCols * 360
            && collage.Height == expectedRows * 236
            && collage.BgraPixels.Length == collage.Width * collage.Height * 4
            && collage.ReportText.Contains("#01")
            && collage.ReportText.Contains("失败原因"),
            "Unmatched AI collage renders valid BGRA contact sheet and structured numbered AI prompt report");
    }

    private static DetectedScreenshotCard MakeCard(int idx, int w, int h) =>
        new(idx, 0, idx, new PixelRect(0, 0, w, h), new PixelRect(0, h + 4, w, 60), IsTruncated: false, IsSingleImageFallback: false);

    private static WorkshopRemoteItem MakeItem(ulong id, string title, string previewUrl) =>
        new(id, title, "", 12345UL, 1700000000u, 1700000000u, 10_000_000L, 100u, 2u, 0.98f, 5000UL, 1000UL,
            ["Video", "Everyone"], previewUrl, WallpaperContentRating.Everyone, "video", "3840 x 2160",
            null, IsSubscribedOnSteam: false, IsInstalledOnSteam: false);

    private static (byte[] Bgra, int Width, int Height) RenderSyntheticGrid(
        int cols, int rows, int cardW, int cardH, int gapX, int gapY,
        int marginLeft, int marginTop,
        byte bgR, byte bgG, byte bgB,
        bool addHeaderChrome, bool truncateBottomRow)
    {
        int width = marginLeft * 2 + cols * cardW + (cols - 1) * gapX + 40;
        int fullHeight = marginTop + rows * (cardH + gapY) + 20;
        int height = truncateBottomRow ? fullHeight - gapY - (cardH / 2) : fullHeight;
        var buf = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            buf[i * 4] = bgB;
            buf[i * 4 + 1] = bgG;
            buf[i * 4 + 2] = bgR;
            buf[i * 4 + 3] = 255;
        }

        void FillRect(int rx, int ry, int rw, int rh, byte r, byte g, byte b)
        {
            for (int y = Math.Max(0, ry); y < Math.Min(height, ry + rh); y++)
                for (int x = Math.Max(0, rx); x < Math.Min(width, rx + rw); x++)
                {
                    int o = (y * width + x) * 4;
                    buf[o] = b; buf[o + 1] = g; buf[o + 2] = r; buf[o + 3] = 255;
                }
        }

        if (addHeaderChrome)
        {
            // Simulated "稍后再看 · 310" header text bar & small toolbar pills (must NOT be detected as cards!)
            FillRect(40, 26, 200, 22, 230, 230, 235);
            FillRect(40, 96, 90, 28, 45, 70, 95);
            FillRect(145, 96, 80, 28, 40, 42, 46);
            FillRect(width - 42, height - 110, 32, 48, 52, 54, 60); // floating feedback pill
        }

        bool dark = bgR < 128;
        byte textBright = dark ? (byte)230 : (byte)32;
        byte textDim = dark ? (byte)115 : (byte)150;

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                int cx = marginLeft + c * (cardW + gapX);
                int cy = marginTop + r * (cardH + gapY);
                byte[] art = MakePatternArtwork(cardW, cardH, seed: (r * 13 + c * 7 + 1));
                for (int y = 0; y < cardH && cy + y < height; y++)
                {
                    for (int x = 0; x < cardW && cx + x < width; x++)
                    {
                        int srcO = (y * cardW + x) * 4;
                        int dstO = ((cy + y) * width + (cx + x)) * 4;
                        buf[dstO] = art[srcO];
                        buf[dstO + 1] = art[srcO + 1];
                        buf[dstO + 2] = art[srcO + 2];
                        buf[dstO + 3] = 255;
                    }
                }
                // Simulated title line + dimmer UP-author line below cover
                if (cy + cardH + 34 < height)
                    FillRect(cx + 2, cy + cardH + 14, cardW - 30, 14, textBright, textBright, textBright);
                if (cy + cardH + 74 < height)
                    FillRect(cx + 2, cy + cardH + 58, cardW - 90, 11, textDim, textDim, textDim);
            }
        }

        return (buf, width, height);
    }

    private static byte[] MakePatternArtwork(int w, int h, int seed)
    {
        var buf = new byte[w * h * 4];
        int mode = seed % 3;
        for (int y = 0; y < h; y++)
        {
            float ny = y / (float)h;
            for (int x = 0; x < w; x++)
            {
                float nx = x / (float)w;
                float r, g, b;
                if (mode == 0)
                {
                    // Warm crimson/gold sunset with central bright sun circle and dark mountain bottom
                    float dSun = MathF.Sqrt((nx - 0.35f) * (nx - 0.35f) + (ny - 0.35f) * (ny - 0.35f));
                    bool mtn = ny > 0.62f + 0.14f * MathF.Sin(nx * 6.5f + seed);
                    r = mtn ? 42f : Math.Clamp(235f - dSun * 170f, 55f, 250f);
                    g = mtn ? 28f : Math.Clamp(165f - dSun * 150f + ny * 35f, 35f, 225f);
                    b = mtn ? 52f : Math.Clamp(80f + nx * 70f, 30f, 180f);
                }
                else if (mode == 1)
                {
                    // Cool cyan/blue diagonal sky with bright silhouette on right
                    float dOrb = MathF.Sqrt((nx - 0.72f) * (nx - 0.72f) + (ny - 0.42f) * (ny - 0.42f));
                    bool pillar = nx < 0.28f && ny > 0.25f;
                    r = pillar ? 30f : Math.Clamp(45f + (1f - dOrb) * 140f, 25f, 220f);
                    g = pillar ? 50f : Math.Clamp(120f + (1f - ny) * 95f - dOrb * 45f, 40f, 240f);
                    b = pillar ? 95f : Math.Clamp(185f + nx * 65f, 90f, 252f);
                }
                else
                {
                    // Emerald/violet striped aurora with bright horizontal band
                    float band = MathF.Exp(-MathF.Pow((ny - 0.50f - 0.12f * MathF.Cos(nx * 5f)) * 5.5f, 2f));
                    r = Math.Clamp(50f + nx * 130f + band * 70f, 20f, 245f);
                    g = Math.Clamp(95f + band * 145f, 35f, 250f);
                    b = Math.Clamp(85f + (1f - nx) * 125f, 30f, 235f);
                }
                int o = (y * w + x) * 4;
                buf[o] = (byte)b;
                buf[o + 1] = (byte)g;
                buf[o + 2] = (byte)r;
                buf[o + 3] = 255;
            }
        }
        return buf;
    }

    private static byte[] AddSimulatedBilibiliBadges(byte[] src, int w, int h)
    {
        var copy = (byte[])src.Clone();
        void Stamp(int x0, int y0, int x1, int y1, byte r, byte g, byte b)
        {
            for (int y = Math.Max(0, y0); y < Math.Min(h, y1); y++)
                for (int x = Math.Max(0, x0); x < Math.Min(w, x1); x++)
                {
                    int o = (y * w + x) * 4;
                    copy[o] = b; copy[o + 1] = g; copy[o + 2] = r; copy[o + 3] = 255;
                }
        }
        // Top-right yellow/black 4K HDR badge
        Stamp((int)(w * 0.68), (int)(h * 0.05), (int)(w * 0.94), (int)(h * 0.19), 235, 200, 60);
        // Bottom-left play count badge
        Stamp((int)(w * 0.03), (int)(h * 0.84), (int)(w * 0.28), (int)(h * 0.96), 240, 240, 240);
        // Bottom-right duration badge
        Stamp((int)(w * 0.76), (int)(h * 0.84), (int)(w * 0.97), (int)(h * 0.96), 240, 240, 240);
        return copy;
    }

    private static byte[] ShiftBrightness(byte[] src, int w, int h, int brightnessDelta)
    {
        var copy = new byte[src.Length];
        for (int i = 0; i < w * h; i++)
        {
            int o = i * 4;
            copy[o] = (byte)Math.Clamp(src[o] + brightnessDelta, 0, 255);
            copy[o + 1] = (byte)Math.Clamp(src[o + 1] + brightnessDelta, 0, 255);
            copy[o + 2] = (byte)Math.Clamp(src[o + 2] + brightnessDelta, 0, 255);
            copy[o + 3] = 255;
        }
        return copy;
    }

    private static byte[] CropCenterSquareAndShiftBrightness(byte[] src, int w, int h, int brightnessDelta)
    {
        int side = Math.Min(w, h);
        int x0 = (w - side) / 2;
        int y0 = (h - side) / 2;
        var cropped = ScreenshotCardDetector.CropBgra(src, w, h, new PixelRect(x0, y0, side, side));
        return ShiftBrightness(cropped, side, side, brightnessDelta);
    }

    private sealed class MockWorkshopGateway(
        Dictionary<string, IReadOnlyList<WorkshopRemoteItem>> searchResponses,
        Dictionary<ulong, WorkshopRemoteItem> idResponses,
        Dictionary<string, DecodedImageBuffer> decodedPreviews,
        HashSet<ulong> installedIds,
        string? failOnQuery) : IWorkshopSearchGateway
    {
        public int SearchCallCount { get; private set; }
        public int QueryByIdCallCount { get; private set; }
        public int SubscribeCallCount { get; private set; }
        public ulong[] LastSubscribedIds { get; private set; } = [];
        public Dictionary<string, int> SearchCallsByTerm { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Task<IReadOnlyDictionary<string, IReadOnlyList<WorkshopRemoteItem>>> BatchSearchGroupedAsync(
            IReadOnlyList<string> queries, int maxPerQuery, WorkshopSearchSort sort, string? requiredTypeTag,
            WallpaperRatingFilter ratingFilter, IProgress<string>? progress, CancellationToken ct)
        {
            var result = new Dictionary<string, IReadOnlyList<WorkshopRemoteItem>>(StringComparer.OrdinalIgnoreCase);
            foreach (string q in queries.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                ct.ThrowIfCancellationRequested();
                if (string.Equals(q, failOnQuery, StringComparison.OrdinalIgnoreCase))
                    continue; // leave uncached so single-card search observes the isolated failure
                SearchCallCount++;
                SearchCallsByTerm[q] = SearchCallsByTerm.GetValueOrDefault(q) + 1;
                result[q] = searchResponses.TryGetValue(q, out var items) ? items.Take(maxPerQuery).ToArray() : [];
            }
            return Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<WorkshopRemoteItem>>>(result);
        }

        public Task<WorkshopSearchPage> SearchAsync(string query, WorkshopSearchSort sort, string? requiredTypeTag,
            WallpaperRatingFilter ratingFilter, uint page, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (string.Equals(query, failOnQuery, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Simulated single-row Steam timeout");
            SearchCallCount++;
            SearchCallsByTerm[query] = SearchCallsByTerm.GetValueOrDefault(query) + 1;
            var items = searchResponses.TryGetValue(query, out var list) ? list : [];
            return Task.FromResult(new WorkshopSearchPage(items, (uint)items.Count, page));
        }

        public Task<WorkshopDetailsLookupResult> QueryByIdsAsync(IReadOnlyList<ulong> ids, bool expandCollections,
            IProgress<string>? progress, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            QueryByIdCallCount++;
            var found = new List<WorkshopRemoteItem>();
            var missing = new List<ulong>();
            foreach (ulong id in ids.Distinct())
            {
                if (idResponses.TryGetValue(id, out var item)) found.Add(item);
                else missing.Add(id);
            }
            return Task.FromResult(new WorkshopDetailsLookupResult(found, missing.ToArray(), 0));
        }

        public Task<byte[]?> DownloadPreviewBytesAsync(string previewUrl, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (decodedPreviews.ContainsKey(previewUrl))
                return Task.FromResult<byte[]?>(System.Text.Encoding.UTF8.GetBytes(previewUrl));
            return Task.FromResult<byte[]?>(null);
        }

        public Task<DecodedImageBuffer?> DecodeImageBytesAsync(byte[] encodedBytes, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            string key = System.Text.Encoding.UTF8.GetString(encodedBytes);
            return Task.FromResult(decodedPreviews.TryGetValue(key, out var img) ? img : null);
        }

        public Task<WorkshopSubscribeResult> SubscribeAsync(IReadOnlyList<ulong> ids, bool expandCollections,
            bool triggerDownload, IProgress<int>? progress, CancellationToken ct)
        {
            SubscribeCallCount++;
            LastSubscribedIds = ids.ToArray();
            var ok = ids.ToHashSet();
            return Task.FromResult(new WorkshopSubscribeResult(ok, new HashSet<ulong>(), ok, new HashSet<ulong>(), new HashSet<ulong>()));
        }

        public bool IsLocallyInstalled(ulong workshopId) => installedIds.Contains(workshopId);
        public string? GetCachedAuthorName(ulong ownerSteamId) => $"Author-{ownerSteamId}";
    }
}
