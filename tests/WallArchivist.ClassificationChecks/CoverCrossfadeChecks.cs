using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class CoverCrossfadeChecks
{
    public static void Run(Action<bool, string> check)
    {
        // 1. Initial mount snaps onto Primary and clears Secondary (zero double-RAM at rest).
        var sm = new CoverCrossfadeStateMachine();
        var mount = sm.BindItem("folder:Work:genshin", @"C:\covers\a.jpg", hasSource: true);
        check(mount.Kind == CoverTransitionKind.SnapReset
            && mount.TargetLayer == CoverLayerSlot.Primary
            && mount.ClearLayer == CoverLayerSlot.Secondary
            && sm.ActiveLayer == CoverLayerSlot.Primary
            && sm.IsSameDisplayed("folder:Work:genshin", @"C:\covers\a.jpg"),
            "Initial mount snaps onto Primary and clears Secondary");

        // 2. Re-binding the exact same folder and cover is a no-op (prevents redundant blank/reload).
        var rebound = sm.BindItem("folder:Work:genshin", @"C:\covers\a.jpg", hasSource: true);
        check(rebound.Kind == CoverTransitionKind.None && rebound.PreserveCurrent,
            "Re-binding identical folder and cover preserves live frame");

        // 3. Same-item rotation stages on Secondary while Primary stays active until ImageOpened.
        var stage = sm.RequestRotation("folder:Work:genshin", @"C:\covers\b.jpg",
            animationsEnabled: true, alreadyDecoded: false);
        check(stage.Kind == CoverTransitionKind.StagePending
            && stage.TargetLayer == CoverLayerSlot.Secondary
            && stage.PreserveCurrent
            && sm.ActiveLayer == CoverLayerSlot.Primary
            && sm.ActiveCoverKey == @"C:\covers\a.jpg"
            && !sm.IsAnimating
            && sm.PendingGeneration == stage.Generation,
            "Same-item rotation stages un-decoded incoming cover on standby without replacing active cover");

        // 4. Stale / out-of-order ImageOpened and completion are ignored.
        var staleOpen = sm.NotifyStandbyOpened(stage.Generation - 1);
        check(staleOpen.Kind == CoverTransitionKind.None && !sm.IsAnimating,
            "Stale ImageOpened from earlier generation is ignored");

        var start = sm.NotifyStandbyOpened(stage.Generation);
        check(start.Kind == CoverTransitionKind.StartCrossfade
            && start.TargetLayer == CoverLayerSlot.Secondary
            && sm.IsAnimating,
            "Matching ImageOpened starts crossfade on standby layer");

        var staleDone = sm.NotifyCrossfadeCompleted(stage.Generation + 99);
        check(staleDone.Kind == CoverTransitionKind.None && sm.IsAnimating,
            "Stale crossfade completion does not flip active layer");

        // 5. Completing crossfade flips active layer to Secondary and clears Primary (zero double-RAM at rest).
        var done = sm.NotifyCrossfadeCompleted(stage.Generation);
        check(done.Kind == CoverTransitionKind.CompleteCrossfade
            && done.TargetLayer == CoverLayerSlot.Secondary
            && done.ClearLayer == CoverLayerSlot.Primary
            && sm.ActiveLayer == CoverLayerSlot.Secondary
            && sm.ActiveCoverKey == @"C:\covers\b.jpg"
            && sm.PendingGeneration == 0
            && !sm.IsAnimating,
            "Completing crossfade flips active layer and clears old layer");

        // 6. Second rotation ping-pongs back onto Primary (zero Source re-assignment after decode).
        var alreadyDecodedStart = sm.RequestRotation("folder:Work:genshin", @"C:\covers\c.png",
            animationsEnabled: true, alreadyDecoded: true);
        check(alreadyDecodedStart.Kind == CoverTransitionKind.StartCrossfade
            && alreadyDecodedStart.TargetLayer == CoverLayerSlot.Primary
            && sm.IsAnimating,
            "Already-decoded rotation starts crossfade directly on opposite ping-pong layer");

        var done2 = sm.NotifyCrossfadeCompleted(alreadyDecodedStart.Generation);
        check(done2.Kind == CoverTransitionKind.CompleteCrossfade
            && done2.TargetLayer == CoverLayerSlot.Primary
            && done2.ClearLayer == CoverLayerSlot.Secondary
            && sm.ActiveLayer == CoverLayerSlot.Primary,
            "Second crossfade completes cleanly back to Primary and clears Secondary");

        // 7. Decode failure preserves currently displayed cover and clears failed standby layer.
        var failing = sm.RequestRotation("folder:Work:genshin", @"C:\covers\broken.jpg",
            animationsEnabled: true, alreadyDecoded: false);
        var staleFail = sm.NotifyStandbyFailed(failing.Generation - 1);
        check(staleFail.Kind == CoverTransitionKind.None && staleFail.ClearLayer is null
            && sm.PendingGeneration == failing.Generation,
            "Stale ImageFailed does not cancel active pending load");

        var fail = sm.NotifyStandbyFailed(failing.Generation);
        check(fail.Kind == CoverTransitionKind.None
            && fail.ClearLayer == CoverLayerSlot.Secondary
            && fail.PreserveCurrent
            && sm.ActiveCoverKey == @"C:\covers\c.png"
            && sm.HasDisplayedCover
            && sm.PendingGeneration == 0
            && !sm.IsAnimating,
            "ImageFailed preserves current cover and clears failed standby slot");

        // 8. Different-item container recycle snaps cleanly and never crossfades Folder A -> Folder B.
        var pendingOnA = sm.RequestRotation("folder:Work:genshin", @"C:\covers\d.jpg",
            animationsEnabled: true, alreadyDecoded: false);
        var wrongItemRotate = sm.RequestRotation("folder:Work:starrail", @"C:\covers\sr1.jpg",
            animationsEnabled: true, alreadyDecoded: true);
        check(wrongItemRotate.Kind == CoverTransitionKind.None,
            "RequestRotation rejects crossfade when item identity does not match bound folder");

        var recycle = sm.BindItem("folder:Work:starrail", @"C:\covers\sr1.jpg", hasSource: true);
        check(recycle.Kind == CoverTransitionKind.SnapReset
            && recycle.TargetLayer == CoverLayerSlot.Primary
            && recycle.ClearLayer == CoverLayerSlot.Secondary
            && sm.ActiveCoverKey == @"C:\covers\sr1.jpg"
            && sm.PendingGeneration == 0
            && !sm.IsAnimating,
            "Container recycle to different folder snaps cleanly and cancels prior pending crossfade");

        var lateOpenFromA = sm.NotifyStandbyOpened(pendingOnA.Generation);
        check(lateOpenFromA.Kind == CoverTransitionKind.None && sm.ActiveCoverKey == @"C:\covers\sr1.jpg",
            "Late ImageOpened from pre-recycle folder is ignored");

        // 9. Animations disabled -> instant swap with zero blank frame and cleared standby.
        var instant = sm.RequestRotation("folder:Work:starrail", @"C:\covers\sr2.jpg",
            animationsEnabled: false, alreadyDecoded: false);
        check(instant.Kind == CoverTransitionKind.InstantSwap
            && instant.TargetLayer == CoverLayerSlot.Primary
            && instant.ClearLayer == CoverLayerSlot.Secondary
            && sm.ActiveCoverKey == @"C:\covers\sr2.jpg"
            && sm.HasDisplayedCover
            && !sm.IsAnimating,
            "Disabled animations trigger instant swap with cleared standby and no blank state");

        // 10. CancelPending returns standby layer when active/staging and ignores subsequent callbacks.
        var toCancel = sm.RequestRotation("folder:Work:starrail", @"C:\covers\sr3.jpg",
            animationsEnabled: true, alreadyDecoded: false);
        var cleared = sm.CancelPending();
        check(cleared == CoverLayerSlot.Secondary
            && sm.NotifyStandbyOpened(toCancel.Generation).Kind == CoverTransitionKind.None
            && sm.CancelPending() is null,
            "CancelPending returns active standby slot once and invalidates in-flight decode");

        // 11. Stagger scheduler spreads 15 visible folders to 1 folder per tick without sweeping lockstep.
        var plan15 = CoverRotationScheduler.ComputeTickPlan(intervalSeconds: 12, visibleRotatingCount: 15);
        check(plan15.IntervalMs == 800 && plan15.BatchCount == 15 && plan15.CardsPerTick == 1,
            "15 visible folders with 12s interval rotate 1 folder every 800ms");

        var visited = Enumerable.Range(0, plan15.BatchCount)
            .Select(i => CoverRotationScheduler.PermuteSlot(i, plan15.BatchCount))
            .ToArray();
        check(visited.Distinct().Count() == plan15.BatchCount
            && visited.All(s => s >= 0 && s < plan15.BatchCount)
            && !(visited[0] == 0 && visited[1] == 1 && visited[2] == 2),
            "Coprime-strided permutation visits every visible folder once per cycle in non-sequential order");

        var planDense = CoverRotationScheduler.ComputeTickPlan(intervalSeconds: 5, visibleRotatingCount: 40);
        check(planDense.IntervalMs >= CoverRotationScheduler.DefaultMinIntervalMs
            && planDense.CardsPerTick > 1
            && planDense.CardsPerTick * planDense.BatchCount >= 40,
            "Dense grid clamps minimum tick interval and covers all visible folders");

        var stagger0 = CoverRotationScheduler.ComputeMicroStaggerMs(0, 4);
        var staggerLast = CoverRotationScheduler.ComputeMicroStaggerMs(3, 4);
        check(stagger0 == 0 && staggerLast == 240
            && CoverRotationScheduler.ComputeMicroStaggerMs(1, 4) > stagger0
            && CoverRotationScheduler.ComputeMicroStaggerMs(2, 4) < staggerLast,
            "Micro-stagger spreads multi-card ticks monotonically inside spread window");

        // 12. Same cover key rotation is ignored cleanly (case-insensitive on Windows paths).
        var duplicate = sm.RequestRotation("folder:Work:starrail", @"c:\covers\SR2.JPG",
            animationsEnabled: true, alreadyDecoded: true);
        check(duplicate.Kind == CoverTransitionKind.None,
            "RequestRotation ignores cover matching the currently displayed path");

        // 13. Same-item rebind mid-crossfade (e.g. ItemsSource refresh) resets IsAnimating cleanly (Wave B5 P1-1).
        var midAnim = sm.RequestRotation("folder:Work:starrail", @"C:\covers\sr4.jpg",
            animationsEnabled: true, alreadyDecoded: true);
        check(midAnim.Kind == CoverTransitionKind.StartCrossfade && sm.IsAnimating && sm.PendingGeneration == midAnim.Generation,
            "Rotation enters animating state before simulated ItemsSource refresh");

        var rebindMidAnim = sm.BindItem("folder:Work:starrail", @"C:\covers\sr2.jpg", hasSource: true);
        check(rebindMidAnim.Kind == CoverTransitionKind.None
            && rebindMidAnim.PreserveCurrent
            && rebindMidAnim.ClearLayer == CoverLayerSlot.Secondary
            && !sm.IsAnimating
            && sm.PendingGeneration == 0
            && sm.NotifyCrossfadeCompleted(midAnim.Generation).Kind == CoverTransitionKind.None,
            "Re-binding same folder and active cover mid-crossfade clears standby and resets IsAnimating");

        var midStage = sm.RequestRotation("folder:Work:starrail", @"C:\covers\sr5.jpg",
            animationsEnabled: true, alreadyDecoded: false);
        var rebindMidStage = sm.BindItem("folder:Work:starrail", @"C:\covers\sr2.jpg", hasSource: true);
        check(rebindMidStage.Kind == CoverTransitionKind.None
            && rebindMidStage.ClearLayer == CoverLayerSlot.Secondary
            && sm.PendingGeneration == 0
            && sm.NotifyStandbyOpened(midStage.Generation).Kind == CoverTransitionKind.None,
            "Re-binding same folder and active cover mid-staging cancels pending decode cleanly");

        // 14. Unbinding / pausing clears state cleanly.
        var paused = sm.BindItem("folder:Work:starrail", null, hasSource: false);
        check(paused.Kind == CoverTransitionKind.SnapReset
            && paused.ClearLayer == CoverLayerSlot.Secondary
            && !sm.HasDisplayedCover
            && sm.ActiveCoverKey is null,
            "Clearing/pausing active item resets both layers cleanly");

        // 15. Wave / Sequential / Checkerboard / Random grid-coordinate scheduler checks (4 cols x 3 rows).
        int[] grid4x3 = Enumerable.Range(0, 12).ToArray();
        check(CoverRotationScheduler.ComputeWaveSweepMs(5) == 2000
            && CoverRotationScheduler.ComputeWaveSweepMs(12) == 4800
            && CoverRotationScheduler.ComputeWaveSweepMs(15) == 6000
            && CoverRotationScheduler.ComputeWaveSweepMs(30) == 6000
            && CoverRotationScheduler.ComputeWaveSweepMs(120) == 6000,
            "Wave sweep duration equals min(interval * 40%, 6000ms)");

        var rowWave = CoverRotationScheduler.ComputeCycleDelays(grid4x3, columns: 4, CoverRotationPattern.RowWave, intervalSeconds: 12);
        check(rowWave.Length == 12
            && rowWave.Where(x => x.Row == 0).All(x => x.WaveOrder == 0 && x.DelayMs == 0)
            && rowWave.Where(x => x.Row == 1).All(x => x.WaveOrder == 1 && x.DelayMs == 2400)
            && rowWave.Where(x => x.Row == 2).All(x => x.WaveOrder == 2 && x.DelayMs == 4800),
            "RowWave groups by real GridView row and spans 4800ms for 12s interval");

        var rowWaveCap = CoverRotationScheduler.ComputeCycleDelays(grid4x3, columns: 4, CoverRotationPattern.RowWave, intervalSeconds: 30);
        check(rowWaveCap.Max(x => x.DelayMs) == 6000 && rowWaveCap.Where(x => x.Row == 1).All(x => x.DelayMs == 3000),
            "RowWave caps total sweep at 6000ms for 30s interval");

        var colWave = CoverRotationScheduler.ComputeCycleDelays(grid4x3, columns: 4, CoverRotationPattern.ColumnWave, intervalSeconds: 12);
        check(colWave.Where(x => x.Column == 0).All(x => x.WaveOrder == 0 && x.DelayMs == 0)
            && colWave.Where(x => x.Column == 1).All(x => x.WaveOrder == 1 && x.DelayMs == 1600)
            && colWave.Where(x => x.Column == 2).All(x => x.WaveOrder == 2 && x.DelayMs == 3200)
            && colWave.Where(x => x.Column == 3).All(x => x.WaveOrder == 3 && x.DelayMs == 4800),
            "ColumnWave groups by real GridView column and spreads evenly over sweep");

        var diagWave = CoverRotationScheduler.ComputeCycleDelays(grid4x3, columns: 4, CoverRotationPattern.DiagonalWave, intervalSeconds: 12);
        check(diagWave.All(x => x.WaveOrder == x.Row + x.Column)
            && diagWave.Min(x => x.DelayMs) == 0
            && diagWave.Max(x => x.DelayMs) == 4800
            && diagWave.GroupBy(x => x.WaveOrder).All(g => g.Select(x => x.DelayMs).Distinct().Count() == 1)
            && diagWave.GroupBy(x => x.WaveOrder).OrderBy(g => g.Key).Select(g => g.First().DelayMs)
                .Zip(diagWave.GroupBy(x => x.WaveOrder).OrderBy(g => g.Key).Skip(1).Select(g => g.First().DelayMs), (a, b) => a < b).All(x => x),
            "DiagonalWave orders strictly along row + col anti-diagonals within sweep");

        var seq4 = CoverRotationScheduler.ComputeCycleDelays([10, 2, 7, 0], columns: 4, CoverRotationPattern.Sequential, intervalSeconds: 12);
        check(seq4.Select(x => x.GridIndex).SequenceEqual([0, 2, 7, 10])
            && seq4.Select(x => x.DelayMs).SequenceEqual([0, 3000, 6000, 9000]),
            "Sequential sorts unsorted visible indices in real grid order with step = interval / count");

        var seq12 = CoverRotationScheduler.ComputeCycleDelays(grid4x3, columns: 4, CoverRotationPattern.Sequential, intervalSeconds: 12);
        check(seq12.Select(x => x.DelayMs).SequenceEqual(Enumerable.Range(0, 12).Select(i => i * 1000)),
            "Sequential fires 12 visible folders at exact 1000ms steps over 12s cycle");

        var checker = CoverRotationScheduler.ComputeCycleDelays(grid4x3, columns: 4, CoverRotationPattern.Checkerboard, intervalSeconds: 12);
        check(checker.Where(x => (x.Row + x.Column) % 2 == 0).All(x => x.WaveOrder == 0 && x.DelayMs == 0)
            && checker.Where(x => (x.Row + x.Column) % 2 == 1).All(x => x.WaveOrder == 1 && x.DelayMs == 6000),
            "Checkerboard splits by (row + col) % 2 with exact half-cycle offset");

        var randomDelays = CoverRotationScheduler.ComputeCycleDelays(grid4x3, columns: 4, CoverRotationPattern.Random, intervalSeconds: 12);
        check(randomDelays.Length == 12
            && randomDelays.All(x => x.DelayMs >= 0 && x.DelayMs < 12000)
            && randomDelays.Select(x => x.WaveOrder).Distinct().Count() == 12
            && !randomDelays.Select(x => x.WaveOrder).SequenceEqual(Enumerable.Range(0, 12)),
            "Random assigns every card a distinct non-sequential slot inside interval");

        // 16. Scrolled viewport normalization & edge cases.
        int[] scrolled = Enumerable.Range(16, 12).ToArray();
        var scrolledWave = CoverRotationScheduler.ComputeCycleDelays(scrolled, columns: 4, CoverRotationPattern.RowWave, intervalSeconds: 12);
        check(scrolledWave.Where(x => x.Row == 4).All(x => x.WaveOrder == 0 && x.DelayMs == 0)
            && scrolledWave.Where(x => x.Row == 6).All(x => x.WaveOrder == 2 && x.DelayMs == 4800),
            "Scrolled non-zero starting row normalizes first visible wave to 0ms");

        check(CoverRotationScheduler.ComputeCycleDelays([], columns: 4, CoverRotationPattern.RowWave, 12).Length == 0
            && CoverRotationScheduler.ComputeCycleDelays([5], columns: 0, CoverRotationPattern.DiagonalWave, 12) is [{ Row: 5, Column: 0, WaveOrder: 0, DelayMs: 0 }]
            && CoverRotationScheduler.ComputeCycleDelays([0, 1, 2], columns: 4, CoverRotationPattern.RowWave, 12).All(x => x.DelayMs == 0)
            && CoverRotationScheduler.TransitionDurationPresetsMs.SequenceEqual([300, 500, 800, 1000, 1500]),
            "Wave scheduler handles empty, single-card, single-row, columns<=0, and exact transition presets");
    }
}
