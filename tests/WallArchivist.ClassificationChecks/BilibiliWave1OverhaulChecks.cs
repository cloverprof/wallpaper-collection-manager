using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class BilibiliWave1OverhaulChecks
{
    public static void Run(Action<bool, string> check)
    {
        RunAsync(check).GetAwaiter().GetResult();
    }

    private static async Task RunAsync(Action<bool, string> check)
    {
        await RunModuleASelectionSafetyAndStateChecksAsync(check);
        await RunModuleBImagePipelineAndDiskCacheChecksAsync(check);
        RunModuleCCoverMatcherAndGroupingChecks(check);
        RunStaticRedlineAndBossKeyChecks(check);
        await RunLiveInspectionBugfixRegressionChecksAsync(check);
        Console.WriteLine("Bilibili Wave 1 overhaul checks passed.");
    }

    private static async Task RunModuleASelectionSafetyAndStateChecksAsync(Action<bool, string> check)
    {
        var ws1 = MakeWs(71001, "Match Alpha", "scene", "3840 x 2160", 25_000_000, updatedUnix: 1700000100);
        var wsLow = MakeWs(71002, "Low Score Beta", "video", "1920 x 1080", 40_000_000, updatedUnix: 1700000200);
        var wsComp1 = MakeWs(71003, "Comp One", "scene", "3840 x 2160", 15_000_000, updatedUnix: 1700000300);
        var wsComp2 = MakeWs(71004, "Comp Two", "video", "3840 x 2160", 30_000_000, updatedUnix: 1700000400);
        var wsCloud = MakeWs(71005, "Cloud Fake", "scene", "3840 x 2160", 10_000_000);

        var itNormal = MakeItem("BV1w1norm", 7001, BilibiliHarvestBucket.NeedsReview, [MakeRanked(ws1, 0.85f)]);
        var itLow = MakeItem("BV1w1low", 7002, BilibiliHarvestBucket.NeedsReview, [MakeRanked(wsLow, 0.42f)]);
        var itInsp = MakeItem("BV1w1insp", 7003, BilibiliHarvestBucket.NeedsReview, [MakeRanked(wsLow, 0.42f)]);
        var itComp = MakeItem("BV1w1comp", 7004, BilibiliHarvestBucket.SuspectedCompilation, [MakeRanked(wsComp1, 0.85f), MakeRanked(wsComp2, 0.82f)]);
        itComp.ParsedCompilationItems = ["Comp One", "Comp Two"];
        itComp.CompilationResolved = true;
        var itCloud = MakeItem("BV1w1cloud", 7005, BilibiliHarvestBucket.SuspectedFakeCloudOnly, [MakeRanked(wsCloud, 0.90f)]);

        var gw = new Wave1MockGateway();
        var bili = new Wave1MockBilibili();
        using var coord = new BilibiliHarvestCoordinator(bili, gw);
        coord.RestoreFromCheckpoint(MakeCheckpoint([itNormal, itLow, itInsp, itComp, itCloud]));

        // 1. AutoCleanupOnSelect == false MUST block auto-cleanup across ALL 4 manual pick paths!
        coord.SetCandidatePreferences(BilibiliCandidatePreferences.Default with { AutoCleanupOnSelect = false });

        var rNorm = coord.SelectCandidate("BV1w1norm", ws1.Id, WorkbenchSelectionMode.Normal);
        var rSoft = coord.SelectCandidate("BV1w1low", wsLow.Id, WorkbenchSelectionMode.SoftOverride);
        // Inspector calling Normal on soft-excluded candidate MUST also record soft override AND honor AutoCleanupOnSelect=false!
        var rInsp = coord.SelectCandidate("BV1w1insp", wsLow.Id, WorkbenchSelectionMode.Normal);
        var compEntries = coord.EnsureCompilationEntries(coord.FindItemByKey("BV1w1comp")!);
        var rComp = coord.SelectCompilationVersion("BV1w1comp", compEntries[0].EntryId, wsComp1.Id);

        var nItem = coord.FindItemByKey("BV1w1norm")!;
        var lItem = coord.FindItemByKey("BV1w1low")!;
        var iItem = coord.FindItemByKey("BV1w1insp")!;
        var cItem = coord.FindItemByKey("BV1w1comp")!;

        check(rNorm.Succeeded && !nItem.ShouldCleanup && nItem.CleanupIntent == CleanupIntent.None
            && rSoft.Succeeded && !lItem.ShouldCleanup && lItem.CleanupIntent == CleanupIntent.None
            && rInsp.Succeeded && !iItem.ShouldCleanup && iItem.CleanupIntent == CleanupIntent.None
            && iItem.ManualSoftOverrides.ContainsKey(wsLow.Id)
            && rComp.Succeeded && !cItem.ShouldCleanup && cItem.CleanupIntent == CleanupIntent.None,
            "Module A: AutoCleanupOnSelect=false prevents auto-cleanup on all 4 paths & Inspector records ManualSoftOverrides");

        // Re-applying current filter keeps Inspector's soft-override pick intact!
        coord.ApplyPolicyToBucket(BilibiliHarvestBucket.NeedsReview, BilibiliCandidatePolicy.DefaultNeedsReview);
        check(iItem.ShouldSubscribe && iItem.SelectedWorkshopIds.SequenceEqual([wsLow.Id]),
            "Module A: Inspector soft-override pick survives re-applying the same filter");

        // 2. Bug 8: Cloud-only video is NEVER auto-subscribed by SelectRecommended, but CAN be manually selected & counted!
        var cloudAutoRec = coord.SelectRecommended(new WorkbenchScope(BilibiliTabKey.SuspectedFakeCloudOnly));
        var cloudItem = coord.FindItemByKey("BV1w1cloud")!;
        bool cloudSkippedByAuto = cloudAutoRec.SelectedVideoCount == 0 && !cloudItem.ShouldSubscribe;
        var rCloudNorm = coord.SelectCandidate("BV1w1cloud", wsCloud.Id, WorkbenchSelectionMode.Normal);
        var cloudAfterManual = coord.GetExecutionSummary();
        check(cloudSkippedByAuto
            && rCloudNorm.Succeeded
            && cloudItem.ShouldSubscribe
            && cloudItem.SelectedWorkshopIds.SequenceEqual([wsCloud.Id])
            && cloudAfterManual.PendingSubscriptionCount >= 1
            && BilibiliCandidateDecision.Evaluate(cloudItem, cloudItem.Candidates[0], excludedInfo: null).Kind == CandidateActionKind.Select,
            "Module A (Bug 8): SuspectedFakeCloudOnly skips SelectRecommended auto-subscribe while allowing manual SelectCandidate & execution summary counting");
        // Clear cloud item selection again before subsequent assertions
        coord.DeselectAll(new WorkbenchScope(BilibiliTabKey.SuspectedFakeCloudOnly));

        // 3. Compilation bucket SelectRecommended ("全选本组") syncs BOTH CompilationEntries AND SelectedWorkshopIds!
        coord.SetCandidatePreferences(BilibiliCandidatePreferences.Default with { AutoCleanupOnSelect = true });
        var comp2 = MakeItem("BV1w1comp2", 7006, BilibiliHarvestBucket.SuspectedCompilation,
            [MakeRanked(wsComp1, 0.85f), MakeRanked(wsComp2, 0.82f)]);
        comp2.ParsedCompilationItems = ["Comp One", "Comp Two"];
        comp2.CompilationResolved = true;
        using var coordComp = new BilibiliHarvestCoordinator(bili, gw);
        coordComp.RestoreFromCheckpoint(MakeCheckpoint([comp2]));
        var recCompRes = coordComp.SelectRecommended(new WorkbenchScope(BilibiliTabKey.SuspectedCompilation));
        var compStored = coordComp.FindItemByKey("BV1w1comp2")!;
        check(recCompRes.SelectedVideoCount == 1
            && compStored.SelectedWorkshopIds.Count == 2
            && compStored.CompilationEntries is { Count: 2 }
            && compStored.CompilationEntries[0].SelectedWorkshopId == wsComp1.Id
            && compStored.CompilationEntries[1].SelectedWorkshopId == wsComp2.Id,
            "Module A: Compilation SelectRecommended synchronizes CompilationEntries[i].SelectedWorkshopId and SelectedWorkshopIds");

        // 4. ReSearchItemAsync empty search preserves existing candidates, manual pick, and ExplicitKeep!
        gw.SearchHandler = (_, _) => Task.FromResult<IReadOnlyList<WorkshopRemoteItem>>([]);
        var researchItem = coord.FindItemByKey("BV1w1norm")!;
        coord.SetCleanupChecked(researchItem.Key, false); // ExplicitKeep
        await coord.ReSearchItemAsync(researchItem, "nonexistent_query_xyz", new BilibiliHarvestOptions(), CancellationToken.None);
        check(researchItem.Candidates.Count == 1
            && researchItem.SelectedWorkshopIds.SequenceEqual([ws1.Id])
            && researchItem.CleanupIntent == CleanupIntent.ExplicitKeep
            && !researchItem.ShouldCleanup,
            "Module A: ReSearchItemAsync empty result preserves existing candidates, manual pick, and ExplicitKeep");

        // Non-empty incremental merge preserves pinned manual pick and ExplicitKeep while appending new candidate!
        var wsExtra = MakeWs(71099, "New Discovered Candidate", "scene", "3840 x 2160", 12_000_000);
        gw.SearchHandler = (_, _) => Task.FromResult<IReadOnlyList<WorkshopRemoteItem>>([wsExtra]);
        await coord.ReSearchItemAsync(researchItem, "New Discovered", new BilibiliHarvestOptions(), CancellationToken.None);
        check(researchItem.Candidates.Any(c => c.Item.Id == ws1.Id)
            && researchItem.Candidates.Any(c => c.Item.Id == wsExtra.Id)
            && researchItem.SelectedWorkshopIds.SequenceEqual([ws1.Id])
            && researchItem.CleanupIntent == CleanupIntent.ExplicitKeep,
            "Module A: ReSearchItemAsync incrementally merges new hits without losing pinned manual pick or ExplicitKeep");

        // 5. SpaceDrawer compound undo: removing a Workshop ID linked across 3 videos creates 1 compound undo entry!
        var sharedWs = MakeWs(72001, "Shared Favorite", "scene", "3840 x 2160", 50_000_000, updatedUnix: 1700009999);
        var s1 = MakeItem("BV1sh1", 7101, BilibiliHarvestBucket.HighConfidence, [MakeRanked(sharedWs, 0.90f)]);
        var s2 = MakeItem("BV1sh2", 7102, BilibiliHarvestBucket.HighConfidence, [MakeRanked(sharedWs, 0.88f)]);
        var s3 = MakeItem("BV1sh3", 7103, BilibiliHarvestBucket.NeedsReview, [MakeRanked(sharedWs, 0.86f)]);
        using var coordCompound = new BilibiliHarvestCoordinator(bili, gw);
        coordCompound.RestoreFromCheckpoint(MakeCheckpoint([s1, s2, s3]));
        coordCompound.SelectCandidate("BV1sh1", sharedWs.Id);
        coordCompound.SelectCandidate("BV1sh2", sharedWs.Id);
        coordCompound.SelectCandidate("BV1sh3", sharedWs.Id);

        var pending = coordCompound.GetPendingSubscriptions();
        check(pending.Length == 1 && pending[0].UpdatedUnix == 1700009999 && pending[0].Sources.Length == 3,
            "Module A: PendingSubscriptionEntry carries real UpdatedUnix and all 3 linked sources");

        var rmRes = coordCompound.RemovePendingSubscriptionAcrossSources(sharedWs.Id, pending[0].Sources);
        check(rmRes.Succeeded && rmRes.AffectedItemCount == 3 && rmRes.UndoOperationId > 0
            && coordCompound.GetPendingSubscriptions().Length == 0
            && coordCompound.FindItemByKey("BV1sh1")!.CleanupIntent == CleanupIntent.ExplicitRemoval,
            "Module A: Compound removal clears all 3 linked sources and preserves ExplicitRemoval");

        var undoComp = coordCompound.UndoOperationById(rmRes.UndoOperationId);
        check(undoComp.Succeeded && undoComp.Kind == WorkbenchUndoKind.CompoundBatch && undoComp.RestoredItemCount == 3
            && coordCompound.GetPendingSubscriptions().Length == 1
            && coordCompound.GetPendingSubscriptions()[0].Sources.Length == 3,
            "Module A: Single compound undo restores all 3 linked sources atomically");

        // 6. Immutable execution snapshot ignores mutations made after confirmation capture!
        var snapItem = MakeItem("BV1snap1", 7201, BilibiliHarvestBucket.HighConfidence, [MakeRanked(ws1, 0.90f), MakeRanked(wsExtra, 0.85f)]);
        using var coordExec = new BilibiliHarvestCoordinator(bili, gw);
        coordExec.RestoreFromCheckpoint(MakeCheckpoint([snapItem]));
        coordExec.SelectCandidate("BV1snap1", ws1.Id);
        var execPlan = coordExec.CaptureExecutionPlanSnapshot();
        // Mutate selection AFTER confirmation snapshot was captured!
        coordExec.SelectCandidate("BV1snap1", wsExtra.Id);
        var execRes = await coordExec.ExecuteConfirmedActionsAsync(
            new BilibiliExecutionOptions(IsDryRun: false), execPlan, null, CancellationToken.None);
        check(execRes.SubscribeResult.Succeeded.Contains(ws1.Id) && !execRes.SubscribeResult.Succeeded.Contains(wsExtra.Id),
            "Module A: ExecuteConfirmedActionsAsync executes strictly against immutable confirmed snapshot");

        // 7. New scan clears old undo history even on empty video queue!
        check(coordExec.CanUndo, "Module A pre-check: CanUndo is true before new scan");
        await coordExec.AnalyzeVideosAsync([], new BilibiliHarvestOptions(), null, null, CancellationToken.None);
        check(!coordExec.CanUndo, "Module A: New scan clears previous undo stack even on empty queue");
    }

    private static async Task RunModuleBImagePipelineAndDiskCacheChecksAsync(Action<bool, string> check)
    {
        // 1. Dual-channel independence: blocking all Steam slots does NOT block Bilibili channel!
        using var pipe = new BilibiliImagePipeline(
            steamClientFactoryOverride: null,
            connectTimeout: TimeSpan.FromSeconds(1),
            bodyStallTimeout: TimeSpan.FromMilliseconds(250));

        var steamRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var steamStarted = new CountdownEvent(4);
        var steamBlockers = Enumerable.Range(0, 4).Select(i => pipe.RunOnChannelAsync<int>(
            ImageDownloadChannel.Steam,
            i == 0 ? ImageFetchPriority.P0 : ImageFetchPriority.P1,
            async _ => { steamStarted.Signal(); await steamRelease.Task; return i; },
            CancellationToken.None)).ToArray();

        check(steamStarted.Wait(2000), "Module B: All 4 Steam slots (1P+3N) acquired concurrently");

        var swBili = Stopwatch.StartNew();
        int biliVal = await pipe.RunOnChannelAsync<int>(
            ImageDownloadChannel.Bilibili,
            ImageFetchPriority.P0,
            _ => Task.FromResult(42),
            CancellationToken.None);
        swBili.Stop();
        steamRelease.SetResult();
        await Task.WhenAll(steamBlockers);

        check(biliVal == 42 && swBili.ElapsedMilliseconds < 500,
            $"Module B: Bilibili channel remains unblocked while Steam channel is 100% saturated ({swBili.ElapsedMilliseconds}ms)");

        // 2. Background scan P3 capped at 2 normal slots so UI P1 slot stays immediately available!
        var bgRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int bgActive = 0, bgPeak = 0, bgTotalStarted = 0;
        var bgEntered2 = new CountdownEvent(2);
        var bgTasks = Enumerable.Range(0, 4).Select(_ => pipe.RunOnChannelAsync<int>(
            ImageDownloadChannel.Steam,
            ImageFetchPriority.P3,
            async _ =>
            {
                int cur = Interlocked.Increment(ref bgActive);
                int prev;
                do { prev = Volatile.Read(ref bgPeak); } while (cur > prev && Interlocked.CompareExchange(ref bgPeak, cur, prev) != prev);
                if (Interlocked.Increment(ref bgTotalStarted) <= 2) bgEntered2.Signal();
                await bgRelease.Task;
                Interlocked.Decrement(ref bgActive);
                return 1;
            },
            CancellationToken.None)).ToArray();

        check(bgEntered2.Wait(2000), "Module B: 2 background P3 tasks entered");
        await Task.Delay(60);
        int peakWhileBlocked = Volatile.Read(ref bgPeak);
        int uiVal = await pipe.RunOnChannelAsync<int>(
            ImageDownloadChannel.Steam,
            ImageFetchPriority.P1,
            _ => Task.FromResult(99),
            CancellationToken.None);
        bgRelease.SetResult();
        await Task.WhenAll(bgTasks);

        check(peakWhileBlocked == 2 && uiVal == 99,
            $"Module B: Background P3 capped at 2 slots (peak={peakWhileBlocked}) while UI P1 executes immediately");

        // 3. Steam 512 -> original PreviewUrl automatic fallback on 404 AND corrupt HTML 200 + body stall timeout!
        byte[] validPng = BuildTinyValidPng();
        var seenUrls = new List<string>();
        using var mockHttp = new HttpClient(new DelegateHttpHandler((req, ct) =>
        {
            string u = req.RequestUri!.ToString();
            lock (seenUrls) seenUrls.Add(u);
            if (u.Contains("stall=1"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new StallingReadStream())
                });
            }
            if (u.Contains("imw=512"))
            {
                if (u.Contains("corrupt=1"))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(Encoding.UTF8.GetBytes("<html><body>502 Bad Gateway</body></html>"))
                    });
                }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(validPng)
            });
        }))
        { Timeout = Timeout.InfiniteTimeSpan };

        using var fallbackPipe = new BilibiliImagePipeline(
            steamClientFactoryOverride: _ => mockHttp,
            connectTimeout: TimeSpan.FromSeconds(1),
            bodyStallTimeout: TimeSpan.FromMilliseconds(220));

        // 404 on 512 -> automatically falls back to stripped original PreviewUrl!
        byte[]? recovered404 = await fallbackPipe.FetchSteamPreviewAsync(
            "https://images.steamusercontent.com/ugc/12345/abc/?imw=512&imh=512&ima=fit",
            null, ImageFetchPriority.P1, ImageRequestProfile.Card, CancellationToken.None);
        check(recovered404 is { Length: > 0 } && recovered404.SequenceEqual(validPng)
            && seenUrls.Any(u => u.EndsWith("/abc/", StringComparison.Ordinal)),
            "Module B: Steam 512 HTTP 404 automatically strips imw/imh/ima and recovers from original PreviewUrl");

        // HTTP 200 corrupt HTML on 512 -> rejected by header check & automatically falls back to original!
        byte[]? recoveredCorrupt = await fallbackPipe.FetchSteamPreviewAsync(
            "https://images.steamusercontent.com/ugc/12345/def/?corrupt=1&imw=512&imh=512&ima=fit",
            "https://images.steamusercontent.com/ugc/12345/def/",
            ImageFetchPriority.P1, ImageRequestProfile.Card, CancellationToken.None);
        check(recoveredCorrupt is { Length: > 0 } && recoveredCorrupt.SequenceEqual(validPng),
            "Module B: Steam 512 HTTP 200 HTML error page is rejected and recovers from original PreviewUrl");

        // Stalled HTTP body after immediate 200 headers times out cleanly via bodyStallTimeout (no hang!)
        var swStall = Stopwatch.StartNew();
        byte[]? stalled = await fallbackPipe.FetchSteamPreviewAsync(
            "https://images.steamusercontent.com/ugc/12345/hang/?stall=1",
            null, ImageFetchPriority.P1, ImageRequestProfile.Thumbnail, CancellationToken.None);
        swStall.Stop();
        check(stalled is null && swStall.ElapsedMilliseconds < 4000,
            $"Module B: Stalled HTTP body after 200 headers aborts via body stall timeout ({swStall.ElapsedMilliseconds}ms)");

        // 4. Bili CDN suffix stripping & HD anti-pollution check!
        string stripped = BilibiliApiClient.StripStandardBiliCdnSuffix("https://i0.hdslb.com/bfs/archive/abc123.jpg@320w_180h.webp?auth=xyz");
        check(stripped == "https://i0.hdslb.com/bfs/archive/abc123.jpg?auth=xyz",
            $"Module B: StripStandardBiliCdnSuffix strips @320w_180h.webp while preserving query signature ({stripped})");

        using var coordCache = new BilibiliHarvestCoordinator(new Wave1MockBilibili(), new Wave1MockGateway());
        string coverUrl = "https://i0.hdslb.com/bfs/archive/test.jpg";
        byte[] low320 = BuildTinyValidPng();
        byte[] hiOrig = BuildTinyValidPng();
        coordCache.CacheCoverBytes(coverUrl, low320);
        bool exactFor1280Before = coordCache.TryGetExactDisplayCoverBytes(coverUrl, 1280, out _);
        bool previewFallback = coordCache.TryGetPreviewFallbackCoverBytes(coverUrl, out var fbBytes);
        coordCache.CacheFullResBiliCoverBytes(coverUrl, hiOrig);
        bool exactFor1280After = coordCache.TryGetExactDisplayCoverBytes(coverUrl, 1280, out var hdBytes);
        check(!exactFor1280Before && previewFallback && ReferenceEquals(fbBytes, low320)
            && exactFor1280After && ReferenceEquals(hdBytes, hiOrig),
            "Module B: 320x180 scan bytes NEVER satisfy exact 1280px Inspector cache key (anti-pollution)");

        // 5. AssetReady live cross-view pub/sub event
        ImageAssetReadyEvent? receivedEvt = null;
        pipe.AssetReady += e => receivedEvt = e;
        pipe.PublishAssetReady(new ImageAssetReadyEvent(false, "ws:71001:1700000100", 1700000100, 3, validPng, 512, 512));
        check(receivedEvt is { AssetIdentity: "ws:71001:1700000100", QualityTier: 3 },
            "Module B: AssetReady notification fires cleanly for cross-view live card recovery");

        // 6. WorkshopThumbnailDiskCache LRU + UpdatedUnix invalidation + LowMemory budget + corrupt header rejection!
        var tempCacheDir = Directory.CreateTempSubdirectory("wallarchivist-thumb-disk-");
        try
        {
            using (var disk = new WorkshopThumbnailDiskCache(tempCacheDir.FullName, lowMemory: false))
            {
                check(disk.MaxBytes == WorkshopThumbnailDiskCache.NormalMaxBytes, "Module B: Normal disk cache budget = 256 MiB");
                check(!disk.TryPut(80001, 100, 512, Encoding.UTF8.GetBytes("<html>bad</html>")),
                    "Module B: Disk cache rejects non-image corrupt payload");
                check(disk.TryPut(80001, 100, 512, validPng)
                    && disk.TryGet(80001, 100, 512, out var readBack)
                    && readBack!.SequenceEqual(validPng),
                    "Module B: Disk cache stores and reads verified Steam thumbnail");
                // UpdatedUnix change invalidates stale version automatically!
                check(!disk.TryGet(80001, 200, 512, out _), "Module B: UpdatedUnix mismatch misses cleanly");
                disk.TryPut(80001, 200, 512, validPng);
                check(!disk.TryGet(80001, 100, 512, out _) && disk.TryGet(80001, 200, 512, out _),
                    "Module B: Writing newer UpdatedUnix evicts old version on disk");
                disk.SetLowMemory(true);
                check(disk.MaxBytes == WorkshopThumbnailDiskCache.LowMemoryMaxBytes, "Module B: LowMemory disk cache budget = 96 MiB");
                disk.FlushNow();
            }

            // Reopen from disk to verify index persistence
            using var reopened = new WorkshopThumbnailDiskCache(tempCacheDir.FullName, lowMemory: false);
            check(reopened.TryGet(80001, 200, 512, out var persisted) && persisted!.SequenceEqual(validPng),
                "Module B: WorkshopThumbnailDiskCache persists index across restarts");
        }
        finally
        {
            try { tempCacheDir.Delete(recursive: true); } catch { }
        }
    }

    private static void RunModuleCCoverMatcherAndGroupingChecks(Action<bool, string> check)
    {
        // 1. Multi-scale 0.55x & 0.75x zoomed 1:1 close-up crops from rich 16:9 image!
        int srcW = 320, srcH = 180;
        byte[] srcBgra = RenderStructuredArtwork(srcW, srcH, seed: 42);
        var srcProf = BilibiliCoverMatcher.Extract(srcBgra, srcW, srcH)!;

        // 0.55x zoomed 1:1 close-up crop (centered at golden ratio 0.382, 0.45)
        byte[] crop55 = CropAndScale(srcBgra, srcW, srcH, 0.382f, 0.45f, 0.55f, 200);
        var ev55 = BilibiliCoverMatcher.Compare(srcProf, BilibiliCoverMatcher.Extract(crop55, 200, 200)!);

        // 0.75x zoomed 1:1 crop + top-right 4K HDR badge + brightness/tint tweak
        byte[] crop75 = CropAndScale(srcBgra, srcW, srcH, 0.50f, 0.50f, 0.75f, 200);
        ApplyBrightnessTintAndBadge(crop75, 200, 200);
        var ev75 = BilibiliCoverMatcher.Compare(srcProf, BilibiliCoverMatcher.Extract(crop75, 200, 200)!);

        // Unrelated artwork with genuinely distinct composition (starfield + mountain silhouette)
        byte[] unrelated = RenderDistinctLandscapeArtwork(200, 200);
        var evUnrel = BilibiliCoverMatcher.Compare(srcProf, BilibiliCoverMatcher.Extract(unrelated, 200, 200)!);

        check(ev55.VisualScore >= 0.65f
            && ev75.VisualScore >= 0.65f
            && evUnrel.VisualScore < 0.40f
            && ev55.VisualScore > evUnrel.VisualScore + 0.30f,
            $"Module C: V2.1 multi-scale alignment nails 0.55x crop ({ev55.VisualScore:P1}) & 0.75x+badge+tint ({ev75.VisualScore:P1}) vs unrelated ({evUnrel.VisualScore:P1})");

        // 2. Semantic boundary fusion lifts true boundary match & suppresses boundary mismatch
        var boundaryEv = new CoverMatchEvidence(0.52f, 0.55f, 0.40f, 0.60f, 0.38f, 0.30f, 0.90f,
            CoverRegionRect.Full, CoverRegionRect.Full, CoverMatchKind.PartialOverlap, null);
        var lifted = BilibiliCoverSemanticVerifier.FuseSemanticScore(boundaryEv, alignedCosine: 0.96f, fullCosine: 0.92f);
        var suppressed = BilibiliCoverSemanticVerifier.FuseSemanticScore(boundaryEv with { GradientAgreement = 0.28f }, alignedCosine: 0.52f, fullCosine: 0.50f);
        check(lifted.VisualScore >= 0.78f && lifted.SemanticSimilarity >= 0.95f
            && suppressed.VisualScore <= 0.30f && !suppressed.IsHighConfidenceEligible,
            $"Module C: Boundary semantic fusion lifts true match ({lifted.VisualScore:P1}) and suppresses mismatch ({suppressed.VisualScore:P1})");

        // 3. Candidate grouping plan:
        //    a) Trusted direct-link folds uncompared search noise & drops 0% noise!
        var wsDirect = MakeWs(73001, "Pisces Direct", "web", "3840 x 2160", 4_700_000);
        var wsZero = MakeWs(73002, "Zero Noise", "scene", "1920 x 1080", 10_000_000);
        var wsUncomp1 = MakeWs(73003, "Uncompared 1", "scene", "1920 x 1080", 10_000_000);
        var wsUncomp2 = MakeWs(73004, "Uncompared 2", "scene", "1920 x 1080", 10_000_000);
        var directItem = MakeItem("BV1pisces", 7301, BilibiliHarvestBucket.HighConfidence,
        [
            new(wsDirect, 1.0f, 1.0f, null, true, false, true, ScreenshotMatchConfidence.High, "Direct"),
            new(wsZero, 0.10f, 0.20f, 0f, false, false, false, ScreenshotMatchConfidence.None, "Zero"),
            new(wsUncomp1, 0.40f, 0.40f, null, false, false, false, ScreenshotMatchConfidence.None, "Uncomp"),
            new(wsUncomp2, 0.35f, 0.35f, null, false, false, false, ScreenshotMatchConfidence.None, "Uncomp")
        ]);
        directItem.CandidateMatchOrigins[wsDirect.Id] = CandidateMatchOrigin.TrustedDirectId;
        var directEval = BilibiliCandidateRanker.Evaluate(directItem, BilibiliCandidatePolicy.DefaultHighConfidence);
        var directPlan = BilibiliComparisonPlan.Build(directItem, directEval);
        check(directPlan.PrimaryItems.Length == 1 && directPlan.PrimaryItems[0].WorkshopId == wsDirect.Id
            && directPlan.FoldedItems.Length == 2
            && directPlan.DroppedZeroNoiseCount == 1,
            $"Module C: Direct-link plan shows 1 primary, folds 2 uncompared, drops 1 actual 0% noise");

        //    b) 0 passing items shows top 4 closest directly, folds remaining, drops 0% noise!
        var lowCands = Enumerable.Range(0, 7).Select(i =>
            MakeRanked(MakeWs(74000UL + (ulong)i, $"Cand {i}", "scene", "1920 x 1080", 10_000_000), i == 6 ? 0f : (0.48f - i * 0.05f))).ToArray();
        var zeroPassItem = MakeItem("BV1galaxy", 7401, BilibiliHarvestBucket.NeedsReview, lowCands);
        var zeroPassEval = BilibiliCandidateRanker.Evaluate(zeroPassItem, BilibiliCandidatePolicy.DefaultNeedsReview);
        var zeroPassPlan = BilibiliComparisonPlan.Build(zeroPassItem, zeroPassEval);
        check(zeroPassPlan.PrimaryItems.Length == 4
            && zeroPassPlan.FoldedItems.Length == 2
            && zeroPassPlan.DroppedZeroNoiseCount == 1
            && zeroPassPlan.PrimaryItems[0].WorkshopId == 74000UL,
            "Module C: 0-passing plan displays top 4 closest directly, folds remaining 2, drops 0% noise");
    }

    private static void RunStaticRedlineAndBossKeyChecks(Action<bool, string> check)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "WallArchivist", "Views", "MainPage.Shell.cs")))
            dir = dir.Parent;
        if (dir is null) return;

        string shellSrc = File.ReadAllText(Path.Combine(dir.FullName, "WallArchivist", "Views", "MainPage.Shell.cs"));
        int idx = shellSrc.IndexOf("_publicModeShortcut.Invoked", StringComparison.Ordinal);
        string snippet = idx >= 0 ? shellSrc.Substring(idx, Math.Min(420, shellSrc.Length - idx)) : "";
        check(!snippet.Contains("Available()", StringComparison.Ordinal)
            && !snippet.Contains("FindParentOfType<TextBox>", StringComparison.Ordinal)
            && snippet.Contains("TogglePublicMode(showToast: true)", StringComparison.Ordinal),
            "Module A (P0-5): Ctrl+Shift+G boss key in MainPage.Shell.cs is unconditional across TextBox/WallpaperSets/Flyouts");

        string authSrc = File.ReadAllText(Path.Combine(dir.FullName, "WallArchivist", "Views", "BilibiliHarvestWindow.AuthAndScan.cs"));
        int idxScanFalse = authSrc.IndexOf("_isScanning = false;", StringComparison.Ordinal);
        int idxStartComp = authSrc.IndexOf("StartBackgroundCompilationQueue();", StringComparison.Ordinal);
        check(idxScanFalse > 0 && idxStartComp > idxScanFalse,
            "Module A: RunScanCoreAsync clears _isScanning BEFORE invoking StartBackgroundCompilationQueue()");

        string filterSrc = File.ReadAllText(Path.Combine(dir.FullName, "WallArchivist", "Views", "BilibiliHarvestWindow.FilterBar.cs"));
        check(!filterSrc.Contains("cleanup.IsOn = true;", StringComparison.Ordinal),
            "Module A: Clear filter never resets AutoCleanupOnSelect back to true");

        string bindSrc = File.ReadAllText(Path.Combine(dir.FullName, "WallArchivist", "Views", "BilibiliHarvestWindow.ImageBinding.cs"));
        check(bindSrc.Contains("errorBtn.Tapped += (_, e) => e.Handled = true;", StringComparison.Ordinal)
            && bindSrc.Contains("IsEventFromRetryButton", StringComparison.Ordinal),
            "Module B: Retry overlay intercepts Tapped bubbling so Inspector never opens accidentally");

        foreach (string path in Directory.EnumerateFiles(Path.Combine(dir.FullName, "WallArchivist", "Services"), "*.cs"))
        {
            int lines = File.ReadAllLines(path).Length;
            if (Path.GetFileName(path) is "BilibiliImagePipeline.cs" or "WorkshopThumbnailDiskCache.cs" or "BilibiliCoverSemanticVerifier.cs")
                check(lines < 1000, $"Wave 1 new service file < 1,000 lines: {Path.GetFileName(path)} ({lines})");
        }
    }

    private static byte[] RenderStructuredArtwork(int w, int h, int seed)
    {
        var bgra = new byte[w * h * 4];
        float p1 = (seed % 17) * 0.41f + 0.7f;
        float p2 = (seed % 23) * 0.37f + 1.1f;
        float cx = 0.35f + (seed % 7) * 0.05f;
        float cy = 0.35f + (seed % 5) * 0.06f;

        for (int y = 0; y < h; y++)
        {
            float ny = y / (float)(h - 1);
            for (int x = 0; x < w; x++)
            {
                float nx = x / (float)(w - 1);
                float dx = nx - cx, dy = ny - cy;
                float dist = MathF.Sqrt(dx * dx + dy * dy);
                float rings = MathF.Sin(dist * (24f + (seed % 5) * 4f) + p1);
                float diag = MathF.Cos((nx * 14f - ny * 11f) + p2);
                float edge = ((int)(nx * 9f + ny * 5f + seed) & 1) == 0 ? 42f : -36f;
                float shape = (MathF.Abs(dx) < 0.18f && MathF.Abs(dy) < 0.22f) ? 65f : 0f;
                float r = Math.Clamp(128f + 55f * rings + 32f * diag + edge + shape, 0f, 255f);
                float g = Math.Clamp(115f + 48f * diag - 30f * rings + shape * 0.6f, 0f, 255f);
                float b = Math.Clamp(135f + 45f * MathF.Sin((nx * 19f + ny * 13f) + p1) - edge * 0.5f, 0f, 255f);
                int o = (y * w + x) * 4;
                bgra[o] = (byte)b;
                bgra[o + 1] = (byte)g;
                bgra[o + 2] = (byte)r;
                bgra[o + 3] = 255;
            }
        }
        return bgra;
    }

    private static byte[] RenderDistinctLandscapeArtwork(int w, int h)
    {
        var bgra = new byte[w * h * 4];
        var rng = new Random(1337);
        for (int y = 0; y < h; y++)
        {
            float ny = y / (float)(h - 1);
            for (int x = 0; x < w; x++)
            {
                float nx = x / (float)(w - 1);
                float horizon = 0.62f + 0.14f * MathF.Sin(nx * 5.3f) - 0.08f * MathF.Cos(nx * 11.7f);
                bool ground = ny > horizon;
                bool star = !ground && rng.Next(0, 120) == 0;
                float r = ground ? 18f + 25f * nx : (star ? 250f : 12f + 35f * (1f - ny));
                float g = ground ? 24f + 18f * (1f - nx) : (star ? 248f : 18f + 42f * (1f - ny));
                float b = ground ? 34f : (star ? 255f : 55f + 95f * (1f - ny));
                int o = (y * w + x) * 4;
                bgra[o] = (byte)Math.Clamp(b, 0, 255);
                bgra[o + 1] = (byte)Math.Clamp(g, 0, 255);
                bgra[o + 2] = (byte)Math.Clamp(r, 0, 255);
                bgra[o + 3] = 255;
            }
        }
        return bgra;
    }

    private static byte[] CropAndScale(byte[] src, int sw, int sh, float centerFracX, float centerFracY, float zoomFracOfShort, int outSide)
    {
        float cropSide = MathF.Min(sw, sh) * zoomFracOfShort;
        float x0 = Math.Clamp(sw * centerFracX - cropSide * 0.5f, 0f, sw - cropSide);
        float y0 = Math.Clamp(sh * centerFracY - cropSide * 0.5f, 0f, sh - cropSide);
        var dst = new byte[outSide * outSide * 4];
        for (int y = 0; y < outSide; y++)
        {
            float sy = y0 + (y + 0.5f) * cropSide / outSide - 0.5f;
            int iy = Math.Clamp((int)MathF.Round(sy), 0, sh - 1);
            for (int x = 0; x < outSide; x++)
            {
                float sx = x0 + (x + 0.5f) * cropSide / outSide - 0.5f;
                int ix = Math.Clamp((int)MathF.Round(sx), 0, sw - 1);
                int so = (iy * sw + ix) * 4;
                int doff = (y * outSide + x) * 4;
                dst[doff] = src[so];
                dst[doff + 1] = src[so + 1];
                dst[doff + 2] = src[so + 2];
                dst[doff + 3] = 255;
            }
        }
        return dst;
    }

    private static void ApplyBrightnessTintAndBadge(byte[] bgra, int w, int h)
    {
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = (y * w + x) * 4;
                // Mild brightness/color shift
                bgra[o] = (byte)Math.Clamp(bgra[o] * 1.08f + 10f, 0, 255);
                bgra[o + 1] = (byte)Math.Clamp(bgra[o + 1] * 1.03f + 6f, 0, 255);
                bgra[o + 2] = (byte)Math.Clamp(bgra[o + 2] * 0.96f + 8f, 0, 255);
                // Top-right "4K HDR" opaque badge
                if (x >= (int)(w * 0.78f) && y <= (int)(h * 0.14f))
                {
                    bgra[o] = 30; bgra[o + 1] = 210; bgra[o + 2] = 250;
                }
            }
        }
    }

    private static async Task RunLiveInspectionBugfixRegressionChecksAsync(Action<bool, string> check)
    {
        // Bug 1: PriorityChannelGate concurrent cancellation + release must never AB-BA deadlock.
        using (var stressPipe = new BilibiliImagePipeline(
            steamClientFactoryOverride: null,
            connectTimeout: TimeSpan.FromSeconds(1),
            bodyStallTimeout: TimeSpan.FromMilliseconds(250)))
        {
            var sw = Stopwatch.StartNew();
            var stressTask = Task.Run(async () =>
            {
                for (int round = 0; round < 60; round++)
                {
                    var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var blockers = Enumerable.Range(0, 4).Select(i => stressPipe.RunOnChannelAsync<int>(
                        ImageDownloadChannel.Bilibili,
                        i == 0 ? ImageFetchPriority.P0 : ImageFetchPriority.P1,
                        async _ => { await gate.Task; return i; },
                        CancellationToken.None)).ToArray();

                    using var ctsA = new CancellationTokenSource();
                    using var ctsB = new CancellationTokenSource();
                    var waiterA = stressPipe.RunOnChannelAsync<int>(
                        ImageDownloadChannel.Bilibili, ImageFetchPriority.P1, _ => Task.FromResult(1), ctsA.Token);
                    var waiterB = stressPipe.RunOnChannelAsync<int>(
                        ImageDownloadChannel.Bilibili, ImageFetchPriority.P1, _ => Task.FromResult(2), ctsB.Token);

                    // Race release against concurrent cancellation on thread-pool threads.
                    var tCancel = Task.Run(() => { ctsA.Cancel(); ctsB.Cancel(); });
                    gate.SetResult();
                    await Task.WhenAll(blockers);
                    await tCancel;
                    try { await waiterA; } catch (OperationCanceledException) { }
                    try { await waiterB; } catch (OperationCanceledException) { }
                }
            });
            bool completedInTime = await Task.WhenAny(stressTask, Task.Delay(5000)) == stressTask;
            if (completedInTime) await stressTask;
            sw.Stop();
            check(completedInTime, $"Bug 1 regression: PriorityChannelGate 60-round cancel/release stress completed without deadlock ({sw.ElapsedMilliseconds}ms)");
        }

        // Bug 3: Compilation selection allows TitleConflict candidates and rejects already-owned candidates cleanly.
        {
            var wsConflict = MakeWs(73001, "Different Title Alt", "scene", "3840 x 2160", 12_000_000);
            var wsOwned = new WorkshopRemoteItem(
                Id: 73002, Title: "Already Owned Alt", CleanDescription: "",
                OwnerSteamId: 0, CreatedUnix: 0, UpdatedUnix: 0, FileSizeBytes: 12_000_000,
                VotesUp: 10, VotesDown: 0, Score: 0.9f, Subscriptions: 500, Favorites: 100,
                Tags: ["scene"], PreviewUrl: "https://images.steamusercontent.com/ugc/73002/preview/",
                Rating: WallpaperContentRating.Everyone, WallpaperType: "scene", Resolution: "3840 x 2160",
                SourceHint: null, IsInstalledOnSteam: true, IsSubscribedOnSteam: true);
            var rankedConflict = new RankedCandidateResult(wsConflict, 0.72f, 0.40f, 0.80f, false, HasTitleConflict: true, true, ScreenshotMatchConfidence.Review, "");
            var rankedOwned = MakeRanked(wsOwned, 0.85f);

            var compItem = MakeItem("BV1bug3comp", 7301, BilibiliHarvestBucket.SuspectedCompilation, [rankedConflict, rankedOwned]);
            compItem.ParsedCompilationItems = ["Slot Conflict", "Slot Owned"];
            compItem.CompilationResolved = true;
            compItem.CompilationEntries =
            [
                new CompilationEntry("BV1bug3comp#0", "Slot Conflict", [rankedConflict], null, false, AlternativeLookupState.Loaded),
                new CompilationEntry("BV1bug3comp#1", "Slot Owned", [rankedOwned], null, false, AlternativeLookupState.Loaded)
            ];

            using var coord = new BilibiliHarvestCoordinator(new Wave1MockBilibili(), new Wave1MockGateway());
            coord.RestoreFromCheckpoint(MakeCheckpoint([compItem]));
            var resConflict = coord.SelectCompilationVersion("BV1bug3comp", "BV1bug3comp#0", wsConflict.Id);
            var resOwned = coord.SelectCompilationVersion("BV1bug3comp", "BV1bug3comp#1", wsOwned.Id);
            check(resConflict.Succeeded
                && !resOwned.Succeeded && resOwned.Reason == WorkbenchActionReason.AlreadyOwned
                && coord.IsOwned(wsOwned),
                "Bug 3 regression: SelectCompilationVersion allows TitleConflict and rejects AlreadyOwned with explicit reason");
        }

        // Bug 4: onlyOutdated skips current items, upgrades global versions on non-cancelled completion
        // even when a cover download fails (preventing banner loop on reopen), and leaves Needs*Rescore=false.
        {
            var ws1 = MakeWs(74001, "Fresh Item", "scene", "3840 x 2160", 10_000_000);
            var ws2 = MakeWs(74002, "Stale Dead Cover Item", "scene", "3840 x 2160", 10_000_000);
            var upToDate = MakeItem("BV1bug4fresh", 7401, BilibiliHarvestBucket.NeedsReview, [MakeRanked(ws1, 0.82f)]);
            upToDate.CoverScorerVersion = BilibiliCoverMatcher.MatcherVersion;
            upToDate.CoverCalibrationRevision = BilibiliCoverMatcher.CalibrationRevision;
            var stale = MakeItem("BV1bug4stale", 7402, BilibiliHarvestBucket.NeedsReview, [MakeRanked(ws2, 0.70f)]);
            stale.CoverScorerVersion = 1;
            stale.CoverCalibrationRevision = 0;

            using var coord = new BilibiliHarvestCoordinator(new Wave1MockBilibili(), new Wave1MockGateway());
            coord.RestoreFromCheckpoint(MakeCheckpoint([upToDate, stale], visualScorerVersion: 1, visualCalibRev: 0));
            int outdatedCount = coord.CountOutdatedRescoreTargets();
            int eligibleCount = coord.CountEligibleRescoreTargets();

            // Mid-way / pre-cancel must NOT bump global versions.
            using (var cancelCts = new CancellationTokenSource())
            {
                cancelCts.Cancel();
                bool threwCancel = false;
                try { await coord.RescoreCoversAsync((IProgress<WorkbenchRescoreProgress>?)null, cancelCts.Token, onlyOutdated: true); }
                catch (OperationCanceledException) { threwCancel = true; }
                check(threwCancel && coord.VisualScorerVersion == 1 && coord.VisualCalibrationRevision == 0,
                    "Bug 4 regression: Cancelled rescore leaves global VisualScorerVersion and VisualCalibrationRevision unchanged");
            }

            var rescoreRes = await coord.RescoreCoversAsync((IProgress<WorkbenchRescoreProgress>?)null, CancellationToken.None, onlyOutdated: true);
            var savedCp = MakeCheckpoint(coord.Items.ToArray(), coord.VisualScorerVersion, coord.VisualCalibrationRevision);
            bool stillNeedsCover = BilibiliHarvestCheckpointStore.NeedsCoverRescore(savedCp);
            bool stillNeedsCalib = BilibiliHarvestCheckpointStore.NeedsCalibrationRescore(savedCp);
            var fullRes = await coord.RescoreCoversAsync((IProgress<WorkbenchRescoreProgress>?)null, CancellationToken.None, onlyOutdated: false);
            check(outdatedCount == 1 && eligibleCount == 2
                && rescoreRes.TotalTargets == 1 && rescoreRes.FailedItems == 1 && !rescoreRes.AllSucceeded
                && coord.VisualScorerVersion == BilibiliCoverMatcher.MatcherVersion
                && coord.VisualCalibrationRevision == BilibiliCoverMatcher.CalibrationRevision
                && !stillNeedsCover && !stillNeedsCalib
                && fullRes.TotalTargets == 2,
                $"Bug 4 regression: onlyOutdated skips current items ({rescoreRes.TotalTargets}/1), upgrades global versions despite dead cover failure (failed={rescoreRes.FailedItems}, needsCover={stillNeedsCover}, needsCalib={stillNeedsCalib}), and onlyOutdated:false targets all eligible ({fullRes.TotalTargets}/2)");
        }

        // Bug 5: ParseCompilationItemList falls back to pinned comment and returns empty for cloud-link-only videos.
        {
            string cloudOnlyDesc = "本期壁纸下载链接:\nhttps://pan.quark.cn/s/b43074351ec4\n壁纸均来自steam里的Wallpaper Engine";
            string pinnedWithList = "本期壁纸：\n1. 加藤惠 樱花雨\n2. 惠 午后阳光\n3. 路人女主 4K动态";
            var parsedFromPinned = BilibiliHarvestMatcher.ParseCompilationItemList(cloudOnlyDesc, pinnedWithList);
            var parsedEmpty = BilibiliHarvestMatcher.ParseCompilationItemList(cloudOnlyDesc, "新人求支持，下载链接在简介");
            check(parsedFromPinned.Length == 3 && parsedEmpty.Length == 0,
                $"Bug 5 regression: ParseCompilationItemList falls back to pinned comment ({parsedFromPinned.Length}) and returns empty on cloud-only ({parsedEmpty.Length})");
        }

        // Bug 6: Cross-video duplicate-wallpaper detection & dedup in SelectRecommended + manual conflict reporting.
        {
            var wsFireflyA = MakeWs(76001, "Firefly 4K Scene", "scene", "3840 x 2160", 35_000_000);
            var wsFireflyB = MakeWs(76002, "Firefly 4K Video", "video", "3840 x 2160", 42_000_000);
            var wsOther = MakeWs(76003, "Unrelated Landscape", "scene", "3840 x 2160", 15_000_000);

            // Two videos of the same Firefly wallpaper with DIFFERENT Top-1 IDs, sharing >=2 candidates with VisualScore >= 0.80.
            var vid1 = MakeItem("BV1firefly1", 7601, BilibiliHarvestBucket.NeedsReview,
                [MakeRanked(wsFireflyA, 0.91f), MakeRanked(wsFireflyB, 0.86f)]);
            var vid2 = MakeItem("BV1firefly2", 7602, BilibiliHarvestBucket.NeedsReview,
                [MakeRanked(wsFireflyB, 0.90f), MakeRanked(wsFireflyA, 0.84f)]);
            var vidUnrel = MakeItem("BV1other76", 7603, BilibiliHarvestBucket.NeedsReview,
                [MakeRanked(wsOther, 0.92f)]);

            using var coord = new BilibiliHarvestCoordinator(new Wave1MockBilibili(), new Wave1MockGateway());
            coord.RestoreFromCheckpoint(MakeCheckpoint([vid1, vid2, vidUnrel]));
            coord.SetCandidatePreferences(BilibiliCandidatePreferences.Default with { AutoCleanupOnSelect = true });

            var peers1 = coord.GetDuplicateWallpaperPeers("BV1firefly1");
            var peers2 = coord.GetDuplicateWallpaperPeers("BV1firefly2");
            var peersUnrel = coord.GetDuplicateWallpaperPeers("BV1other76");
            check(peers1.Length == 1 && peers1[0].Key == "BV1firefly2"
                && peers2.Length == 1 && peers2[0].Key == "BV1firefly1"
                && peersUnrel.Length == 0,
                "Bug 6 regression: GetDuplicateWallpaperPeers links two videos sharing >=2 high-visual candidates with different Top-1 IDs");

            var recRes = coord.SelectRecommended(new WorkbenchScope(BilibiliTabKey.NeedsReview));
            var stored1 = coord.FindItemByKey("BV1firefly1")!;
            var stored2 = coord.FindItemByKey("BV1firefly2")!;
            var storedUnrel = coord.FindItemByKey("BV1other76")!;
            var selectedPeerFor2 = coord.GetSelectedDuplicatePeer("BV1firefly2");
            check(stored1.ShouldSubscribe && stored1.SelectedWorkshopIds.SequenceEqual([wsFireflyA.Id])
                && !stored2.ShouldSubscribe && stored2.SelectedWorkshopIds.Count == 0
                && stored2.ShouldCleanup && stored2.CleanupIntent == CleanupIntent.ExplicitRemoval
                && storedUnrel.ShouldSubscribe && storedUnrel.SelectedWorkshopIds.SequenceEqual([wsOther.Id])
                && recRes.UniqueWorkshopIdCount == 2
                && selectedPeerFor2 is { Peer.Key: "BV1firefly1", PeerWorkshopId: 76001, HasDifferentWorkshopId: false },
                "Bug 6 regression: SelectRecommended subscribes only 1 Workshop ID across duplicate pair and marks second cleanup-only");

            // Manual pick of a DIFFERENT Workshop ID on the second video reports a duplicate conflict!
            var manualRes = coord.SelectCandidate("BV1firefly2", wsFireflyB.Id, WorkbenchSelectionMode.Normal);
            var conflictOn1 = coord.GetSelectedDuplicatePeer("BV1firefly1");
            var conflictOn2 = coord.GetSelectedDuplicatePeer("BV1firefly2");
            check(manualRes.Succeeded
                && conflictOn1 is { Peer.Key: "BV1firefly2", PeerWorkshopId: 76002, HasDifferentWorkshopId: true }
                && conflictOn2 is { Peer.Key: "BV1firefly1", PeerWorkshopId: 76001, HasDifferentWorkshopId: true },
                "Bug 6 regression: GetSelectedDuplicatePeer reports HasDifferentWorkshopId=true when two different IDs are manually picked");
        }

        // Bug 7: High-confidence owned detection (e.g. 97%-owned [1] behind 95%-unowned [0]) + auto-cleanup defaults + ReconcileRestoredAutoItems.
        {
            var wsUnowned95 = MakeWs(77001, "Shorekeeper Unowned", "scene", "3840 x 2160", 20_000_000);
            var wsOwned97 = new WorkshopRemoteItem(
                Id: 77002, Title: "Shorekeeper Owned", CleanDescription: "",
                OwnerSteamId: 0, CreatedUnix: 0, UpdatedUnix: 0, FileSizeBytes: 20_000_000,
                VotesUp: 10, VotesDown: 0, Score: 0.9f, Subscriptions: 500, Favorites: 100,
                Tags: ["scene"], PreviewUrl: "https://images.steamusercontent.com/ugc/77002/preview/",
                Rating: WallpaperContentRating.Everyone, WallpaperType: "scene", Resolution: "3840 x 2160",
                SourceHint: null, IsInstalledOnSteam: true, IsSubscribedOnSteam: true);
            var wsOwned14 = new WorkshopRemoteItem(
                Id: 77003, Title: "Different Wallpaper Owned", CleanDescription: "",
                OwnerSteamId: 0, CreatedUnix: 0, UpdatedUnix: 0, FileSizeBytes: 20_000_000,
                VotesUp: 10, VotesDown: 0, Score: 0.9f, Subscriptions: 500, Favorites: 100,
                Tags: ["scene"], PreviewUrl: "https://images.steamusercontent.com/ugc/77003/preview/",
                Rating: WallpaperContentRating.Everyone, WallpaperType: "scene", Resolution: "3840 x 2160",
                SourceHint: null, IsInstalledOnSteam: true, IsSubscribedOnSteam: true);
            var wsUnowned70 = MakeWs(77004, "Candidate 70", "scene", "3840 x 2160", 20_000_000);

            var noFake = new BilibiliFakeShareAssessment(false, [], [], null);
            var cloudFake = new BilibiliFakeShareAssessment(true, ["https://pan.quark.cn/s/b7"], ["夸克"], "1 link");
            bool IsOwnedWs(WorkshopRemoteItem w) => w.IsInstalledOnSteam || w.IsSubscribedOnSteam;

            var rankedUnowned70 = new RankedCandidateResult(wsUnowned70, 0.70f, 0.70f, 0.70f, false, false, false, ScreenshotMatchConfidence.Review, "");
            var rankedOwned14 = new RankedCandidateResult(wsOwned14, 0.14f, 0.50f, 0.14f, false, false, false, ScreenshotMatchConfidence.None, "");

            var bucketOwnedBehind = BilibiliHarvestMatcher.ClassifyHarvestBucket(
                BilibiliVideoClassification.GenuineSingleWallpaper, [], noFake,
                [MakeRanked(wsUnowned95, 0.95f), MakeRanked(wsOwned97, 0.97f)], IsOwnedWs);
            var bucketDiffOwned = BilibiliHarvestMatcher.ClassifyHarvestBucket(
                BilibiliVideoClassification.GenuineSingleWallpaper, [], noFake,
                [rankedUnowned70, rankedOwned14], IsOwnedWs);
            var bucketCloudOwned = BilibiliHarvestMatcher.ClassifyHarvestBucket(
                BilibiliVideoClassification.GenuineSingleWallpaper, [], cloudFake,
                [MakeRanked(wsUnowned95, 0.95f), MakeRanked(wsOwned97, 0.97f)], IsOwnedWs);
            check(bucketOwnedBehind == BilibiliHarvestBucket.AlreadyOwned
                && bucketDiffOwned == BilibiliHarvestBucket.NeedsReview
                && bucketCloudOwned == BilibiliHarvestBucket.AlreadyOwned,
                $"Bug 7 regression: HasHighConfidenceOwnedMatch promotes 97%-owned [1] behind 95%-unowned [0] ({bucketOwnedBehind}/{bucketCloudOwned}) and ignores 14%-owned ({bucketDiffOwned})");

            // ReconcileRestoredAutoItems: untouched auto items promoted & cleaned; CleanupUserTouched & parsed comp & Ignored stay untouched.
            var recOwned = MakeItem("BV1b7owned", 7701, BilibiliHarvestBucket.NeedsReview,
                [MakeRanked(wsUnowned95, 0.95f), MakeRanked(wsOwned97, 0.97f)]);
            var recTouched = MakeItem("BV1b7touch", 7702, BilibiliHarvestBucket.Unmatched, []);
            recTouched.CleanupUserTouched = true;
            recTouched.CleanupIntent = CleanupIntent.ExplicitKeep;
            var recCloud = MakeItem("BV1b7cloud", 7703, BilibiliHarvestBucket.SuspectedFakeCloudOnly, []);
            var recUnmatched = MakeItem("BV1b7unm", 7704, BilibiliHarvestBucket.Unmatched, []);
            var recEmptyComp = MakeItem("BV1b7ecomp", 7705, BilibiliHarvestBucket.SuspectedCompilation, []);
            var recParsedComp = MakeItem("BV1b7pcomp", 7706, BilibiliHarvestBucket.SuspectedCompilation, []);
            recParsedComp.ParsedCompilationItems = ["One", "Two", "Three"];
            var recIgnored = MakeItem("BV1b7ign", 7707, BilibiliHarvestBucket.IgnoredNonWallpaper, []);
            var recReview = MakeItem("BV1b7rev", 7708, BilibiliHarvestBucket.NeedsReview, [rankedUnowned70, rankedOwned14]);

            using var coordOn = new BilibiliHarvestCoordinator(new Wave1MockBilibili(), new Wave1MockGateway());
            coordOn.RestoreFromCheckpoint(MakeCheckpoint([recOwned, recTouched, recCloud, recUnmatched, recEmptyComp, recParsedComp, recIgnored, recReview]));
            coordOn.SetCandidatePreferences(BilibiliCandidatePreferences.Default with { AutoCleanupOnSelect = true });
            int countOn = coordOn.ReconcileRestoredAutoItems();
            var dOwned = coordOn.FindItemByKey("BV1b7owned")!;
            var dCloud = coordOn.FindItemByKey("BV1b7cloud")!;
            var dUnm = coordOn.FindItemByKey("BV1b7unm")!;
            var dEcomp = coordOn.FindItemByKey("BV1b7ecomp")!;
            var dTouch = coordOn.FindItemByKey("BV1b7touch")!;
            var dPcomp = coordOn.FindItemByKey("BV1b7pcomp")!;
            var dIgn = coordOn.FindItemByKey("BV1b7ign")!;
            var dRev = coordOn.FindItemByKey("BV1b7rev")!;
            check(countOn == 4
                && dOwned.Bucket == BilibiliHarvestBucket.AlreadyOwned
                && dOwned.AlreadyOwnedWorkshopIds.Contains(wsOwned97.Id)
                && dOwned.ShouldCleanup
                && dOwned.CleanupIntent == CleanupIntent.ExplicitRemoval
                && dCloud.ShouldCleanup
                && dUnm.ShouldCleanup
                && dEcomp.ShouldCleanup
                && !dTouch.ShouldCleanup
                && !dPcomp.ShouldCleanup
                && !dIgn.ShouldCleanup
                && dRev.Bucket == BilibiliHarvestBucket.NeedsReview
                && !dRev.ShouldCleanup,
                $"Bug 7 regression: ReconcileRestoredAutoItems promotes/cleans untouched auto items ({countOn}) while respecting CleanupUserTouched, parsed compilation, NeedsReview, and IgnoredNonWallpaper");

            // With AutoCleanupOnSelect = false, NO items are marked ShouldCleanup.
            using var coordOff = new BilibiliHarvestCoordinator(new Wave1MockBilibili(), new Wave1MockGateway());
            coordOff.RestoreFromCheckpoint(MakeCheckpoint([recCloud, recUnmatched, recEmptyComp]));
            coordOff.SetCandidatePreferences(BilibiliCandidatePreferences.Default with { AutoCleanupOnSelect = false });
            coordOff.ReconcileRestoredAutoItems();
            check(!coordOff.FindItemByKey("BV1b7cloud")!.ShouldCleanup
                && !coordOff.FindItemByKey("BV1b7unm")!.ShouldCleanup
                && !coordOff.FindItemByKey("BV1b7ecomp")!.ShouldCleanup,
                "Bug 7 regression: AutoCleanupOnSelect=false leaves empty compilation/cloud/unmatched ShouldCleanup=false");
        }

        // Bug 9: BatchSetCleanup toggles cleanup on AlreadyOwned/Cloud/Unmatched tabs with atomic undo and ignores IgnoredNonWallpaper.
        {
            var wsCand = MakeWs(79001, "Cloud Cand", "scene", "3840 x 2160", 10_000_000);
            var b9Owned = MakeItem("BV1b9owned", 7901, BilibiliHarvestBucket.AlreadyOwned, []);
            var b9Cloud = MakeItem("BV1b9cloud", 7902, BilibiliHarvestBucket.SuspectedFakeCloudOnly, [MakeRanked(wsCand, 0.70f)]);
            var b9Unm = MakeItem("BV1b9unm", 7903, BilibiliHarvestBucket.Unmatched, []);
            var b9Ign = MakeItem("BV1b9ign", 7904, BilibiliHarvestBucket.IgnoredNonWallpaper, []);

            using var coord = new BilibiliHarvestCoordinator(new Wave1MockBilibili(), new Wave1MockGateway());
            coord.RestoreFromCheckpoint(MakeCheckpoint([b9Owned, b9Cloud, b9Unm, b9Ign]));
            coord.SelectCandidate("BV1b9cloud", wsCand.Id, WorkbenchSelectionMode.Normal);

            var rTrue = coord.BatchSetCleanup(new WorkbenchScope(BilibiliTabKey.AlreadyOwned), shouldCleanup: true);
            var rCloudFalse = coord.BatchSetCleanup(new WorkbenchScope(BilibiliTabKey.SuspectedFakeCloudOnly), shouldCleanup: false);
            coord.BatchSetCleanup(new WorkbenchScope(BilibiliTabKey.IgnoredNonWallpaper), shouldCleanup: true);

            var sOwned = coord.FindItemByKey("BV1b9owned")!;
            var sCloud = coord.FindItemByKey("BV1b9cloud")!;
            var sIgn = coord.FindItemByKey("BV1b9ign")!;
            check(rTrue.EligibleItemCount == 1
                && sOwned.ShouldCleanup && sOwned.CleanupIntent == CleanupIntent.ExplicitRemoval && sOwned.CleanupUserTouched
                && rCloudFalse.EligibleItemCount == 1
                && !sCloud.ShouldCleanup && sCloud.CleanupIntent == CleanupIntent.ExplicitKeep && sCloud.CleanupUserTouched
                && !sCloud.ShouldSubscribe && sCloud.SelectedWorkshopIds.Count == 0
                && !sIgn.ShouldCleanup,
                "Bug 9 regression: BatchSetCleanup(true/false) updates cleanup flags, clears selection on false, and ignores IgnoredNonWallpaper");

            var undoRes = coord.UndoLastOperation(); // Undo IgnoredNonWallpaper (0 affected) -> pop next
            if (undoRes.RestoredItemCount == 0) undoRes = coord.UndoLastOperation();
            var sCloudAfterUndo = coord.FindItemByKey("BV1b9cloud")!;
            check(undoRes.Succeeded && sCloudAfterUndo.ShouldSubscribe && sCloudAfterUndo.SelectedWorkshopIds.SequenceEqual([wsCand.Id]),
                "Bug 9 regression: UndoLastOperation restores previous selection & cleanup state after BatchSetCleanup(false)");
        }

        // Bug 10 & Bug 11: Per-request timeout starts inside P3 pipeline delegate; strong rescored/restored ManualPick promotes out of Unmatched while preserving user selection & cleanup.
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "WallArchivist", "Services", "BilibiliHarvestCoordinator.Covers.cs")))
                dir = dir.Parent;
            if (dir is not null)
            {
                string coversSrc = File.ReadAllText(Path.Combine(dir.FullName, "WallArchivist", "Services", "BilibiliHarvestCoordinator.Covers.cs"));
                check(coversSrc.Contains("CreatePreviewTimeoutCts(slotCt)", StringComparison.Ordinal)
                    && coversSrc.Contains("CreateStepTimeoutCts(slotCt)", StringComparison.Ordinal)
                    && !coversSrc.Contains("                    stepCts.Token);", StringComparison.Ordinal)
                    && !coversSrc.Contains("                        fallbackCts.Token);", StringComparison.Ordinal),
                    "Bug 10 regression: P3 queue wait never burns per-request preview/cover timeout (timeouts created inside slotCt delegate)");
            }

            var wsStrong = MakeWs(81001, "终焉，于此降临", "scene", "3840 x 2160", 30_000_000);
            var trappedManual = MakeItem("BV1b11manual", 8101, BilibiliHarvestBucket.Unmatched,
                [MakeRanked(wsStrong, 0.99f)]);
            trappedManual.CleanedTitle = new("终焉，于此降临", "终焉，于此降临", [], []);
            trappedManual.SelectionIntent = CandidateSelectionIntent.ManualPick;
            trappedManual.ManualWorkshopId = wsStrong.Id;
            trappedManual.SelectedWorkshopIds.Add(wsStrong.Id);
            trappedManual.ShouldSubscribe = true;
            trappedManual.ShouldCleanup = true;
            trappedManual.CleanupUserTouched = true;
            trappedManual.CleanupIntent = CleanupIntent.AfterSuccessfulSubscription;

            using var coord = new BilibiliHarvestCoordinator(new Wave1MockBilibili(), new Wave1MockGateway());
            coord.RestoreFromCheckpoint(MakeCheckpoint([trappedManual]));
            int promoted = coord.ReconcileRestoredAutoItems();
            var after = coord.FindItemByKey("BV1b11manual")!;
            check(promoted == 1
                && after.Bucket == BilibiliHarvestBucket.HighConfidence
                && after.SelectionIntent == CandidateSelectionIntent.ManualPick
                && after.SelectedWorkshopIds.SequenceEqual([wsStrong.Id])
                && after.ShouldSubscribe
                && after.ShouldCleanup
                && after.CleanupUserTouched
                && after.CleanupIntent == CleanupIntent.AfterSuccessfulSubscription
                && BilibiliHarvestCoordinator.ShouldPromoteBucket(BilibiliHarvestBucket.Unmatched, BilibiliHarvestBucket.HighConfidence)
                && BilibiliHarvestCoordinator.ShouldPromoteBucket(BilibiliHarvestBucket.SuspectedFakeCloudOnly, BilibiliHarvestBucket.NeedsReview)
                && !BilibiliHarvestCoordinator.ShouldPromoteBucket(BilibiliHarvestBucket.HighConfidence, BilibiliHarvestBucket.Unmatched),
                "Bug 11 regression: ReconcileRestoredAutoItems promotes trapped 99% ManualPick out of Unmatched to HighConfidence while preserving selection & cleanup intent");
        }

        // Bug 12: CountUncomparedCoverTargets, RescoreSingleItemAsync, and RescoreUncomparedCoversAsync skip already-verified items.
        {
            var wsVerified = MakeWs(82001, "Verified Item", "scene", "3840 x 2160", 20_000_000);
            var wsMissing = MakeWs(82002, "Missing Cover Item", "scene", "3840 x 2160", 20_000_000);
            var verifiedItem = MakeItem("BV1b12ok", 8201, BilibiliHarvestBucket.NeedsReview, [MakeRanked(wsVerified, 0.72f)]);
            verifiedItem.CoverScorerVersion = BilibiliCoverMatcher.MatcherVersion;
            verifiedItem.CoverCalibrationRevision = BilibiliCoverMatcher.CalibrationRevision;
            var missingItem = MakeItem("BV1b12miss", 8202, BilibiliHarvestBucket.Unmatched, [MakeRanked(wsMissing, null)]);
            missingItem.CoverScorerVersion = BilibiliCoverMatcher.MatcherVersion;
            missingItem.CoverCalibrationRevision = BilibiliCoverMatcher.CalibrationRevision;

            using var coord = new BilibiliHarvestCoordinator(new Wave1MockBilibili(), new Wave1MockGateway());
            coord.RestoreFromCheckpoint(MakeCheckpoint([verifiedItem, missingItem],
                visualScorerVersion: BilibiliCoverMatcher.MatcherVersion,
                visualCalibRev: BilibiliCoverMatcher.CalibrationRevision));

            int outdated = coord.CountOutdatedRescoreTargets();
            int uncompared = coord.CountUncomparedCoverTargets();
            var uncompRes = await coord.RescoreUncomparedCoversAsync(null, CancellationToken.None);
            bool singleOk = await coord.RescoreSingleItemAsync(coord.FindItemByKey("BV1b12miss")!, CancellationToken.None);
            check(outdated == 0
                && uncompared == 1
                && uncompRes.TotalTargets == 1
                && uncompRes.FailedItems == 1
                && !singleOk,
                $"Bug 12 regression: CountUncomparedCoverTargets ({uncompared}) & RescoreUncomparedCoversAsync ({uncompRes.TotalTargets}/1) skip verified items while keeping migration outdated count ({outdated}) at 0");
        }

        // Bug 13: Retry removal succeeds when SubscribedInSession==true and effectiveSubCount==0;
        // cleanup retry recovers from transient failure; GetPendingRemovals lists all queued videos.
        {
            var ws13 = MakeWs(83001, "Retry Subscribed", "scene", "3840 x 2160", 15_000_000);
            var itemRetry = MakeItem("BV1b13retry", 8301, BilibiliHarvestBucket.HighConfidence, [MakeRanked(ws13, 0.92f)]);
            itemRetry.SubscribedInSession = true;
            itemRetry.ShouldSubscribe = true;
            itemRetry.SelectedWorkshopIds.Add(ws13.Id);
            itemRetry.ShouldCleanup = true;
            itemRetry.CleanupIntent = CleanupIntent.AfterSuccessfulSubscription;

            var itemDirect = MakeItem("BV1b13direct", 8302, BilibiliHarvestBucket.Unmatched, []);
            itemDirect.ShouldCleanup = true;
            itemDirect.CleanupIntent = CleanupIntent.ExplicitRemoval;

            var biliMock = new Wave1MockBilibili
            {
                FailOnceWatchLaterAid = 8301
            };
            using var coord = new BilibiliHarvestCoordinator(biliMock, new Wave1MockGateway())
            {
                CleanupCallSpacing = TimeSpan.Zero,
                CleanupRetryBackoff = TimeSpan.Zero
            };
            coord.RestoreFromCheckpoint(MakeCheckpoint([itemRetry, itemDirect]));

            var pendingRemovals = coord.GetPendingRemovals();
            bool hasRetryReason = pendingRemovals.Any(r => r.ItemKey == "BV1b13retry" && r.SubscribedInSession && r.Tab == BilibiliTabKey.HighConfidence);
            bool hasDirectReason = pendingRemovals.Any(r => r.ItemKey == "BV1b13direct" && !r.IsAfterSubscribe && r.Tab == BilibiliTabKey.Unmatched);

            // Empty plan snapshot simulates retry where effectiveSubCount == 0 for the already-subscribed item.
            var retryPlan = new BilibiliExecutionPlanSnapshot(
                DateTimeOffset.UtcNow,
                coord.GetExecutionSummary(),
                [
                    new BilibiliExecutionPlanItemSnapshot("BV1b13retry", BilibiliHarvestBucket.HighConfidence, [], true, CleanupIntent.AfterSuccessfulSubscription),
                    new BilibiliExecutionPlanItemSnapshot("BV1b13direct", BilibiliHarvestBucket.Unmatched, [], true, CleanupIntent.ExplicitRemoval)
                ],
                HasFakeCloudCleanup: false,
                HasAlreadyOwnedCleanup: false);

            var execRes = await coord.ExecuteConfirmedActionsAsync(
                new BilibiliExecutionOptions(IsDryRun: false, AllowCleanupWatchLater: true),
                retryPlan,
                null,
                CancellationToken.None);

            check(pendingRemovals.Length == 2
                && hasRetryReason
                && hasDirectReason
                && execRes.CleanedWatchLaterCount == 2
                && execRes.CleanupFailedCount == 0
                && execRes.SkippedCleanupCount == 0
                && biliMock.WatchLaterRemoveCalls.Count(a => a == 8301) == 2
                && biliMock.WatchLaterRemoveCalls.Count(a => a == 8302) == 1,
                $"Bug 13 regression: GetPendingRemovals ({pendingRemovals.Length}) accurate, retry skips SubscribedInSession guard when effectiveSubCount==0, and transient removal failure recovers on retry (cleaned={execRes.CleanedWatchLaterCount})");
        }

        // Bug 14: Pure Steam Workshop download progress & stall tracker transitions.
        {
            ulong[] ids = [84001, 84002, 84003];
            var statusesActive = new Dictionary<ulong, WorkshopDownloadStatus>
            {
                [84001] = new(84001, true, true, false, false, 1000, 1000, @"C:\w\1"),
                [84002] = new(84002, true, false, true, false, 500, 2000, null),
                [84003] = new(84003, true, false, false, true, 0, 1500, null)
            };
            var active = BilibiliDownloadProgressTracker.Evaluate(ids, statusesActive, 0, 0, TimeSpan.FromSeconds(30));
            var stalled = BilibiliDownloadProgressTracker.Evaluate(ids, statusesActive, 1, 1500, TimeSpan.FromSeconds(26));
            var statusesDone = new Dictionary<ulong, WorkshopDownloadStatus>
            {
                [84001] = new(84001, true, true, false, false, 1000, 1000, @"C:\w\1"),
                [84002] = new(84002, true, true, false, false, 2000, 2000, @"C:\w\2"),
                [84003] = new(84003, true, true, false, false, 1500, 1500, @"C:\w\3")
            };
            var done = BilibiliDownloadProgressTracker.Evaluate(ids, statusesDone, 1, 1500, TimeSpan.FromSeconds(5));
            check(!active.IsComplete && !active.IsStalled && active.ProgressAdvanced
                && active.InstalledCount == 1 && active.DownloadingCount == 1 && active.PendingCount == 1
                && active.RemainingIds.SequenceEqual([84002UL, 84003UL])
                && stalled.IsStalled && !stalled.IsComplete && !stalled.ProgressAdvanced
                && done.IsComplete && !done.IsStalled && done.InstalledCount == 3 && done.RemainingIds.Length == 0,
                "Bug 14 regression: BilibiliDownloadProgressTracker classifies active, stalled (>=25s), and complete states accurately");
        }

        // Bug 16 (#64): Nested RunOnChannelAsync on a saturated Steam channel must execute re-entrantly without self-starvation.
        using (var rePipe = new BilibiliImagePipeline(
            steamClientFactoryOverride: null,
            connectTimeout: TimeSpan.FromSeconds(1),
            bodyStallTimeout: TimeSpan.FromMilliseconds(250)))
        {
            var holdGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var entered = new CountdownEvent(4);
            var nestedSw = Stopwatch.StartNew();
            var blockers = Enumerable.Range(0, 4).Select(i => rePipe.RunOnChannelAsync<int>(
                ImageDownloadChannel.Steam,
                i == 0 ? ImageFetchPriority.P0 : ImageFetchPriority.P1,
                async tok =>
                {
                    entered.Signal();
                    if (i == 0)
                    {
                        await Task.Run(() => entered.Wait(2000));
                        // All 4 Steam slots are now saturated; nested acquire MUST re-enter immediately.
                        int? inner = await rePipe.RunOnChannelAsync<int>(
                            ImageDownloadChannel.Steam,
                            ImageFetchPriority.P1,
                            _ => Task.FromResult(77),
                            tok);
                        holdGate.SetResult();
                        return inner ?? -1;
                    }
                    await holdGate.Task;
                    return i;
                },
                CancellationToken.None)).ToArray();

            bool doneInTime = await Task.WhenAny(Task.WhenAll(blockers), Task.Delay(3000)) is Task<int[]> completedTask && completedTask.IsCompletedSuccessfully;
            nestedSw.Stop();
            int firstVal = doneInTime ? blockers[0].Result : -1;
            check(doneInTime && firstVal == 77,
                $"Bug 16 regression: Nested Steam RunOnChannelAsync avoids self-starvation while all 4 slots are saturated ({nestedSw.ElapsedMilliseconds}ms)");
        }

        // Bug 17: Animated GIF preview detection & gentle tie-breaker in candidate ranking.
        {
            byte[] gif2Frame = BuildTinyTwoFrameGif(16, 16);
            byte[] staticPng = BuildTinyValidPng();

            bool gifDecoded = BilibiliCoverFeatures.TryDecodeImageBytesWic(gif2Frame, 64, out _, out int gw, out int gh, out bool gifAnimated);
            bool pngDecoded = BilibiliCoverFeatures.TryDecodeImageBytesWic(staticPng, 64, out _, out _, out _, out bool pngAnimated);
            var gifProfile = BilibiliCoverFeatures.ExtractFromImageBytes(gif2Frame);
            var pngProfile = BilibiliCoverFeatures.ExtractFromImageBytes(staticPng);
            check(gifDecoded && gw == 16 && gh == 16 && gifAnimated
                && pngDecoded && !pngAnimated
                && gifProfile is { IsAnimatedPreview: true }
                && pngProfile is null or { IsAnimatedPreview: false },
                $"Bug 17 regression: 2-frame GIF decodes IsAnimatedPreview=true (gif={gifDecoded}/{gifAnimated}/{gifProfile?.IsAnimatedPreview}), static PNG decodes false (png={pngDecoded}/{pngAnimated})");

            var cleaned = new CleanedScreenshotTitle(
                RawText: "Shorekeeper 4K",
                NormalizedText: "Shorekeeper 4K",
                CleanedQuery: "Shorekeeper 4K",
                FallbackQueries: [],
                ExtractedSpecs: [],
                DetectedWorkshopIds: [],
                IdSource: ScreenshotIdSourceKind.None,
                Suitability: ScreenshotCardSuitability.Normal,
                SuitabilityReason: null);

            CoverMatchEvidence MakeEv(float score, bool animated) => new(
                VisualScore: score,
                LumaCorrelation: score,
                GradientAgreement: score,
                ChromaAgreement: score,
                SpatialSupport: score,
                SourceCoverage: 1f,
                CandidateCoverage: 1f,
                SourceRegion: CoverRegionRect.Full,
                CandidateRegion: CoverRegionRect.Full,
                Kind: CoverMatchKind.FullOverlap,
                SemanticSimilarity: null)
            {
                RawLumaCorrelation = score,
                RobustLumaCorrelation = score,
                ValidBlockCount = 9,
                ValidQuadrantCount = 4,
                IsHighConfidenceEligible = score >= 0.55f,
                IsAnimatedPreview = animated
            };

            // (b) Close high-similarity pair: animated GIF ranks ahead of static preview in both scorer and ranker.
            var wsStatic = MakeWs(87001, "Shorekeeper 4K", "scene", "3840 x 2160", 20_000_000);
            var wsAnim = MakeWs(87002, "Shorekeeper 4K", "scene", "3840 x 2160", 20_000_000);
            var closeOutcome = ScreenshotVisualScorer.RankCandidatesWithEvidence(
                cleaned,
                [wsStatic, wsAnim],
                new Dictionary<ulong, CoverMatchEvidence>
                {
                    [wsStatic.Id] = MakeEv(0.86f, animated: false),
                    [wsAnim.Id] = MakeEv(0.85f, animated: true)
                });
            var closeItem = MakeItem("BV1b17close", 8701, BilibiliHarvestBucket.NeedsReview, closeOutcome.Candidates.ToArray());
            var closeEval = BilibiliCandidateRanker.Evaluate(closeItem, BilibiliCandidatePolicy.DefaultNeedsReview, CandidateOwnershipSnapshot.Empty);
            check(closeOutcome.Candidates[0].Item.Id == wsAnim.Id
                && closeOutcome.Candidates[0].IsAnimatedPreview
                && !closeOutcome.Candidates[1].IsAnimatedPreview
                && closeEval.Eligible[0].Item.Id == wsAnim.Id,
                $"Bug 17 regression: Animated GIF (0.85) wins close tie over static (0.86) in scorer ({closeOutcome.Candidates[0].Item.Id}) and ranker ({closeEval.Eligible[0].Item.Id})");

            // (c) Low-similarity animated GIF (0.30) NEVER beats static match (0.85), nor does title-conflicting animated GIF.
            var wsStrongStatic = MakeWs(87003, "Shorekeeper 4K", "scene", "3840 x 2160", 20_000_000);
            var wsWeakAnim = MakeWs(87004, "Shorekeeper 4K", "scene", "3840 x 2160", 20_000_000);
            var lowOutcome = ScreenshotVisualScorer.RankCandidatesWithEvidence(
                cleaned,
                [wsWeakAnim, wsStrongStatic],
                new Dictionary<ulong, CoverMatchEvidence>
                {
                    [wsStrongStatic.Id] = MakeEv(0.85f, animated: false),
                    [wsWeakAnim.Id] = MakeEv(0.30f, animated: true)
                });
            var lowItem = MakeItem("BV1b17low", 8702, BilibiliHarvestBucket.NeedsReview, lowOutcome.Candidates.ToArray());
            var lowEval = BilibiliCandidateRanker.Evaluate(lowItem, BilibiliCandidatePolicy.DefaultNeedsReview, CandidateOwnershipSnapshot.Empty);
            check(lowOutcome.Candidates[0].Item.Id == wsStrongStatic.Id
                && lowEval.Eligible[0].Item.Id == wsStrongStatic.Id
                && MathF.Abs(lowOutcome.Candidates[1].CombinedScore - (0.65f * 0.30f + 0.35f * lowOutcome.Candidates[1].TitleScore)) < 0.001f,
                $"Bug 17 regression: Low-similarity animated GIF (0.30) receives zero bonus and never beats static match (0.85)");

            // (d) Title-conflicting animated GIF receives zero bonus in both scorer (vis=0.55) and ranker (vis=0.85).
            var conflictCleaned = new CleanedScreenshotTitle(
                RawText: "Shorekeeper 4K",
                NormalizedText: "Shorekeeper 4K",
                CleanedQuery: "Shorekeeper 4K",
                FallbackQueries: [],
                ExtractedSpecs: [],
                DetectedWorkshopIds: [wsAnim.Id],
                IdSource: ScreenshotIdSourceKind.OcrBareCandidate,
                Suitability: ScreenshotCardSuitability.Normal,
                SuitabilityReason: null);
            var wsConflictAnim = MakeWs(87005, "Completely Unrelated", "scene", "3840 x 2160", 20_000_000);
            var conflictOutcome = ScreenshotVisualScorer.RankCandidatesWithEvidence(
                conflictCleaned,
                [wsConflictAnim],
                new Dictionary<ulong, CoverMatchEvidence>
                {
                    [wsConflictAnim.Id] = MakeEv(0.55f, animated: true)
                },
                exactMatchedIds: new HashSet<ulong> { wsConflictAnim.Id });
            var conflictCand = conflictOutcome.Candidates[0];
            var conflictStaticR = new RankedCandidateResult(wsStatic, 0.85f, 0.8f, 0.85f, false, false, true, ScreenshotMatchConfidence.Review, "");
            var conflictAnimR = new RankedCandidateResult(wsConflictAnim, 0.85f, 0.1f, 0.85f, false, true, true, ScreenshotMatchConfidence.Review, "") { IsAnimatedPreview = true };
            var conflictEval = BilibiliCandidateRanker.Evaluate(
                MakeItem("BV1b17conf", 8703, BilibiliHarvestBucket.NeedsReview, [conflictStaticR, conflictAnimR]),
                BilibiliCandidatePolicy.DefaultNeedsReview,
                CandidateOwnershipSnapshot.Empty);
            check(conflictCand.HasTitleConflict
                && MathF.Abs(conflictCand.CombinedScore - (0.65f * 0.55f + 0.35f * conflictCand.TitleScore)) < 0.001f
                && conflictEval.Eligible[0].Item.Id == wsStatic.Id,
                "Bug 17 regression: Title-conflicting animated GIF receives zero tie-break bonus in scorer and ranker");
        }
    }

    private static byte[] BuildTinyTwoFrameGif(int width, int height)
    {
        using var ms = new MemoryStream();
        // Header: GIF89a
        ms.Write(Encoding.ASCII.GetBytes("GIF89a"));
        // Logical Screen Descriptor (2-color GCT)
        ms.WriteByte((byte)width); ms.WriteByte((byte)(width >> 8));
        ms.WriteByte((byte)height); ms.WriteByte((byte)(height >> 8));
        ms.WriteByte(0x80); // GCT flag=1, color res=0, sort=0, size=0 (2 entries)
        ms.WriteByte(0x00); // background color index
        ms.WriteByte(0x00); // pixel aspect ratio
        // Global Color Table: black & white
        ms.Write([0x10, 0x20, 0x30, 0xE0, 0xF0, 0xFF]);

        // Uncompressed LZW stream for minCodeSize=2 (clear=4, eoi=5, codes 0/1 fit in 3 bits)
        static byte[] EncodePixels(int count, int phase)
        {
            var data = new List<byte>();
            int bitBuf = 0, bitCount = 0;
            void WriteCode(int code)
            {
                bitBuf |= code << bitCount;
                bitCount += 3;
                while (bitCount >= 8)
                {
                    data.Add((byte)(bitBuf & 0xFF));
                    bitBuf >>= 8;
                    bitCount -= 8;
                }
            }
            for (int i = 0; i < count; i++)
            {
                WriteCode(4); // clear code keeps code size fixed at 3 bits
                WriteCode(((i + i / 16 + phase) & 1));
            }
            WriteCode(5); // EOI
            if (bitCount > 0) data.Add((byte)(bitBuf & 0xFF));
            return data.ToArray();
        }

        for (int frame = 0; frame < 2; frame++)
        {
            // Graphic Control Extension
            ms.Write([0x21, 0xF9, 0x04, 0x04, 0x0A, 0x00, 0x00, 0x00]);
            // Image Descriptor
            ms.WriteByte(0x2C);
            ms.WriteByte(0x00); ms.WriteByte(0x00);
            ms.WriteByte(0x00); ms.WriteByte(0x00);
            ms.WriteByte((byte)width); ms.WriteByte((byte)(width >> 8));
            ms.WriteByte((byte)height); ms.WriteByte((byte)(height >> 8));
            ms.WriteByte(0x00); // no LCT, not interlaced
            // Image Data (min LZW code size = 2)
            ms.WriteByte(0x02);
            byte[] lzw = EncodePixels(width * height, frame);
            for (int offset = 0; offset < lzw.Length; offset += 250)
            {
                int chunk = Math.Min(250, lzw.Length - offset);
                ms.WriteByte((byte)chunk);
                ms.Write(lzw, offset, chunk);
            }
            ms.WriteByte(0x00); // block terminator
        }
        // Trailer
        ms.WriteByte(0x3B);
        return ms.ToArray();
    }

    private static byte[] BuildTinyValidPng() =>
        Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO7+8L0AAAAASUVORK5CYII=");

    private static WorkshopRemoteItem MakeWs(ulong id, string title, string type, string res, long size, uint updatedUnix = 0) =>
        new(
            Id: id, Title: title, CleanDescription: "",
            OwnerSteamId: 0, CreatedUnix: 0, UpdatedUnix: updatedUnix, FileSizeBytes: size,
            VotesUp: 10, VotesDown: 0, Score: 0.9f, Subscriptions: 500, Favorites: 100,
            Tags: [type, res], PreviewUrl: $"https://images.steamusercontent.com/ugc/{id}/preview/",
            Rating: WallpaperContentRating.Everyone, WallpaperType: type, Resolution: res,
            SourceHint: null, IsInstalledOnSteam: false, IsSubscribedOnSteam: false);

    private static RankedCandidateResult MakeRanked(WorkshopRemoteItem ws, float? visual) =>
        new(ws, visual ?? 0.5f, 0.8f, visual, false, false, true, ScreenshotMatchConfidence.Review, "");

    private static BilibiliHarvestItem MakeItem(string bvid, long aid, BilibiliHarvestBucket bucket, RankedCandidateResult[] cands) =>
        new()
        {
            Key = bvid,
            Video = new BilibiliVideoItem(aid, bvid, $"Video {bvid}", $"https://i0.hdslb.com/bfs/archive/{bvid}.jpg", "", null, [], "", "Author", 1, 30, BilibiliSourceKind.WatchLater, "稍后再看", null),
            Bucket = bucket,
            Candidates = cands
        };

    private static BilibiliHarvestCheckpoint MakeCheckpoint(
        BilibiliHarvestItem[] items,
        int? visualScorerVersion = null,
        int? visualCalibRev = null) =>
        new(BilibiliHarvestCheckpointStore.CurrentVersion, 10001, BilibiliCheckpointMode.BuiltIn, DateTimeOffset.UtcNow, true,
            items.Length, items.Length, new BilibiliCheckpointSources(true, [], []), new BilibiliCheckpointFilterState(null, null, 0, false),
            BilibiliTabKey.HighConfidence, [], items.Select(i => BilibiliHarvestCheckpointStore.ToSnapshot(i, 0)).ToArray(),
            VisualScorerVersion: visualScorerVersion,
            VisualCalibrationRevision: visualCalibRev);

    private sealed class DelegateHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            fn(request, cancellationToken);
    }

    private sealed class StallingReadStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 1024;
        public override long Position { get; set; }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class Wave1MockBilibili : IBilibiliApiClient
    {
        public long FailOnceWatchLaterAid { get; set; }
        public List<long> WatchLaterRemoveCalls { get; } = [];
        private int _failedOnce;
        public bool IsLoggedIn => true;
        public bool HasSavedSession => true;
        public bool IsReplyRateLimited => false;
        public Task<BilibiliQrGenerateResult> GenerateQrCodeAsync(CancellationToken ct) => throw new NotImplementedException();
        public Task<BilibiliQrPollResult> PollQrCodeAsync(string qrcodeKey, CancellationToken ct) => throw new NotImplementedException();
        public Task<BilibiliAccountInfo> GetAccountInfoAsync(CancellationToken ct) => Task.FromResult(new BilibiliAccountInfo(10001, "Test", "", true));
        public Task<IReadOnlyList<BilibiliVideoItem>> GetWatchLaterAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<BilibiliVideoItem>>([]);
        public Task<IReadOnlyList<BilibiliFavoriteFolder>> GetFavoriteFoldersAsync(long mid, CancellationToken ct) => Task.FromResult<IReadOnlyList<BilibiliFavoriteFolder>>([]);
        public Task<BilibiliFavoritePage> GetFavoriteFolderItemsAsync(long mediaId, int page, int pageSize, CancellationToken ct) => Task.FromResult(new BilibiliFavoritePage([], false, 0, 0));
        public Task<BilibiliVideoDetail?> GetVideoDetailAsync(string bvid, CancellationToken ct) => Task.FromResult<BilibiliVideoDetail?>(null);
        public Task<string?> GetPinnedCommentTextAsync(long aid, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<string?> GetPinnedCommentTextAsync(long aid, long ownerMid, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<byte[]?> DownloadCoverBytesAsync(string coverUrl, CancellationToken ct) => Task.FromResult<byte[]?>(null);
        public Task<BilibiliCleanupResult> RemoveFromWatchLaterAsync(long aid, CancellationToken ct)
        {
            WatchLaterRemoveCalls.Add(aid);
            if (FailOnceWatchLaterAid == aid && Interlocked.Exchange(ref _failedOnce, 1) == 0)
                return Task.FromResult(new BilibiliCleanupResult(false, -412, "rate limited"));
            return Task.FromResult(new BilibiliCleanupResult(true, 0, "ok"));
        }
        public Task<BilibiliCleanupResult> RemoveFromFavoriteFolderAsync(long aid, long mediaId, CancellationToken ct) => Task.FromResult(new BilibiliCleanupResult(true, 0, "ok"));
        public void Logout() { }
    }

    private sealed class Wave1MockGateway : IWorkshopSearchGateway
    {
        public Func<string, CancellationToken, Task<IReadOnlyList<WorkshopRemoteItem>>>? SearchHandler { get; set; }

        public async Task<WorkshopSearchPage> SearchAsync(string query, WorkshopSearchSort sort, string? requiredTypeTag, WallpaperRatingFilter ratingFilter, uint page, CancellationToken ct)
        {
            var items = SearchHandler is not null ? await SearchHandler(query, ct) : [];
            return new WorkshopSearchPage(items, (uint)items.Count, page);
        }

        public Task<WorkshopDetailsLookupResult> QueryByIdsAsync(IReadOnlyList<ulong> ids, bool expandCollections, IProgress<string>? progress, CancellationToken ct) =>
            Task.FromResult(new WorkshopDetailsLookupResult([], ids.ToArray(), 0));

        public Task<byte[]?> DownloadPreviewBytesAsync(string previewUrl, CancellationToken ct) => Task.FromResult<byte[]?>(null);
        public Task<DecodedImageBuffer?> DecodeImageBytesAsync(byte[] encodedBytes, CancellationToken ct) => Task.FromResult<DecodedImageBuffer?>(null);

        public Task<WorkshopSubscribeResult> SubscribeAsync(IReadOnlyList<ulong> ids, bool expandCollections, bool triggerDownload, IProgress<int>? progress, CancellationToken ct) =>
            Task.FromResult(new WorkshopSubscribeResult(new HashSet<ulong>(ids), new HashSet<ulong>(), new HashSet<ulong>(), new HashSet<ulong>(), new HashSet<ulong>()));

        public bool IsLocallyInstalled(ulong workshopId) => false;
        public string? GetCachedAuthorName(ulong ownerSteamId) => null;
    }
}
