using System.IO;
using System.Text;
using System.Text.Json;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class BilibiliWorkbenchV2Checks
{
    public static void Run(Action<bool, string> check)
    {
        RunMetricHighlightsChecks(check);
        RunCandidateDecisionAndOverrideChecks(check);
        RunComparisonPlanChecks(check);
        RunComparisonLayoutAndDecodeChecks(check);
        RunPreviewSchedulerAndVoteBudgetChecks(check);
        RunCheckpointV3AndSupplementChecks(check);
    }

    private static void RunMetricHighlightsChecks(Action<bool, string> check)
    {
        const ulong mb = 1024UL * 1024UL;

        // Cross-format SmallGap boundary table (Astra Section 3.4)
        void AssertSize(string label, (string Type, ulong Bytes)[] entries, SizeHighlightMode expectedMode, ulong[] expectedIds)
        {
            var cands = entries.Select((e, i) => MakeRanked(MakeWs((ulong)(i + 1), e.Type, (long)e.Bytes), 0.85f)).ToArray();
            var h = GroupMetricHighlights.Compute(cands);
            check(h.SizeMode == expectedMode
                && h.BestSizeIds.OrderBy(x => x).SequenceEqual(expectedIds.OrderBy(x => x)),
                $"MetricHighlights size [{label}]: mode={h.SizeMode}, best=[{string.Join(',', h.BestSizeIds)}]");
            foreach (ulong id in h.BestSizeIds)
            {
                string tip = h.GetSizeTooltip(id, (ulong)cands[id - 1].Item.FileSizeBytes);
                check(!tip.Contains("画质更好", StringComparison.Ordinal) && !tip.Contains("画质最佳", StringComparison.Ordinal),
                    $"Size tooltip avoids unverified quality claim: '{tip}'");
            }
        }

        AssertSize("100/110 MB -> larger", [("scene", 100 * mb), ("video", 110 * mb)], SizeHighlightMode.PreferLargerSmallGap, [2]);
        AssertSize("100/115 MB (15% edge) -> larger", [("scene", 100 * mb), ("web", 115 * mb)], SizeHighlightMode.PreferLargerSmallGap, [2]);
        AssertSize("100/116 MB -> smaller", [("scene", 100 * mb), ("video", 116 * mb)], SizeHighlightMode.PreferSmallerLargeGap, [1]);
        AssertSize("10/11 MiB -> larger", [("video", 10 * mb), ("scene", 11 * mb)], SizeHighlightMode.PreferLargerSmallGap, [2]);
        AssertSize("10/12 MiB (2 MiB / 20% edge) -> larger", [("scene", 10 * mb), ("video", 12 * mb)], SizeHighlightMode.PreferLargerSmallGap, [2]);
        AssertSize("13/71.1/28.8 -> smaller", [("scene", 13 * mb), ("video", 71_100_000UL), ("web", 28_800_000UL)], SizeHighlightMode.PreferSmallerLargeGap, [1]);
        AssertSize("100/110/800 -> smaller", [("scene", 100 * mb), ("web", 110 * mb), ("video", 800 * mb)], SizeHighlightMode.PreferSmallerLargeGap, [1]);
        AssertSize("unknown/110 -> none", [("scene", 0), ("video", 110 * mb)], SizeHighlightMode.None, []);
        AssertSize("equal/equal -> none", [("scene", 50 * mb), ("video", 50 * mb)], SizeHighlightMode.None, []);

        // Ties + subscription/visual/approval highlights (require >=2 distinct known values!)
        var tieCands = new[]
        {
            MakeRanked(MakeWs(1, "scene", (long)(10 * mb), subs: 5000, votesUp: 9, votesDown: 1, hasVotes: true), 0.90f),
            MakeRanked(MakeWs(2, "video", (long)(10 * mb), subs: 5000, votesUp: 18, votesDown: 2, hasVotes: true), 0.90f),
            MakeRanked(MakeWs(3, "web", (long)(40 * mb), subs: 100, votesUp: 5, votesDown: 5, hasVotes: true), 0.65f)
        };
        var tieH = GroupMetricHighlights.Compute(tieCands);
        check(tieH.BestSubscriptionIds.OrderBy(x => x).SequenceEqual([1UL, 2UL])
              && tieH.BestVisualIds.OrderBy(x => x).SequenceEqual([1UL, 2UL])
              && tieH.BestApprovalIds.OrderBy(x => x).SequenceEqual([1UL, 2UL])
              && tieH.HasAnyVotes,
            "MetricHighlights shares highlights on exact ties across subs, visual, and approval ratio");

        var singleKnownRatio = new[]
        {
            MakeRanked(MakeWs(1, "scene", (long)(10 * mb), subs: 5000, votesUp: 9, votesDown: 1, hasVotes: true), 0.90f),
            MakeRanked(MakeWs(2, "video", (long)(10 * mb), subs: 5000, votesUp: 18, votesDown: 2, hasVotes: true), 0.90f),
            MakeRanked(MakeWs(3, "web", (long)(40 * mb), subs: 100, votesUp: 0, votesDown: 0, hasVotes: false), 0.65f)
        };
        var singleH = GroupMetricHighlights.Compute(singleKnownRatio);
        check(singleH.BestApprovalIds.Count == 0 && singleH.HasAnyVotes,
            "MetricHighlights suppresses approval highlight when only 1 distinct known ratio exists");

        // Split size formatting
        var (num, unit) = GroupMetricHighlights.FormatSizeSplit(100UL * mb);
        check(num == "100" && unit == " MB", $"FormatSizeSplit strips trailing .0 ('{num}' + '{unit}')");

        // Vote metric formatting (Astra 3.5)
        var hidden = GroupMetricHighlights.FormatMetricVote(0, 0, false, groupHasAnyVotes: false, englishOverride: false);
        var missing = GroupMetricHighlights.FormatMetricVote(0, 0, false, groupHasAnyVotes: true, englishOverride: false);
        var zeroVotes = GroupMetricHighlights.FormatMetricVote(0, 0, true, groupHasAnyVotes: true, englishOverride: false);
        var smallSample = GroupMetricHighlights.FormatMetricVote(3, 1, true, groupHasAnyVotes: true, englishOverride: false);
        var rated = GroupMetricHighlights.FormatMetricVote(96, 4, true, groupHasAnyVotes: true, englishOverride: false);
        check(!hidden.ShowRow
            && missing.ShowRow && missing.Number == "—"
            && zeroVotes.ShowRow && zeroVotes.Number == "0" && zeroVotes.Unit == " 票"
            && smallSample.ShowRow && smallSample.Number == "3/4" && smallSample.Unit == " 好评"
            && rated.ShowRow && rated.Number == "96" && rated.Unit == "%",
            "FormatMetricVote hides empty group row and formats missing/0/1-4/>=5 votes honestly");
    }

    private static void RunCandidateDecisionAndOverrideChecks(Action<bool, string> check)
    {
        // Cover bar: direct ID has NO progress bar; below threshold is amber with threshold in label (Opus #437 #1)
        var directNoVis = MakeRanked(MakeWs(10, "scene", 10_000_000), visual: null, isExact: true);
        var directBar = BilibiliCandidateDecision.FormatCoverMetric(directNoVis, 60, CandidateMatchOrigin.TrustedDirectId);
        check(directBar.BarState == CoverBarState.DirectId && !directBar.ShowProgressBar,
            "Direct ID without visual score shows NO fake full progress bar");

        var belowVis = MakeRanked(MakeWs(11, "scene", 10_000_000), visual: 0.44f);
        var belowBar = BilibiliCandidateDecision.FormatCoverMetric(belowVis, 60, CandidateMatchOrigin.SearchMatch);
        check(belowBar.BarState == CoverBarState.BelowThreshold
            && belowBar.ShowProgressBar
            && belowBar.Label.Contains("60%", StringComparison.Ordinal)
            && belowBar.ValueNumber == "44",
            $"Below-threshold cover metric moves threshold into label ('{belowBar.Label}', val='{belowBar.ValueNumber}%')");

        // Soft override flow + undo + batch protection of manual rows
        var lowCand = MakeRanked(MakeWs(201, "scene", 12_000_000, subs: 300), visual: 0.44f);
        var okCand = MakeRanked(MakeWs(202, "scene", 12_000_000, subs: 300), visual: 0.88f);
        var conflictCand = MakeRanked(MakeWs(203, "scene", 12_000_000, subs: 900), visual: 0.88f, hasConflict: true);
        var item = MakeHarvestItem("BV1ov", BilibiliHarvestBucket.HighConfidence, [lowCand, okCand, conflictCand]);
        var autoItem = MakeHarvestItem("BV1auto", BilibiliHarvestBucket.HighConfidence, [MakeRanked(MakeWs(204, "scene", 12_000_000, subs: 300), visual: 0.85f)]);

        using var coord = CreateMockCoordinator([item, autoItem]);
        var eval = coord.EvaluateItem(item, BilibiliCandidatePolicy.DefaultHighConfidence);
        var plan = BilibiliComparisonPlan.Build(item, eval);

        var lowPres = plan.Items.Single(p => p.WorkshopId == 201);
        var conflictPres = plan.Items.Single(p => p.WorkshopId == 203);
        check(lowPres.Decision.CanOverrideSoft && !lowPres.Decision.IsHardBlocked
            && conflictPres.Decision.IsHardBlocked,
            "Soft cover limit is overridable while title conflict stays hard-blocked");

        bool refusedHard = coord.TrySelectCandidateWithSoftOverride(item, 203, conflictPres.Decision.SoftReasons, out _);
        check(!refusedHard, "Coordinator refuses soft override on hard-blocked title conflict");

        bool okOverride = coord.TrySelectCandidateWithSoftOverride(item, 201, lowPres.Decision.SoftReasons, out var undoSnap);
        check(okOverride
            && item.ShouldSubscribe
            && item.SelectedWorkshopIds.SequenceEqual([201UL])
            && item.ShouldCleanup
            && item.CleanupIntent == CleanupIntent.AfterSuccessfulSubscription
            && item.ManualSoftOverrides.ContainsKey(201),
            "V3 soft override directly selects candidate and defaults cleanup to AfterSuccessfulSubscription");

        coord.ApplyPolicyToBucket(BilibiliHarvestBucket.HighConfidence, BilibiliCandidatePolicy.DefaultHighConfidence, autoCleanupOnSelect: true);
        check(item.ShouldSubscribe && item.SelectedWorkshopIds.SequenceEqual([201UL]) && !item.IsManualPickFilteredOut,
            "Soft-overridden ManualPick remains active across policy re-application");

        // Batch select with includeManualRows=false protects manual pick while selecting auto row!
        coord.BatchSelectFirstInBucket(BilibiliHarvestBucket.HighConfidence, BilibiliCandidatePolicy.DefaultHighConfidence, autoCleanupOnSelect: false, includeManualRows: false);
        check(item.SelectedWorkshopIds.SequenceEqual([201UL])
            && autoItem.SelectedWorkshopIds.SequenceEqual([204UL]),
            "BatchSelectFirstInBucket(includeManualRows: false) protects user's manual override");

        // Single-item undo restores prior state cleanly
        check(undoSnap is not null && coord.RestoreSingleItemSnapshot(undoSnap)
            && !item.ManualSoftOverrides.ContainsKey(201),
            "RestoreSingleItemSnapshot cleanly undoes soft override");
    }

    private static void RunComparisonPlanChecks(Action<bool, string> check)
    {
        var cands = Enumerable.Range(1, 10)
            .Select(i => MakeRanked(MakeWs((ulong)(300 + i), "scene", 10_000_000 + i * 100_000L, subs: (ulong)(100 * i)), i <= 6 ? 0.85f : 0.40f))
            .ToArray();
        var item = MakeHarvestItem("BV1plan10", BilibiliHarvestBucket.HighConfidence, cands);
        using var coord = CreateMockCoordinator([item]);
        var plan = BilibiliComparisonPlan.Build(item, coord.EvaluateItem(item));

        check(plan.TotalCount == 10
            && plan.EligibleCount == 6
            && plan.ExcludedCount == 4
            && plan.FirstExcludedIndex == 6,
            $"ComparisonPlan keeps all 10 candidates (6 eligible + 4 excluded, boundary={plan.FirstExcludedIndex}) without DisplayLimit truncation");

        var allLow = MakeHarvestItem("BV1alllow", BilibiliHarvestBucket.HighConfidence,
            [MakeRanked(MakeWs(401, "scene", 10_000_000), 0.35f), MakeRanked(MakeWs(402, "scene", 12_000_000), 0.42f)]);
        var allLowPlan = BilibiliComparisonPlan.Build(allLow, coord.EvaluateItem(allLow));
        check(allLowPlan.TotalCount == 2 && allLowPlan.EligibleCount == 0 && allLowPlan.ExcludedCount == 2 && allLowPlan.FirstExcludedIndex == 0,
            "ComparisonPlan surfaces all excluded candidates when 0 pass filters");
    }

    private static void RunComparisonLayoutAndDecodeChecks(Action<bool, string> check)
    {
        var l1280 = BilibiliComparisonLayout.ComputeRowLayout(1280, 1216, candidateCount: 10);
        check(l1280.SourceWidth == 336 && l1280.SourceHeight == 189
            && l1280.VisibleSlots == 3
            && l1280.SquareSide >= 168 && l1280.SquareSide <= 240
            && l1280.MetricWidth == 96,
            $"1280x780 layout: src={l1280.SourceWidth}x{l1280.SourceHeight}, slots={l1280.VisibleSlots}, sq={l1280.SquareSide}");

        var l1600 = BilibiliComparisonLayout.ComputeRowLayout(1600, 1532, candidateCount: 10);
        check(l1600.VisibleSlots == 3 && l1600.SquareSide >= 224,
            $"1600x900 layout defaults to 3 large squares (slots={l1600.VisibleSlots}, sq={l1600.SquareSide})");

        var l1920Four = BilibiliComparisonLayout.ComputeRowLayout(1920, 1660, candidateCount: 4);
        var l1920Three = BilibiliComparisonLayout.ComputeRowLayout(1920, 1660, candidateCount: 3);
        check(l1920Four.VisibleSlots == 4 && l1920Four.SquareSide >= 184 && l1920Three.VisibleSlots == 3,
            $"1920x1080 shows 4 cols only when candidateCount>=4 and square>=184 (4->{l1920Four.VisibleSlots}@{l1920Four.SquareSide}, 3->{l1920Three.VisibleSlots})");

        var l920 = BilibiliComparisonLayout.ComputeRowLayout(920, 856, candidateCount: 3);
        check(l920.VisibleSlots == 1 && l920.SquareSide >= 168,
            $"920x620 drops column count instead of cramming <168 squares (slots={l920.VisibleSlots}, sq={l920.SquareSide})");

        // Hard mathematical invariant across 320..3840 widths and 0..10 candidates:
        // total rendered row width (including cell padding, metric column, cover-metric gap,
        // source-to-candidates gap, and inter-column gaps) MUST NEVER exceed inner available width.
        int[] extraWidths = [320, 480, 579, 580, 640, 768, 920, 1024, 1040, 1080, 1200, 1280, 1366, 1440, 1552, 1600, 1680, 1920, 2560, 3840];
        var sweepWidths = Enumerable.Range(0, (3840 - 320) / 8 + 1)
            .Select(i => 320 + i * 8)
            .Concat(extraWidths)
            .Distinct()
            .OrderBy(w => w)
            .ToArray();
        string? firstViolation = null;
        foreach (int rootW in sweepWidths)
        {
            double maxRow = BilibiliComparisonLayout.ResolveRowMaxWidth(rootW);
            double defaultInner = Math.Max(0.0, Math.Min(maxRow, Math.Max(0.0, rootW - 44.0)) - 26.0);
            double[] innerCandidates = [defaultInner, Math.Min(maxRow, rootW)];
            foreach (double inner in innerCandidates)
            {
                for (int candCount = 0; candCount <= 10; candCount++)
                {
                    var layout = BilibiliComparisonLayout.ComputeRowLayout(rootW, inner, candCount);
                    double total = BilibiliComparisonLayout.ComputeTotalRowWidth(layout);
                    bool valid = layout.VisibleSlots is >= 1 and <= 4
                        && layout.SourceWidth >= 0 && layout.SourceHeight >= 0
                        && layout.SquareSide >= 0 && layout.MetricWidth >= 0
                        && total <= inner + 0.0001;
                    if (!valid && firstViolation is null)
                        firstViolation = $"root={rootW}, inner={inner:0.#}, cands={candCount}, slots={layout.VisibleSlots}, src={layout.SourceWidth}, sq={layout.SquareSide}, metric={layout.MetricWidth}, total={total:0.#}";
                }
            }
        }
        check(firstViolation is null,
            firstViolation is null
                ? $"ComparisonLayout invariant holds across {sweepWidths.Length} widths (320..3840) x 0..10 candidates: totalWidth <= availableWidth"
                : $"ComparisonLayout invariant VIOLATED: {firstViolation}");

        // Static anti-regression guards against LayoutCycleException feedback loops
        var repoDir = new DirectoryInfo(AppContext.BaseDirectory);
        while (repoDir is not null && !File.Exists(Path.Combine(repoDir.FullName, "WallArchivist", "Views", "BilibiliHarvestWindow.Comparison.cs")))
            repoDir = repoDir.Parent;
        check(repoDir is not null, "Locate repo root for Bilibili layout cycle guards");
        if (repoDir is not null)
        {
            string compSrc = File.ReadAllText(Path.Combine(repoDir.FullName, "WallArchivist", "Views", "BilibiliHarvestWindow.Comparison.cs"));
            string winSrc = File.ReadAllText(Path.Combine(repoDir.FullName, "WallArchivist", "Views", "BilibiliHarvestWindow.xaml.cs"));
            string cardsSrc = File.ReadAllText(Path.Combine(repoDir.FullName, "WallArchivist", "Views", "BilibiliHarvestWindow.Cards.cs"));
            string inspSrc = File.ReadAllText(Path.Combine(repoDir.FullName, "WallArchivist", "Views", "BilibiliHarvestWindow.Inspector.cs"));
            check(!compSrc.Contains("body.SizeChanged +=", StringComparison.Ordinal)
                && !compSrc.Contains("layout.SquareSide + 4", StringComparison.Ordinal)
                && compSrc.Contains("new Grid { ColumnSpacing = 0 }", StringComparison.Ordinal)
                && winSrc.Contains("ScheduleRowLayoutSync()", StringComparison.Ordinal)
                && winSrc.Contains("Interlocked.Exchange(ref _rowLayoutSyncQueued, 1)", StringComparison.Ordinal)
                && winSrc.Contains("CardsScrollViewer.SizeChanged -= OnCardsScrollViewerSizeChanged", StringComparison.Ordinal)
                && cardsSrc.Contains("CardsScrollViewer.SizeChanged += OnCardsScrollViewerSizeChanged", StringComparison.Ordinal)
                && inspSrc.Contains("Math.Abs(frame.Width - targetWidth) < 2.0", StringComparison.Ordinal),
                "BilibiliHarvestWindow eliminates body.SizeChanged feedback loop, uses zero-phantom-gap columns, coalesces viewport resize via DispatcherQueue, and guards Inspector zoom.SizeChanged");
        }

        // Explicit DecodeTarget fixes 9/16 square decode bug & decouples HD from >512px
        var sqTarget = BilibiliComparisonLayout.ResolveWorkshopListDecodeTarget(224, 2.0);
        var (sw, sh) = BilibiliComparisonLayout.ComputeScaledSize(512, 512, sqTarget);
        check(sqTarget.PixelWidth == 512 && sqTarget.PixelHeight == 512 && sw == 512 && sh == 512 && !sqTarget.UsesFullResolutionAsset,
            $"512x512 square decodes to 512x512 (got {sw}x{sh})");

        var biliList = BilibiliComparisonLayout.ResolveBiliListDecodeTarget(336, 1.0);
        var (bw, bh) = BilibiliComparisonLayout.ComputeScaledSize(1280, 720, biliList);
        check(bw == 640 && bh == 360 && !biliList.UsesFullResolutionAsset,
            $"16:9 Bilibili cover decodes cleanly to 640x360 without triggering full-res download (got {bw}x{bh})");

        string disp640 = BilibiliApiClient.BuildDisplayBiliCoverUrl("https://i0.hdslb.com/bfs/archive/abc.jpg", new Uri("https://i0.hdslb.com/bfs/archive/abc.jpg"), 640, 360);
        string compact320 = BilibiliApiClient.BuildCompactBiliCoverUrl("https://i0.hdslb.com/bfs/archive/abc.jpg", new Uri("https://i0.hdslb.com/bfs/archive/abc.jpg"));
        check(disp640.EndsWith("@640w_360h.webp", StringComparison.Ordinal) && compact320.EndsWith("@320w_180h.webp", StringComparison.Ordinal),
            "BilibiliApiClient keeps @320w_180h.webp for scan and adds @640w_360h.webp for list display");
    }

    private static void RunPreviewSchedulerAndVoteBudgetChecks(Action<bool, string> check)
    {
        check(BilibiliPreviewScheduler.ClassifyPriority(true, true, 2) == PreviewPriority.VisibleEligible
            && BilibiliPreviewScheduler.ClassifyPriority(true, false, 2) == PreviewPriority.VisibleExcluded
            && BilibiliPreviewScheduler.ClassifyPriority(true, false, 0) == PreviewPriority.VisibleEligible
            && BilibiliPreviewScheduler.ClassifyPriority(false, true, 2) == PreviewPriority.Prefetch,
            "3-tier preview scheduler promotes all-excluded rows immediately and delays mixed excluded items");

        var budget = new BilibiliVoteHydrationBudget(batchLimit: 20, sessionLimit: 100);
        var ids1 = Enumerable.Range(1, 30).Select(i => (ulong)i).ToArray();
        var b1 = budget.DequeueBatch(ids1);
        check(b1.Length == 20 && budget.RemainingBudget == 80, "VoteHydrationBudget caps batch to 20");
        // Duplicate IDs skipped
        var bDup = budget.DequeueBatch(ids1.Take(20));
        check(bDup.Length == 0 && budget.RemainingBudget == 80, "VoteHydrationBudget deduplicates already-attempted IDs");
        for (int k = 0; k < 5; k++)
            _ = budget.DequeueBatch(Enumerable.Range(100 + k * 25, 25).Select(i => (ulong)i));
        check(budget.AttemptedCount == 100 && budget.RemainingBudget == 0
            && budget.DequeueBatch([9999UL]).Length == 0,
            "VoteHydrationBudget caps session lifetime to 100 IDs");
        budget.Reset();
        budget.MarkSteamUnavailable();
        check(budget.DequeueBatch([1UL, 2UL]).Length == 0, "VoteHydrationBudget halts immediately when Steam is unavailable");
    }

    private static void RunCheckpointV3AndSupplementChecks(Action<bool, string> check)
    {
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-bili-cpv3-");
        try
        {
            var store = new BilibiliHarvestCheckpointStore(tempDir.FullName);

            // Legacy V2 with 2 non-compilation items having exactly 3 candidates -> SuspectedLegacyThree
            var threeA = MakeHarvestItem("BV1t1", BilibiliHarvestBucket.HighConfidence,
                [MakeRanked(MakeWs(1, "scene", 10_000_000), 0.9f), MakeRanked(MakeWs(2, "scene", 10_000_000), 0.8f), MakeRanked(MakeWs(3, "scene", 10_000_000), 0.7f)]);
            var threeB = MakeHarvestItem("BV1t2", BilibiliHarvestBucket.NeedsReview,
                [MakeRanked(MakeWs(4, "scene", 10_000_000), 0.8f), MakeRanked(MakeWs(5, "scene", 10_000_000), 0.75f), MakeRanked(MakeWs(6, "scene", 10_000_000), 0.72f)]);
            var v2Suspect = new BilibiliHarvestCheckpoint(
                Version: 2, AccountMid: 123, Mode: BilibiliCheckpointMode.BuiltIn, DateTimeOffset.UtcNow, true, 2, 2,
                new BilibiliCheckpointSources(true, [], []), new BilibiliCheckpointFilterState(null, null, 0, true),
                BilibiliTabKey.HighConfidence, [], [BilibiliHarvestCheckpointStore.ToSnapshot(threeA), BilibiliHarvestCheckpointStore.ToSnapshot(threeB)]);
            check(BilibiliHarvestCheckpointStore.DetectLegacyThreeCandidateState(v2Suspect) == LegacyCandidateHintKind.SuspectedLegacyThree,
                "DetectLegacyThreeCandidateState flags legacy V2 all-3 snapshot as SuspectedLegacyThree");

            var freshV3 = v2Suspect with { Version = 3, CandidatePoolLimitAtScan = 10 };
            check(BilibiliHarvestCheckpointStore.DetectLegacyThreeCandidateState(freshV3) == LegacyCandidateHintKind.None,
                "Fresh V3 scan with CandidatePoolLimitAtScan=10 never falsely flags 3-result queries");

            // ManualSoftOverrides round-trip in V3 checkpoint
            threeA.SelectionIntent = CandidateSelectionIntent.ManualPick;
            threeA.ManualWorkshopId = 3;
            threeA.SelectedWorkshopIds.Add(3);
            threeA.ShouldSubscribe = true;
            threeA.ManualSoftOverrides[3] = [CandidateExclusionReasonKind.BelowMinVisual];
            var saveCp = freshV3 with { AnalyzedItems = [BilibiliHarvestCheckpointStore.ToSnapshot(threeA)] };
            store.Save(saveCp);
            var loaded = store.LoadForAccount(123);
            var restored = BilibiliHarvestCheckpointStore.FromSnapshot(loaded!.AnalyzedItems[0]);
            check(loaded.Version == 3
                && loaded.CandidatePoolLimitAtScan == 10
                && restored.ManualSoftOverrides.TryGetValue(3, out var ov)
                && ov.SequenceEqual([CandidateExclusionReasonKind.BelowMinVisual]),
                "Checkpoint V3 round-trips CandidatePoolLimitAtScan and ManualSoftOverrides");

            // SupplementCandidatesAsync expands 3 -> up to 10 with ZERO Bilibili calls while preserving manual pick & cleanup intent!
            var extraResults = Enumerable.Range(10, 8)
                .Select(i => MakeWs((ulong)i, "scene", 10_000_000 + i * 1000L, subs: 500) with { Title = "Test Wallpaper " + i })
                .ToArray();
            var biliStub = new ZeroCallBilibiliStub();
            var gwStub = new SupplementGatewayStub(extraResults);
            using var coord = new BilibiliHarvestCoordinator(biliStub, gwStub);
            coord.RestoreFromCheckpoint(loaded);
            var target = coord.Items[0];
            target.CleanedInSession = false;
            target.CleanupUserTouched = true;
            target.CleanupIntent = CleanupIntent.ExplicitRemoval;
            target.ShouldCleanup = true;
            target.CleanedInSession = false;
            target.CleanedInSession = false;
            var (updated, added) = coord.SupplementCandidatesAsync(new BilibiliHarvestOptions(IsDryRun: true), null, null, CancellationToken.None).GetAwaiter().GetResult();
            check(updated == 1 && added == 7 && target.Candidates.Count == 10
                && biliStub.CallCount == 0
                && target.SelectionIntent == CandidateSelectionIntent.ManualPick
                && target.ManualWorkshopId == 3
                && target.ManualSoftOverrides.ContainsKey(3)
                && target.CleanupIntent == CleanupIntent.ExplicitRemoval
                && target.ShouldCleanup,
                $"SupplementCandidatesAsync expands 3->10 (added={added}) with 0 Bilibili API calls and preserves manual pick/override/cleanup");
        }
        finally
        {
            if (tempDir.Exists) tempDir.Delete(recursive: true);
        }
    }

    private static WorkshopRemoteItem MakeWs(
        ulong id,
        string type,
        long sizeBytes,
        ulong subs = 100,
        uint votesUp = 0,
        uint votesDown = 0,
        bool? hasVotes = null) =>
        new(
            Id: id,
            Title: $"Test Wallpaper {id}",
            CleanDescription: "",
            OwnerSteamId: 76561198900000001UL,
            CreatedUnix: 1700000000u,
            UpdatedUnix: 1700000000u,
            FileSizeBytes: sizeBytes,
            VotesUp: votesUp,
            VotesDown: votesDown,
            Score: votesUp + votesDown > 0 ? votesUp / (float)(votesUp + votesDown) : 0f,
            Subscriptions: subs,
            Favorites: 10,
            Tags: [type, "3840 x 2160", "Everyone"],
            PreviewUrl: $"https://images.steamusercontent.com/{id}",
            Rating: WallpaperContentRating.Everyone,
            WallpaperType: type,
            Resolution: "3840 x 2160",
            SourceHint: null,
            IsSubscribedOnSteam: false,
            IsInstalledOnSteam: false)
        {
            HasSubscriptionCount = true,
            HasFavoriteCount = true,
            HasVoteCounts = hasVotes
        };

    private static RankedCandidateResult MakeRanked(
        WorkshopRemoteItem ws,
        float? visual,
        bool isExact = false,
        bool hasConflict = false) =>
        new(ws, 0.8f, 0.8f, visual, isExact, hasConflict, visual >= 0.7f, ScreenshotMatchConfidence.High, "");

    private static BilibiliHarvestItem MakeHarvestItem(string key, BilibiliHarvestBucket bucket, RankedCandidateResult[] cands) =>
        new()
        {
            Key = key,
            Video = new BilibiliVideoItem(1, key, "Test Wallpaper", "", "", null, [], "单机游戏", "Author", 10001, 30, BilibiliSourceKind.WatchLater, "稍后再看", null),
            SourceClassification = BilibiliVideoClassification.GenuineSingleWallpaper,
            Bucket = bucket,
            MatchedTier = BilibiliMatchTier.Tier2CleanedTitle,
            CleanedTitle = new("Test Wallpaper", "Test Wallpaper", [], []),
            Candidates = cands
        };

    private static BilibiliHarvestCoordinator CreateMockCoordinator(IReadOnlyList<BilibiliHarvestItem> items)
    {
        var bili = new ZeroCallBilibiliStub();
        var gw = new SupplementGatewayStub([]);
        return ReferencePreservingCoordinator(bili, gw, items);
    }

    private static BilibiliHarvestCoordinator ReferencePreservingCoordinator(
        IBilibiliApiClient bili,
        IWorkshopSearchGateway gw,
        IReadOnlyList<BilibiliHarvestItem> items)
    {
        var c = new BilibiliHarvestCoordinator(bili, gw);
        var field = typeof(BilibiliHarvestCoordinator).GetField("_items", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var list = (List<BilibiliHarvestItem>)field.GetValue(c)!;
        list.AddRange(items);
        return c;
    }

    private sealed class ZeroCallBilibiliStub : IBilibiliApiClient
    {
        public int CallCount;
        public bool HasSavedSession => false;
        public bool IsLoggedIn => false;
        public Task<BilibiliQrGenerateResult> GenerateQrCodeAsync(CancellationToken ct) { CallCount++; throw new InvalidOperationException(); }
        public Task<BilibiliQrPollResult> PollQrCodeAsync(string qrcodeKey, CancellationToken ct) { CallCount++; throw new InvalidOperationException(); }
        public Task<BilibiliAccountInfo> GetAccountInfoAsync(CancellationToken ct) { CallCount++; throw new InvalidOperationException(); }
        public Task<IReadOnlyList<BilibiliFavoriteFolder>> GetFavoriteFoldersAsync(long mid, CancellationToken ct) { CallCount++; throw new InvalidOperationException(); }
        public Task<IReadOnlyList<BilibiliVideoItem>> GetWatchLaterAsync(CancellationToken ct) { CallCount++; throw new InvalidOperationException(); }
        public Task<BilibiliFavoritePage> GetFavoriteFolderItemsAsync(long mediaId, int page, int pageSize, CancellationToken ct) { CallCount++; throw new InvalidOperationException(); }
        public Task<BilibiliVideoDetail?> GetVideoDetailAsync(string bvid, CancellationToken ct) { CallCount++; throw new InvalidOperationException(); }
        public Task<string?> GetPinnedCommentTextAsync(long aid, CancellationToken ct) { CallCount++; throw new InvalidOperationException(); }
        public Task<byte[]?> DownloadCoverBytesAsync(string coverUrl, CancellationToken ct) { CallCount++; return Task.FromResult<byte[]?>(null); }
        public Task<BilibiliCleanupResult> RemoveFromWatchLaterAsync(long aid, CancellationToken ct) { CallCount++; throw new InvalidOperationException(); }
        public Task<BilibiliCleanupResult> RemoveFromFavoriteFolderAsync(long aid, long mediaId, CancellationToken ct) { CallCount++; throw new InvalidOperationException(); }
        public void Logout() { }
    }

    private sealed class SupplementGatewayStub(WorkshopRemoteItem[] searchHits) : IWorkshopSearchGateway
    {
        public Task<WorkshopSearchPage> SearchAsync(string query, WorkshopSearchSort sort, string? requiredTypeTag, WallpaperRatingFilter ratingFilter, uint page, CancellationToken ct) =>
            Task.FromResult(new WorkshopSearchPage(searchHits, (uint)searchHits.Length, page));
        public Task<WorkshopDetailsLookupResult> QueryByIdsAsync(IReadOnlyList<ulong> ids, bool expandCollections, IProgress<string>? progress, CancellationToken ct) =>
            Task.FromResult(new WorkshopDetailsLookupResult([], [], 0));
        public Task<byte[]?> DownloadPreviewBytesAsync(string previewUrl, CancellationToken ct) => Task.FromResult<byte[]?>(null);
        public Task<DecodedImageBuffer?> DecodeImageBytesAsync(byte[] encodedBytes, CancellationToken ct) => Task.FromResult<DecodedImageBuffer?>(null);
        public bool IsLocallyInstalled(ulong workshopId) => false;
        public string? GetCachedAuthorName(ulong ownerSteamId) => null;
        public Task<WorkshopSubscribeResult> SubscribeAsync(IReadOnlyList<ulong> ids, bool expandCollections, bool triggerDownload, IProgress<int>? progress, CancellationToken ct) =>
            throw new InvalidOperationException();
    }
}
