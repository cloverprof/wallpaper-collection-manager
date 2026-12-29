using System.Collections.Concurrent;
using System.IO;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class BilibiliCoverSourceBugChecks
{
    public static void Run(Action<bool, string> check)
    {
        RunMultiQueryVisualBudgetChecksAsync(check).GetAwaiter().GetResult();
        RunCheckpointRestoreBackfillChecksAsync(check).GetAwaiter().GetResult();
        RunLoadedCoverAutoScoringChecksAsync(check).GetAwaiter().GetResult();
        RunSourcePillScopeAndRescanChecksAsync(check).GetAwaiter().GetResult();
        RunWindowWiringStaticChecks(check);
        Console.WriteLine("Bilibili cover-scoring & source-pill bug checks passed.");
    }

    private static async Task RunMultiQueryVisualBudgetChecksAsync(Action<bool, string> check)
    {
        const int w = 240, h = 135;
        byte[] bmpAstesia = CheckTestHelpers.EncodeBmp24(MakeTexturedArtwork(w, h, seed: 11), w, h);
        byte[] bmpOther = CheckTestHelpers.EncodeBmp24(MakeTexturedArtwork(w, h, seed: 73), w, h);
        byte[] bmpOther2 = CheckTestHelpers.EncodeBmp24(MakeTexturedArtwork(w, h, seed: 149), w, h);

        // Reproduce exact Bug #2 scenario:
        // Query 1 ("星极-季夏") returns 12 unrelated hits (would previously exhaust all 10/10 visual budget).
        // Query 2 ("星极") returns the exact match "星极 季夏 - Astesia Fin de l'Ete - @无尽Immeasurable" + 2 others.
        var query1Hits = new List<WorkshopRemoteItem>(12);
        var previewMap = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        query1Hits.Add(MakeWs(910000001UL, "四季夏目", "https://steam.invalid/q1_0.bmp", subs: 5362));
        previewMap["https://steam.invalid/q1_0.bmp"] = bmpOther;
        for (int i = 1; i < 12; i++)
        {
            string url = $"https://steam.invalid/q1_{i}.bmp";
            query1Hits.Add(MakeWs(910000001UL + (ulong)i, $"季夏杂项_{i}", url, subs: (ulong)(100 + i * 10)));
            previewMap[url] = (i % 2 == 0) ? bmpOther : bmpOther2;
        }

        var wsExact = MakeWs(920000001UL, "星极 季夏 - Astesia Fin de l'Ete - @无尽Immeasurable", "https://steam.invalid/astesia.bmp", subs: 1114) with
        {
            CreatorName = "Immeasurable"
        };
        var wsStar1 = MakeWs(920000002UL, "星极", "https://steam.invalid/star1.bmp", subs: 2263);
        var wsStar2 = MakeWs(920000003UL, "星极", "https://steam.invalid/star2.bmp", subs: 2151);
        previewMap["https://steam.invalid/astesia.bmp"] = bmpAstesia;
        previewMap["https://steam.invalid/star1.bmp"] = bmpOther;
        previewMap["https://steam.invalid/star2.bmp"] = bmpOther2;

        var video = MakeVideo(
            aid: 9001,
            bvid: "BV1astesia01",
            title: "星极-季夏-动态壁纸",
            coverUrl: "https://bili.invalid/astesia.bmp",
            ownerName: "无尽Immeasurable");

        var bili = new TrackingBilibiliClient(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            [video.CoverUrl] = bmpAstesia
        });
        var gw = new TrackingGateway(
            searchResults: new Dictionary<string, IReadOnlyList<WorkshopRemoteItem>>(StringComparer.OrdinalIgnoreCase)
            {
                ["星极-季夏"] = query1Hits,
                ["星极"] = [wsExact, wsStar1, wsStar2]
            },
            previewBytes: previewMap);

        using var coord = new BilibiliHarvestCoordinator(bili, gw) { EnableNativeVoteHydration = false };
        await coord.AnalyzeVideosAsync(
            [video],
            new BilibiliHarvestOptions(IsDryRun: true, FetchDetailsAndPinnedComments: false, EnableCoverOcrFallback: false),
            progress: null,
            onItemUpdated: null,
            CancellationToken.None);

        var analyzed = coord.Items.Single();
        var exactCand = analyzed.Candidates.FirstOrDefault(c => c.Item.Id == wsExact.Id);
        check(exactCand is not null
            && exactCand.VisualScore is >= 0.85f
            && analyzed.Candidates[0].Item.Id == wsExact.Id
            && analyzed.Bucket == BilibiliHarvestBucket.HighConfidence,
            $"Bug #2a: Multi-query exact match is NOT starved by Query-1 hits (topId={analyzed.Candidates.FirstOrDefault()?.Item.Id}, exactScore={exactCand?.VisualScore}, bucket={analyzed.Bucket})");

        // Direct unit check on SelectCandidatesForVisualScoring: already-loaded candidates never crowd out newly added ones.
        var all14 = query1Hits.Concat([wsExact, wsStar1]).ToArray();
        var dummyProf = BilibiliCoverMatcher.ExtractFromImageBytes(bmpOther)!;
        var alreadyLoaded = query1Hits.ToDictionary(x => x.Id, _ => dummyProf);
        var nextBatch = BilibiliHarvestCoordinator.SelectCandidatesForVisualScoring(
            collected: all14,
            alreadyLoadedIds: alreadyLoaded,
            primaryQuery: "星极-季夏",
            normalizedTitle: "星极 季夏",
            activeQueryTerm: "星极",
            bilibiliOwnerName: "无尽Immeasurable",
            creatorHints: null,
            getCreatorName: null,
            maxVisualCandidates: 6,
            alreadyScoredCount: 6,
            maxTotalVisualBudget: BilibiliHarvestCoordinator.MaxTotalVisualDownloadsPerVideo);

        check(nextBatch.Count == 2 && nextBatch[0].Id == wsExact.Id && nextBatch[1].Id == wsStar1.Id,
            $"Bug #2a: SelectCandidatesForVisualScoring skips already-loaded IDs and prioritizes new title/creator match (count={nextBatch.Count}, first={nextBatch.FirstOrDefault()?.Id})");
    }

    private static async Task RunCheckpointRestoreBackfillChecksAsync(Action<bool, string> check)
    {
        const int w = 240, h = 135;
        byte[] bmpAstesia = CheckTestHelpers.EncodeBmp24(MakeTexturedArtwork(w, h, seed: 21), w, h);
        byte[] bmpWrong = CheckTestHelpers.EncodeBmp24(MakeTexturedArtwork(w, h, seed: 89), w, h);

        var wsLowScored = MakeWs(930000001UL, "四季夏目", "https://steam.invalid/dead_preserved.bmp", subs: 5362);
        var wsExactMissing = MakeWs(930000002UL, "星极 季夏 - Astesia Fin de l'Ete - @无尽Immeasurable", "https://steam.invalid/astesia_bf.bmp", subs: 1114);
        var wsOtherMissing = MakeWs(930000003UL, "星极", "https://steam.invalid/star_bf.bmp", subs: 2263);

        var item1 = new BilibiliHarvestItem
        {
            Key = "BV1bfItem01",
            Video = MakeVideo(9301, "BV1bfItem01", "星极-季夏-动态壁纸", "https://bili.invalid/bf1.bmp", "无尽Immeasurable"),
            SourceClassification = BilibiliVideoClassification.GenuineSingleWallpaper,
            Bucket = BilibiliHarvestBucket.NeedsReview,
            CleanedTitle = new BilibiliCleanedTitle("星极-季夏-动态壁纸", "星极-季夏", ["星极"], []),
            CoverScorerVersion = BilibiliCoverMatcher.MatcherVersion,
            CoverCalibrationRevision = BilibiliCoverMatcher.CalibrationRevision,
            Candidates =
            [
                new RankedCandidateResult(wsLowScored, 0.40f, 0.35f, 0.30f, false, false, false, ScreenshotMatchConfidence.Review, ""),
                new RankedCandidateResult(wsExactMissing, 0.65f, 0.78f, null, false, false, false, ScreenshotMatchConfidence.Review, "") { IsCreatorMatched = true },
                new RankedCandidateResult(wsOtherMissing, 0.42f, 0.50f, null, false, false, false, ScreenshotMatchConfidence.Review, "")
            ]
        };

        // Item 2: ManualPick + ExplicitKeep must be 100% preserved during backfill.
        var wsManual = MakeWs(930000010UL, "Manual Pick", "https://steam.invalid/manual_pick.bmp", subs: 500);
        var item2 = new BilibiliHarvestItem
        {
            Key = "BV1bfItem02",
            Video = MakeVideo(9302, "BV1bfItem02", "手动选择壁纸", "https://bili.invalid/bf2.bmp", "Tester"),
            SourceClassification = BilibiliVideoClassification.GenuineSingleWallpaper,
            Bucket = BilibiliHarvestBucket.NeedsReview,
            CleanedTitle = new BilibiliCleanedTitle("手动选择壁纸", "手动选择", [], []),
            CoverScorerVersion = BilibiliCoverMatcher.MatcherVersion,
            CoverCalibrationRevision = BilibiliCoverMatcher.CalibrationRevision,
            Candidates =
            [
                new RankedCandidateResult(wsManual, 0.50f, 0.60f, null, false, false, false, ScreenshotMatchConfidence.Review, "")
            ],
            SelectionIntent = CandidateSelectionIntent.ManualPick,
            ManualWorkshopId = wsManual.Id,
            ShouldSubscribe = true,
            ShouldCleanup = false,
            CleanupIntent = CleanupIntent.ExplicitKeep,
            CleanupUserTouched = true
        };
        item2.SelectedWorkshopIds.Add(wsManual.Id);

        // Item 3: TrustedDirectId with VisualScore == null must NOT be flagged as needing visual backfill.
        var wsDirect = MakeWs(930000020UL, "Direct ID Match", "https://steam.invalid/direct_skip.bmp", subs: 9999);
        var item3 = new BilibiliHarvestItem
        {
            Key = "BV1bfItem03",
            Video = MakeVideo(9303, "BV1bfItem03", "工坊直链壁纸", "https://bili.invalid/bf3.bmp", "DirectUp"),
            SourceClassification = BilibiliVideoClassification.GenuineSingleWallpaper,
            Bucket = BilibiliHarvestBucket.HighConfidence,
            MatchedTier = BilibiliMatchTier.Tier1DirectId,
            DirectIds = new DirectWorkshopIdExtraction([wsDirect.Id], [], HasExplicitId: true),
            CleanedTitle = new BilibiliCleanedTitle("工坊直链壁纸", "工坊直链", [], []),
            CoverScorerVersion = BilibiliCoverMatcher.MatcherVersion,
            CoverCalibrationRevision = BilibiliCoverMatcher.CalibrationRevision,
            Candidates =
            [
                new RankedCandidateResult(wsDirect, 0.92f, 0.50f, null, true, false, false, ScreenshotMatchConfidence.High, "")
            ],
            CandidateMatchOrigins = new Dictionary<ulong, CandidateMatchOrigin>
            {
                [wsDirect.Id] = CandidateMatchOrigin.TrustedDirectId
            }
        };

        var bili = new TrackingBilibiliClient(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["https://bili.invalid/bf1.bmp"] = bmpAstesia,
            ["https://bili.invalid/bf2.bmp"] = bmpAstesia,
            ["https://bili.invalid/bf3.bmp"] = bmpAstesia
        });
        var gw = new TrackingGateway(
            searchResults: new Dictionary<string, IReadOnlyList<WorkshopRemoteItem>>(),
            previewBytes: new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
            {
                // Note: wsLowScored URL intentionally omitted to prove existing 0.30f score is preserved without re-downloading!
                ["https://steam.invalid/astesia_bf.bmp"] = bmpAstesia,
                ["https://steam.invalid/star_bf.bmp"] = bmpWrong,
                ["https://steam.invalid/manual_pick.bmp"] = bmpAstesia,
                ["https://steam.invalid/direct_skip.bmp"] = bmpAstesia
            });

        var cp = MakeCheckpoint(
            [item1, item2, item3],
            new BilibiliCheckpointSources(true, [101], ["Fav1"]),
            visualScorerVersion: 1,
            visualCalibRev: 0);

        using var coord = new BilibiliHarvestCoordinator(bili, gw) { EnableNativeVoteHydration = false };
        coord.RestoreFromCheckpoint(cp);

        int targetsBefore = coord.CountUncomparedNonDirectTargets();
        var updatedOrder = new List<string>();
        var res = await coord.BackfillUncomparedCoversAsync(
            prioritizedItemKey: item1.Key,
            prioritizedTab: BilibiliTabKey.NeedsReview,
            onItemUpdated: it => { lock (updatedOrder) updatedOrder.Add(it.Key); },
            CancellationToken.None);

        var after1 = coord.FindItemByKey(item1.Key)!;
        var after2 = coord.FindItemByKey(item2.Key)!;
        var preservedLow = after1.Candidates.FirstOrDefault(c => c.Item.Id == wsLowScored.Id);
        var scoredExact = after1.Candidates.FirstOrDefault(c => c.Item.Id == wsExactMissing.Id);
        bool touchedAlreadyScoredUrl = gw.RequestedPreviewUrls.Any(u => u.Contains("dead_preserved", StringComparison.OrdinalIgnoreCase));
        bool touchedDirectUrl = gw.RequestedPreviewUrls.Any(u => u.Contains("direct_skip", StringComparison.OrdinalIgnoreCase));

        check(targetsBefore == 2
            && res.TotalTargets == 2 && res.RescoredItems == 2 && res.FailedItems == 0
            && updatedOrder.Count == 2 && updatedOrder[0] == item1.Key
            && !touchedAlreadyScoredUrl && !touchedDirectUrl
            && after1.Candidates[0].Item.Id == wsExactMissing.Id
            && scoredExact?.VisualScore is >= 0.85f
            && preservedLow?.VisualScore is >= 0.29f and <= 0.31f
            && after1.Bucket == BilibiliHarvestBucket.HighConfidence
            && after2.SelectionIntent == CandidateSelectionIntent.ManualPick
            && after2.CleanupIntent == CleanupIntent.ExplicitKeep && !after2.ShouldCleanup
            && coord.VisualScorerVersion == 1 && coord.VisualCalibrationRevision == 0,
            $"Bug #2b: Checkpoint backfill prioritizes active item, skips TrustedDirectId & already-scored URLs, promotes exact match while preserving 30% score & manual choices, and keeps legacy global versions intact (targets={targetsBefore}, top={after1.Candidates[0].Item.Id}, preserved={preservedLow?.VisualScore}, bucket={after1.Bucket})");
    }

    private static async Task RunLoadedCoverAutoScoringChecksAsync(Action<bool, string> check)
    {
        const int w = 240, h = 135;
        byte[] bmpAstesia = CheckTestHelpers.EncodeBmp24(MakeTexturedArtwork(w, h, seed: 37), w, h);

        var wsLow = MakeWs(940000001UL, "四季夏目", "https://steam.invalid/lc_low.bmp", subs: 5362);
        var wsExact = MakeWs(940000002UL, "星极 季夏 - Astesia Fin de l'Ete - @无尽Immeasurable", "https://steam.invalid/lc_exact.bmp", subs: 1114);
        var wsUncached = MakeWs(940000003UL, "星极", "https://steam.invalid/lc_uncached.bmp", subs: 2263);

        var item = new BilibiliHarvestItem
        {
            Key = "BV1lcItem01",
            Video = MakeVideo(9401, "BV1lcItem01", "星极-季夏-动态壁纸", "https://bili.invalid/lc1.bmp", "无尽Immeasurable"),
            SourceClassification = BilibiliVideoClassification.GenuineSingleWallpaper,
            Bucket = BilibiliHarvestBucket.NeedsReview,
            CleanedTitle = new BilibiliCleanedTitle("星极-季夏-动态壁纸", "星极-季夏", ["星极"], []),
            CoverScorerVersion = BilibiliCoverMatcher.MatcherVersion,
            CoverCalibrationRevision = BilibiliCoverMatcher.CalibrationRevision,
            Candidates =
            [
                new RankedCandidateResult(wsLow, 0.40f, 0.35f, 0.30f, false, false, false, ScreenshotMatchConfidence.Review, ""),
                new RankedCandidateResult(wsExact, 0.65f, 0.78f, null, false, false, false, ScreenshotMatchConfidence.Review, "") { IsCreatorMatched = true },
                new RankedCandidateResult(wsUncached, 0.42f, 0.50f, null, false, false, false, ScreenshotMatchConfidence.Review, "")
            ]
        };

        var bili = new TrackingBilibiliClient(new Dictionary<string, byte[]>());
        var gw = new TrackingGateway(
            searchResults: new Dictionary<string, IReadOnlyList<WorkshopRemoteItem>>(),
            previewBytes: new Dictionary<string, byte[]>());

        using var coord = new BilibiliHarvestCoordinator(bili, gw) { EnableNativeVoteHydration = false };
        coord.RestoreFromCheckpoint(MakeCheckpoint([item], new BilibiliCheckpointSources(true, [], [])));
        var restored = coord.FindItemByKey(item.Key)!;

        // Simulate UI having already decoded/cached HD display cover (bili-d640:) and Steam card cover (card:)
        coord.CacheDisplayCoverBytes(restored.Video.CoverUrl, 640, bmpAstesia);
        coord.CacheCardPreview(wsExact.Id, bmpAstesia);

        // P1-1 regression: off-thread compute MUST NOT mutate item until UI-thread CommitComputedVisualEvidence!
        var computed = await coord.ComputeUncomparedEvidenceFromLoadedCoversAsync(restored, CancellationToken.None);
        bool untouchedBeforeCommit = computed is not null
            && restored.Candidates[0].Item.Id == wsLow.Id
            && !restored.Candidates.First(c => c.Item.Id == wsExact.Id).VisualScore.HasValue
            && restored.Bucket == BilibiliHarvestBucket.NeedsReview
            && restored.SelectedWorkshopIds.Count == 0;
        check(untouchedBeforeCommit,
            "P1-1: ComputeUncomparedEvidenceFromLoadedCoversAsync performs zero off-thread mutations before UI commit");

        // Simulate user manually picking wsLow + ExplicitKeep BETWEEN off-thread compute and UI-thread commit.
        var restoredCopyForManual = coord.FindItemByKey(item.Key)!;
        var first = coord.CommitComputedVisualEvidence(computed!);
        var second = await coord.TryScoreUncomparedFromLoadedCoversAsync(restored, CancellationToken.None);

        var afterExact = restored.Candidates.FirstOrDefault(c => c.Item.Id == wsExact.Id);
        var afterLow = restored.Candidates.FirstOrDefault(c => c.Item.Id == wsLow.Id);
        var afterUncached = restored.Candidates.FirstOrDefault(c => c.Item.Id == wsUncached.Id);

        check(bili.CoverDownloadCalls == 0 && gw.PreviewDownloadCalls == 0
            && first.NewlyScoredCount == 1 && first.RankingChanged && first.BucketChanged
            && second.NewlyScoredCount == 0
            && restored.Candidates[0].Item.Id == wsExact.Id
            && afterExact?.VisualScore is >= 0.85f
            && afterLow?.VisualScore is >= 0.29f and <= 0.31f
            && !afterUncached!.VisualScore.HasValue
            && restored.Bucket == BilibiliHarvestBucket.HighConfidence,
            $"Bug #2c: Already-loaded HD Bili cover + Steam card cover auto-scores with 0 network calls, promotes & reorders smoothly, and preserves existing scores (biliDl={bili.CoverDownloadCalls}, steamDl={gw.PreviewDownloadCalls}, scored={first.NewlyScoredCount}, top={restored.Candidates[0].Item.Id})");

        // Also verify a concurrent manual pick made between off-thread compute & UI commit is 100% preserved.
        coord.CacheCardPreview(wsUncached.Id, bmpAstesia);
        var computed2 = await coord.ComputeUncomparedEvidenceFromLoadedCoversAsync(restoredCopyForManual, CancellationToken.None);
        coord.TrySelectCandidate(restoredCopyForManual, wsLow.Id);
        coord.SetCleanupChecked(restoredCopyForManual.Key, false);
        var commitAfterManual = coord.CommitComputedVisualEvidence(computed2!);
        check(commitAfterManual.NewlyScoredCount == 1
            && restoredCopyForManual.SelectionIntent == CandidateSelectionIntent.ManualPick
            && restoredCopyForManual.SelectedWorkshopIds.SequenceEqual([wsLow.Id])
            && !restoredCopyForManual.ShouldCleanup,
            "P1-1: CommitComputedVisualEvidence preserves manual pick & cleanup made between off-thread compute and UI commit");
    }

    private static async Task RunSourcePillScopeAndRescanChecksAsync(Action<bool, string> check)
    {
        var wlPlus6 = new BilibiliCheckpointSources(
            IncludeWatchLater: true,
            FavoriteFolderIds: [11, 22, 33, 44, 55, 66],
            FavoriteFolderTitles: ["1", "2", "3", "4", "5", "6"]);
        var wlPlus6Reordered = new BilibiliCheckpointSources(
            IncludeWatchLater: true,
            FavoriteFolderIds: [66, 55, 44, 33, 22, 11],
            FavoriteFolderTitles: ["6", "5", "4", "3", "2", "1"]);
        var wlOnly = new BilibiliCheckpointSources(
            IncludeWatchLater: true,
            FavoriteFolderIds: [],
            FavoriteFolderTitles: []);
        var folderOnly = new BilibiliCheckpointSources(
            IncludeWatchLater: false,
            FavoriteFolderIds: [11],
            FavoriteFolderTitles: ["1"]);

        check(BilibiliCompareViewModel.AreSameSourceScope(wlPlus6, wlPlus6Reordered)
            && !BilibiliCompareViewModel.AreSameSourceScope(wlOnly, wlPlus6)
            && !BilibiliCompareViewModel.AreSameSourceScope(folderOnly, wlPlus6)
            && !BilibiliCompareViewModel.AreSameSourceScope(wlOnly, null),
            "Bug #3: AreSameSourceScope compares WatchLater + order-independent folder ID sets cleanly");

        var matchedPill = BilibiliCompareViewModel.FormatSourceSummaryPill(wlPlus6, wlPlus6, 2311);
        var switchedPill = BilibiliCompareViewModel.FormatSourceSummaryPill(wlOnly, wlPlus6, 2311);
        var resetPill = BilibiliCompareViewModel.FormatSourceSummaryPill(wlOnly, wlOnly, 0);
        var freshWlPill = BilibiliCompareViewModel.FormatSourceSummaryPill(wlOnly, wlOnly, 262);

        check(matchedPill.CountMatchesSelection && matchedPill.PillText.Contains("2,311", StringComparison.Ordinal)
            && !switchedPill.CountMatchesSelection && switchedPill.PillText == UiText.Get("稍后再看")
            && !switchedPill.PillText.Contains("2,311", StringComparison.Ordinal)
            && !resetPill.CountMatchesSelection && resetPill.PillText == UiText.Get("稍后再看")
            && freshWlPill.CountMatchesSelection && freshWlPill.PillText.Contains("262", StringComparison.Ordinal),
            $"Bug #3: Source pill drops stale 2,311 count on selection switch/mismatch and reflects fresh 262 count (matched='{matchedPill.PillText}', switched='{switchedPill.PillText}', fresh='{freshWlPill.PillText}')");

        // End-to-end coordinator check: restore 2,311-total checkpoint -> fresh ScanSelectedSourcesAsync(WatchLater only, 262 items).
        var oldItems = new[]
        {
            new BilibiliHarvestItem
            {
                Key = "BV1old00001",
                Video = MakeVideo(1, "BV1old00001", "普通视频旧缓存", "", "OldUp"),
                SourceClassification = BilibiliVideoClassification.IgnoredNonWallpaper,
                Bucket = BilibiliHarvestBucket.IgnoredNonWallpaper
            }
        };
        var oldCp = MakeCheckpoint(oldItems, wlPlus6) with { TotalQueuedVideos = 2311 };

        var watchLater262 = new List<BilibiliVideoItem>(262);
        for (int i = 0; i < 252; i++)
            watchLater262.Add(MakeVideo(1000 + i, $"BV1nonwp{i:D4}", $"日常Vlog第{i}期", "", "DailyUp", BilibiliSourceKind.WatchLater, "稍后再看"));
        for (int i = 0; i < 10; i++)
            watchLater262.Add(MakeVideo(2000 + i, $"BV1wpvid{i:D4}", $"【Wallpaper】壁纸推荐{i}", "", "WpUp", BilibiliSourceKind.WatchLater, "稍后再看"));

        var bili = new TrackingBilibiliClient(new Dictionary<string, byte[]>(), watchLaterItems: watchLater262);
        var gw = new TrackingGateway(
            searchResults: new Dictionary<string, IReadOnlyList<WorkshopRemoteItem>>(),
            previewBytes: new Dictionary<string, byte[]>());

        using var coord = new BilibiliHarvestCoordinator(bili, gw) { EnableNativeVoteHydration = false };
        coord.RestoreFromCheckpoint(oldCp);
        int totalAfterRestore = coord.CurrentScanTotal;

        int totalAtQueueFetch = -1;
        await coord.ScanSelectedSourcesAsync(
            includeWatchLater: true,
            favoriteFolders: [],
            new BilibiliHarvestOptions(IsDryRun: true, FetchDetailsAndPinnedComments: false, EnableCoverOcrFallback: false),
            progress: null,
            onItemUpdated: null,
            CancellationToken.None,
            onQueueFetched: _ => totalAtQueueFetch = coord.CurrentScanTotal);

        var pillAtQueue = BilibiliCompareViewModel.FormatSourceSummaryPill(wlOnly, wlOnly, totalAtQueueFetch);
        check(totalAfterRestore == 2311
            && totalAtQueueFetch == 262
            && coord.CurrentScanTotal == 262
            && coord.CurrentIgnoredCount == 252
            && coord.CurrentWallpaperTotal == 10
            && pillAtQueue.CountMatchesSelection && pillAtQueue.PillText.Contains("262", StringComparison.Ordinal),
            $"Bug #3: Fresh WatchLater rescan resets 2,311 checkpoint total and sets CurrentScanTotal=262 right at onQueueFetched (restored={totalAfterRestore}, atQueue={totalAtQueueFetch}, final={coord.CurrentScanTotal})");

        coord.ResetScanStateForNewScan();
        check(coord.CurrentScanTotal == 0 && coord.Items.Count == 0 && coord.PendingVideoQueue.Count == 0,
            "Bug #3: ResetScanStateForNewScan immediately clears stale scan counters and items");
    }

    private static void RunWindowWiringStaticChecks(Action<bool, string> check)
    {
        var dir = CheckTestHelpers.FindRepoDirectory("WallArchivist", "Views", "BilibiliHarvestWindow.AuthAndScan.cs");
        if (dir is null) return;

        string viewsDir = Path.Combine(dir.FullName, "WallArchivist", "Views");
        string authSrc = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.AuthAndScan.cs"));
        string restoreSrc = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.Restore.cs"));
        string bindSrc = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.ImageBinding.cs"));
        string execSrc = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.ExecutionBar.cs"));
        string cmdSrc = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.Commands.cs"));
        string winSrc = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.xaml.cs"));

        check(authSrc.Contains("FormatSourceSummaryPill(", StringComparison.Ordinal)
            && authSrc.Contains("summary = pill.PillText;", StringComparison.Ordinal)
            && authSrc.Contains("AreSameSourceScope(", StringComparison.Ordinal)
            && authSrc.Contains("ResetScanStateForNewScan()", StringComparison.Ordinal)
            && restoreSrc.Contains("_activeScannedSources ?? _lastSelectedSources", StringComparison.Ordinal)
            && winSrc.Contains("UpdateSourceSummaryHeader();", StringComparison.Ordinal),
            "Bug #3 static wiring: AuthAndScan, Restore & ShowAndRefresh scope source pill, resume gating, reset, and checkpoint save cleanly");

        check(restoreSrc.Contains("StartRestoreUncomparedBackfill()", StringComparison.Ordinal)
            && restoreSrc.Contains("ScheduleLoadedCoverAutoScore(", StringComparison.Ordinal)
            && restoreSrc.Contains("ComputeBackfillUncomparedEvidenceAsync(", StringComparison.Ordinal)
            && restoreSrc.Contains("ComputeUncomparedEvidenceFromLoadedCoversAsync(", StringComparison.Ordinal)
            && restoreSrc.Contains("CommitComputedVisualEvidence(", StringComparison.Ordinal)
            && restoreSrc.Contains("_isBatchLookupRunning", StringComparison.Ordinal)
            && execSrc.Contains("CancelRestoreBackfill();", StringComparison.Ordinal)
            && execSrc.Contains("CancelLoadedCoverAutoScore();", StringComparison.Ordinal)
            && cmdSrc.Contains("CancelRestoreBackfill();", StringComparison.Ordinal)
            && cmdSrc.Contains("CancelLoadedCoverAutoScore();", StringComparison.Ordinal)
            && bindSrc.Contains("NotifyWorkspaceSlotCommitted(", StringComparison.Ordinal)
            && winSrc.Contains("CancelRestoreBackfill()", StringComparison.Ordinal)
            && winSrc.Contains("DisposeLoadedCoverAutoScore()", StringComparison.Ordinal),
            "Bug #2 static wiring: Off-thread compute -> UI-thread commit, Execute/BatchLookup/ReSearch cancellation, and full close/hide teardown are wired");
    }

    private static BilibiliHarvestCheckpoint MakeCheckpoint(
        BilibiliHarvestItem[] items,
        BilibiliCheckpointSources sources,
        int? visualScorerVersion = null,
        int? visualCalibRev = null) =>
        new(
            Version: BilibiliHarvestCheckpointStore.CurrentVersion,
            AccountMid: 12345,
            Mode: BilibiliCheckpointMode.BuiltIn,
            UpdatedUtc: DateTimeOffset.UtcNow,
            IsComplete: true,
            TotalQueuedVideos: items.Length,
            CompletedVideoCount: items.Length,
            SelectedSources: sources,
            FilterState: new BilibiliCheckpointFilterState(null, null, 0, true),
            ActiveTab: BilibiliTabKey.NeedsReview,
            PendingVideoQueue: items.Select(i => i.Video).ToArray(),
            AnalyzedItems: items.Select(i => BilibiliHarvestCheckpointStore.ToSnapshot(i)).ToArray(),
            VisualScorerVersion: visualScorerVersion ?? BilibiliCoverMatcher.MatcherVersion,
            VisualCalibrationRevision: visualCalibRev ?? BilibiliCoverMatcher.CalibrationRevision);

    private static BilibiliVideoItem MakeVideo(
        long aid,
        string bvid,
        string title,
        string coverUrl,
        string ownerName,
        BilibiliSourceKind kind = BilibiliSourceKind.FavoriteFolder,
        string sourceName = "5") =>
        new(
            Aid: aid,
            Bvid: bvid,
            Title: title,
            CoverUrl: coverUrl,
            Description: "",
            PinnedComment: null,
            Tags: [],
            CategoryName: "单机游戏",
            OwnerName: ownerName,
            OwnerMid: 777001,
            DurationSeconds: 20,
            SourceKind: kind,
            SourceName: sourceName,
            FavoriteMediaId: kind == BilibiliSourceKind.FavoriteFolder ? 101 : null);

    private static WorkshopRemoteItem MakeWs(ulong id, string title, string previewUrl, ulong subs) =>
        new(
            Id: id,
            Title: title,
            CleanDescription: "",
            OwnerSteamId: 76561198000000000UL + (id % 100000UL),
            CreatedUnix: 1700000000u,
            UpdatedUnix: 1700000000u,
            FileSizeBytes: 25_000_000,
            VotesUp: 100,
            VotesDown: 2,
            Score: 0.9f,
            Subscriptions: subs,
            Favorites: subs / 2,
            Tags: ["Video", "Everyone"],
            PreviewUrl: previewUrl,
            Rating: WallpaperContentRating.Everyone,
            WallpaperType: "Video",
            Resolution: "1920 x 1080",
            SourceHint: null,
            IsSubscribedOnSteam: false,
            IsInstalledOnSteam: false,
            ConsumerAppId: 431960u)
        {
            HasSubscriptionCount = true,
            HasVoteCounts = true
        };

    private static byte[] MakeTexturedArtwork(int w, int h, int seed)
    {
        var bgra = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int idx = (y * w + x) * 4;
                double fx = (x + seed * 3) / (double)w;
                double fy = (y + seed * 5) / (double)h;
                double wave1 = Math.Sin(fx * Math.PI * (3 + (seed % 5)) + fy * 4.0);
                double wave2 = Math.Cos(fy * Math.PI * (4 + (seed % 4)) - fx * 6.0);
                double block = ((x / 16 + y / 16 + seed) % 3 == 0) ? 0.35 : -0.25;
                double lum = Math.Clamp(0.5 + 0.25 * wave1 + 0.20 * wave2 + block, 0.05, 0.95);
                byte r = (byte)Math.Clamp((int)(lum * (180 + (seed * 37 % 75))), 0, 255);
                byte g = (byte)Math.Clamp((int)((1.0 - 0.4 * lum) * (120 + (seed * 53 % 110))), 0, 255);
                byte b = (byte)Math.Clamp((int)(lum * (140 + (seed * 71 % 115))), 0, 255);
                bgra[idx] = b;
                bgra[idx + 1] = g;
                bgra[idx + 2] = r;
                bgra[idx + 3] = 255;
            }
        }
        return bgra;
    }

    private sealed class TrackingBilibiliClient(
        IReadOnlyDictionary<string, byte[]> coverBytes,
        IReadOnlyList<BilibiliVideoItem>? watchLaterItems = null) : SignedInBilibiliClient
    {
        private int _coverDownloadCalls;
        public int CoverDownloadCalls => Volatile.Read(ref _coverDownloadCalls);

        public override Task<IReadOnlyList<BilibiliVideoItem>> GetWatchLaterAsync(CancellationToken ct) =>
            Task.FromResult(watchLaterItems ?? []);

        public override Task<byte[]?> DownloadCoverBytesAsync(string coverUrl, CancellationToken ct)
        {
            Interlocked.Increment(ref _coverDownloadCalls);
            return Task.FromResult(coverBytes.TryGetValue(coverUrl, out var b) ? b : null);
        }
    }

    private sealed class TrackingGateway(
        IReadOnlyDictionary<string, IReadOnlyList<WorkshopRemoteItem>> searchResults,
        IReadOnlyDictionary<string, byte[]> previewBytes) : StubWorkshopSearchGateway(searchResults)
    {
        private int _previewDownloadCalls;
        public int PreviewDownloadCalls => Volatile.Read(ref _previewDownloadCalls);
        public ConcurrentBag<string> RequestedPreviewUrls { get; } = [];

        public override Task<byte[]?> DownloadPreviewBytesAsync(string previewUrl, CancellationToken ct)
        {
            Interlocked.Increment(ref _previewDownloadCalls);
            RequestedPreviewUrls.Add(previewUrl);
            if (previewBytes.TryGetValue(previewUrl, out var exact))
                return Task.FromResult<byte[]?>(exact);
            string stripped = WorkshopSubscriptions.StripResizeQueryParams(previewUrl);
            return Task.FromResult(previewBytes.TryGetValue(stripped, out var fallback) ? fallback : null);
        }
    }
}
