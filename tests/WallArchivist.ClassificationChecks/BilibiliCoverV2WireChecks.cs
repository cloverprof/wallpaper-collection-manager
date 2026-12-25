using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Text.Json;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class BilibiliCoverV2WireChecks
{
    public static void Run(Action<bool, string> check)
    {
        RunMaxEncodedBytesGuardCheck(check);
        RunHighConfidenceEligibilityGuardChecks(check);
        RunCoordinatorV2WicAndTimeoutChecks(check).GetAwaiter().GetResult();
        RunRescoreCoversPreservesIntentAndVersionChecks(check).GetAwaiter().GetResult();
        RunCheckpointRoundTripAndLegacyHintChecks(check);
        RunUiTextRescoreParityCheck(check);
        Console.WriteLine("Bilibili cover V2 wire checks passed.");
    }

    private static void RunMaxEncodedBytesGuardCheck(Action<bool, string> check)
    {
        var oversized = new byte[BilibiliCoverFeatures.MaxEncodedImageBytes + 1];
        bool ok = BilibiliCoverFeatures.TryDecodeImageBytesWic(
            oversized,
            BilibiliCoverFeatures.DecodeMaxDimension,
            out byte[]? pixels,
            out int width,
            out int height);
        var profile = BilibiliCoverMatcher.ExtractFromImageBytes(oversized);

        check(!ok && pixels is null && width == 0 && height == 0 && profile is null,
            $"TryDecodeImageBytesWic & ExtractFromImageBytes reject payloads > {BilibiliCoverFeatures.MaxEncodedImageBytes / (1024 * 1024)} MiB immediately");
    }

    private static void RunHighConfidenceEligibilityGuardChecks(Action<bool, string> check)
    {
        var wsShore3 = MakeWorkshopItem(3900000003UL, "守岸人", "https://example.invalid/shore3.bmp", subs: 5000);
        wsShore3 = wsShore3 with { CreatorName = "SameAuthor" };

        var cleaned = ScreenshotTitleCleaner.Analyze("守岸人");
        var blockedEvidence = new Dictionary<ulong, CoverMatchEvidence>
        {
            [wsShore3.Id] = new CoverMatchEvidence(
                VisualScore: 0.86f,
                LumaCorrelation: 0.62f,
                GradientAgreement: 0.09f,
                ChromaAgreement: 0.90f,
                SpatialSupport: 0.30f,
                SourceCoverage: 0.92f,
                CandidateCoverage: 0.92f,
                SourceRegion: CoverRegionRect.Full,
                CandidateRegion: CoverRegionRect.Full,
                Kind: CoverMatchKind.RejectedLowStructure,
                SemanticSimilarity: null)
            {
                RawLumaCorrelation = 0.21f,
                RobustLumaCorrelation = 0.72f,
                ValidBlockCount = 4,
                ValidQuadrantCount = 2,
                IsHighConfidenceEligible = false,
                GuardReason = "low-raw-luma"
            }
        };

        var ranking = ScreenshotVisualScorer.RankCandidatesWithEvidence(
            cleaned,
            [wsShore3],
            blockedEvidence,
            bilibiliOwnerName: "SameAuthor");
        var top = ranking.Candidates[0];
        var noFake = new BilibiliFakeShareAssessment(false, [], [], null);
        var cloudFake = new BilibiliFakeShareAssessment(true, ["https://pan.quark.cn/s/test"], ["夸克网盘"], "1 link");

        check(top.Confidence == ScreenshotMatchConfidence.Review
            && ranking.RecommendedCandidateId is null
            && top.IsHighConfidenceEligible == false,
            "RankCandidatesWithEvidence propagates IsHighConfidenceEligible=false and blocks High confidence");

        check(!BilibiliHarvestMatcher.IsVisualHighConfidence(ranking.Candidates, "守岸人"),
            "IsVisualHighConfidence strictly rejects IsHighConfidenceEligible=false even with high visual score, exact title, and creator match");

        var bucket = BilibiliHarvestMatcher.ClassifyHarvestBucket(
            BilibiliVideoClassification.GenuineSingleWallpaper,
            directResolvedItems: [],
            noFake,
            ranking.Candidates,
            _ => false,
            cleanedQuery: "守岸人");
        var cloudBucket = BilibiliHarvestMatcher.ClassifyHarvestBucket(
            BilibiliVideoClassification.GenuineSingleWallpaper,
            directResolvedItems: [],
            cloudFake,
            ranking.Candidates,
            _ => false,
            cleanedQuery: "守岸人");

        check(bucket == BilibiliHarvestBucket.NeedsReview && cloudBucket == BilibiliHarvestBucket.SuspectedFakeCloudOnly,
            $"ClassifyHarvestBucket keeps guarded cover out of HighConfidence and cloud bypass (normal={bucket}, cloud={cloudBucket})");
    }

    private static async Task RunCoordinatorV2WicAndTimeoutChecks(Action<bool, string> check)
    {
        const int w = 240, h = 135;
        byte[] artA = MakeTexturedArtwork(w, h, mode: 0);
        byte[] artB = MakeTexturedArtwork(w, h, mode: 1);
        byte[] bmpA = EncodeBmp24(artA, w, h);
        byte[] bmpB = EncodeBmp24(artB, w, h);

        var wsMatch = MakeWorkshopItem(3910000001UL, "星海苍穹", "https://steam.invalid/match.bmp", subs: 1200);
        var wsOther = MakeWorkshopItem(3910000002UL, "星海苍穹", "https://steam.invalid/other.bmp", subs: 9900);
        var video = MakeVideo(501, "BV1wire00001", "【4K动态壁纸】星海苍穹", "https://bili.invalid/coverA.bmp");

        var bili = new MockBilibili(
            coverBytes: new() { ["https://bili.invalid/coverA.bmp"] = bmpA });
        var gw = new MockGateway(
            searchResults: new() { ["星海苍穹"] = [wsOther, wsMatch] },
            previewBytes: new()
            {
                ["https://steam.invalid/match.bmp"] = bmpA,
                ["https://steam.invalid/other.bmp"] = bmpB
            });

        // 1. Timeout on first preview fetch must NOT cache a permanent low score!
        gw.FailOnceWithTimeout.TryAdd("https://steam.invalid/match.bmp", 1);

        using var coord = new BilibiliHarvestCoordinator(bili, gw);
        var options = new BilibiliHarvestOptions(IsDryRun: true, FetchDetailsAndPinnedComments: false, EnableCoverOcrFallback: false);
        await coord.AnalyzeVideosAsync([video], options, null, null, CancellationToken.None);

        var analyzed = coord.Items.Single();
        check(coord.VisualScorerVersion == BilibiliCoverMatcher.MatcherVersion,
            $"Coordinator sets VisualScorerVersion={BilibiliCoverMatcher.MatcherVersion} after V2 analysis");
        check(gw.FallbackDecodeCalls == 0,
            $"Coordinator uses pure-.NET WIC ExtractFromImageBytes fast path (fallbackDecodes={gw.FallbackDecodeCalls})");
        check(coord.CoverFeatureCacheCount > 0 && coord.CoverFeatureCacheBytes <= BilibiliCoverFeatureCache.DefaultMaxBytes,
            $"Shared BilibiliCoverFeatureCache is bounded (count={coord.CoverFeatureCacheCount}, bytes={coord.CoverFeatureCacheBytes})");
        check(analyzed.Candidates.Any(c => c.Item.Id == wsMatch.Id && !c.VisualScore.HasValue),
            "Timed-out candidate preview is not scored as a permanent low score during initial scan");

        // Retry via RescoreCoversAsync: timed-out preview is NOT poisoned in cache, so retry fetches & scores it!
        var (rescored, _) = await coord.RescoreCoversAsync(null, null, CancellationToken.None);
        var retriedTop = analyzed.Candidates[0];
        check(rescored == 1
            && retriedTop.Item.Id == wsMatch.Id
            && retriedTop.VisualScore >= 0.90f
            && retriedTop.IsHighConfidenceEligible == true
            && analyzed.Bucket == BilibiliHarvestBucket.HighConfidence,
            $"Timed-out preview is cleanly retried and promoted on RescoreCoversAsync (top={retriedTop.Item.Id}, vis={retriedTop.VisualScore:F2}, bucket={analyzed.Bucket})");

        coord.Clear();
        check(coord.CoverFeatureCacheCount == 0 && coord.CoverFeatureCacheBytes == 0,
            "Coordinator Clear() releases cached cover feature arrays");
    }

    private static async Task RunRescoreCoversPreservesIntentAndVersionChecks(Action<bool, string> check)
    {
        const int w = 240, h = 135;
        byte[] artA = MakeTexturedArtwork(w, h, mode: 0);
        byte[] artB = MakeTexturedArtwork(w, h, mode: 1);
        byte[] artC = MakeTexturedArtwork(w, h, mode: 2);
        byte[] bmpA = EncodeBmp24(artA, w, h);
        byte[] bmpB = EncodeBmp24(artB, w, h);
        byte[] bmpC = EncodeBmp24(artC, w, h);

        var wsMatchA = MakeWorkshopItem(3920000001UL, "月下剑影", "https://steam.invalid/a.bmp");
        var wsWrongB = MakeWorkshopItem(3920000002UL, "月下剑影", "https://steam.invalid/b.bmp");
        var wsOtherC = MakeWorkshopItem(3920000003UL, "异图角色", "https://steam.invalid/c.bmp");

        // Item A: Auto row with stale V1 inverted ranking [wsWrongB (0.85), wsMatchA (0.40)]
        var itemAuto = new BilibiliHarvestItem
        {
            Key = "BV1autoV1",
            Video = MakeVideo(601, "BV1autoV1", "月下剑影", "https://bili.invalid/cachedA.bmp"),
            SourceClassification = BilibiliVideoClassification.GenuineSingleWallpaper,
            Bucket = BilibiliHarvestBucket.HighConfidence,
            MatchedTier = BilibiliMatchTier.Tier2CleanedTitle,
            CleanedTitle = new("月下剑影", "月下剑影", [], []),
            Candidates =
            [
                new(wsWrongB, 0.85f, 0.80f, 0.85f, false, false, false, ScreenshotMatchConfidence.High, "V1"),
                new(wsMatchA, 0.40f, 0.80f, 0.40f, false, false, false, ScreenshotMatchConfidence.Review, "V1")
            ],
            ShouldSubscribe = true,
            SelectionIntent = CandidateSelectionIntent.Auto,
            ActiveWorkshopId = wsWrongB.Id
        };
        itemAuto.SelectedWorkshopIds.Add(wsWrongB.Id);

        // Item B: Auto row falsely marked HighConfidence in V1 against mismatched artwork -> must demote!
        var itemDemote = new BilibiliHarvestItem
        {
            Key = "BV1demoteV1",
            Video = MakeVideo(602, "BV1demoteV1", "异图角色", "https://bili.invalid/cachedA.bmp"),
            SourceClassification = BilibiliVideoClassification.GenuineSingleWallpaper,
            Bucket = BilibiliHarvestBucket.HighConfidence,
            MatchedTier = BilibiliMatchTier.Tier2CleanedTitle,
            CleanedTitle = new("异图角色", "异图角色", [], []),
            Candidates =
            [
                new(wsOtherC, 0.84f, 0.90f, 0.84f, false, false, false, ScreenshotMatchConfidence.High, "V1")
            ],
            ShouldSubscribe = true,
            ShouldCleanup = true,
            CleanupIntent = CleanupIntent.AfterSuccessfulSubscription,
            CleanupUserTouched = false,
            SelectionIntent = CandidateSelectionIntent.Auto,
            ActiveWorkshopId = wsOtherC.Id
        };
        itemDemote.SelectedWorkshopIds.Add(wsOtherC.Id);

        // Item C: User ManualPick + ManualSoftOverrides + CleanupIntent.ExplicitRemoval (uncached Bilibili cover!)
        var itemManualPick = new BilibiliHarvestItem
        {
            Key = "BV1manualPick",
            Video = MakeVideo(603, "BV1manualPick", "月下剑影", "https://bili.invalid/uncachedA.bmp"),
            SourceClassification = BilibiliVideoClassification.GenuineSingleWallpaper,
            Bucket = BilibiliHarvestBucket.NeedsReview,
            MatchedTier = BilibiliMatchTier.Tier2CleanedTitle,
            CleanedTitle = new("月下剑影", "月下剑影", [], []),
            Candidates =
            [
                new(wsWrongB, 0.65f, 0.80f, 0.65f, false, false, false, ScreenshotMatchConfidence.Review, "V1"),
                new(wsMatchA, 0.55f, 0.80f, 0.55f, false, false, false, ScreenshotMatchConfidence.Review, "V1")
            ],
            ShouldSubscribe = true,
            ShouldCleanup = true,
            SelectionIntent = CandidateSelectionIntent.ManualPick,
            ManualWorkshopId = wsWrongB.Id,
            ActiveWorkshopId = wsWrongB.Id,
            CleanupIntent = CleanupIntent.ExplicitRemoval,
            CleanupUserTouched = true,
            ManualSoftOverrides = new() { [wsWrongB.Id] = [CandidateExclusionReasonKind.BelowMinVisual] }
        };
        itemManualPick.SelectedWorkshopIds.Add(wsWrongB.Id);

        // Item D: User ManualNone -> must stay unselected even after V2 finds a 90%+ match!
        var itemManualNone = new BilibiliHarvestItem
        {
            Key = "BV1manualNone",
            Video = MakeVideo(604, "BV1manualNone", "月下剑影", "https://bili.invalid/cachedA.bmp"),
            SourceClassification = BilibiliVideoClassification.GenuineSingleWallpaper,
            Bucket = BilibiliHarvestBucket.HighConfidence,
            MatchedTier = BilibiliMatchTier.Tier2CleanedTitle,
            CleanedTitle = new("月下剑影", "月下剑影", [], []),
            Candidates =
            [
                new(wsMatchA, 0.60f, 0.80f, 0.60f, false, false, false, ScreenshotMatchConfidence.Review, "V1")
            ],
            ShouldSubscribe = false,
            SelectionIntent = CandidateSelectionIntent.ManualNone,
            ActiveWorkshopId = wsMatchA.Id
        };

        var legacyCp = new BilibiliHarvestCheckpoint(
            Version: BilibiliHarvestCheckpointStore.CurrentVersion,
            AccountMid: 123456,
            Mode: BilibiliCheckpointMode.BuiltIn,
            UpdatedUtc: DateTimeOffset.UtcNow,
            IsComplete: true,
            TotalQueuedVideos: 4,
            CompletedVideoCount: 4,
            SelectedSources: new(true, [], []),
            FilterState: new(null, null, 0, true),
            ActiveTab: BilibiliTabKey.HighConfidence,
            PendingVideoQueue: [],
            AnalyzedItems:
            [
                BilibiliHarvestCheckpointStore.ToSnapshot(itemAuto),
                BilibiliHarvestCheckpointStore.ToSnapshot(itemDemote),
                BilibiliHarvestCheckpointStore.ToSnapshot(itemManualPick),
                BilibiliHarvestCheckpointStore.ToSnapshot(itemManualNone)
            ],
            VisualScorerVersion: 1);

        check(BilibiliHarvestCheckpointStore.NeedsCoverRescore(legacyCp),
            "NeedsCoverRescore flags legacy VisualScorerVersion=1 checkpoint");

        var bili = new MockBilibili(coverBytes: new() { ["https://bili.invalid/uncachedA.bmp"] = bmpA });
        var gw = new MockGateway(
            searchResults: [],
            previewBytes: new()
            {
                ["https://steam.invalid/a.bmp"] = bmpA,
                ["https://steam.invalid/b.bmp"] = bmpB,
                ["https://steam.invalid/c.bmp"] = bmpC
            });

        using var coord = new BilibiliHarvestCoordinator(bili, gw);
        coord.RestoreFromCheckpoint(legacyCp);
        coord.CacheCoverBytes("https://bili.invalid/cachedA.bmp", bmpA);
        coord.CachePreviewBytes(wsMatchA.Id, bmpA);
        coord.CachePreviewBytes(wsWrongB.Id, bmpB);

        check(coord.VisualScorerVersion == 1,
            "RestoreFromCheckpoint preserves legacy VisualScorerVersion=1 before rescore");

        // Verify cancellation does NOT falsely mark VisualScorerVersion=2
        using (var cancelCts = new CancellationTokenSource())
        {
            cancelCts.Cancel();
            bool canceled = false;
            try { await coord.RescoreCoversAsync(null, null, cancelCts.Token); }
            catch (OperationCanceledException) { canceled = true; }
            check(canceled && coord.VisualScorerVersion == 1,
                "Canceled RescoreCoversAsync leaves VisualScorerVersion=1");
        }

        var (rescoredItems, updatedRankings) = await coord.RescoreCoversAsync(null, null, CancellationToken.None);

        check(bili.NonCoverApiCallCount == 0,
            $"RescoreCoversAsync makes 0 Bilibili list/detail/reply calls (nonCoverCalls={bili.NonCoverApiCallCount})");
        check(bili.DownloadedCoverUrls.Count == 1 && bili.DownloadedCoverUrls[0] == "https://bili.invalid/uncachedA.bmp",
            $"RescoreCoversAsync reuses cached Bilibili covers and only fetches missing cover (fetched=[{string.Join(",", bili.DownloadedCoverUrls)}])");
        check(rescoredItems == 4 && updatedRankings >= 2 && coord.VisualScorerVersion == BilibiliCoverMatcher.MatcherVersion,
            $"RescoreCoversAsync rescores all 4 items, updates rankings, and bumps VisualScorerVersion=2 (rescored={rescoredItems}, reranked={updatedRankings}, ver={coord.VisualScorerVersion})");

        var rAuto = coord.Items.Single(x => x.Key == "BV1autoV1");
        var rDemote = coord.Items.Single(x => x.Key == "BV1demoteV1");
        var rManualPick = coord.Items.Single(x => x.Key == "BV1manualPick");
        var rManualNone = coord.Items.Single(x => x.Key == "BV1manualNone");

        check(rAuto.Candidates[0].Item.Id == wsMatchA.Id && rAuto.SelectedWorkshopIds.SequenceEqual([wsMatchA.Id]),
            $"RescoreCoversAsync re-ranks Auto item to true V2 match (top={rAuto.Candidates[0].Item.Id}, vis={rAuto.Candidates[0].VisualScore:F2})");
        check(rDemote.Bucket == BilibiliHarvestBucket.Unmatched
            && !rDemote.ShouldSubscribe
            && rDemote.ShouldCleanup
            && rDemote.CleanupIntent == CleanupIntent.ExplicitRemoval,
            $"RescoreCoversAsync demotes V1 false-positive Auto item to Unmatched, clears subscribe, and applies default cleanup (bucket={rDemote.Bucket})");
        check(rManualPick.Candidates[0].Item.Id == wsMatchA.Id
            && rManualPick.SelectionIntent == CandidateSelectionIntent.ManualPick
            && rManualPick.ManualWorkshopId == wsWrongB.Id
            && rManualPick.SelectedWorkshopIds.SequenceEqual([wsWrongB.Id])
            && rManualPick.ActiveWorkshopId == wsWrongB.Id
            && rManualPick.CleanupIntent == CleanupIntent.ExplicitRemoval
            && rManualPick.CleanupUserTouched
            && rManualPick.ManualSoftOverrides.TryGetValue(wsWrongB.Id, out var overrides)
            && overrides.SequenceEqual([CandidateExclusionReasonKind.BelowMinVisual]),
            "RescoreCoversAsync updates candidate ranking while 100% preserving ManualPick, ManualSoftOverrides, ActiveWorkshopId, and CleanupIntent");
        check(rManualNone.SelectionIntent == CandidateSelectionIntent.ManualNone
            && rManualNone.SelectedWorkshopIds.Count == 0
            && !rManualNone.ShouldSubscribe,
            "RescoreCoversAsync 100% preserves ManualNone even when V2 finds a strong match");
    }

    private static void RunCheckpointRoundTripAndLegacyHintChecks(Action<bool, string> check)
    {
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-cover-v2-cp-");
        try
        {
            var store = new BilibiliHarvestCheckpointStore(tempDir.FullName);
            var ws = MakeWorkshopItem(3930000001UL, "Checkpoint V2 Test", "");
            var item = new BilibiliHarvestItem
            {
                Key = "BV1cpv2",
                Video = MakeVideo(701, "BV1cpv2", "Checkpoint V2 Test", ""),
                SourceClassification = BilibiliVideoClassification.GenuineSingleWallpaper,
                Bucket = BilibiliHarvestBucket.NeedsReview,
                MatchedTier = BilibiliMatchTier.Tier2CleanedTitle,
                CleanedTitle = new("Checkpoint V2 Test", "Checkpoint V2 Test", [], []),
                Candidates =
                [
                    new(ws, 0.70f, 0.90f, 0.70f, false, false, false, ScreenshotMatchConfidence.Review, "V2")
                    {
                        IsHighConfidenceEligible = false
                    }
                ]
            };

            var cp = new BilibiliHarvestCheckpoint(
                Version: BilibiliHarvestCheckpointStore.CurrentVersion,
                AccountMid: 42,
                Mode: BilibiliCheckpointMode.BuiltIn,
                UpdatedUtc: DateTimeOffset.UtcNow,
                IsComplete: true,
                TotalQueuedVideos: 1,
                CompletedVideoCount: 1,
                SelectedSources: new(true, [], []),
                FilterState: new(null, null, 0, true),
                ActiveTab: BilibiliTabKey.NeedsReview,
                PendingVideoQueue: [],
                AnalyzedItems: [BilibiliHarvestCheckpointStore.ToSnapshot(item)],
                VisualScorerVersion: BilibiliHarvestCheckpointStore.CurrentVisualScorerVersion);

            store.Save(cp);
            var loaded = store.Load();
            check(loaded is not null
                && loaded.VisualScorerVersion == 2
                && !BilibiliHarvestCheckpointStore.NeedsCoverRescore(loaded)
                && loaded.AnalyzedItems[0].Candidates[0].IsHighConfidenceEligible == false,
                "Checkpoint V3 round-trips VisualScorerVersion=2 and IsHighConfidenceEligible=false accurately");
        }
        finally
        {
            try { tempDir.Delete(recursive: true); } catch { }
        }
    }

    private static void RunUiTextRescoreParityCheck(Action<bool, string> check)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "WallArchivist", "Assets", "UiText.json")))
            dir = dir.Parent;
        check(dir is not null, "Locate repository root for rescore UiText.json check");
        if (dir is null) return;

        string jsonPath = Path.Combine(dir.FullName, "WallArchivist", "Assets", "UiText.json");
        byte[] bytes = File.ReadAllBytes(jsonPath);
        bool hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        int bareLf = 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] == (byte)'\n' && (i == 0 || bytes[i - 1] != (byte)'\r'))
                bareLf++;
        }

        using var doc = JsonDocument.Parse(bytes);
        var en = doc.RootElement.GetProperty("English");
        string[] requiredKeys =
        [
            "重新计算封面",
            "重新计算封面（旧版算法可重算）",
            "旧版封面算法可重算",
            "使用新版封面匹配算法重算相似度（复用缓存封面，不重拉 B 站）",
            "正在重算封面 ({0}/{1})：{2}",
            "已重算 {0} 条封面，更新排序 {1} 条",
            "未找到可用于重算的封面",
            "封面重算完成",
            "已取消封面重算",
            "封面重算失败"
        ];
        bool allPaired = requiredKeys.All(k => en.TryGetProperty(k, out var val) && !string.IsNullOrWhiteSpace(val.GetString()));
        check(!hasBom && bareLf == 0 && allPaired,
            $"UiText.json keeps UTF-8 no-BOM, pure CRLF, and exact paired EN/ZH rescore entries (hasBom={hasBom}, bareLf={bareLf}, paired={allPaired})");
    }

    private static BilibiliVideoItem MakeVideo(long aid, string bvid, string title, string coverUrl) =>
        new(aid, bvid, title, coverUrl, "Wallpaper Engine", null, [], "单机游戏", "Author", 1001, 25, BilibiliSourceKind.WatchLater, "稍后再看", null);

    private static WorkshopRemoteItem MakeWorkshopItem(ulong id, string title, string previewUrl, ulong subs = 100) =>
        new(id, title, "", 0, 0, 0, 10_000_000, 0, 0, 0f, subs, 0, ["Scene", "4K"], previewUrl, WallpaperContentRating.Everyone, "scene", "3840x2160", null, false, false);

    private static byte[] MakeTexturedArtwork(int w, int h, int mode)
    {
        var buf = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            float ny = y / (float)h;
            for (int x = 0; x < w; x++)
            {
                float nx = x / (float)w;
                float r, g, b;
                if (mode == 0)
                {
                    float stripe = MathF.Sin(nx * 29f + ny * 7f) * 60f;
                    float ring = MathF.Cos(MathF.Sqrt((nx - 0.35f) * (nx - 0.35f) + (ny - 0.4f) * (ny - 0.4f)) * 42f) * 55f;
                    r = 128f + stripe + ring * 0.6f;
                    g = 90f + ny * 110f + ring * 0.4f;
                    b = 140f - nx * 80f + stripe * 0.5f;
                }
                else if (mode == 1)
                {
                    float checkVal = (((x / 18) + (y / 14)) & 1) == 0 ? 75f : -75f;
                    float diag = MathF.Sin((nx - ny) * 37f) * 45f;
                    r = 115f + checkVal + diag * 0.3f;
                    g = 125f - checkVal * 0.7f + diag;
                    b = 135f + MathF.Cos(nx * 19f) * 50f;
                }
                else
                {
                    float wave = MathF.Sin(nx * 15f) * MathF.Cos(ny * 23f) * 90f;
                    float block = (nx > 0.55f && ny < 0.48f) ? 80f : -40f;
                    r = 110f + wave + block * 0.8f;
                    g = 120f + MathF.Sin(ny * 31f) * 70f - block * 0.4f;
                    b = 100f - wave * 0.6f + block;
                }
                int o = (y * w + x) * 4;
                buf[o] = (byte)Math.Clamp((int)MathF.Round(b), 0, 255);
                buf[o + 1] = (byte)Math.Clamp((int)MathF.Round(g), 0, 255);
                buf[o + 2] = (byte)Math.Clamp((int)MathF.Round(r), 0, 255);
                buf[o + 3] = 255;
            }
        }
        return buf;
    }

    private static byte[] EncodeBmp24(byte[] bgra, int w, int h)
    {
        int rowStride = ((w * 3 + 3) / 4) * 4;
        int pixelBytes = rowStride * h;
        var bmp = new byte[54 + pixelBytes];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BitConverter.TryWriteBytes(bmp.AsSpan(2, 4), bmp.Length);
        BitConverter.TryWriteBytes(bmp.AsSpan(10, 4), 54);
        BitConverter.TryWriteBytes(bmp.AsSpan(14, 4), 40);
        BitConverter.TryWriteBytes(bmp.AsSpan(18, 4), w);
        BitConverter.TryWriteBytes(bmp.AsSpan(22, 4), h);
        BitConverter.TryWriteBytes(bmp.AsSpan(26, 2), (ushort)1);
        BitConverter.TryWriteBytes(bmp.AsSpan(28, 2), (ushort)24);
        BitConverter.TryWriteBytes(bmp.AsSpan(34, 4), pixelBytes);
        for (int y = 0; y < h; y++)
        {
            int srcY = h - 1 - y;
            int dstRow = 54 + y * rowStride;
            for (int x = 0; x < w; x++)
            {
                int so = (srcY * w + x) * 4;
                int doff = dstRow + x * 3;
                bmp[doff] = bgra[so];
                bmp[doff + 1] = bgra[so + 1];
                bmp[doff + 2] = bgra[so + 2];
            }
        }
        return bmp;
    }

    private sealed class MockBilibili(Dictionary<string, byte[]> coverBytes) : IBilibiliApiClient
    {
        public int NonCoverApiCallCount;
        public List<string> DownloadedCoverUrls { get; } = [];
        public bool HasSavedSession => false;
        public bool IsLoggedIn => false;
        public Task<BilibiliQrGenerateResult> GenerateQrCodeAsync(CancellationToken ct) { NonCoverApiCallCount++; throw new InvalidOperationException(); }
        public Task<BilibiliQrPollResult> PollQrCodeAsync(string qrcodeKey, CancellationToken ct) { NonCoverApiCallCount++; throw new InvalidOperationException(); }
        public Task<BilibiliAccountInfo> GetAccountInfoAsync(CancellationToken ct) { NonCoverApiCallCount++; throw new InvalidOperationException(); }
        public Task<IReadOnlyList<BilibiliFavoriteFolder>> GetFavoriteFoldersAsync(long mid, CancellationToken ct) { NonCoverApiCallCount++; throw new InvalidOperationException(); }
        public Task<IReadOnlyList<BilibiliVideoItem>> GetWatchLaterAsync(CancellationToken ct) { NonCoverApiCallCount++; throw new InvalidOperationException(); }
        public Task<BilibiliFavoritePage> GetFavoriteFolderItemsAsync(long mediaId, int page, int pageSize, CancellationToken ct) { NonCoverApiCallCount++; throw new InvalidOperationException(); }
        public Task<BilibiliVideoDetail?> GetVideoDetailAsync(string bvid, CancellationToken ct) { NonCoverApiCallCount++; throw new InvalidOperationException(); }
        public Task<string?> GetPinnedCommentTextAsync(long aid, CancellationToken ct) { NonCoverApiCallCount++; throw new InvalidOperationException(); }
        public Task<byte[]?> DownloadCoverBytesAsync(string coverUrl, CancellationToken ct)
        {
            lock (DownloadedCoverUrls) DownloadedCoverUrls.Add(coverUrl);
            return Task.FromResult(coverBytes.TryGetValue(coverUrl, out var b) ? b : null);
        }
        public Task<BilibiliCleanupResult> RemoveFromWatchLaterAsync(long aid, CancellationToken ct) { NonCoverApiCallCount++; throw new InvalidOperationException(); }
        public Task<BilibiliCleanupResult> RemoveFromFavoriteFolderAsync(long aid, long mediaId, CancellationToken ct) { NonCoverApiCallCount++; throw new InvalidOperationException(); }
        public void Logout() { }
    }

    private sealed class MockGateway(
        Dictionary<string, IReadOnlyList<WorkshopRemoteItem>> searchResults,
        Dictionary<string, byte[]> previewBytes) : IWorkshopSearchGateway
    {
        public int FallbackDecodeCalls;
        public ConcurrentDictionary<string, int> FailOnceWithTimeout { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Task<WorkshopSearchPage> SearchAsync(string query, WorkshopSearchSort sort, string? requiredTypeTag, WallpaperRatingFilter ratingFilter, uint page, CancellationToken ct) =>
            Task.FromResult(new WorkshopSearchPage(searchResults.TryGetValue(query, out var items) ? items : [], 0, page));

        public Task<WorkshopDetailsLookupResult> QueryByIdsAsync(IReadOnlyList<ulong> ids, bool expandCollections, IProgress<string>? progress, CancellationToken ct) =>
            Task.FromResult(new WorkshopDetailsLookupResult([], ids.ToArray(), 0));

        public Task<byte[]?> DownloadPreviewBytesAsync(string previewUrl, CancellationToken ct)
        {
            if (FailOnceWithTimeout.TryRemove(previewUrl, out _))
                throw new TimeoutException("Simulated preview download timeout");
            return Task.FromResult(previewBytes.TryGetValue(previewUrl, out var b) ? b : null);
        }

        public Task<DecodedImageBuffer?> DecodeImageBytesAsync(byte[] encodedBytes, CancellationToken ct)
        {
            Interlocked.Increment(ref FallbackDecodeCalls);
            return Task.FromResult<DecodedImageBuffer?>(null);
        }

        public Task<WorkshopSubscribeResult> SubscribeAsync(IReadOnlyList<ulong> ids, bool expandCollections, bool triggerDownload, IProgress<int>? progress, CancellationToken ct) =>
            throw new InvalidOperationException();
        public bool IsLocallyInstalled(ulong workshopId) => false;
        public string? GetCachedAuthorName(ulong ownerSteamId) => null;
    }
}
