using System.IO;
using WallArchivist.Classification;

namespace WallArchivist.ClassificationChecks;

internal static class TourStateMachineChecks
{
    public static void Run(Action<bool, string> check)
    {
        TestNormalStepProgressionAndBack(check);
        TestAutoSkipHiddenAndZeroSizedTargets(check);
        TestOnBeforeEnterRevealsTarget(check);
        TestJumpToAndSkipAndFinish(check);
        TestEmptyAndAllHiddenStepLists(check);
        TestSpotlightGeometryMath(check);
        TestCalloutMetricsAndSmartPlacement(check);
        TestNarrowShortHighDpiClampResilience(check);
        TestInteractiveTourStatePersistence(check);
    }

    private static void TestNormalStepProgressionAndBack(Action<bool, string> check)
    {
        var visited = new List<int>();
        var ended = new List<TourEndReason>();

        var steps = new[]
        {
            new TourStepEntry("folders", () => true),
            new TourStepEntry("search", () => true),
            new TourStepEntry("filters", () => true),
            new TourStepEntry("workshop", () => true),
            new TourStepEntry("appearance", () => true)
        };

        var sm = new TourStateMachine(steps);
        sm.StepChanged += (_, index) => visited.Add(index);
        sm.Ended += (_, reason) => ended.Add(reason);

        check(sm.State == TourLifecycleState.Idle && !sm.IsActive && !sm.CanGoBack && sm.StepCounterText == "0 / 5",
            "TourStateMachine starts idle with 0 / 5 counter");

        check(sm.Start() && sm.IsActive && sm.CurrentIndex == 0 && !sm.CanGoBack && !sm.IsLastStep && sm.StepCounterText == "1 / 5",
            "Start enters step 1 / 5 with CanGoBack=false");
        check(!sm.Previous(), "Previous on first step returns false and stays active");

        check(sm.Next() && sm.CurrentIndex == 1 && sm.CanGoBack && !sm.IsLastStep && sm.StepCounterText == "2 / 5",
            "Next advances to step 2 / 5 with CanGoBack=true");
        check(sm.Previous() && sm.CurrentIndex == 0 && !sm.CanGoBack && sm.StepCounterText == "1 / 5",
            "Previous returns cleanly to step 1 / 5");

        check(sm.Next() && sm.Next() && sm.Next() && sm.Next(), "Next steps sequentially through step 5");
        check(sm.CurrentIndex == 4 && sm.IsLastStep && sm.CanGoBack && sm.StepCounterText == "5 / 5",
            "Step 5 reports IsLastStep=true and counter 5 / 5");

        check(!sm.Next() && !sm.IsActive && sm.State == TourLifecycleState.Finished,
            "Next on last step completes tour cleanly");
        check(ended.SequenceEqual([TourEndReason.Completed]), "Completed reason fires exactly once");
        check(visited.SequenceEqual([0, 1, 0, 1, 2, 3, 4]), "StepChanged sequence matches exact navigation");
    }

    private static void TestAutoSkipHiddenAndZeroSizedTargets(Action<bool, string> check)
    {
        bool[] ready = [false, true, false, true, false];
        var ended = new List<TourEndReason>();

        var steps = Enumerable.Range(0, ready.Length)
            .Select(i => new TourStepEntry($"step-{i}", () => ready[i]))
            .ToArray();

        var sm = new TourStateMachine(steps);
        sm.Ended += (_, reason) => ended.Add(reason);

        // Step 0 is hidden -> Start auto-skips to step 1, CanGoBack must stay false!
        check(sm.Start() && sm.CurrentIndex == 1 && !sm.CanGoBack && sm.StepCounterText == "2 / 5",
            "Start skips hidden initial step and keeps CanGoBack=false");

        // Step 2 is hidden -> Next auto-skips to step 3
        check(sm.Next() && sm.CurrentIndex == 3 && sm.CanGoBack && sm.StepCounterText == "4 / 5",
            "Next skips hidden middle step cleanly");

        // Previous skips back over hidden step 2 directly to step 1
        check(sm.Previous() && sm.CurrentIndex == 1 && !sm.CanGoBack,
            "Previous skips hidden middle step back to last visible step");

        // Advance to step 3, then step 4 is hidden -> Next completes tour instead of stalling
        check(sm.Next() && sm.CurrentIndex == 3, "Re-advance to step 3");
        check(!sm.Next() && !sm.IsActive && sm.State == TourLifecycleState.Finished,
            "Next finishes tour when all trailing steps are hidden");
        check(ended.SequenceEqual([TourEndReason.Completed]),
            "Auto-skipping trailing hidden steps ends with Completed");
    }

