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
    }
}
