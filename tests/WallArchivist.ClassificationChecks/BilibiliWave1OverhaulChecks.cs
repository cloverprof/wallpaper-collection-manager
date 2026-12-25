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

        // 2. Cloud-only video MUST be rejected on BOTH Normal and SoftOverride modes (no '0 sub / 1 remove' contradiction!)
        var rCloudNorm = coord.SelectCandidate("BV1w1cloud", wsCloud.Id, WorkbenchSelectionMode.Normal);
        var rCloudSoft = coord.SelectCandidate("BV1w1cloud", wsCloud.Id, WorkbenchSelectionMode.SoftOverride);
        var cloudItem = coord.FindItemByKey("BV1w1cloud")!;
        check(!rCloudNorm.Succeeded && rCloudNorm.Reason == WorkbenchActionReason.CloudOnlyVideo
            && !rCloudSoft.Succeeded && rCloudSoft.Reason == WorkbenchActionReason.CloudOnlyVideo
            && !cloudItem.ShouldSubscribe && !cloudItem.ShouldCleanup,
            "Module A: SuspectedFakeCloudOnly blocks Normal and SoftOverride selection at service layer");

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

    private static byte[] BuildTinyValidPng() =>
        Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO7+8L0AAAAASUVORK5CYII=");

    private static WorkshopRemoteItem MakeWs(ulong id, string title, string type, string res, long size, uint updatedUnix = 0) =>
        new(id, title, $"https://images.steamusercontent.com/ugc/{id}/preview/", 0, 0, updatedUnix, size, 10, 0, 0.9f, 500, 100,
            [type, res], "", WallpaperContentRating.Everyone, type, res, null, false, false);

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

    private static BilibiliHarvestCheckpoint MakeCheckpoint(BilibiliHarvestItem[] items) =>
        new(BilibiliHarvestCheckpointStore.CurrentVersion, 10001, BilibiliCheckpointMode.BuiltIn, DateTimeOffset.UtcNow, true,
            items.Length, items.Length, new BilibiliCheckpointSources(true, [], []), new BilibiliCheckpointFilterState(null, null, 0, false),
            BilibiliTabKey.HighConfidence, [], items.Select(i => BilibiliHarvestCheckpointStore.ToSnapshot(i, 0)).ToArray());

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
        public Task<BilibiliCleanupResult> RemoveFromWatchLaterAsync(long aid, CancellationToken ct) => Task.FromResult(new BilibiliCleanupResult(true, 0, "ok"));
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