    private static void TestOnBeforeEnterRevealsTarget(Action<bool, string> check)
    {
        bool sidebarOpen = false;
        int leaveCalls = 0;

        var steps = new[]
        {
            new TourStepEntry(
                "sidebar-step",
                IsTargetReady: () => sidebarOpen,
                OnBeforeEnter: () => sidebarOpen = true,
                OnAfterLeave: () => leaveCalls++),
            new TourStepEntry("second-step", IsTargetReady: () => true)
        };

        var sm = new TourStateMachine(steps);
        check(sm.Start() && sm.CurrentIndex == 0 && sidebarOpen,
            "OnBeforeEnter runs before readiness check so hidden sidebar target becomes visible");
        check(sm.Next() && sm.CurrentIndex == 1 && leaveCalls == 1,
            "OnAfterLeave runs when transitioning away from previous step");
        sm.Finish();
        check(!sm.IsActive && sm.State == TourLifecycleState.Finished,
            "Finish transitions active tour to Finished");
    }

    private static void TestJumpToAndSkipAndFinish(Action<bool, string> check)
    {
        var ended = new List<TourEndReason>();
        var steps = new[]
        {
            new TourStepEntry("s0", () => true),
            new TourStepEntry("s1", () => false),
            new TourStepEntry("s2", () => true),
            new TourStepEntry("s3", () => true)
        };

        var sm = new TourStateMachine(steps);
        sm.Ended += (_, r) => ended.Add(r);

        check(!sm.JumpTo(-1) && !sm.JumpTo(99), "Out-of-range JumpTo returns false");
        check(sm.Start() && sm.CurrentIndex == 0, "Start at s0");
        check(sm.JumpTo(1) && sm.CurrentIndex == 2 && sm.CanGoBack,
            "JumpTo hidden step auto-advances to next ready step");
        check(sm.Previous() && sm.CurrentIndex == 0,
            "Previous after JumpTo returns to origin step");

        sm.Skip();
        check(!sm.IsActive && sm.State == TourLifecycleState.Skipped && ended.SequenceEqual([TourEndReason.Skipped]),
            "Skip terminates active tour with Skipped reason");

        // Idempotent Skip/Finish after already ended
        sm.Skip();
        sm.Finish();
        check(ended.Count == 1, "Repeated Skip/Finish after end is idempotent");
    }

    private static void TestEmptyAndAllHiddenStepLists(Action<bool, string> check)
    {
        var emptyReasons = new List<TourEndReason>();
        var emptySm = new TourStateMachine([]);
        emptySm.Ended += (_, r) => emptyReasons.Add(r);

        check(!emptySm.Start() && !emptySm.IsActive && emptySm.StepCounterText == "0 / 0",
            "Empty step list never enters active state and formats 0 / 0");
        check(emptyReasons.SequenceEqual([TourEndReason.NoVisibleSteps]),
            "Empty step list reports NoVisibleSteps");
        check(!emptySm.Next() && !emptySm.Previous() && !emptySm.JumpTo(0),
            "Navigation on empty tour safely returns false");

        var hiddenReasons = new List<TourEndReason>();
        var hiddenSm = new TourStateMachine([
            new TourStepEntry("h1", () => false),
            new TourStepEntry("h2", () => false)
        ]);
        hiddenSm.Ended += (_, r) => hiddenReasons.Add(r);
        check(!hiddenSm.Start() && !hiddenSm.IsActive && hiddenReasons.SequenceEqual([TourEndReason.NoVisibleSteps]),
            "All-hidden step list finishes safely with NoVisibleSteps");
    }

