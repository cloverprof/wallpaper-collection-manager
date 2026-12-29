using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class RestoreFlashGuardChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckGuardStateMachine(check);
        CheckRestoreLifecycleInvariants(check);
        Console.WriteLine("Restore-from-minimize glass exclusion guard & staged cache checks passed.");
    }

    private static void CheckGuardStateMachine(Action<bool, string> check)
    {
        var guard = new DesktopGlassRestoreExclusionGuard();
        nint hwnd = 0x3209D8;
        nint otherHwnd = 0x440010;

        // Invalid / non-Session states must never arm WDA_EXCLUDEFROMCAPTURE.
        check(guard.Arm(0, DesktopGlassRestoreExclusionGuard.SessionCaptureStatus) == RestoreExclusionGuardAction.None
            && !guard.IsArmed,
            "Restore guard ignores zero HWND");
        check(guard.Arm(hwnd, nativeStatus: 0) == RestoreExclusionGuardAction.None && !guard.IsArmed,
            "Restore guard does not arm while native glass is still Starting (status=0)");
        check(guard.Arm(hwnd, DesktopGlassRestoreExclusionGuard.AffinityCaptureStatus) == RestoreExclusionGuardAction.None
            && !guard.IsArmed,
            "Restore guard never interferes with CaptureMode::Affinity (status=2)");
        check(guard.Arm(hwnd, nativeStatus: -1) == RestoreExclusionGuardAction.None && !guard.IsArmed,
            "Restore guard does not arm on failed native status");

        // Session mode (status=1) arms cleanly and deduplicates repeated arming.
        check(guard.Arm(hwnd, DesktopGlassRestoreExclusionGuard.SessionCaptureStatus) == RestoreExclusionGuardAction.SetExcludeFromCapture
            && guard.IsArmed && guard.ArmedHwnd == hwnd && !guard.ReleasePending,
            "Restore guard arms WDA_EXCLUDEFROMCAPTURE for CaptureMode::Session on minimize/hide");
        check(guard.Arm(hwnd, DesktopGlassRestoreExclusionGuard.SessionCaptureStatus) == RestoreExclusionGuardAction.None
            && guard.IsArmed && guard.ArmedHwnd == hwnd,
            "Repeated arming on the same HWND is a no-op while staying armed");

        // Resume with animations enabled schedules full DWM restore hold (350ms).
        var resumeAnim = guard.OnResumed(hwnd, DesktopGlassRestoreExclusionGuard.SessionCaptureStatus, animationsEnabled: true, out int animDelay, out nint animClear);
        check(resumeAnim == RestoreExclusionGuardAction.ScheduleRelease
            && animDelay == DesktopGlassRestoreExclusionGuard.RestoreAnimationHoldMs
            && animClear == 0 && guard.IsArmed && guard.ReleasePending,
            "Restore with animations enabled holds exclusion across DWM restore transition (350ms)");

        // Re-minimizing mid-restore cancels pending release without dropping exclusion.
        guard.OnSuspend();
        check(guard.IsArmed && !guard.ReleasePending
            && guard.Arm(hwnd, DesktopGlassRestoreExclusionGuard.SessionCaptureStatus) == RestoreExclusionGuardAction.None,
            "Re-minimizing during restore hold cancels pending release and stays armed");

        // Resume with animations disabled uses shorter settle window (80ms) and releases cleanly on tick.
        var resumeFast = guard.OnResumed(hwnd, DesktopGlassRestoreExclusionGuard.SessionCaptureStatus, animationsEnabled: false, out int fastDelay, out nint fastClear);
        check(resumeFast == RestoreExclusionGuardAction.ScheduleRelease
            && fastDelay == DesktopGlassRestoreExclusionGuard.NoAnimationSettleMs
            && fastClear == 0 && guard.ReleasePending,
            "Restore with animations disabled schedules short settle release (80ms)");
        var tickRelease = guard.OnReleaseTimerElapsed(DesktopGlassRestoreExclusionGuard.SessionCaptureStatus, out nint releasedHwnd);
        check(tickRelease == RestoreExclusionGuardAction.ClearAffinityNow
            && releasedHwnd == hwnd && !guard.IsArmed && !guard.ReleasePending,
            "Release timer restores WDA_NONE when native remains in CaptureMode::Session");

        // If native fell back to CaptureMode::Affinity before timer elapsed, abandon without clearing affinity.
        check(guard.Arm(hwnd, DesktopGlassRestoreExclusionGuard.SessionCaptureStatus) == RestoreExclusionGuardAction.SetExcludeFromCapture,
            "Guard can re-arm cleanly on subsequent minimize");
        _ = guard.OnResumed(hwnd, DesktopGlassRestoreExclusionGuard.SessionCaptureStatus, animationsEnabled: true, out _, out _);
        var tickAffinity = guard.OnReleaseTimerElapsed(DesktopGlassRestoreExclusionGuard.AffinityCaptureStatus, out nint affinityClear);
        check(tickAffinity == RestoreExclusionGuardAction.AbandonWithoutClearing
            && affinityClear == 0 && !guard.IsArmed && !guard.ReleasePending,
            "Release timer abandons without clearing affinity if native switched to CaptureMode::Affinity");

        // Mid-resume fallback to Affinity also abandons cleanly without clearing affinity.
        _ = guard.Arm(hwnd, DesktopGlassRestoreExclusionGuard.SessionCaptureStatus);
        var resumeAffinity = guard.OnResumed(hwnd, DesktopGlassRestoreExclusionGuard.AffinityCaptureStatus, animationsEnabled: true, out _, out nint resumeAffinityClear);
        check(resumeAffinity == RestoreExclusionGuardAction.AbandonWithoutClearing
            && resumeAffinityClear == 0 && !guard.IsArmed,
            "Resume abandons without clearing affinity when native switched to CaptureMode::Affinity");

        // Native failure or HWND change on resume clears affinity immediately.
        _ = guard.Arm(hwnd, DesktopGlassRestoreExclusionGuard.SessionCaptureStatus);
        var resumeFailed = guard.OnResumed(hwnd, nativeStatus: -1, animationsEnabled: true, out _, out nint failedClear);
        check(resumeFailed == RestoreExclusionGuardAction.ClearAffinityNow
            && failedClear == hwnd && !guard.IsArmed,
            "Resume after native failure clears temporary display affinity immediately");

        _ = guard.Arm(hwnd, DesktopGlassRestoreExclusionGuard.SessionCaptureStatus);
        var resumeOther = guard.OnResumed(otherHwnd, DesktopGlassRestoreExclusionGuard.SessionCaptureStatus, animationsEnabled: true, out _, out nint otherClear);
        check(resumeOther == RestoreExclusionGuardAction.ClearAffinityNow
            && otherClear == hwnd && !guard.IsArmed,
            "Resume on a different HWND clears the previously armed HWND immediately");

        // Stop always returns armed HWND for WDA_NONE cleanup and resets state.
        _ = guard.Arm(hwnd, DesktopGlassRestoreExclusionGuard.SessionCaptureStatus);
        check(guard.OnStop() == hwnd && !guard.IsArmed && !guard.ReleasePending && guard.OnStop() == 0,
            "Stop clears armed state and returns HWND for immediate WDA_NONE restoration");
    }

    private static void CheckRestoreLifecycleInvariants(Action<bool, string> check)
    {
        string? repoRoot = CheckTestHelpers.FindRepoRoot();
        check(repoRoot is not null, "RestoreFlash: Located repository root");
        if (repoRoot is null) return;

        string desktopGlassSrc = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Services", "DesktopGlass.cs"));
        string themeSrc = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Services", "ThemeService.cs"));
        string materialHelperSrc = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "WindowMaterialHelper.cs"));
        string mainPageSrc = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "MainPage.xaml.cs"));
        string appSrc = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "App.xaml.cs"));

        check(desktopGlassSrc.Contains("SetWindowDisplayAffinity", StringComparison.Ordinal)
            && desktopGlassSrc.Contains("WdaExcludeFromCapture = 0x00000011", StringComparison.Ordinal)
            && desktopGlassSrc.Contains("internal void ArmRestoreExclusionGuard()", StringComparison.Ordinal)
            && desktopGlassSrc.Contains("internal void ReleaseRestoreGuardIfVisible(bool animationsEnabled)", StringComparison.Ordinal)
            && desktopGlassSrc.Contains("OnReleaseTimerElapsed(liveStatus", StringComparison.Ordinal)
            && desktopGlassSrc.Contains("ClearRestoreGuardNow();", StringComparison.Ordinal),
            "DesktopGlass wires WDA_EXCLUDEFROMCAPTURE restore guard with visible unfocused release, live wa_glass_status verification, and Stop cleanup");

        int dgSuspendStart = desktopGlassSrc.IndexOf("internal void Suspend()", StringComparison.Ordinal);
        int dgStopStart = desktopGlassSrc.IndexOf("internal void Stop(", StringComparison.Ordinal);
        string dgSuspendBody = dgSuspendStart >= 0 && dgStopStart > dgSuspendStart ? desktopGlassSrc[dgSuspendStart..dgStopStart] : "";
        check(dgSuspendBody.Length > 0
            && !dgSuspendBody.Contains("StopRestoreGuardTimer()", StringComparison.Ordinal)
            && !dgSuspendBody.Contains("_restoreGuard.OnSuspend()", StringComparison.Ordinal),
            "DesktopGlass.Suspend does not cancel an in-flight restore release timer during non-hide secondary-window yields");

        int pauseStart = themeSrc.IndexOf("internal void PauseGlass(", StringComparison.Ordinal);
        int detachSysStart = themeSrc.IndexOf("private void DetachSystemBackdrop()", StringComparison.Ordinal);
        string pauseBody = pauseStart >= 0 && detachSysStart > pauseStart ? themeSrc[pauseStart..detachSysStart] : "";
        check(pauseBody.Contains("Glass.Suspend();", StringComparison.Ordinal)
            && pauseBody.Contains("Glass.ArmRestoreExclusionGuard();", StringComparison.Ordinal)
            && themeSrc.Contains("animationsEnabled: Animations", StringComparison.Ordinal)
            && themeSrc.Contains("if (!_hidden) Glass.ReleaseRestoreGuardIfVisible(Animations);", StringComparison.Ordinal),
            "ThemeService.PauseGlass arms restore exclusion guard on minimize/hide and releases on unfocused/yielded visible restores");

        int suspendHideStart = materialHelperSrc.IndexOf("internal static void SuspendForHide(", StringComparison.Ordinal);
        int detachStart = materialHelperSrc.IndexOf("internal static void Detach(", StringComparison.Ordinal);
        string suspendHideBody = suspendHideStart >= 0 && detachStart > suspendHideStart ? materialHelperSrc[suspendHideStart..detachStart] : "";
        check(suspendHideBody.Contains("cache.LiveGlass?.Suspend();", StringComparison.Ordinal)
            && suspendHideBody.Contains("cache.LiveGlass?.ArmRestoreExclusionGuard();", StringComparison.Ordinal)
            && materialHelperSrc.Contains("glass.ReleaseRestoreGuardIfVisible(theme.Animations);", StringComparison.Ordinal),
            "WindowMaterialHelper arms restore exclusion guard on SuspendForHide and releases on unfocused secondary restore in Sync");

        int setPausedStart = mainPageSrc.IndexOf("internal void SetWallpaperPreviewsPaused(", StringComparison.Ordinal);
        int evictStart = mainPageSrc.IndexOf("internal void EvictHiddenVisualCaches(", StringComparison.Ordinal);
        string setPausedBody = setPausedStart >= 0 && evictStart > setPausedStart ? mainPageSrc[setPausedStart..evictStart] : "";
        check(setPausedBody.Length > 0
            && !setPausedBody.Contains("_scene.SetSuspended(true);", StringComparison.Ordinal)
            && !setPausedBody.Contains("_railArt?.Release();", StringComparison.Ordinal)
            && !setPausedBody.Contains("ReleaseBackdropComposition();", StringComparison.Ordinal)
            && !setPausedBody.Contains("ReleaseArtworkCache();", StringComparison.Ordinal)
            && !setPausedBody.Contains("RefreshRealizedCards(clearImages: true);", StringComparison.Ordinal)
            && mainPageSrc.Contains("internal void EvictHiddenVisualCaches(bool includeBackdropArt)", StringComparison.Ordinal),
            "MainPage.SetWallpaperPreviewsPaused keeps banner, rail, and realized cards warm on minimize; deep-idle eviction lives in EvictHiddenVisualCaches");

        int evictHelperStart = appSrc.IndexOf("private async Task EvictHiddenVisualCachesOnUiThreadAsync(", StringComparison.Ordinal);
        int evictHelperOpen = evictHelperStart >= 0 ? appSrc.IndexOf('{', evictHelperStart) : -1;
        int evictHelperEnd = evictHelperOpen >= 0 ? appSrc.IndexOf("public void ToggleWindowMode()", evictHelperOpen, StringComparison.Ordinal) : -1;
        string evictHelperBody = evictHelperOpen >= 0 && evictHelperEnd > evictHelperOpen ? appSrc[evictHelperOpen..evictHelperEnd] : "";
        check(evictHelperBody.Length > 0
            && appSrc.Contains("var dispatcher = window?.DispatcherQueue;", StringComparison.Ordinal)
            && appSrc.Contains("EvictHiddenVisualCachesOnUiThreadAsync(dispatcher, token)", StringComparison.Ordinal)
            && !evictHelperBody.Contains(".DispatcherQueue", StringComparison.Ordinal)
            && evictHelperBody.Contains("catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException)", StringComparison.Ordinal)
            && appSrc.Contains("page.EvictHiddenVisualCaches(includeBackdropArt: ThemeService.Active.Current.LowMemory)", StringComparison.Ordinal)
            && appSrc.Contains("SetDockPreviewsPaused(true, evictImmediately: true);", StringComparison.Ordinal),
            "App captures DispatcherQueue on UI thread before Task.Run, guards TryEnqueue COM/disposed exceptions, and stages hidden eviction to Stage 2 deep idle");
    }
}
