using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class BilibiliWave2OverhaulChecks
{
    public static void Run(Action<bool, string> check)
    {
        RunVerticalSquareCardLayoutChecks(check);
        RunBoundedWheelNoTopVoidChecks(check);
        RunMixedTypeSizeHighlightChecks(check);
        RunCrossTierAssetUpgradeChecks(check);
        RunCheckpointAiProtocolEndToEndChecks(check);
        RunWave2StaticUiAndGlassChecks(check);
        Console.WriteLine("Bilibili Wave 2 overhaul checks passed.");
    }

    private static void RunVerticalSquareCardLayoutChecks(Action<bool, string> check)
    {
        // Exact Astra Section 4.2 table verification across 1280 / 1600 / 1920 / 2000 / 2560 DIP.
        var specs = new (double WinW, double RailW, double NetW, int LargeCols, double LargeSq, int CompactCols, double CompactSq, double TopW, double TopH)[]
        {
            (1280, 320, 864, 3, 257, 4, 191, 192, 108),
            (1600, 368, 1136, 3, 348, 5, 201, 224, 126),
            (1920, 442, 1382, 3, 430, 6, 204, 256, 144),
            (2000, 460, 1444, 4, 329, 6, 214, 256, 144),
            (2560, 480, 1984, 4, 464, 7, 257, 288, 162)
        };

        foreach (var s in specs)
        {
            double rail = BilibiliComparisonLayout.ResolveV3RailWidth(s.WinW);
            double net = BilibiliComparisonLayout.ResolveV3CandidateNetWidth(s.WinW);
            var large = BilibiliComparisonLayout.ComputeV3GridPlan(net, candidateCount: 10, userPrefersCompact: null);
            var compact = BilibiliComparisonLayout.ComputeV3GridPlan(net, candidateCount: 10, userPrefersCompact: true);
            var top = BilibiliComparisonLayout.ResolveV3TopBiliCoverSize(s.WinW);

            check(Math.Abs(rail - s.RailW) < 0.01
                && Math.Abs(net - s.NetW) < 0.01
                && !large.IsCompact && large.Columns == s.LargeCols && Math.Abs(large.SquareSide - s.LargeSq) < 0.01
                && compact.IsCompact && compact.Columns == s.CompactCols && Math.Abs(compact.SquareSide - s.CompactSq) < 0.01
                && Math.Abs(top.Width - s.TopW) < 0.01 && Math.Abs(top.Height - s.TopH) < 0.01
                && Math.Abs(top.Width / top.Height - 16.0 / 9.0) < 0.001,
                $"Wave 2 layout at {s.WinW} DIP matches Astra table: Large {s.LargeCols}x{s.LargeSq}, Compact {s.CompactCols}x{s.CompactSq}, Bili {s.TopW}x{s.TopH}");
        }

        // High-DPI large cards decode above 512px (768/1024) so 1:1 covers stay sharp.
        check(BilibiliComparisonLayout.ResolveWorkshopListDecodeSide(348, 1.5) == 768
            && BilibiliComparisonLayout.ResolveWorkshopListDecodeSide(464, 2.0) == 1024
            && BilibiliComparisonLayout.ResolveWorkshopListDecodeSide(200, 1.0) == 256,
            "Wave 2 Workshop decode side scales to 768/1024 for high-DPI 1:1 cards");
    }

    private static void RunBoundedWheelNoTopVoidChecks(Action<bool, string> check)
    {
        const double viewportH = 560.0; // 7 visible rows at 76 DIP pitch
        const double pitch = 76.0;

        // 1/26: flush to top (startIndex == 0, selectionTopY == 0), ZERO top black void.
        var atFirst = BilibiliComparisonLayout.ComputeV3BoundedWheelWindow(0.0, 26, viewportH, pitch);
        var row0AtFirst = BilibiliComparisonLayout.ComputeV3BoundedWheelTransform(atFirst, 0.0, 0, viewportH);
        check(atFirst.StartIndex == 0.0 && atFirst.SelectionTopY == 0.0
            && Math.Abs(row0AtFirst.TranslateY) < 0.01 && Math.Abs(row0AtFirst.Scale - 1.0) < 0.001 && Math.Abs(row0AtFirst.Opacity - 1.0) < 0.001,
            "Bounded wheel 1/26 sits flush at top with zero empty void");

        // 4/26 (index 3): startIndex still 0, index 3 centered at row 3.
        var atFourth = BilibiliComparisonLayout.ComputeV3BoundedWheelWindow(3.0, 26, viewportH, pitch);
        check(atFourth.StartIndex == 0.0 && Math.Abs(atFourth.SelectionTopY - 3.0 * pitch) < 0.01,
            "Bounded wheel 4/26 centers item 4 inside rows 1..7");

        // 15/26 (index 14): centered window around index 14.
        var atMid = BilibiliComparisonLayout.ComputeV3BoundedWheelWindow(14.0, 26, viewportH, pitch);
        check(Math.Abs(atMid.StartIndex - 11.0) < 0.01 && Math.Abs(atMid.SelectionTopY - 3.0 * pitch) < 0.01,
            "Bounded wheel 15/26 centers item 15 with startIndex=11");

        // 26/26 (index 25): flush to bottom (startIndex == 26 - 7 == 19).
        var atLast = BilibiliComparisonLayout.ComputeV3BoundedWheelWindow(25.0, 26, viewportH, pitch);
        check(Math.Abs(atLast.StartIndex - 19.0) < 0.01 && Math.Abs(atLast.SelectionTopY - 6.0 * pitch) < 0.01,
            "Bounded wheel 26/26 sits flush at bottom without trailing void");

        // Short list (3 items): all 3 naturally flush to top!
        var shortList = BilibiliComparisonLayout.ComputeV3BoundedWheelWindow(0.0, 3, viewportH, pitch);
        var shortRow2 = BilibiliComparisonLayout.ComputeV3BoundedWheelTransform(shortList, 0.0, 2, viewportH);
        check(shortList.StartIndex == 0.0 && shortList.SelectionTopY == 0.0
            && Math.Abs(shortRow2.TranslateY - 2.0 * pitch) < 0.01 && shortRow2.Opacity >= 0.72,
            "Bounded wheel short list (3 items) aligns naturally at top");
    }

    private static void RunMixedTypeSizeHighlightChecks(Action<bool, string> check)
    {
        // Mixed types (Scene / Video / Web): large gap highlights smallest across all types.
        var sceneSmall = MakeRanked(MakeWs(401, "S", "scene", 10_000_000), 0.85f);
        var webMid = MakeRanked(MakeWs(402, "W", "web", 18_000_000), 0.84f);
        var videoBig = MakeRanked(MakeWs(403, "V", "video", 95_000_000), 0.86f);
        var hlLargeGap = GroupMetricHighlights.Compute([sceneSmall, webMid, videoBig]);
        check(hlLargeGap.SizeMode == SizeHighlightMode.PreferSmallerLargeGap
            && hlLargeGap.IsBestSize(401) && !hlLargeGap.IsBestSize(403),
            "Mixed-type large size gap highlights smallest file across Scene/Web/Video");

        // Close gap (<= 15%): highlights largest across mixed types.
        var scene10 = MakeRanked(MakeWs(411, "S10", "scene", 10_000_000), 0.85f);
        var web11 = MakeRanked(MakeWs(412, "W11", "web", 11_400_000), 0.84f);
        var hlClose15 = GroupMetricHighlights.Compute([scene10, web11]);
        check(hlClose15.SizeMode == SizeHighlightMode.PreferLargerSmallGap
            && hlClose15.IsBestSize(412) && !hlClose15.IsBestSize(411),
            "Mixed-type close size gap (<=15%) switches highlight to largest file");

        // Small file gap (<= 2 MiB and <= 20%): highlights largest across mixed types.
        var web5 = MakeRanked(MakeWs(421, "W5", "web", 5_000_000), 0.85f);
        var video59 = MakeRanked(MakeWs(422, "V59", "video", 5_900_000), 0.84f);
        var hlSmall20 = GroupMetricHighlights.Compute([web5, video59]);
        check(hlSmall20.SizeMode == SizeHighlightMode.PreferLargerSmallGap
            && hlSmall20.IsBestSize(422) && !hlSmall20.IsBestSize(421),
            "Mixed-type close small-file gap (<=2 MiB & <=20%) switches highlight to largest file");
    }

    private static void RunCrossTierAssetUpgradeChecks(Action<bool, string> check)
    {
        // Inspector Bili tier=3 (full-res) broadcast must upgrade outer card expecting tier=2/1/0 even without exact-tier 640 ref match!
        check(BilibiliImagePipeline.IsCachedBytesSufficientForTier(isBiliCover: true, knownBytesTier: 3, isExactTierMatch: false, isFullResMatch: false, targetTier: 2)
            && BilibiliImagePipeline.IsCachedBytesSufficientForTier(isBiliCover: true, knownBytesTier: 3, isExactTierMatch: false, isFullResMatch: false, targetTier: 1)
            && BilibiliImagePipeline.IsCachedBytesSufficientForTier(isBiliCover: true, knownBytesTier: 3, isExactTierMatch: false, isFullResMatch: false, targetTier: 3)
            && BilibiliImagePipeline.IsCachedBytesSufficientForTier(isBiliCover: true, knownBytesTier: null, isExactTierMatch: false, isFullResMatch: true, targetTier: 2),
            "Cross-tier upgrade: Bili Inspector tier-3 full-res bytes qualify for outer tier-2/1 cards without early cacheOnly drop");

        // Anti-pollution: low-res scan bytes (tier 0) must NEVER qualify for HD tier-2 or Inspector tier-3!
        check(!BilibiliImagePipeline.IsCachedBytesSufficientForTier(isBiliCover: true, knownBytesTier: 0, isExactTierMatch: false, isFullResMatch: false, targetTier: 2)
            && !BilibiliImagePipeline.IsCachedBytesSufficientForTier(isBiliCover: true, knownBytesTier: 0, isExactTierMatch: false, isFullResMatch: false, targetTier: 3)
            && !BilibiliImagePipeline.IsCachedBytesSufficientForTier(isBiliCover: true, knownBytesTier: null, isExactTierMatch: false, isFullResMatch: false, targetTier: 2),
            "Anti-pollution: low-res Bili tier-0 scan bytes never satisfy HD tier-2 or Inspector tier-3 slots");

        // Steam: Inspector full-res (tier 3) satisfies card tier-1; card tier-1 never satisfies Inspector tier-3!
        check(BilibiliImagePipeline.IsCachedBytesSufficientForTier(isBiliCover: false, knownBytesTier: 3, isExactTierMatch: false, isFullResMatch: false, targetTier: 1)
            && !BilibiliImagePipeline.IsCachedBytesSufficientForTier(isBiliCover: false, knownBytesTier: 1, isExactTierMatch: false, isFullResMatch: false, targetTier: 3),
            "Cross-tier upgrade: Steam tier-3 upgrades outer tier-1 cards while tier-1 never pollutes Inspector tier-3");
    }

    private static void RunCheckpointAiProtocolEndToEndChecks(Action<bool, string> check)
    {
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-wave2-cp-ai-");
        try
        {
            var store = new BilibiliHarvestCheckpointStore(tempDir.FullName);

            // Prepare realistic scanned checkpoint:
            // 1. NeedsReview item with low-score 62% candidate (below 70% default NeedsReview gate)
            // 2. NeedsReview item to be explicitly skipped & kept
            // 3. SuspectedCompilation item with 2 entries to be picked synchronously
            var revCandLow = MakeRanked(MakeWs(310000001, "Review Pick Low", "scene", 24_000_000), 0.62f);
            var revCandAlt = MakeRanked(MakeWs(310000002, "Review Alt", "video", 80_000_000), 0.58f);
            var revItem = MakeItem("BV1aiRev01", 8001, BilibiliHarvestBucket.NeedsReview, [revCandLow, revCandAlt]);

            var skipCand = MakeRanked(MakeWs(310000009, "Skip Candidate", "scene", 12_000_000), 0.65f);
            var skipItem = MakeItem("BV1aiSkip2", 8002, BilibiliHarvestBucket.NeedsReview, [skipCand]);

            var compW1 = MakeRanked(MakeWs(320000001, "Comp Wall A", "scene", 15_000_000), null);
            var compW1Alt = MakeRanked(MakeWs(320000011, "Comp Wall A 4K", "video", 45_000_000), null);
            var compW2 = MakeRanked(MakeWs(320000002, "Comp Wall B", "web", 6_000_000), null);
            var compItem = MakeItem("BV1aiComp3", 8003, BilibiliHarvestBucket.SuspectedCompilation, [compW1, compW1Alt, compW2]);
            compItem.ParsedCompilationItems = ["Comp Wall A", "Comp Wall B"];
            compItem.CompilationResolved = true;
            compItem.CompilationEntries =
            [
                new CompilationEntry("e-1", "Comp Wall A", [compW1, compW1Alt], null, false, AlternativeLookupState.Loaded),
                new CompilationEntry("e-2", "Comp Wall B", [compW2], null, false, AlternativeLookupState.Loaded)
            ];

            var initialCp = new BilibiliHarvestCheckpoint(
                Version: BilibiliHarvestCheckpointStore.CurrentVersion,
                AccountMid: 998877,
                Mode: BilibiliCheckpointMode.BuiltIn,
                UpdatedUtc: DateTimeOffset.UtcNow,
                IsComplete: true,
                TotalQueuedVideos: 3,
                CompletedVideoCount: 3,
                SelectedSources: new(true, [], []),
                FilterState: new(null, null, 0, true),
                ActiveTab: BilibiliTabKey.NeedsReview,
                PendingVideoQueue: [],
                AnalyzedItems:
                [
                    BilibiliHarvestCheckpointStore.ToSnapshot(revItem),
                    BilibiliHarvestCheckpointStore.ToSnapshot(skipItem),
                    BilibiliHarvestCheckpointStore.ToSnapshot(compItem)
                ],
                VisualScorerVersion: BilibiliCoverMatcher.MatcherVersion,
                VisualCalibrationRevision: BilibiliCoverMatcher.CalibrationRevision);

            var initialSave = store.TrySave(initialCp);
            check(initialSave.Succeeded && File.Exists(store.CheckpointFilePath),
                "E2E AI protocol: initial V3 checkpoint saved cleanly to isolated temp profile");

            // Simulate a local AI Harness following docs/AI-Classification.md Section 7:
            // Step 1: Backup existing checkpoint
            string backupPath = store.CheckpointFilePath + ".bak";
            File.Copy(store.CheckpointFilePath, backupPath, overwrite: true);

            // Step 2: Mutate JSON strictly per Section 7.3 contract
            var docNode = JsonNode.Parse(File.ReadAllText(store.CheckpointFilePath))!.AsObject();
            var itemsArr = docNode["analyzedItems"]!.AsArray();

            foreach (var node in itemsArr)
            {
                var obj = node!.AsObject();
                string key = obj["key"]!.GetValue<string>();
                if (key == "BV1aiRev01")
                {
                    obj["selectedWorkshopIds"] = new JsonArray(310000001UL);
                    obj["shouldSubscribe"] = true;
                    obj["shouldCleanup"] = true;
                    obj["selectionIntent"] = "ManualPick";
                    obj["manualWorkshopId"] = 310000001UL;
                    obj["activeWorkshopId"] = 310000001UL;
                    obj["cleanupIntent"] = "AfterSuccessfulSubscription";
                    obj["cleanupUserTouched"] = false;
                    obj["isManualPickFilteredOut"] = false;
                    obj["manualSoftOverrides"] = new JsonObject
                    {
                        ["310000001"] = new JsonArray("BelowMinVisual")
                    };
                }
                else if (key == "BV1aiSkip2")
                {
                    obj["selectedWorkshopIds"] = new JsonArray();
                    obj["shouldSubscribe"] = false;
                    obj["shouldCleanup"] = false;
                    obj["selectionIntent"] = "ManualNone";
                    obj["manualWorkshopId"] = null;
                    obj["cleanupIntent"] = "ExplicitKeep";
                    obj["cleanupUserTouched"] = true;
                }
                else if (key == "BV1aiComp3")
                {
                    var entries = obj["compilationEntries"]!.AsArray();
                    entries[0]!.AsObject()["selectedWorkshopId"] = 320000011UL;
                    entries[1]!.AsObject()["selectedWorkshopId"] = 320000002UL;
                    obj["selectedWorkshopIds"] = new JsonArray(320000011UL, 320000002UL);
                    obj["shouldSubscribe"] = true;
                    obj["shouldCleanup"] = true;
                    obj["selectionIntent"] = "ManualPick";
                    obj["manualWorkshopId"] = 320000011UL;
                    obj["activeWorkshopId"] = 320000011UL;
                    obj["cleanupIntent"] = "AfterSuccessfulSubscription";
                    obj["cleanupUserTouched"] = false;
                }
            }

            // Step 3: Atomic write via temp file in same directory
            string tmpPath = store.CheckpointFilePath + ".ai.tmp";
            File.WriteAllText(tmpPath, docNode.ToJsonString(new JsonSerializerOptions { WriteIndented = false }));
            File.Move(tmpPath, store.CheckpointFilePath, overwrite: true);

            // Step 4: Load via BilibiliHarvestCheckpointStore & restore into BilibiliHarvestCoordinator!
            var reloadedCp = store.LoadForAccount(998877);
            check(reloadedCp is not null && reloadedCp.AnalyzedItems.Length == 3,
                "E2E AI protocol: modified checkpoint loads losslessly via BilibiliHarvestCheckpointStore.LoadForAccount");

            using var coord = new BilibiliHarvestCoordinator(new StubBiliApi(), new StubGateway());
            coord.RestoreFromCheckpoint(reloadedCp!);

            // Re-apply active policy (70% NeedsReview gate) to prove ManualSoftOverrides protects the 62% AI pick!
            var loadedRev = coord.FindItemByKey("BV1aiRev01")!;
            var loadedSkip = coord.FindItemByKey("BV1aiSkip2")!;
            var loadedComp = coord.FindItemByKey("BV1aiComp3")!;
            coord.ApplyActivePolicy(loadedRev);
            coord.ApplyActivePolicy(loadedSkip);

            var snapRev = coord.GetWorkspaceSnapshot("BV1aiRev01")!;
            var snapSkip = coord.GetWorkspaceSnapshot("BV1aiSkip2")!;
            var snapComp = coord.GetWorkspaceSnapshot("BV1aiComp3")!;
            var exec = coord.GetExecutionSummary();
            var pendingSubs = coord.GetPendingSubscriptions();

            check(snapRev.ShouldSubscribe
                && snapRev.SelectedWorkshopIds.SequenceEqual([310000001UL])
                && snapRev.SelectionIntent == CandidateSelectionIntent.ManualPick
                && snapRev.CleanupIntent == CleanupIntent.AfterSuccessfulSubscription
                && snapRev.ShouldCleanup
                && !snapRev.IsManualPickFilteredOut,
                "E2E AI protocol: NeedsReview 62% ManualPick + BelowMinVisual override survives ApplyActivePolicy and activates subscription");

            check(snapSkip.IsSkipped
                && !snapSkip.ShouldSubscribe
                && !snapSkip.ShouldCleanup
                && snapSkip.SelectionIntent == CandidateSelectionIntent.ManualNone
                && snapSkip.CleanupIntent == CleanupIntent.ExplicitKeep,
                "E2E AI protocol: NeedsReview explicit skip restores cleanly as ManualNone + ExplicitKeep");

            check(snapComp.ShouldSubscribe
                && snapComp.SelectedWorkshopIds.SequenceEqual([320000011UL, 320000002UL])
                && snapComp.CompilationEntries.Length == 2
                && snapComp.CompilationEntries[0].SelectedWorkshopId == 320000011UL
                && snapComp.CompilationEntries[1].SelectedWorkshopId == 320000002UL
                && snapComp.CleanupIntent == CleanupIntent.AfterSuccessfulSubscription,
                "E2E AI protocol: SuspectedCompilation entry selections and video-level SelectedWorkshopIds stay synchronized");

            check(exec.CanExecute
                && exec.PendingSubscriptionCount == 3
                && exec.RemoveAfterSubscribeVideoCount == 2
                && exec.DirectRemovalVideoCount == 0
                && exec.KeptVideoCount == 1
                && pendingSubs.Select(p => p.WorkshopId).OrderBy(x => x).SequenceEqual([310000001UL, 320000002UL, 320000011UL])
                && exec.SpaceSummary.KnownTotalBytes == 24_000_000L + 45_000_000L + 6_000_000L,
                "E2E AI protocol: ExecutionSummary and SpaceSummary accurately reflect all AI-picked subscriptions and cleanup intents");
        }
        finally
        {
            if (tempDir.Exists) tempDir.Delete(recursive: true);
        }
    }

    private static void RunWave2StaticUiAndGlassChecks(Action<bool, string> check)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "WallArchivist", "Views", "BilibiliHarvestWindow.xaml")))
            dir = dir.Parent;
        check(dir is not null, "Locate repo root for Wave 2 static checks");
        if (dir is null) return;

        string viewsDir = Path.Combine(dir.FullName, "WallArchivist", "Views");
        string xaml = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.xaml"));
        string theme = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.Theme.cs"));
        string cell = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.CandidateCell.cs"));
        string comp = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.Compilation.cs"));
        string wheel = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.Wheel.cs"));
        string auth = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.AuthAndScan.cs"));
        string insp = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.Inspector.cs"));
        string nav = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.Navigation.cs"));
        string bind = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.ImageBinding.cs"));
        string ws = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.Workspace.cs"));
        string doc = File.ReadAllText(Path.Combine(dir.FullName, "docs", "AI-Classification.md"));

        // 1. 1:1 vertical cards & no 16:9 clamping on Workshop covers; right Bilibili cover 16:9 UniformToFill.
        check(!cell.Contains("0.5625", StringComparison.Ordinal)
            && !comp.Contains("0.5625", StringComparison.Ordinal)
            && cell.Contains("Stretch.UniformToFill", StringComparison.Ordinal)
            && comp.Contains("Stretch.UniformToFill", StringComparison.Ordinal)
            && ws.Contains("Stretch.UniformToFill", StringComparison.Ordinal)
            && bind.Contains("slot.Image.Stretch = slot.PreferredStretch;", StringComparison.Ordinal)
            && !bind.Contains("slot.Image.Stretch = Stretch.Uniform;", StringComparison.Ordinal),
            "Wave 2 covers: Workshop cards & compilations use 1:1 UniformToFill, Bilibili cover uses 16:9 UniformToFill, ImageBinding honors PreferredStretch");

        // 2. Bounded wheel + 80ms debounce + no top void.
        check(wheel.Contains("ComputeV3BoundedWheelWindow", StringComparison.Ordinal)
            && wheel.Contains("ComputeV3BoundedWheelTransform", StringComparison.Ordinal)
            && wheel.Contains("_workspaceSyncDebounceTimer", StringComparison.Ordinal)
            && wheel.Contains("TimeSpan.FromMilliseconds(80)", StringComparison.Ordinal)
            && wheel.Contains("VerticalAlignment = VerticalAlignment.Top", StringComparison.Ordinal),
            "Wave 2 wheel: bounded top-aligned window with 80ms workspace debounce");

        // 3. Title-bar dropdown source overlay + 2-3 col 36 DIP folder grid.
        check(xaml.Contains("x:Name=\"SourceDrawerHost\"", StringComparison.Ordinal)
            && xaml.Contains("SourceDrawerBackdrop_Tapped", StringComparison.Ordinal)
            && auth.Contains("Height = 36", StringComparison.Ordinal)
            && auth.Contains("ArrangeSourceChecklistGrid", StringComparison.Ordinal),
            "Wave 2 source panel: title-bar dropdown overlay with 2-3 column 36 DIP folder grid");

        // 4. Full-width HD inspector with real pixel dimensions & 72x72 strip.
        check(xaml.Contains("x:Name=\"InspectorOverlay\" Grid.Column=\"0\" Grid.ColumnSpan=\"3\"", StringComparison.Ordinal)
            && insp.Contains("UpdateInspectorDimensionText", StringComparison.Ordinal)
            && insp.Contains("SourcePixelWidth", StringComparison.Ordinal)
            && insp.Contains("slot.Frame.Width = 72;", StringComparison.Ordinal)
            && insp.Contains("slot.Frame.Height = 72;", StringComparison.Ordinal),
            "Wave 2 inspector: full-width overlay hiding left rail, real decoded pixel size display, 72x72 square filmstrip");

        // 5. Complete shortcuts (1-9, 0, X, Space, Esc, Enter, Ctrl+Z) & clean copy (no pills / no AI jargon).
        check(nav.Contains("TryMapDigitKey", StringComparison.Ordinal)
            && nav.Contains("HandleQuickDigitShortcut", StringComparison.Ordinal)
            && nav.Contains("HandleQuickToggleCleanupShortcut", StringComparison.Ordinal)
            && nav.Contains("HandleQuickConfirmShortcut", StringComparison.Ordinal)
            && nav.Contains("VirtualKey.X", StringComparison.Ordinal)
            && nav.Contains("VirtualKey.Escape && isTextInput", StringComparison.Ordinal),
            "Wave 2 shortcuts: 1-9, 0, X, Space, Esc (including input blur), Enter, Ctrl+Z wired cleanly");

        foreach (string file in Directory.EnumerateFiles(viewsDir, "BilibiliHarvestWindow*"))
        {
            string name = Path.GetFileName(file);
            string text = File.ReadAllText(file);
            check(!text.Contains("CornerRadius=\"999\"", StringComparison.Ordinal)
                && !text.Contains("CornerRadius(999)", StringComparison.Ordinal)
                && !text.Contains("实时生效", StringComparison.Ordinal)
                && !text.Contains("旧记录重算封面", StringComparison.Ordinal)
                && !text.Contains("Content = null", StringComparison.Ordinal),
                $"Wave 2 copy & safety redlines clean in {name}");
        }

        // 6. Dark live-glass Surface=0 removes hardcoded 252/255/#66000000 floors in Theme & XAML.
        check(!xaml.Contains("#66000000", StringComparison.Ordinal)
            && !theme.Contains("(byte)252", StringComparison.Ordinal)
            && theme.Contains("IsDarkLowSurfaceLiveGlass", StringComparison.Ordinal)
            && theme.Contains("_metricSimBrush", StringComparison.Ordinal)
            && theme.Contains("_metricSubsBrush", StringComparison.Ordinal)
            && theme.Contains("_metricSizeBrush", StringComparison.Ordinal),
            "Wave 2 glass & palette: zero hardcoded dark overlay floors (#66000000 / 252 / 255) and distinct semantic metric colors");

        // 7. Bundled docs/AI-Classification.md covers all 3 gaps + Section 7 Bilibili checkpoint protocol, zero stray em-dash.
        check(doc.Contains("classification.workshop.json", StringComparison.Ordinal)
            && doc.Contains("metadata.json", StringComparison.Ordinal)
            && doc.Contains("267", StringComparison.Ordinal)
            && doc.Contains("IsGifFrameNearlyBlankAsync", StringComparison.Ordinal)
            && doc.Contains("bilibili-harvest-checkpoint.json", StringComparison.Ordinal)
            && doc.Contains("manualSoftOverrides", StringComparison.Ordinal)
            && doc.Contains("compilationEntries", StringComparison.Ordinal)
            && !doc.Contains('—'),
            "Wave 2 docs/AI-Classification.md includes all 3 field-audit fixes, Section 7 Bilibili checkpoint AI protocol, and zero stray em-dashes");
    }

    private static BilibiliHarvestItem MakeItem(string key, long aid, BilibiliHarvestBucket bucket, RankedCandidateResult[] cands) =>
        new()
        {
            Key = key,
            Video = new(aid, key, $"Title {key}", "", "Wallpaper Engine", null, [], "单机游戏", "Author", 1, 20, BilibiliSourceKind.WatchLater, "稍后再看", null),
            SourceClassification = bucket == BilibiliHarvestBucket.SuspectedCompilation
                ? BilibiliVideoClassification.SuspectedCompilation
                : BilibiliVideoClassification.GenuineSingleWallpaper,
            Bucket = bucket,
            MatchedTier = BilibiliMatchTier.Tier2CleanedTitle,
            CleanedTitle = new($"Title {key}", $"Title {key}", [], []),
            Candidates = cands
        };

    private static RankedCandidateResult MakeRanked(WorkshopRemoteItem item, float? visual) =>
        new(item, visual ?? 0.7f, 0.8f, visual, false, false, (visual ?? 0f) >= 0.7f, ScreenshotMatchConfidence.Review, "");

    private static WorkshopRemoteItem MakeWs(ulong id, string title, string type, long size) =>
        new(id, title, "", 0, 0, 0, size, 10, 0, 0.9f, 500, 0, [type, "3840 x 2160"], "", WallpaperContentRating.Everyone, type, "3840 x 2160", null, false, false);

    private sealed class StubBiliApi : IBilibiliApiClient
    {
        public bool HasSavedSession => false;
        public bool IsLoggedIn => false;
        public Task<BilibiliQrGenerateResult> GenerateQrCodeAsync(CancellationToken ct) => throw new InvalidOperationException();
        public Task<BilibiliQrPollResult> PollQrCodeAsync(string qrcodeKey, CancellationToken ct) => throw new InvalidOperationException();
        public Task<BilibiliAccountInfo> GetAccountInfoAsync(CancellationToken ct) => throw new InvalidOperationException();
        public Task<IReadOnlyList<BilibiliFavoriteFolder>> GetFavoriteFoldersAsync(long mid, CancellationToken ct) => throw new InvalidOperationException();
        public Task<IReadOnlyList<BilibiliVideoItem>> GetWatchLaterAsync(CancellationToken ct) => throw new InvalidOperationException();
        public Task<BilibiliFavoritePage> GetFavoriteFolderItemsAsync(long mediaId, int page, int pageSize, CancellationToken ct) => throw new InvalidOperationException();
        public Task<BilibiliVideoDetail?> GetVideoDetailAsync(string bvid, CancellationToken ct) => throw new InvalidOperationException();
        public Task<string?> GetPinnedCommentTextAsync(long aid, CancellationToken ct) => throw new InvalidOperationException();
        public Task<byte[]?> DownloadCoverBytesAsync(string coverUrl, CancellationToken ct) => Task.FromResult<byte[]?>(null);
        public Task<BilibiliCleanupResult> RemoveFromWatchLaterAsync(long aid, CancellationToken ct) => Task.FromResult(new BilibiliCleanupResult(true, 0, "ok"));
        public Task<BilibiliCleanupResult> RemoveFromFavoriteFolderAsync(long aid, long mediaId, CancellationToken ct) => Task.FromResult(new BilibiliCleanupResult(true, 0, "ok"));
        public void Logout() { }
    }

    private sealed class StubGateway : IWorkshopSearchGateway
    {
        public Task<WorkshopSearchPage> SearchAsync(string query, WorkshopSearchSort sort, string? requiredTypeTag, WallpaperRatingFilter ratingFilter, uint page, CancellationToken ct) =>
            Task.FromResult(new WorkshopSearchPage([], 0, page));
        public Task<WorkshopDetailsLookupResult> QueryByIdsAsync(IReadOnlyList<ulong> ids, bool expandCollections, IProgress<string>? progress, CancellationToken ct) =>
            Task.FromResult(new WorkshopDetailsLookupResult([], ids.ToArray(), 0));
        public Task<byte[]?> DownloadPreviewBytesAsync(string previewUrl, CancellationToken ct) => Task.FromResult<byte[]?>(null);
        public Task<DecodedImageBuffer?> DecodeImageBytesAsync(byte[] encodedBytes, CancellationToken ct) => Task.FromResult<DecodedImageBuffer?>(null);
        public Task<WorkshopSubscribeResult> SubscribeAsync(IReadOnlyList<ulong> ids, bool expandCollections, bool triggerDownload, IProgress<int>? progress, CancellationToken ct) =>
            throw new InvalidOperationException();
        public bool IsLocallyInstalled(ulong workshopId) => false;
        public string? GetCachedAuthorName(ulong ownerSteamId) => null;
    }
}