    private static void TestSpotlightGeometryMath(Action<bool, string> check)
    {
        var normal = TourSpotlightMath.ComputeCutout(new TourRect(100, 50, 200, 36), 1200, 800, padding: 7, baseCornerRadius: 8);
        check(normal.IsValid && Math.Abs(normal.Rect.X - 93) < 0.01 && Math.Abs(normal.Rect.Y - 43) < 0.01
            && Math.Abs(normal.Rect.Width - 214) < 0.01 && Math.Abs(normal.Rect.Height - 50) < 0.01
            && Math.Abs(normal.CornerRadius - 15) < 0.01,
            "Spotlight cutout adds 7 DIP padding and base+pad corner radius (capped at 18)");

        var clamped = TourSpotlightMath.ComputeCutout(new TourRect(2, 2, 100, 12), 104, 16, padding: 6, baseCornerRadius: 14);
        check(clamped.IsValid && clamped.Rect.X == 0 && clamped.Rect.Y == 0
            && clamped.Rect.Right <= 104 && clamped.Rect.Bottom <= 16 && clamped.CornerRadius <= 8,
            "Spotlight cutout clamps cleanly to host bounds and half-height radius");

        var union = TourSpotlightMath.Union([new TourRect(20, 10, 180, 36), new TourRect(204, 11, 34, 34)]);
        check(union.IsValid && union.X == 20 && union.Y == 10 && Math.Abs(union.Width - 218) < 0.01 && Math.Abs(union.Height - 36) < 0.01,
            "Union combines adjacent search box and syntax button into one spotlight rect");

        check(TourSpotlightMath.AreClose(normal, new TourSpotlightCutout(new TourRect(93.2, 43.1, 214.1, 50.0), 15), 0.5),
            "AreClose suppresses sub-pixel layout jitter");
        check(!TourSpotlightMath.IntersectsHost(new TourRect(-200, 10, 180, 36), 1200, 800),
            "Off-screen collapsed pane bounds fail host intersection check");

        // Morph vs fade-cut rule: <240 DIP center distance & <2x size ratio -> morph; cross-window jump -> fade-cut
        check(TourSpotlightMath.ShouldMorphSpotlight(new TourRect(200, 100, 80, 34), new TourRect(310, 100, 96, 34)),
            "Nearby same-toolbar buttons use smooth morph");
        check(!TourSpotlightMath.ShouldMorphSpotlight(new TourRect(20, 150, 160, 37), new TourRect(1020, 20, 110, 34)),
            "Far jump from left rail to top-right button uses crisp fade-cut");
        check(!TourSpotlightMath.ShouldMorphSpotlight(new TourRect(200, 100, 40, 34), new TourRect(260, 100, 120, 34)),
            "Large >2x size ratio uses crisp fade-cut instead of awkward stretch");
    }

    private static void TestCalloutMetricsAndSmartPlacement(Action<bool, string> check)
    {
        var wide = TourSpotlightMath.ComputeCalloutMetrics(1200, isDockMode: false);
        check(!wide.IsCompact && wide.CardWidth == 336 && wide.CornerRadius == 16 && wide.MascotWidth == 46 && wide.MascotRestAngleDegrees == -9.0,
            "Wide host (>=900) uses standard 336 DIP card & 46x52 mascot at -9 deg");

        var narrow310 = TourSpotlightMath.ComputeCalloutMetrics(310, isDockMode: false);
        check(narrow310.IsCompact && narrow310.CardWidth == 284 && narrow310.CornerRadius == 13 && narrow310.MascotWidth == 32 && narrow310.MascotRestAngleDegrees == -6.0,
            "Narrow 310 DIP secondary window (WallpaperConfigWindow) fits 284 DIP compact card");

        var dock = TourSpotlightMath.ComputeCalloutMetrics(360, isDockMode: true);
        check(dock.IsCompact && dock.PreferVertical && dock.CardWidth <= 284,
            "Dock mode switches to compact vertical-preferred card");

        // Standard right placement for sidebar target
        var sidebarCutout = new TourRect(10, 140, 164, 48);
        var rightPlace = TourSpotlightMath.ComputeCalloutPlacement(sidebarCutout, 336, 175, 1200, 800, wide, TourPlacementSide.Right);
        check(rightPlace.Side == TourPlacementSide.Right && rightPlace.HasArrow && !rightPlace.IsEdgeDocked
            && rightPlace.CardRect.X >= sidebarCutout.Right + TourSpotlightMath.CardToRingGap - 0.5
            && rightPlace.MascotMode == TourMascotPlacement.PeekingTopLeft,
            "Sidebar target places callout on the right with 14 DIP gap and peeking mascot");

        // Top-right button near caption buttons: must stay below caption buttons and within right margin
        var topRightCutout = new TourRect(1040, 46, 120, 40);
        var topRightPlace = TourSpotlightMath.ComputeCalloutPlacement(topRightCutout, 336, 175, 1200, 800, wide, TourPlacementSide.Bottom);
        check(topRightPlace.Side == TourPlacementSide.Bottom && topRightPlace.HasArrow
            && topRightPlace.CardRect.Right <= 1200 - TourSpotlightMath.EdgeMargin + 0.5
            && topRightPlace.CardRect.Y >= topRightCutout.Bottom + TourSpotlightMath.CardToRingGap - 0.5,
            "Top-right target stays inside viewport bounds and clears caption buttons");

        // Mascot-arrow conflict on far-left target with Bottom placement: switches to inline 28 DIP mascot cleanly
        var farLeftTop = new TourRect(16, 120, 40, 36);
        var conflictPlace = TourSpotlightMath.ComputeCalloutPlacement(farLeftTop, 336, 175, 1200, 800, wide, TourPlacementSide.Bottom);
        check(conflictPlace.Side == TourPlacementSide.Bottom && conflictPlace.MascotMode == TourMascotPlacement.InlineHeader,
            "Bottom-placed callout on far-left target resolves mascot-arrow collision by switching to inline mascot");

        // Tiny / ultra-short window edge-dock fallback never overlaps target
        var tinyTarget = new TourRect(60, 110, 180, 40);
        var edgeDock = TourSpotlightMath.ComputeCalloutPlacement(tinyTarget, 284, 170, 310, 260, narrow310, TourPlacementSide.Auto);
        check(edgeDock.IsEdgeDocked && !edgeDock.HasArrow && edgeDock.MascotMode == TourMascotPlacement.InlineHeader
            && edgeDock.CardRect.X >= TourSpotlightMath.EdgeMargin - 0.5
            && edgeDock.CardRect.Right <= 310 - TourSpotlightMath.EdgeMargin + 0.5,
            "Ultra-tight 310x260 window degrades cleanly to edge-docked inline-mascot bar");
    }

