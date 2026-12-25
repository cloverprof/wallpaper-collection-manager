using System.Text.Json;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class BilibiliV3CoreChecks
{
    public static void Run(Action<bool, string> check)
    {
        RunAll12CleanupStateMachineChecksAsync(check).GetAwaiter().GetResult();
        RunSpaceStatsDedupAndUnknownSizeChecks(check);
        RunCompilationAlternativesAndCheckpointCompatChecksAsync(check).GetAwaiter().GetResult();
        RunSmoothSpatialSupportAndCalibrationChecks(check);
        RunRescorePartialFailureVersionGuardChecksAsync(check).GetAwaiter().GetResult();
        RunV3LayoutGridAndWheelMathChecks(check);
        RunUnifiedTrackBContractAndUndoChecks(check);
        RunConcurrencyAndBoundaryRegressionChecksAsync(check).GetAwaiter().GetResult();
        Console.WriteLine("Bilibili V3 core checks passed.");
    }

    private static async Task RunAll12CleanupStateMachineChecksAsync(Action<bool, string> check)
    {
        var ws1 = MakeWs(51001, "Shorekeeper 4K", "scene", "3840 x 2160", 48_300_000, subs: 69_000);
        var ws2 = MakeWs(51002, "Shorekeeper Alt", "video", "3840 x 2160", 263_100_000, subs: 12_000);
        var wsLow = MakeWs(51003, "Floral Reverie", "video", "3840 x 2160", 20_600_000, subs: 1_500);
        var wsSupra = MakeWs(51004, "Anheo x Supra", "scene", "3840 x 2160", 467_000_000, subs: 5_000);

        // 1. 普通手选 -> 自动勾选 AfterSuccessfulSubscription
        var itNormal = MakeItem("BV1t01", 1001, BilibiliHarvestBucket.NeedsReview,
            [MakeRanked(ws1, 0.85f), MakeRanked(ws2, 0.82f)]);
        // 2. 低分手选（软覆盖）-> 自动勾选 AfterSuccessfulSubscription
        var itLow = MakeItem("BV1t02", 1002, BilibiliHarvestBucket.NeedsReview,
            [MakeRanked(wsLow, 0.42f)]);
        // 3. 手选 -> 主动取消移出 -> 更换候选 -> 保持不勾 (ExplicitKeep)
        var itKeep = MakeItem("BV1t03", 1003, BilibiliHarvestBucket.NeedsReview,
            [MakeRanked(ws1, 0.85f), MakeRanked(ws2, 0.84f)]);
        // 4 & 5. 手选 -> 取消候选 -> 保持直接移出 -> 再选择 -> 成功后移出
        var itSupra = MakeItem("BV1t04", 1004, BilibiliHarvestBucket.HighConfidence,
            [MakeRanked(wsSupra, 0.90f)]);
        // 6. 手选 -> 被筛选隐藏 -> 保留意图暂停执行，绝不改为直接移出
        var itHidden = MakeItem("BV1t06", 1006, BilibiliHarvestBucket.NeedsReview,
            [MakeRanked(ws2, 0.82f), MakeRanked(ws1, 0.80f)]);
        // 7 & 8. 合集选3项 -> 取消2项 -> 保持成功后移出；全不选 -> 保持直接移出
        var cA = MakeRanked(MakeWs(52001, "Comp A", "scene", "3840 x 2160", 5_500_000), null);
        var cB = MakeRanked(MakeWs(52002, "Comp B", "video", "3840 x 2160", 86_200_000), null);
        var cC = MakeRanked(MakeWs(52003, "Comp C", "web", "1920 x 1080", 12_000_000), null);
        var itComp = MakeItem("BV1t07", 1007, BilibiliHarvestBucket.SuspectedCompilation, [cA, cB, cC]);
        itComp.ParsedCompilationItems = ["Comp A", "Comp B", "Comp C"];
        // 9. 订阅失败 -> 保护视频不移出
        var itSubFail = MakeItem("BV1t09", 1009, BilibiliHarvestBucket.HighConfidence,
            [MakeRanked(MakeWs(53001, "Fail Sub", "scene", "3840 x 2160", 10_000_000), 0.92f)]);
        // 10. 合集部分失败 (2 succeed, 1 fail) -> 保护视频不移出
        var itCompPartial = MakeItem("BV1t10", 1010, BilibiliHarvestBucket.SuspectedCompilation,
            [MakeRanked(MakeWs(54001, "Ok1", "scene", "3840 x 2160", 10_000_000), null),
             MakeRanked(MakeWs(54002, "Ok2", "scene", "3840 x 2160", 10_000_000), null),
             MakeRanked(MakeWs(54003, "Fail3", "scene", "3840 x 2160", 10_000_000), null)]);
        itCompPartial.ParsedCompilationItems = ["Ok1", "Ok2", "Fail3"];

        var removedAids = new List<long>();
        var failIds = new HashSet<ulong> { 53001, 54003 };
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-v3-sm-");
        try
        {
            var bili = new MockBilibili(removedAids);
            var gw = new MockGateway(failSubscribeIds: failIds);
            using var coord = new BilibiliHarvestCoordinator(
                bili, gw, historyStore: new BilibiliHarvestHistoryStore(tempDir.FullName));
            coord.RestoreFromCheckpoint(MakeCheckpoint([itNormal, itLow, itKeep, itSupra, itHidden, itComp, itSubFail, itCompPartial]));

            var n = coord.FindItemByKey("BV1t01")!;
            var low = coord.FindItemByKey("BV1t02")!;
            var keep = coord.FindItemByKey("BV1t03")!;
            var supra = coord.FindItemByKey("BV1t04")!;
            var hidden = coord.FindItemByKey("BV1t06")!;
            var comp = coord.FindItemByKey("BV1t07")!;
            var subFail = coord.FindItemByKey("BV1t09")!;
            var compPartial = coord.FindItemByKey("BV1t10")!;

            // Transition 1
            var r1 = coord.SelectCandidate(n.Key, ws1.Id, WorkbenchSelectionMode.Normal);
            check(r1.Succeeded && n.ShouldCleanup && n.CleanupIntent == CleanupIntent.AfterSuccessfulSubscription,
                "SM#1 Normal manual pick auto-checks AfterSuccessfulSubscription");

            // Transition 2
            var r2 = coord.SelectCandidate(low.Key, wsLow.Id, WorkbenchSelectionMode.SoftOverride);
            check(r2.Succeeded && low.ShouldSubscribe && low.ShouldCleanup && low.CleanupIntent == CleanupIntent.AfterSuccessfulSubscription,
                "SM#2 Low-score manual pick (soft override) auto-checks AfterSuccessfulSubscription");

            // Transition 3
            coord.SelectCandidate(keep.Key, ws1.Id, WorkbenchSelectionMode.Normal);
            coord.SetCleanupChecked(keep.Key, false);
            check(!keep.ShouldCleanup && keep.CleanupIntent == CleanupIntent.ExplicitKeep,
                "SM#3a Explicit uncheck stores ExplicitKeep");
            coord.SelectCandidate(keep.Key, ws2.Id, WorkbenchSelectionMode.Normal);
            check(!keep.ShouldCleanup && keep.CleanupIntent == CleanupIntent.ExplicitKeep && keep.SelectedWorkshopIds.SequenceEqual([ws2.Id]),
                "SM#3b Switching candidate preserves ExplicitKeep unchecked state");

            // Transition 4 & 5
            coord.SelectCandidate(supra.Key, wsSupra.Id, WorkbenchSelectionMode.Normal);
            coord.DeselectCandidate(supra.Key, wsSupra.Id);
            check(!supra.ShouldSubscribe && supra.ShouldCleanup && supra.CleanupIntent == CleanupIntent.ExplicitRemoval,
                "SM#4 Deselecting Supra keeps removal checked as ExplicitRemoval");
            coord.SelectCandidate(supra.Key, wsSupra.Id, WorkbenchSelectionMode.Normal);
            check(supra.ShouldSubscribe && supra.ShouldCleanup && supra.CleanupIntent == CleanupIntent.AfterSuccessfulSubscription,
                "SM#5 Re-selecting Supra switches back to AfterSuccessfulSubscription");

            // Transition 6
            coord.SelectCandidate(hidden.Key, ws2.Id, WorkbenchSelectionMode.Normal);
            coord.ApplyPolicyToBucket(BilibiliHarvestBucket.NeedsReview, BilibiliCandidatePolicy.DefaultNeedsReview with { AllowedTypes = ["scene"] });
            check(hidden.IsManualPickFilteredOut
                && !hidden.ShouldSubscribe
                && !hidden.ShouldCleanup
                && hidden.CleanupIntent == CleanupIntent.AfterSuccessfulSubscription,
                "SM#6 Filter-hidden manual pick pauses execution without turning into ExplicitRemoval");
            coord.ApplyPolicyToBucket(BilibiliHarvestBucket.NeedsReview, BilibiliCandidatePolicy.DefaultNeedsReview);
            check(hidden.ShouldSubscribe && hidden.ShouldCleanup && hidden.CleanupIntent == CleanupIntent.AfterSuccessfulSubscription,
                "SM#6b Relaxing filter restores paused manual pick and removal intent");

            // Transition 7 & 8
            foreach (ulong id in new ulong[] { 52001, 52002, 52003 })
                coord.TryToggleCandidate(comp, id);
            check(comp.SelectedWorkshopIds.Count == 3 && comp.ShouldCleanup && comp.CleanupIntent == CleanupIntent.AfterSuccessfulSubscription,
                "SM#7a Compilation selecting 3 items sets AfterSuccessfulSubscription");
            coord.TryToggleCandidate(comp, 52001);
            coord.TryToggleCandidate(comp, 52002);
            check(comp.SelectedWorkshopIds.SequenceEqual([52003UL]) && comp.ShouldCleanup && comp.CleanupIntent == CleanupIntent.AfterSuccessfulSubscription,
                "SM#7b Compilation deselecting 2 of 3 keeps AfterSuccessfulSubscription");
            coord.TryToggleCandidate(comp, 52003);
            check(comp.SelectedWorkshopIds.Count == 0 && comp.ShouldCleanup && comp.CleanupIntent == CleanupIntent.ExplicitRemoval,
                "SM#8 Compilation deselecting last item switches to ExplicitRemoval");

            // Transition 9 & 10
            coord.SelectCandidate(subFail.Key, 53001, WorkbenchSelectionMode.Normal);
            foreach (ulong id in new ulong[] { 54001, 54002, 54003 })
                coord.TryToggleCandidate(compPartial, id);
            await coord.ExecuteConfirmedActionsAsync(new BilibiliExecutionOptions(IsDryRun: false), null, CancellationToken.None);
            check(!subFail.SubscribedInSession && !removedAids.Contains(subFail.Video.Aid),
                "SM#9 Failed subscription protects video from removal");
            check(!compPartial.SubscribedInSession && !removedAids.Contains(compPartial.Video.Aid),
                "SM#10 Partial compilation failure (2/3 ok) protects video from removal");
            check(comp.CleanedInSession && removedAids.Contains(comp.Video.Aid),
                "ExplicitRemoval executes removal when not blocked by failed subscription");

            // Transition 11: Checkpoint save/restore preserves ExplicitKeep, ExplicitRemoval, AfterSuccessfulSubscription, ManualSoftOverrides
            var itCp1 = MakeItem("BV1t01", 1001, BilibiliHarvestBucket.NeedsReview, [MakeRanked(ws1, 0.85f)]);
            var itCp2 = MakeItem("BV1t02", 1002, BilibiliHarvestBucket.NeedsReview, [MakeRanked(wsLow, 0.42f)]);
            var itCp3 = MakeItem("BV1t03", 1003, BilibiliHarvestBucket.NeedsReview, [MakeRanked(ws1, 0.85f)]);
            var itCp11 = MakeItem("BV1t11", 1011, BilibiliHarvestBucket.HighConfidence, [MakeRanked(wsSupra, 0.90f)]);
            using var coordCp = new BilibiliHarvestCoordinator(bili, gw);
            coordCp.RestoreFromCheckpoint(MakeCheckpoint([itCp1, itCp2, itCp3, itCp11]));
            coordCp.SelectCandidate("BV1t01", ws1.Id, WorkbenchSelectionMode.Normal);
            coordCp.SelectCandidate("BV1t02", wsLow.Id, WorkbenchSelectionMode.SoftOverride);
            coordCp.SelectCandidate("BV1t03", ws1.Id, WorkbenchSelectionMode.Normal);
            coordCp.SetCleanupChecked("BV1t03", false);
            coordCp.SelectCandidate("BV1t11", wsSupra.Id, WorkbenchSelectionMode.Normal);
            coordCp.DeselectCandidate("BV1t11", wsSupra.Id);

            var store = new BilibiliHarvestCheckpointStore(tempDir.FullName);
            var cpSave = MakeCheckpoint(coordCp.Items.ToArray());
            var saveRes = store.TrySave(cpSave);
            var loaded = store.Load();
            using var coord2 = new BilibiliHarvestCoordinator(bili, gw);
            coord2.RestoreFromCheckpoint(loaded!);
            check(saveRes.Succeeded
                && coord2.FindItemByKey("BV1t03")!.CleanupIntent == CleanupIntent.ExplicitKeep
                && !coord2.FindItemByKey("BV1t03")!.ShouldCleanup
                && coord2.FindItemByKey("BV1t11")!.CleanupIntent == CleanupIntent.ExplicitRemoval
                && coord2.FindItemByKey("BV1t11")!.ShouldCleanup
                && coord2.FindItemByKey("BV1t02")!.CleanupIntent == CleanupIntent.AfterSuccessfulSubscription
                && coord2.FindItemByKey("BV1t02")!.ManualSoftOverrides.ContainsKey(wsLow.Id),
                "SM#11 Checkpoint save/restore preserves ExplicitKeep, ExplicitRemoval, AfterSuccessfulSubscription, and soft overrides");

            // Transition 12: Batch operation -> UndoLastOperation restores exact prior state
            var beforeUndo = coord2.FindItemByKey("BV1t03")!.CleanupIntent;
            coord2.DeselectAll(new WorkbenchScope(BilibiliTabKey.NeedsReview));
            check(!coord2.FindItemByKey("BV1t01")!.ShouldSubscribe
                && coord2.FindItemByKey("BV1t01")!.CleanupIntent == CleanupIntent.ExplicitRemoval,
                "SM#12a DeselectAll clears subscriptions while keeping removal intent");
            var undoRes = coord2.UndoLastOperation();
            check(undoRes.Succeeded
                && undoRes.Kind == WorkbenchUndoKind.BucketBatch
                && coord2.FindItemByKey("BV1t01")!.ShouldSubscribe
                && coord2.FindItemByKey("BV1t01")!.CleanupIntent == CleanupIntent.AfterSuccessfulSubscription
                && coord2.FindItemByKey("BV1t03")!.CleanupIntent == beforeUndo,
                "SM#12b UndoLastOperation fully restores batch selection and cleanup intents");
        }
        finally
        {
            if (tempDir.Exists) tempDir.Delete(recursive: true);
        }
    }

    private static void RunSpaceStatsDedupAndUnknownSizeChecks(Action<bool, string> check)
    {
        var sharedScene = MakeWs(61001, "Shared Scene", "scene", "3840 x 2160", 100_000_000);
        var bigVideo = MakeWs(61002, "Big Video", "video", "3840 x 2160", 300_000_000);
        var webUnknownSize = MakeWs(61003, "Unknown Size Web", "web", "1920 x 1080", 0);
        var otherKnown = MakeWs(61004, "Other Type", "application", "1920 x 1080", 50_000_000);

        var it1 = MakeItem("BV1sp1", 2001, BilibiliHarvestBucket.HighConfidence, [MakeRanked(sharedScene, 0.9f)]);
        it1.SelectedWorkshopIds.Add(sharedScene.Id);
        it1.ShouldSubscribe = true;

        var it2 = MakeItem("BV1sp2", 2002, BilibiliHarvestBucket.HighConfidence, [MakeRanked(sharedScene, 0.9f)]);
        it2.SelectedWorkshopIds.Add(sharedScene.Id);
        it2.ShouldSubscribe = true;

        var it3 = MakeItem("BV1sp3", 2003, BilibiliHarvestBucket.NeedsReview, [MakeRanked(bigVideo, 0.8f)]);
        it3.SelectedWorkshopIds.Add(bigVideo.Id);
        it3.ShouldSubscribe = true;

        var it4 = MakeItem("BV1sp4", 2004, BilibiliHarvestBucket.NeedsReview, [MakeRanked(webUnknownSize, 0.8f)]);
        it4.SelectedWorkshopIds.Add(webUnknownSize.Id);
        it4.ShouldSubscribe = true;

        var it5 = MakeItem("BV1sp5", 2005, BilibiliHarvestBucket.NeedsReview, [MakeRanked(otherKnown, 0.8f)]);
        it5.SelectedWorkshopIds.Add(otherKnown.Id);
        it5.ShouldSubscribe = true;

        var stats = BilibiliHarvestSpaceStats.Compute([it1, it2, it3, it4, it5]);
        check(stats.UniqueItemCount == 4
            && stats.SceneCount == 1 && stats.VideoCount == 1 && stats.WebCount == 1 && stats.UnknownTypeCount == 1
            && stats.KnownTotalBytes == 450_000_000L
            && stats.UnknownSizeCount == 1 && stats.HasUnknownSizes
            && stats.ItemsLargestFirst[0].WorkshopId == 61002
            && stats.ItemsLargestFirst[1].WorkshopId == 61001 && stats.ItemsLargestFirst[1].SourceCount == 2
            && stats.ItemsLargestFirst[^1].WorkshopId == 61003 && !stats.ItemsLargestFirst[^1].IsSizeKnown
            && Math.Abs(stats.VideoShare - 300_000_000.0 / 450_000_000.0) < 1e-6,
            "Space stats deduplicate WorkshopIds, sort largest-first, keep unknown size separate from 0, and compute shares over known bytes");

        // Same compilation with two entries selecting the same WorkshopId must expose BOTH EntryIds as sources.
        var dupWs = MakeWs(62001, "Dup Comp Wall", "scene", "3840 x 2160", 80_000_000);
        var dupComp = MakeItem("BV1dupComp", 2099, BilibiliHarvestBucket.SuspectedCompilation, [MakeRanked(dupWs, null)]);
        dupComp.CompilationEntries =
        [
            new CompilationEntry("e1", "Entry 1", [MakeRanked(dupWs, null)], dupWs.Id, false, AlternativeLookupState.Loaded),
            new CompilationEntry("e2", "Entry 2", [MakeRanked(dupWs, null)], dupWs.Id, false, AlternativeLookupState.Loaded)
        ];
        dupComp.SelectedWorkshopIds.Add(dupWs.Id);
        dupComp.ShouldSubscribe = true;
        var dupStats = BilibiliHarvestSpaceStats.Compute([dupComp]);
        check(dupStats.UniqueItemCount == 1
            && dupStats.ItemsLargestFirst.Length == 1
            && dupStats.ItemsLargestFirst[0].SourceCount == 2
            && dupStats.ItemsLargestFirst[0].Sources.Select(s => s.EntryId).OrderBy(x => x).SequenceEqual(["e1", "e2"]),
            "Space stats track every EntryId when multiple entries in the same compilation select the same WorkshopId");
    }

    private static async Task RunCompilationAlternativesAndCheckpointCompatChecksAsync(Action<bool, string> check)
    {
        var primary = MakeWs(71001, "Mint Girl", "scene", "4K", 5_500_000, subs: 443);
        var altBig = MakeWs(71002, "Mint Girl 4K", "video", "4K", 86_200_000, subs: 12_000);
        var altSmall = MakeWs(71003, "Mint Girl Lite", "scene", "2K", 3_100_000, subs: 938);

        var compItem = MakeItem("BV1compAlt", 3001, BilibiliHarvestBucket.SuspectedCompilation,
            [new RankedCandidateResult(primary, 0.8f, 0.8f, null, false, false, true, ScreenshotMatchConfidence.Review, "合集条目「异环薄荷」工坊匹配")]);
        compItem.ParsedCompilationItems = ["异环薄荷"];
        compItem.CompilationResolved = true;

        var bili = new MockBilibili([]);
        var gw = new MockGateway(searchResults: new() { ["异环薄荷"] = [primary, altBig, altSmall] });
        using var coord = new BilibiliHarvestCoordinator(bili, gw);
        coord.RestoreFromCheckpoint(MakeCheckpoint([compItem]));

        var wsSnap = coord.GetWorkspaceSnapshot("BV1compAlt")!;
        check(wsSnap.CompilationEntries.Length == 1 && gw.SearchCallCount == 0 && bili.NonCoverCalls == 0,
            "Restoring old checkpoint synthesizes CompilationEntries lazily with zero network calls");

        string entryId = wsSnap.CompilationEntries[0].EntryId;
        var altRes = await coord.LookupAlternativesAsync("BV1compAlt", entryId, CancellationToken.None);
        check(altRes.Succeeded
            && altRes.State == AlternativeLookupState.Loaded
            && altRes.Candidates.Length == 3
            && altRes.Candidates.All(c => !c.VisualScore.HasValue)
            && bili.NonCoverCalls == 0,
            "LookupAlternativesAsync loads up to 5 Steam alternatives without bogus compilation visual scores or Bilibili calls");

        var selRes = coord.SelectCompilationVersion("BV1compAlt", entryId, altSmall.Id);
        var restored = coord.FindItemByKey("BV1compAlt")!;
        check(selRes.Succeeded
            && restored.SelectedWorkshopIds.SequenceEqual([altSmall.Id])
            && restored.ShouldCleanup
            && restored.CleanupIntent == CleanupIntent.AfterSuccessfulSubscription
            && coord.GetPendingSubscriptions().Any(p => p.WorkshopId == altSmall.Id),
            "SelectCompilationVersion switches entry version, syncs SelectedWorkshopIds & CleanupIntent, and feeds space drawer");

        // 299-item legacy checkpoint compatibility & < 12 MiB size ceiling
        var legacyItems = Enumerable.Range(0, 299).Select(i =>
        {
            var c = MakeRanked(MakeWs((ulong)(80000 + i), $"Legacy {i}", "scene", "3840 x 2160", 15_000_000), 0.72f);
            var it = MakeItem($"BV1leg{i:D3}", 4000 + i, i % 10 == 0 ? BilibiliHarvestBucket.SuspectedCompilation : BilibiliHarvestBucket.HighConfidence, [c]);
            if (i % 10 == 0) it.ParsedCompilationItems = [$"Title {i}A", $"Title {i}B", $"Title {i}C"];
            return BilibiliHarvestCheckpointStore.ToSnapshot(it);
        }).ToArray();

        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-v3-cp299-");
        try
        {
            var store = new BilibiliHarvestCheckpointStore(tempDir.FullName);
            var cp299 = new BilibiliHarvestCheckpoint(
                Version: BilibiliHarvestCheckpointStore.CurrentVersion,
                AccountMid: 1234,
                Mode: BilibiliCheckpointMode.BuiltIn,
                UpdatedUtc: DateTimeOffset.UtcNow,
                IsComplete: true,
                TotalQueuedVideos: 299,
                CompletedVideoCount: 299,
                SelectedSources: new(true, [], []),
                FilterState: new(null, null, 0, true),
                ActiveTab: BilibiliTabKey.HighConfidence,
                PendingVideoQueue: [],
                AnalyzedItems: legacyItems,
                VisualScorerVersion: 1);

            var save299 = store.TrySave(cp299);
            var loaded299 = store.Load();
            check(save299.Succeeded
                && save299.PayloadBytes < BilibiliHarvestCheckpointStore.MaxFileBytes
                && loaded299 is not null
                && loaded299.AnalyzedItems.Length == 299
                && BilibiliHarvestCheckpointStore.NeedsCoverRescore(loaded299)
                && BilibiliHarvestCheckpointStore.NeedsCalibrationRescore(loaded299),
                $"299-item legacy checkpoint stays well below 12 MiB ({save299.PayloadBytes / 1024} KiB) and flags NeedsCoverRescore");

            var v2OldCalib = cp299 with { VisualScorerVersion = 2, VisualCalibrationRevision = null };
            check(!BilibiliHarvestCheckpointStore.NeedsCoverRescore(v2OldCalib)
                && BilibiliHarvestCheckpointStore.NeedsCalibrationRescore(v2OldCalib),
                "NeedsCalibrationRescore detects pre-calibration V2 checkpoints without breaking V2 NeedsCoverRescore contract");
        }
        finally
        {
            if (tempDir.Exists) tempDir.Delete(recursive: true);
        }
    }

    private static void RunSmoothSpatialSupportAndCalibrationChecks(Action<bool, string> check)
    {
        var bgra = new byte[160 * 90 * 4];
        for (int y = 0; y < 90; y++)
            for (int x = 0; x < 160; x++)
            {
                int o = (y * 160 + x) * 4;
                byte v = (byte)(((x / 8 + y / 8) & 1) == 0 ? 40 : 210);
                bgra[o] = v; bgra[o + 1] = v; bgra[o + 2] = v; bgra[o + 3] = 255;
            }
        var prof = BilibiliCoverMatcher.Extract(bgra, 160, 90)!;
        var tr = new BilibiliCoverAlignment.OverlapTransform(1f, 0f, 0f, 1f, 1f, CoverRegionRect.Full, CoverRegionRect.Full);

        CoverMatchEvidence EvalAt(float support) => BilibiliCoverMatcher.ScoreAlignment(prof, prof,
            new BilibiliCoverAlignment.WindowEvaluation(tr, 0.90f, 0.95f, 0.94f, 0.80f, 2f, support, 12, 4, 40f, 40f, 12f, 12f, 0f));

        var below = EvalAt(0.349f);
        var above = EvalAt(0.351f);
        float jump = MathF.Abs(above.VisualScore - below.VisualScore);
        check(jump < 0.01f
            && !below.IsHighConfidenceEligible
            && above.IsHighConfidenceEligible
            && EvalAt(0.25f).VisualScore < EvalAt(0.30f).VisualScore
            && EvalAt(0.30f).VisualScore < EvalAt(0.40f).VisualScore,
            $"SpatialSupport transition across 0.35 is continuous (jump={jump:F4}) while preserving IsHighConfidenceEligible gate");
    }

    private static async Task RunRescorePartialFailureVersionGuardChecksAsync(Action<bool, string> check)
    {
        var bgra = new byte[160 * 90 * 4];
        for (int y = 0; y < 90; y++)
            for (int x = 0; x < 160; x++)
            {
                int o = (y * 160 + x) * 4;
                bgra[o] = (byte)(x * 255 / 160);
                bgra[o + 1] = (byte)(y * 255 / 90);
                bgra[o + 2] = (byte)(((x ^ y) * 3) & 0xFF);
                bgra[o + 3] = 255;
            }
        byte[] bmp = EncodeBmp24(bgra, 160, 90);

        var okItem = MakeItem("BV1rsOk", 9001, BilibiliHarvestBucket.NeedsReview,
            [MakeRanked(MakeWs(91001, "OK", "scene", "3840 x 2160", 10_000_000) with { PreviewUrl = "https://s.invalid/ok.bmp" }, 0.50f)]);
        okItem.Video = okItem.Video with { CoverUrl = "https://b.invalid/ok.bmp" };

        var failItem = MakeItem("BV1rsFail", 9002, BilibiliHarvestBucket.NeedsReview,
            [MakeRanked(MakeWs(91002, "Fail", "scene", "3840 x 2160", 10_000_000) with { PreviewUrl = "https://s.invalid/missing.bmp" }, 0.50f)]);
        failItem.Video = failItem.Video with { CoverUrl = "https://b.invalid/missing.bmp" };

        var bili = new MockBilibili([], new() { ["https://b.invalid/ok.bmp"] = bmp });
        var gw = new MockGateway(previewBytes: new() { ["https://s.invalid/ok.bmp"] = bmp });
        using var coord = new BilibiliHarvestCoordinator(bili, gw);
        coord.RestoreFromCheckpoint(MakeCheckpoint([okItem, failItem], visualScorerVersion: 1, visualCalibRev: 0));

        using (var cancelCts = new CancellationTokenSource())
        {
            cancelCts.Cancel();
            bool canceled = false;
            try { await coord.RescoreCoversAsync(progress: null, cancelCts.Token); }
            catch (OperationCanceledException) { canceled = true; }
            check(canceled && coord.VisualScorerVersion == 1 && coord.VisualCalibrationRevision == 0,
                "Cancelled RescoreCoversAsync leaves global VisualScorerVersion and VisualCalibrationRevision unchanged");
        }

        var res = await coord.RescoreCoversAsync(progress: null, CancellationToken.None);
        check(!res.AllSucceeded && res.RescoredItems == 1 && res.FailedItems == 1
            && coord.VisualScorerVersion == BilibiliCoverMatcher.MatcherVersion
            && coord.VisualCalibrationRevision == BilibiliCoverMatcher.CalibrationRevision
            && coord.FindItemByKey("BV1rsOk")!.CoverScorerVersion == BilibiliCoverMatcher.MatcherVersion
            && coord.FindItemByKey("BV1rsFail")!.CoverScorerVersion is null,
            "Non-cancelled RescoreCoversAsync upgrades global versions on partial failure while stamping only succeeded items");
    }

    private static void RunV3LayoutGridAndWheelMathChecks(Action<bool, string> check)
    {
        var m1280 = BilibiliComparisonLayout.ComputeV3WindowMetrics(1280, 800);
        var m1600 = BilibiliComparisonLayout.ComputeV3WindowMetrics(1600, 900);
        var m1920 = BilibiliComparisonLayout.ComputeV3WindowMetrics(1920, 1080);
        var m2000 = BilibiliComparisonLayout.ComputeV3WindowMetrics(2000, 1085);
        var m2560 = BilibiliComparisonLayout.ComputeV3WindowMetrics(2560, 1440);

        check(m1280.RailWidth == 320 && m1280.LargeColumns == 3 && m1280.CompactColumns == 4
            && m1600.RailWidth == 368 && m1600.LargeColumns == 3 && m1600.CompactColumns == 5
            && m1920.RailWidth == 442 && m1920.LargeColumns == 3 && m1920.CompactColumns == 6
            && m2000.RailWidth == 460 && m2000.LargeColumns == 4 && m2000.CompactColumns == 6
            && m2560.RailWidth == 480 && m2560.LargeColumns == 4 && m2560.CompactColumns == 7,
            "V3 window metrics match Astra Section 4.2 1:1 card column breakpoints across 1280/1600/1920/2000/2560");

        var g10At1280 = BilibiliComparisonLayout.ComputeV3GridPlan(864, 10);
        var g10At1600 = BilibiliComparisonLayout.ComputeV3GridPlan(1136, 10);
        var g10At1920 = BilibiliComparisonLayout.ComputeV3GridPlan(1382, 10);
        var g10At2000 = BilibiliComparisonLayout.ComputeV3GridPlan(1444, 10);
        var g10At2560 = BilibiliComparisonLayout.ComputeV3GridPlan(1984, 10);
        var gManualCompact = BilibiliComparisonLayout.ComputeV3GridPlan(1444, 10, userPrefersCompact: true);
        check(!g10At1280.IsCompact && g10At1280.Columns == 3 && g10At1280.SquareSide == 257
            && !g10At1600.IsCompact && g10At1600.Columns == 3 && g10At1600.SquareSide == 348
            && !g10At1920.IsCompact && g10At1920.Columns == 3 && g10At1920.SquareSide == 430
            && !g10At2000.IsCompact && g10At2000.Columns == 4 && g10At2000.SquareSide == 329
            && !g10At2560.IsCompact && g10At2560.Columns == 4 && g10At2560.SquareSide == 464
            && gManualCompact.IsCompact && gManualCompact.Columns == 6 && gManualCompact.SquareSide == 214,
            "V3 grid defaults to Large 1:1 vertical cards without auto-compact and matches Astra exact square sides");

        var w0 = BilibiliComparisonLayout.ComputeV3WheelTransform(3.0, 3, 80.0);
        var w3 = BilibiliComparisonLayout.ComputeV3WheelTransform(3.0, 6, 80.0);
        var w4 = BilibiliComparisonLayout.ComputeV3WheelTransform(3.0, 7, 80.0);
        check(Math.Abs(w0.TranslateX) < 1e-6 && Math.Abs(w0.Scale - 1.0) < 1e-6 && Math.Abs(w0.Opacity - 1.0) < 1e-6
            && Math.Abs(w3.TranslateX + 18.0) < 1e-6 && Math.Abs(w3.Scale - 0.92) < 1e-3 && Math.Abs(w3.Opacity - 0.72) < 1e-3
            && Math.Abs(w4.Opacity) < 1e-6,
            "V3 wheel transform matches Astra Section 5 arc curve (18 DIP inset, 0.92 min scale, 0.72 min opacity)");
    }

    private static void RunUnifiedTrackBContractAndUndoChecks(Action<bool, string> check)
    {
        var ws = MakeWs(95001, "Contract Test", "scene", "3840 x 2160", 42_000_000);
        var item = MakeItem("BV1ctr", 9501, BilibiliHarvestBucket.NeedsReview, [MakeRanked(ws, 0.85f)]);
        using var coord = new BilibiliHarvestCoordinator(new MockBilibili([]), new MockGateway());
        coord.RestoreFromCheckpoint(MakeCheckpoint([item]));

        coord.SelectCandidate("BV1ctr", 95001, WorkbenchSelectionMode.Normal);
        var snap = coord.GetWorkspaceSnapshot("BV1ctr")!;
        var exec = coord.GetExecutionSummary();
        check(snap.ShouldSubscribe && snap.CleanupIntent == CleanupIntent.AfterSuccessfulSubscription
            && snap.CleanupLabelMode == V3CleanupLabelMode.RemoveAfterSingleSubscription
            && exec.PendingSubscriptionCount == 1 && exec.RemoveAfterSubscribeVideoCount == 1 && exec.DirectRemovalVideoCount == 0 && exec.CanExecute,
            "Track B unified snapshot and execution summary stay strictly consistent");

        coord.SkipVideo("BV1ctr");
        var skipped = coord.GetWorkspaceSnapshot("BV1ctr")!;
        check(skipped.IsSkipped && !skipped.ShouldSubscribe && !skipped.ShouldCleanup
            && skipped.CleanupIntent == CleanupIntent.ExplicitKeep
            && skipped.CleanupLabelMode == V3CleanupLabelMode.KeepWithoutSubscription,
            "SkipVideo transitions cleanly to ManualNone + ExplicitKeep");

        var undo = coord.UndoLastOperation();
        check(undo.Succeeded && coord.GetWorkspaceSnapshot("BV1ctr")!.ShouldSubscribe,
            "UndoLastOperation restores state prior to SkipVideo");
    }

    private static async Task RunConcurrencyAndBoundaryRegressionChecksAsync(Action<bool, string> check)
    {
        // 1. Concurrent LookupAlternativesAsync + interleaved SelectCompilationVersion must NOT lose updates.
        var p1 = MakeWs(97001, "Alpha Primary", "scene", "4K", 10_000_000);
        var p1Alt = MakeWs(97002, "Alpha Alt", "video", "4K", 20_000_000);
        var p2 = MakeWs(97003, "Beta Primary", "scene", "4K", 15_000_000);
        var p2Alt = MakeWs(97004, "Beta Alt", "video", "4K", 25_000_000);

        var compItem = MakeItem("BV1concComp", 9701, BilibiliHarvestBucket.SuspectedCompilation,
            [new(p1, 0.8f, 0.8f, null, false, false, true, ScreenshotMatchConfidence.Review, "合集条目「Alpha」工坊匹配"),
             new(p2, 0.8f, 0.8f, null, false, false, true, ScreenshotMatchConfidence.Review, "合集条目「Beta」工坊匹配")]);
        compItem.ParsedCompilationItems = ["Alpha", "Beta"];
        compItem.CompilationResolved = true;

        var gateAlpha = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateBeta = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredAlpha = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredBeta = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var concGw = new ControlledSearchGateway(async (q, ct) =>
        {
            if (q == "Alpha") { enteredAlpha.TrySetResult(); await gateAlpha.Task.WaitAsync(ct); return [p1, p1Alt]; }
            if (q == "Beta") { enteredBeta.TrySetResult(); await gateBeta.Task.WaitAsync(ct); return [p2, p2Alt]; }
            return [];
        });
        using (var coord = new BilibiliHarvestCoordinator(new MockBilibili([]), concGw))
        {
            coord.RestoreFromCheckpoint(MakeCheckpoint([compItem]));
            var entries = coord.GetWorkspaceSnapshot("BV1concComp")!.CompilationEntries;
            string eAlpha = entries[0].EntryId;
            string eBeta = entries[1].EntryId;

            var tAlpha = coord.LookupAlternativesAsync("BV1concComp", eAlpha, CancellationToken.None);
            var tBeta = coord.LookupAlternativesAsync("BV1concComp", eBeta, CancellationToken.None);
            await Task.WhenAll(enteredAlpha.Task, enteredBeta.Task);

            // User selects p1 while both alternative lookups are still in-flight!
            var sel = coord.SelectCompilationVersion("BV1concComp", eAlpha, p1.Id);
            check(sel.Succeeded, "Concurrent SelectCompilationVersion succeeds during in-flight lookups");

            gateAlpha.SetResult();
            gateBeta.SetResult();
            var res = await Task.WhenAll(tAlpha, tBeta);

            var after = coord.GetWorkspaceSnapshot("BV1concComp")!.CompilationEntries;
            check(res[0].Succeeded && res[1].Succeeded
                && after[0].LookupState == AlternativeLookupState.Loaded
                && after[0].Candidates.Any(c => c.Item.Id == p1Alt.Id)
                && after[0].SelectedWorkshopId == p1.Id
                && after[1].LookupState == AlternativeLookupState.Loaded
                && after[1].Candidates.Any(c => c.Item.Id == p2Alt.Id),
                "Concurrent LookupAlternativesAsync preserves both entries' alternatives and interleaved user selection");
        }

        // 2. LookupCandidatesAsync must NOT roll back concurrent user selection / ExplicitKeep made while in-flight.
        var existingWs = MakeWs(98001, "Live Item", "scene", "4K", 12_000_000);
        var newWs = MakeWs(98002, "Live Item New", "video", "4K", 22_000_000);
        var liveItem = MakeItem("BV1concBatch", 9801, BilibiliHarvestBucket.NeedsReview, [MakeRanked(existingWs, 0.85f)]);
        liveItem.CleanedTitle = new("Live Item", "Live Item", [], []);

        var enteredBatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateBatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var batchGw = new ControlledSearchGateway(async (q, ct) =>
        {
            enteredBatch.TrySetResult();
            await gateBatch.Task.WaitAsync(ct);
            return [newWs];
        });
        using (var coord = new BilibiliHarvestCoordinator(new MockBilibili([]), batchGw))
        {
            coord.RestoreFromCheckpoint(MakeCheckpoint([liveItem]));
            var tLookup = coord.LookupCandidatesAsync(new WorkbenchScope(BilibiliTabKey.NeedsReview), null, CancellationToken.None);
            await enteredBatch.Task;

            coord.SelectCandidate("BV1concBatch", existingWs.Id, WorkbenchSelectionMode.Normal);
            coord.SetCleanupChecked("BV1concBatch", false);
            gateBatch.SetResult();
            var lookupRes = await tLookup;

            var afterItem = coord.FindItemByKey("BV1concBatch")!;
            check(lookupRes.Succeeded == 1 && lookupRes.Failed == 0
                && afterItem.Candidates.Any(c => c.Item.Id == newWs.Id)
                && afterItem.SelectedWorkshopIds.SequenceEqual([existingWs.Id])
                && afterItem.CleanupIntent == CleanupIntent.ExplicitKeep
                && !afterItem.ShouldCleanup,
                "LookupCandidatesAsync appends new candidates without rolling back concurrent selection or ExplicitKeep");
        }

        // 3. SelectRecommended / DeselectAll ignore IgnoredNonWallpaper and do not push empty Undo snapshots.
        var ignoredItem = MakeItem("BV1ign", 9901, BilibiliHarvestBucket.IgnoredNonWallpaper, [MakeRanked(existingWs, 0.9f)]);
        ignoredItem.SelectionIntent = CandidateSelectionIntent.Auto;
        using (var coord = new BilibiliHarvestCoordinator(new MockBilibili([]), new MockGateway()))
        {
            coord.RestoreFromCheckpoint(MakeCheckpoint([ignoredItem]));
            var recRes = coord.SelectRecommended(new WorkbenchScope(BilibiliTabKey.IgnoredNonWallpaper));
            var desRes = coord.DeselectAll(new WorkbenchScope(BilibiliTabKey.IgnoredNonWallpaper));
            var emptyRes = coord.SelectRecommended(new WorkbenchScope(BilibiliTabKey.NeedsReview));
            var stored = coord.FindItemByKey("BV1ign")!;
            check(recRes.TotalItemsInBucket == 0 && desRes.TotalItemsInBucket == 0 && emptyRes.TotalItemsInBucket == 0
                && !coord.CanUndo
                && stored.SelectionIntent == CandidateSelectionIntent.Auto
                && !stored.ShouldSubscribe
                && !stored.ShouldCleanup,
                "SelectRecommended and DeselectAll skip IgnoredNonWallpaper and push no empty undo snapshots");
        }

        // 4. ResolveCompilationItemAsync preserves explicit user cleanup intent (ExplicitKeep / ExplicitRemoval).
        var compKeep = MakeItem("BV1compKeep", 9911, BilibiliHarvestBucket.SuspectedCompilation, []);
        compKeep.ParsedCompilationItems = ["KeepEntry"];
        var compGw = new MockGateway(searchResults: new() { ["KeepEntry"] = [MakeWs(99101, "KeepEntry", "scene", "4K", 8_000_000)] });
        using (var coord = new BilibiliHarvestCoordinator(new MockBilibili([]), compGw))
        {
            coord.RestoreFromCheckpoint(MakeCheckpoint([compKeep]));
            coord.SetCleanupChecked("BV1compKeep", false);
            await coord.ResolveCompilationItemAsync(coord.FindItemByKey("BV1compKeep")!, CancellationToken.None);
            var afterKeep = coord.FindItemByKey("BV1compKeep")!;
            check(afterKeep.CleanupIntent == CleanupIntent.ExplicitKeep && afterKeep.CleanupUserTouched && !afterKeep.ShouldCleanup,
                "ResolveCompilationItemAsync preserves explicit CleanupIntent.ExplicitKeep");
        }
    }

    private sealed class ControlledSearchGateway(
        Func<string, CancellationToken, Task<IReadOnlyList<WorkshopRemoteItem>>> onSearch) : IWorkshopSearchGateway
    {
        public async Task<WorkshopSearchPage> SearchAsync(string query, WorkshopSearchSort sort, string? requiredTypeTag, WallpaperRatingFilter ratingFilter, uint page, CancellationToken ct)
        {
            var hits = await onSearch(query, ct);
            return new WorkshopSearchPage(hits, (uint)hits.Count, page);
        }
        public Task<WorkshopDetailsLookupResult> QueryByIdsAsync(IReadOnlyList<ulong> ids, bool expandCollections, IProgress<string>? progress, CancellationToken ct) =>
            Task.FromResult(new WorkshopDetailsLookupResult([], ids.ToArray(), 0));
        public Task<byte[]?> DownloadPreviewBytesAsync(string previewUrl, CancellationToken ct) => Task.FromResult<byte[]?>(null);
        public Task<DecodedImageBuffer?> DecodeImageBytesAsync(byte[] encodedBytes, CancellationToken ct) => Task.FromResult<DecodedImageBuffer?>(null);
        public Task<WorkshopSubscribeResult> SubscribeAsync(IReadOnlyList<ulong> ids, bool expandCollections, bool triggerDownload, IProgress<int>? progress, CancellationToken ct) =>
            throw new InvalidOperationException();
        public bool IsLocallyInstalled(ulong workshopId) => false;
        public string? GetCachedAuthorName(ulong ownerSteamId) => null;
    }

    private static BilibiliHarvestCheckpoint MakeCheckpoint(
        BilibiliHarvestItem[] items,
        int visualScorerVersion = 2,
        int visualCalibRev = 1) =>
        new(
            Version: BilibiliHarvestCheckpointStore.CurrentVersion,
            AccountMid: 100,
            Mode: BilibiliCheckpointMode.BuiltIn,
            UpdatedUtc: DateTimeOffset.UtcNow,
            IsComplete: true,
            TotalQueuedVideos: items.Length,
            CompletedVideoCount: items.Length,
            SelectedSources: new(true, [], []),
            FilterState: new(null, null, 0, true),
            ActiveTab: BilibiliTabKey.HighConfidence,
            PendingVideoQueue: [],
            AnalyzedItems: items.Select(i => BilibiliHarvestCheckpointStore.ToSnapshot(i)).ToArray(),
            VisualScorerVersion: visualScorerVersion,
            VisualCalibrationRevision: visualCalibRev);

    private static BilibiliHarvestItem MakeItem(string key, long aid, BilibiliHarvestBucket bucket, RankedCandidateResult[] cands) =>
        new()
        {
            Key = key,
            Video = new(aid, key, $"Title {key}", "", "Wallpaper Engine", null, [], "单机游戏", "Author", 1, 20, BilibiliSourceKind.WatchLater, "稍后再看", null),
            SourceClassification = bucket == BilibiliHarvestBucket.SuspectedCompilation ? BilibiliVideoClassification.SuspectedCompilation : BilibiliVideoClassification.GenuineSingleWallpaper,
            Bucket = bucket,
            MatchedTier = BilibiliMatchTier.Tier2CleanedTitle,
            CleanedTitle = new($"Title {key}", $"Title {key}", [], []),
            Candidates = cands
        };

    private static RankedCandidateResult MakeRanked(WorkshopRemoteItem item, float? visual) =>
        new(item, visual ?? 0.7f, 0.8f, visual, false, false, (visual ?? 0f) >= 0.7f, ScreenshotMatchConfidence.Review, "");

    private static WorkshopRemoteItem MakeWs(ulong id, string title, string type, string res, long size, ulong subs = 1000) =>
        new(id, title, "", 0, 0, 0, size, 10, 0, 0.9f, subs, 0, [type, res], "", WallpaperContentRating.Everyone, type, res, null, false, false);

    private static byte[] EncodeBmp24(byte[] bgra, int w, int h)
    {
        int rowStride = ((w * 3 + 3) / 4) * 4;
        var bmp = new byte[54 + rowStride * h];
        bmp[0] = (byte)'B'; bmp[1] = (byte)'M';
        BitConverter.TryWriteBytes(bmp.AsSpan(2, 4), bmp.Length);
        BitConverter.TryWriteBytes(bmp.AsSpan(10, 4), 54);
        BitConverter.TryWriteBytes(bmp.AsSpan(14, 4), 40);
        BitConverter.TryWriteBytes(bmp.AsSpan(18, 4), w);
        BitConverter.TryWriteBytes(bmp.AsSpan(22, 4), h);
        BitConverter.TryWriteBytes(bmp.AsSpan(26, 2), (ushort)1);
        BitConverter.TryWriteBytes(bmp.AsSpan(28, 2), (ushort)24);
        BitConverter.TryWriteBytes(bmp.AsSpan(34, 4), rowStride * h);
        for (int y = 0; y < h; y++)
        {
            int srcY = h - 1 - y;
            int dstRow = 54 + y * rowStride;
            for (int x = 0; x < w; x++)
            {
                int so = (srcY * w + x) * 4;
                bmp[dstRow + x * 3] = bgra[so];
                bmp[dstRow + x * 3 + 1] = bgra[so + 1];
                bmp[dstRow + x * 3 + 2] = bgra[so + 2];
            }
        }
        return bmp;
    }

    private sealed class MockBilibili(List<long> removedAids, Dictionary<string, byte[]>? covers = null) : IBilibiliApiClient
    {
        public int NonCoverCalls;
        public bool HasSavedSession => false;
        public bool IsLoggedIn => false;
        public Task<BilibiliQrGenerateResult> GenerateQrCodeAsync(CancellationToken ct) { NonCoverCalls++; throw new InvalidOperationException(); }
        public Task<BilibiliQrPollResult> PollQrCodeAsync(string qrcodeKey, CancellationToken ct) { NonCoverCalls++; throw new InvalidOperationException(); }
        public Task<BilibiliAccountInfo> GetAccountInfoAsync(CancellationToken ct) { NonCoverCalls++; throw new InvalidOperationException(); }
        public Task<IReadOnlyList<BilibiliFavoriteFolder>> GetFavoriteFoldersAsync(long mid, CancellationToken ct) { NonCoverCalls++; throw new InvalidOperationException(); }
        public Task<IReadOnlyList<BilibiliVideoItem>> GetWatchLaterAsync(CancellationToken ct) { NonCoverCalls++; throw new InvalidOperationException(); }
        public Task<BilibiliFavoritePage> GetFavoriteFolderItemsAsync(long mediaId, int page, int pageSize, CancellationToken ct) { NonCoverCalls++; throw new InvalidOperationException(); }
        public Task<BilibiliVideoDetail?> GetVideoDetailAsync(string bvid, CancellationToken ct) { NonCoverCalls++; throw new InvalidOperationException(); }
        public Task<string?> GetPinnedCommentTextAsync(long aid, CancellationToken ct) { NonCoverCalls++; throw new InvalidOperationException(); }
        public Task<byte[]?> DownloadCoverBytesAsync(string coverUrl, CancellationToken ct) =>
            Task.FromResult(covers is not null && covers.TryGetValue(coverUrl, out var b) ? b : null);
        public Task<BilibiliCleanupResult> RemoveFromWatchLaterAsync(long aid, CancellationToken ct)
        {
            removedAids.Add(aid);
            return Task.FromResult(new BilibiliCleanupResult(true, 0, "ok"));
        }
        public Task<BilibiliCleanupResult> RemoveFromFavoriteFolderAsync(long aid, long mediaId, CancellationToken ct)
        {
            removedAids.Add(aid);
            return Task.FromResult(new BilibiliCleanupResult(true, 0, "ok"));
        }
        public void Logout() { }
    }

    private sealed class MockGateway(
        HashSet<ulong>? failSubscribeIds = null,
        Dictionary<string, IReadOnlyList<WorkshopRemoteItem>>? searchResults = null,
        Dictionary<string, byte[]>? previewBytes = null) : IWorkshopSearchGateway
    {
        public int SearchCallCount;
        public Task<WorkshopSearchPage> SearchAsync(string query, WorkshopSearchSort sort, string? requiredTypeTag, WallpaperRatingFilter ratingFilter, uint page, CancellationToken ct)
        {
            Interlocked.Increment(ref SearchCallCount);
            var hits = searchResults is not null && searchResults.TryGetValue(query, out var items) ? items : [];
            return Task.FromResult(new WorkshopSearchPage(hits, (uint)hits.Count, page));
        }
        public Task<WorkshopDetailsLookupResult> QueryByIdsAsync(IReadOnlyList<ulong> ids, bool expandCollections, IProgress<string>? progress, CancellationToken ct) =>
            Task.FromResult(new WorkshopDetailsLookupResult([], ids.ToArray(), 0));
        public Task<byte[]?> DownloadPreviewBytesAsync(string previewUrl, CancellationToken ct) =>
            Task.FromResult(previewBytes is not null && previewBytes.TryGetValue(previewUrl, out var b) ? b : null);
        public Task<DecodedImageBuffer?> DecodeImageBytesAsync(byte[] encodedBytes, CancellationToken ct) =>
            Task.FromResult<DecodedImageBuffer?>(null);
        public Task<WorkshopSubscribeResult> SubscribeAsync(IReadOnlyList<ulong> ids, bool expandCollections, bool triggerDownload, IProgress<int>? progress, CancellationToken ct)
        {
            var ok = new HashSet<ulong>();
            var failed = new HashSet<ulong>();
            foreach (ulong id in ids)
            {
                if (failSubscribeIds is not null && failSubscribeIds.Contains(id)) failed.Add(id);
                else ok.Add(id);
            }
            return Task.FromResult(new WorkshopSubscribeResult(ok, new HashSet<ulong>(), ok, failed, new HashSet<ulong>()));
        }
        public bool IsLocallyInstalled(ulong workshopId) => false;
        public string? GetCachedAuthorName(ulong ownerSteamId) => null;
    }
}
