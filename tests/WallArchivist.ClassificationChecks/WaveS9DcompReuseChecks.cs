using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class WaveS9DcompReuseChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckSessionResumeFailureLatch(check);
        CheckReusableHideVsPermanentDetachInvariants(check);
        CheckThemeServiceAndDesktopGlassNonDestructiveSuspend(check);
        CheckWorkshopMinorHygieneFixes(check);
        Console.WriteLine("Wave S9 DComp/DXGI/LiveGlass reuse & non-destructive suspend checks passed.");
    }

    private static void CheckSessionResumeFailureLatch(Action<bool, string> check)
    {
        var session = new DesktopGlassSessionState();
        nint hwnd = 0x2002;
        var key = DesktopGlassApplyKey.Create(
            hwnd, day: false, frost: 31, tint: 0, bend: 69, saturation: 68,
            freezeBehind: true, currentStatus: 0, preserveProcessFreeze: true);
        session.RecordApplySuccess(key, out _);
        session.RecordCheck(1, isForeground: true, out _, out _, out _);
        session.Suspend();
        session.RecordApplySuccess(key, out bool isNew, out bool wasSuspended);
        bool ok = session.SyncNativeStatusOnResume(-1, out nint detached);
        check(!isNew && wasSuspended && !ok && detached == hwnd && session.Failed && session.Window == 0 && session.ReportedStatus == -1,
            "S9 DesktopGlass: Negative native status on resume latches Failed and returns hwnd for cleanup");
    }

    private static void CheckReusableHideVsPermanentDetachInvariants(Action<bool, string> check)
    {
        string? repoRoot = CheckTestHelpers.FindRepoRoot();
        check(repoRoot is not null, "S9: Located repository root");
        if (repoRoot is null) return;

        string viewsDir = Path.Combine(repoRoot, "WallArchivist", "Views");
        (string FileName, string HideMarker, string HideEndMarker, string CloseMarker)[] reusableWindows =
        [
            ("WallpaperHdExportWindow.xaml.cs", "private void HideForReuse()", "private void ResetSessionResources(", "private void Window_Closed("),
            ("WallpaperConfigWindow.cs", "public void HideWindow()", "public void SetOpacity(", "private void CleanupOnClose()"),
            ("WorkshopBrowserWindow.xaml.cs", "private void HideForReuse()", "internal void ForceClose()", "private void Window_Closed("),
            ("BilibiliHarvestWindow.xaml.cs", "private void HideForReuse()", "internal void ForceClose()", "private void Window_Closed("),
            ("UsageStatsWindow.cs", "private void HideForReuse()", "internal void ForceClose()", "private void OnWindowClosed("),
            ("RandomPickDeckWindow.xaml.cs", "private void HideForReuse()", "internal void ForceClose()", "private void Window_Closed(")
        ];

        foreach (var (fileName, hideMarker, hideEndMarker, closeMarker) in reusableWindows)
        {
            string src = File.ReadAllText(Path.Combine(viewsDir, fileName));
            int hideStart = src.IndexOf(hideMarker, StringComparison.Ordinal);
            int hideEnd = hideStart >= 0 ? src.IndexOf(hideEndMarker, hideStart, StringComparison.Ordinal) : -1;
            string hideBody = hideStart >= 0 && hideEnd > hideStart ? src[hideStart..hideEnd] : "";

            int closeStart = src.IndexOf(closeMarker, StringComparison.Ordinal);
            string closeTail = closeStart >= 0 ? src[closeStart..] : "";

            check(hideBody.Length > 0
                && hideBody.Contains("WindowMaterialHelper.SuspendForHide(this);", StringComparison.Ordinal)
                && !hideBody.Contains("WindowMaterialHelper.Detach(", StringComparison.Ordinal),
                $"S9 {fileName}: Hide path uses non-destructive SuspendForHide(this) instead of Detach()");

            check(closeTail.Contains("WindowMaterialHelper.Detach(this, ref _backdrop);", StringComparison.Ordinal),
                $"S9 {fileName}: Real Closed/Cleanup path retains full WindowMaterialHelper.Detach(this, ref _backdrop)");
        }

        string materialHelperSrc = File.ReadAllText(Path.Combine(viewsDir, "WindowMaterialHelper.cs"));
        int suspendStart = materialHelperSrc.IndexOf("internal static void SuspendForHide(", StringComparison.Ordinal);
        int detachStart = materialHelperSrc.IndexOf("internal static void Detach(", StringComparison.Ordinal);
        string suspendBody = suspendStart >= 0 && detachStart > suspendStart ? materialHelperSrc[suspendStart..detachStart] : "";
        string detachBody = detachStart >= 0 ? materialHelperSrc[detachStart..] : "";

        int detachBackdropIdx = detachBody.IndexOf("window.SystemBackdrop = null;", StringComparison.Ordinal);
        int detachStopIdx = detachBody.IndexOf("glass.Stop();", StringComparison.Ordinal);

        check(suspendBody.Length > 0
            && suspendBody.Contains("cache.LiveGlass?.Suspend();", StringComparison.Ordinal)
            && !suspendBody.Contains("window.SystemBackdrop = null;", StringComparison.Ordinal)
            && !suspendBody.Contains("glass.Stop();", StringComparison.Ordinal)
            && detachBackdropIdx >= 0 && detachStopIdx > detachBackdropIdx
            && materialHelperSrc.Contains("ActiveLiveGlassSecondaryWindows", StringComparison.Ordinal),
            "S9 WindowMaterialHelper: SuspendForHide keeps SystemBackdrop & native target warm, while Detach clears SystemBackdrop before glass.Stop()");
    }

    private static void CheckThemeServiceAndDesktopGlassNonDestructiveSuspend(Action<bool, string> check)
    {
        string? repoRoot = CheckTestHelpers.FindRepoRoot();
        if (repoRoot is null) return;

        string servicesDir = Path.Combine(repoRoot, "WallArchivist", "Services");
        string themeSrc = File.ReadAllText(Path.Combine(servicesDir, "ThemeService.cs"));
        string desktopGlassSrc = File.ReadAllText(Path.Combine(servicesDir, "DesktopGlass.cs"));

        int yieldStart = themeSrc.IndexOf("internal void SetSecondaryLiveGlassYield(", StringComparison.Ordinal);
        int startBackdropStart = themeSrc.IndexOf("internal void StartBackdrop()", StringComparison.Ordinal);
        string yieldBody = yieldStart >= 0 && startBackdropStart > yieldStart ? themeSrc[yieldStart..startBackdropStart] : "";

        int pauseStart = themeSrc.IndexOf("internal void PauseGlass(", StringComparison.Ordinal);
        int detachSysStart = themeSrc.IndexOf("private void DetachSystemBackdrop()", StringComparison.Ordinal);
        string pauseBody = pauseStart >= 0 && detachSysStart > pauseStart ? themeSrc[pauseStart..detachSysStart] : "";

        int shutdownStart = themeSrc.IndexOf("internal void PrepareShutdown()", StringComparison.Ordinal);
        string shutdownTail = shutdownStart >= 0 ? themeSrc[shutdownStart..] : "";

        check(yieldBody.Contains("ApplyFinish(", StringComparison.Ordinal)
            && !yieldBody.Contains("ApplyCore(", StringComparison.Ordinal)
            && pauseBody.Contains("Glass.Suspend();", StringComparison.Ordinal)
            && !pauseBody.Contains("Glass.Stop();", StringComparison.Ordinal)
            && !pauseBody.Contains("DetachSystemBackdrop();", StringComparison.Ordinal)
            && themeSrc.Contains("else if (glassStep.SuspendGlass) Glass.Suspend();", StringComparison.Ordinal)
            && shutdownTail.Contains("DetachSystemBackdrop();", StringComparison.Ordinal)
            && shutdownTail.Contains("Glass.Stop();", StringComparison.Ordinal),
            "S9 ThemeService: Yield & PauseGlass suspend non-destructively without SwapChain/Backdrop churn while PrepareShutdown runs full teardown");

        int dgSuspendStart = desktopGlassSrc.IndexOf("internal void Suspend()", StringComparison.Ordinal);
        int dgStopStart = desktopGlassSrc.IndexOf("internal void Stop(", StringComparison.Ordinal);
        string dgSuspendBody = dgSuspendStart >= 0 && dgStopStart > dgSuspendStart ? desktopGlassSrc[dgSuspendStart..dgStopStart] : "";
        check(dgSuspendBody.Contains("StopWatch();", StringComparison.Ordinal)
            && dgSuspendBody.Contains("_state.Suspend();", StringComparison.Ordinal)
            && !dgSuspendBody.Contains("wa_glass_detach", StringComparison.Ordinal)
            && desktopGlassSrc.Contains("SyncNativeStatusOnResume(", StringComparison.Ordinal),
            "S9 DesktopGlass: Suspend stops watch timer without calling wa_glass_detach and syncs native status on resume");
    }

    private static void CheckWorkshopMinorHygieneFixes(Action<bool, string> check)
    {
        string? repoRoot = CheckTestHelpers.FindRepoRoot();
        if (repoRoot is null) return;

        string viewsDir = Path.Combine(repoRoot, "WallArchivist", "Views");
        string wsXamlCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.xaml.cs"));
        string wsCoverCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.CoverLoader.cs"));
        string wsModelsCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.CardModels.cs"));

        int markIdx = wsCoverCs.IndexOf("entry.MarkDisposed();", StringComparison.Ordinal);
        int lowEnqueueIdx = wsCoverCs.IndexOf("DispatcherQueuePriority.Low, () => entry.StopAndDispose()", StringComparison.Ordinal);

        check(!wsXamlCs.Contains("RoEClosedHResult", StringComparison.Ordinal)
            && wsModelsCs.Contains("public void MarkDisposed()", StringComparison.Ordinal)
            && markIdx > 0 && lowEnqueueIdx > markIdx,
            "S9 Workshop #94 hygiene: MarkDisposed() flips before Low-priority StopAndDispose() and unused RoEClosedHResult is removed");
    }
}