    private static void TestNarrowShortHighDpiClampResilience(Action<bool, string> check)
    {
        // Regression for P0-2: TryEvaluateSide previously threw ArgumentException in Math.Clamp when:
        // 1) Right/Left side had hostH < cardH + 2*EdgeMargin + topOverhang (short / High-DPI / compact window)
        // 2) Bottom/Top side had hostW < cardW + 2*EdgeMargin (narrow transition / Dock resize)
        var wideMetrics = TourSpotlightMath.ComputeCalloutMetrics(1200, isDockMode: false);
        var compactMetrics = TourSpotlightMath.ComputeCalloutMetrics(310, isDockMode: false);

        // Case 1: Short window where card fits vertically WITHOUT peeking mascot overhang (200 + 24 <= 230 < 200 + 24 + 22)
        // Previously crashed in Right/Left TryEvaluateSide with minY=34 > maxY=18!
        var leftTarget = new TourRect(12, 90, 80, 36);
        var shortRight = TourSpotlightMath.ComputeCalloutPlacement(
            leftTarget, cardWidth: 300, cardHeight: 200, hostWidth: 720, hostHeight: 230,
            metrics: wideMetrics, preferredSide: TourPlacementSide.Right, allowMascot: true);
        check(shortRight.Side == TourPlacementSide.Right && !shortRight.IsEdgeDocked
            && shortRight.MascotMode == TourMascotPlacement.InlineHeader
            && shortRight.CardRect.Y >= TourSpotlightMath.EdgeMargin - 0.5
            && shortRight.CardRect.Bottom <= 230 - TourSpotlightMath.EdgeMargin + 0.5,
            "Short window (hostH between cardH+2*margin and cardH+2*margin+topOverhang) falls back to inline mascot without Math.Clamp crash");

        // Case 2: Very short High-DPI window (e.g. 150%-200% scale, hostH=180 < cardH=200 + 2*margin)
        var veryShort = TourSpotlightMath.ComputeCalloutPlacement(
            new TourRect(16, 40, 120, 36), cardWidth: 284, cardHeight: 200, hostWidth: 640, hostHeight: 180,
            metrics: compactMetrics, preferredSide: TourPlacementSide.Right, allowMascot: true);
        check(veryShort.IsEdgeDocked && double.IsFinite(veryShort.CardRect.X) && double.IsFinite(veryShort.CardRect.Y),
            "Very short High-DPI window (hostH < cardH) never throws and degrades cleanly to edge-docked placement");

        // Case 3: Ultra-narrow window during resize/transition (hostW=170 < 160 + 2*EdgeMargin=184)
        var ultraNarrow = TourSpotlightMath.ComputeCalloutPlacement(
            new TourRect(10, 40, 140, 36), cardWidth: 284, cardHeight: 170, hostWidth: 170, hostHeight: 480,
            metrics: compactMetrics, preferredSide: TourPlacementSide.Bottom, allowMascot: true);
        check(ultraNarrow.IsEdgeDocked && double.IsFinite(ultraNarrow.CardRect.X) && double.IsFinite(ultraNarrow.CardRect.Y),
            "Ultra-narrow window (hostW < minCardW + 2*EdgeMargin) never throws in Bottom/Top Math.Clamp");

        // Case 4: Left-side placement on short window with right-side target clearing caption buttons
        var rightTarget = new TourRect(560, 80, 90, 36);
        var shortLeft = TourSpotlightMath.ComputeCalloutPlacement(
            rightTarget, cardWidth: 300, cardHeight: 190, hostWidth: 720, hostHeight: 220,
            metrics: wideMetrics, preferredSide: TourPlacementSide.Left, allowMascot: true);
        check(shortLeft.Side == TourPlacementSide.Left && !shortLeft.IsEdgeDocked
            && shortLeft.MascotMode == TourMascotPlacement.InlineHeader,
            "Left-side placement on short window degrades cleanly to inline mascot without throwing");

        // Case 4b: Left-side target near top-right caption buttons on short window degrades to edge-dock without throwing
        var captionNearTarget = new TourRect(600, 80, 90, 36);
        var shortLeftCaption = TourSpotlightMath.ComputeCalloutPlacement(
            captionNearTarget, cardWidth: 300, cardHeight: 190, hostWidth: 720, hostHeight: 220,
            metrics: wideMetrics, preferredSide: TourPlacementSide.Left, allowMascot: true);
        check(shortLeftCaption.IsEdgeDocked && double.IsFinite(shortLeftCaption.CardRect.X) && double.IsFinite(shortLeftCaption.CardRect.Y),
            "Left-side placement colliding with top-right caption buttons on short window degrades cleanly without throwing");

        // Case 5: Extreme / non-finite host and card inputs never throw
        var extreme = TourSpotlightMath.ComputeCalloutPlacement(
            new TourRect(10, 10, 40, 20), cardWidth: double.NaN, cardHeight: double.PositiveInfinity,
            hostWidth: 80, hostHeight: 60, metrics: compactMetrics, preferredSide: TourPlacementSide.Auto);
        check(double.IsFinite(extreme.CardRect.X) && double.IsFinite(extreme.CardRect.Y)
            && extreme.CardRect.Width > 0 && extreme.CardRect.Height > 0,
            "Extreme and non-finite tour placement inputs never throw and return finite geometry");

        var nanCutout = TourSpotlightMath.ComputeCutout(new TourRect(10, 10, 50, 30), double.PositiveInfinity, 400);
        check(!nanCutout.IsValid, "ComputeCutout rejects infinite host dimensions cleanly");
    }

