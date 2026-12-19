using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class UxClarityChecks
{
    public static void Run(Action<bool, string> check)
    {
        TestRailHintTimingAndSweep(check);
        TestRailHintExitGraceAndWarmWindow(check);
        TestRailHintStaleTickAndDismiss(check);
        TestRailHintPlacement(check);
        TestFirstRunWelcomePolicy(check);
    }

    private static void TestRailHintTimingAndSweep(Action<bool, string> check)
    {
        var sm = new RailHintStateMachine();
        check(sm.Phase == RailHintPhase.Idle, "RailHint starts idle");

        // Cold open takes 160ms
        var t1 = sm.OnPointerEnter("folders", nowMs: 1000);
        check(t1.Command == RailHintCommandKind.Schedule && t1.DelayMs == RailHintStateMachine.ColdDelayMs && !t1.IsWarmSwap,
            "Cold pointer enter schedules 160ms");

        // Leaving before 160ms cancels cleanly (zero flicker)
        var tCancel = sm.OnPointerExit("folders", nowMs: 1080);
        check(tCancel.Command == RailHintCommandKind.Hide && sm.Phase == RailHintPhase.Idle,
            "Leaving before 160ms cancels without showing");

        // Full cold open shows card
        var t2 = sm.OnPointerEnter("folders", nowMs: 2000);
        check(t2.Command == RailHintCommandKind.Schedule && t2.DelayMs == 160, "Second cold enter schedules 160ms");
        var tShow = sm.OnTick(2160);
        check(tShow.Command == RailHintCommandKind.Show && tShow.TargetId == "folders" && !tShow.IsWarmSwap,
            "Tick at 160ms shows cold card");

        // Rapid sweep across 3 buttons: "all" (20ms), "sets" (20ms), stop on "savedViews" (45ms)
        var s1 = sm.OnPointerEnter("all", nowMs: 2200);
        check(s1.Command == RailHintCommandKind.Schedule && s1.DelayMs == RailHintStateMachine.WarmDelayMs && s1.IsWarmSwap,
            "Moving to adjacent button schedules 45ms warm swap");
        var s2 = sm.OnPointerEnter("sets", nowMs: 2220);
        check(s2.Command == RailHintCommandKind.Schedule && s2.TargetId == "sets" && s2.DelayMs == 45,
            "Sweeping to next button replaces candidate before showing intermediate");
        // Stale exit from "all" must not clear "sets"
        var staleExit = sm.OnPointerExit("all", nowMs: 2225);
        check(staleExit.Command == RailHintCommandKind.None && sm.CandidateId == "sets",
            "Stale exit from earlier button does not clear current candidate");
        var s3 = sm.OnPointerEnter("savedViews", nowMs: 2240);
        check(s3.Command == RailHintCommandKind.Schedule && s3.TargetId == "savedViews" && s3.DelayMs == 45,
            "Stopping on target schedules 45ms warm swap");
        var swap = sm.OnTick(2285);
        check(swap.Command == RailHintCommandKind.Show && swap.TargetId == "savedViews" && swap.IsWarmSwap,
            "Only final target is shown after rapid sweep");
    }

    private static void TestRailHintExitGraceAndWarmWindow(Action<bool, string> check)
    {
        var sm = new RailHintStateMachine();
        sm.OnPointerEnter("rulesData", 100);
        sm.OnTick(260);

        // Exiting starts 95ms grace window
        var exit = sm.OnPointerExit("rulesData", 500);
        check(exit.Command == RailHintCommandKind.Schedule && exit.DelayMs == RailHintStateMachine.ExitDelayMs
            && sm.Phase == RailHintPhase.WaitingToHide,
            "Exiting visible card starts 95ms exit grace");

        // Returning to same button during grace cancels hide
        var back = sm.OnPointerEnter("rulesData", 550);
        check(back.Command == RailHintCommandKind.None && sm.Phase == RailHintPhase.Visible,
            "Re-entering same button during grace cancels hide");

        // Exit and let grace expire -> hides and opens 450ms warm window
        sm.OnPointerExit("rulesData", 600);
        var hide = sm.OnTick(695);
        check(hide.Command == RailHintCommandKind.Hide && sm.Phase == RailHintPhase.Idle,
            "Card hides after 95ms exit grace");

        // Re-entering within 450ms warm window uses 45ms delay
        var warmReenter = sm.OnPointerEnter("settings", 695 + 300);
        check(warmReenter.Command == RailHintCommandKind.Schedule && warmReenter.DelayMs == RailHintStateMachine.WarmDelayMs,
            "Re-entering within 450ms warm window uses 45ms delay");
        sm.OnPointerExit("settings", 695 + 320);

        // After warm window expires (>450ms), cold 160ms applies again
        var coldAgain = sm.OnPointerEnter("settings", 695 + 451);
        check(coldAgain.Command == RailHintCommandKind.Schedule && coldAgain.DelayMs == RailHintStateMachine.ColdDelayMs,
            "After 450ms warm window expires, cold 160ms delay resumes");
    }

    private static void TestRailHintStaleTickAndDismiss(Action<bool, string> check)
    {
        var sm = new RailHintStateMachine();
        sm.OnPointerEnter("playlists", 1000);
        var early = sm.OnTick(1100);
        check(early.Command == RailHintCommandKind.Schedule && early.DelayMs == 60 && sm.Phase == RailHintPhase.WaitingToShow,
            "Early tick reschedules remaining interval instead of showing prematurely");

        var dismiss = sm.OnDismissImmediate();
        check(dismiss.Command == RailHintCommandKind.Hide && sm.Phase == RailHintPhase.Idle && sm.CandidateId is null,
            "Immediate dismiss cancels pending show");

        var afterDismiss = sm.OnPointerEnter("playlists", 1110);
        check(afterDismiss.Command == RailHintCommandKind.Schedule && afterDismiss.DelayMs == RailHintStateMachine.ColdDelayMs,
            "Immediate dismiss clears warm window");
    }

    private static void TestRailHintPlacement(Action<bool, string> check)
    {
        var normal = RailHintStateMachine.ComputePlacement(
            paneRight: 187, targetTop: 120, targetHeight: 37,
            cardWidth: 240, cardHeight: 56,
            hostWidth: 1200, hostHeight: 720, preferredMaxWidth: 296);
        check(normal.Visible && Math.Abs(normal.X - 195) < 0.01 && Math.Abs(normal.Y - 110.5) < 0.01,
            "Card sits 8 DIP right of rail and vertically centered on target row");

        var clampedBottom = RailHintStateMachine.ComputePlacement(
            paneRight: 187, targetTop: 690, targetHeight: 37,
            cardWidth: 240, cardHeight: 56,
            hostWidth: 1200, hostHeight: 720, preferredMaxWidth: 296);
        check(clampedBottom.Visible && Math.Abs(clampedBottom.Y - (720 - 56 - 8)) < 0.01,
            "Card clamps cleanly to bottom viewport margin");

        var tooNarrow = RailHintStateMachine.ComputePlacement(
            paneRight: 187, targetTop: 120, targetHeight: 37,
            cardWidth: 240, cardHeight: 56,
            hostWidth: 360, hostHeight: 720, preferredMaxWidth: 296);
        check(!tooNarrow.Visible, "Card hides when horizontal space beside rail is under 168 DIP");
    }

    private static void TestFirstRunWelcomePolicy(Action<bool, string> check)
    {
        check(OnboardingState.DecideFirstRunSurface(false, true, 500, false) == FirstRunWelcomeKind.None,
            "Returning user sees no welcome banner");
        check(OnboardingState.DecideFirstRunSurface(true, false, 500, false) == FirstRunWelcomeKind.None,
            "Loading state shows no welcome banner");
        check(OnboardingState.DecideFirstRunSurface(true, true, 500, false) == FirstRunWelcomeKind.WelcomeWithLibrary,
            "Fresh user with wallpapers sees non-blocking welcome banner");
        check(OnboardingState.DecideFirstRunSurface(true, true, 500, true) == FirstRunWelcomeKind.None,
            "Late welcome banner never pushes gallery down after user interacted");
        check(OnboardingState.DecideFirstRunSurface(true, true, 0, false) == FirstRunWelcomeKind.EmptyLibrary,
            "Fresh user with empty library routes to empty-library actions instead of 0-wallpaper banner");
        check(!OnboardingState.ShouldShowCommunityUpdateBanner(firstRunBannerVisible: true),
            "Community update banner defers while welcome banner is visible");
        check(OnboardingState.ShouldShowCommunityUpdateBanner(firstRunBannerVisible: false),
            "Community update banner displays once welcome banner is dismissed");
    }
}