    private static void TestInteractiveTourStatePersistence(Action<bool, string> check)
    {
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-tour-state-");
        try
        {
            string profile = tempDir.FullName;
            check(!InteractiveTourState.HasSeenTour(profile, InteractiveTourState.MainWindowTourId),
                "Fresh profile reports tour unseen");
            check(!InteractiveTourState.HasSeenTour("", "main-window") && !InteractiveTourState.MarkTourSeen(profile, " "),
                "Blank profile or tourId is rejected safely");

            check(InteractiveTourState.MarkTourSeen(profile, InteractiveTourState.MainWindowTourId),
                "MarkTourSeen persists main window tour");
            check(InteractiveTourState.HasSeenTour(profile, InteractiveTourState.MainWindowTourId)
                && InteractiveTourState.HasSeenTour(profile, "MAIN-WINDOW"),
                "HasSeenTour reads persisted state case-insensitively");
            check(!InteractiveTourState.HasSeenTour(profile, "bilibili-harvest"),
                "Marking one tour does not mark unrelated secondary window tours");

            check(InteractiveTourState.MarkTourSeen(profile, "bilibili-harvest")
                && InteractiveTourState.HasSeenTour(profile, InteractiveTourState.MainWindowTourId)
                && InteractiveTourState.HasSeenTour(profile, "bilibili-harvest"),
                "Multiple distinct tours coexist in tour.state.json");

            check(InteractiveTourState.ResetTourSeen(profile, "bilibili-harvest")
                && !InteractiveTourState.HasSeenTour(profile, "bilibili-harvest")
                && InteractiveTourState.HasSeenTour(profile, InteractiveTourState.MainWindowTourId),
                "Resetting one tour leaves other tours intact");

            // Corrupt JSON resilience
            File.WriteAllText(Path.Combine(profile, InteractiveTourState.FileName), "{broken");
            check(!InteractiveTourState.HasSeenTour(profile, InteractiveTourState.MainWindowTourId),
                "Corrupt tour.state.json falls back cleanly without throwing");
            check(InteractiveTourState.MarkTourSeen(profile, "hd-export")
                && InteractiveTourState.HasSeenTour(profile, "hd-export"),
                "MarkTourSeen recovers cleanly after corrupt state file");
        }
        finally
        {
            if (tempDir.Exists) tempDir.Delete(recursive: true);
        }
    }
}
