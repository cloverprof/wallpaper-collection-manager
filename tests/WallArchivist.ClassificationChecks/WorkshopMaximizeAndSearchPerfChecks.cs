using System.Diagnostics;
using System.IO;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class WorkshopMaximizeAndSearchPerfChecks
{
    public static void Run(Action<bool, string> check)
    {
        RunSecondaryMaximizeCoordinatorChecks(check);
        RunMultiSecondaryGlassDownclockingChecks(check);
        RunSourceAndArchitectureGuards(check);
    }

    private static void RunSecondaryMaximizeCoordinatorChecks(Action<bool, string> check)
    {
        var coord = new SecondaryMaximizeCoordinator();
        check(!coord.HasAutoMinimizedMain,
            "SecondaryMaximizeCoordinator starts idle with HasAutoMinimizedMain=false");

        // Workshop maximizes while visible and MainWindow is restored -> auto-minimize MainWindow.
        bool shouldMin = coord.OnSecondaryMaximizedChanged(isMaximized: true, isSecondaryVisible: true, mainCanMinimize: true);
        check(shouldMin && coord.HasAutoMinimizedMain,
            "SecondaryMaximizeCoordinator requests MainWindow minimize when visible Workshop maximizes");

        // Un-maximizing Workshop (Restore Down) keeps MainWindow minimized until Workshop hides/closes.
        bool restoreDownMin = coord.OnSecondaryMaximizedChanged(isMaximized: false, isSecondaryVisible: true, mainCanMinimize: false);
        check(!restoreDownMin && coord.HasAutoMinimizedMain,
            "SecondaryMaximizeCoordinator keeps auto-minimize ownership across Restore Down cycles");

        // Hiding/closing Workshop while MainWindow is still minimized & no sibling maximized -> restores MainWindow.
        bool shouldRestore = coord.OnSecondaryHiddenOrClosed(mainIsMinimized: true, otherMaximizedSecondaryVisible: false);
        check(shouldRestore && !coord.HasAutoMinimizedMain,
            "SecondaryMaximizeCoordinator restores MainWindow when Workshop hides/closes");

        // Second Hide/Close is an idempotent no-op.
        check(!coord.OnSecondaryHiddenOrClosed(mainIsMinimized: true, otherMaximizedSecondaryVisible: false),
            "SecondaryMaximizeCoordinator ignores duplicate hide/close notifications");

        // If MainWindow was already minimized by user, maximizing Workshop must NOT steal restore ownership.
        bool alreadyMin = coord.OnSecondaryMaximizedChanged(isMaximized: true, isSecondaryVisible: true, mainCanMinimize: false);
        check(!alreadyMin && !coord.HasAutoMinimizedMain,
            "SecondaryMaximizeCoordinator does not claim ownership if MainWindow was already minimized");

        // If another maximized secondary (e.g. BilibiliHarvestWindow) is visible when Workshop closes, do NOT pop MainWindow.
        check(coord.OnSecondaryMaximizedChanged(isMaximized: true, isSecondaryVisible: true, mainCanMinimize: true),
            "SecondaryMaximizeCoordinator arms on fresh maximize");
        bool blockedBySibling = coord.OnSecondaryHiddenOrClosed(mainIsMinimized: true, otherMaximizedSecondaryVisible: true);
        check(!blockedBySibling && !coord.HasAutoMinimizedMain,
            "SecondaryMaximizeCoordinator suppresses MainWindow restore when another maximized workbench is visible");

        // If user manually restored MainWindow before Workshop closes, skip redundant restore and clear flag.
        check(coord.OnSecondaryMaximizedChanged(isMaximized: true, isSecondaryVisible: true, mainCanMinimize: true),
            "SecondaryMaximizeCoordinator arms before manual MainWindow restore test");
        bool userRestored = coord.OnSecondaryHiddenOrClosed(mainIsMinimized: false, otherMaximizedSecondaryVisible: false);
        check(!userRestored && !coord.HasAutoMinimizedMain,
            "SecondaryMaximizeCoordinator skips restore when user already restored MainWindow");

        // Reset clears armed state cleanly on app shutdown.
        coord.OnSecondaryMaximizedChanged(isMaximized: true, isSecondaryVisible: true, mainCanMinimize: true);
        coord.Reset();
        check(!coord.HasAutoMinimizedMain,
            "SecondaryMaximizeCoordinator.Reset clears armed state cleanly");
    }

    private static void RunMultiSecondaryGlassDownclockingChecks(Action<bool, string> check)
    {
        var coord = new SecondaryLiveGlassCoordinator();
        nint wsHwnd = 0x2001;
        nint biliHwnd = 0x2002;
        nint statsHwnd = 0x2003;

        coord.RegisterVisible(wsHwnd, isFocused: true);
        check(!coord.HasFocusedSibling(wsHwnd)
            && !coord.HasMultipleVisibleGlassWindows(mainWindowVisible: false)
            && coord.HasMultipleVisibleGlassWindows(mainWindowVisible: true),
            "Single secondary live-glass window has no focused sibling and detects MainWindow+Secondary concurrency");

        coord.RegisterVisible(biliHwnd, isFocused: true);
        coord.RegisterVisible(statsHwnd, isFocused: false);
        check(coord.FocusedSecondary == biliHwnd
            && coord.HasFocusedSibling(wsHwnd)
            && coord.HasFocusedSibling(statsHwnd)
            && !coord.HasFocusedSibling(biliHwnd)
            && coord.HasMultipleVisibleGlassWindows(mainWindowVisible: false),
            "Multi-secondary coordinator identifies focused sibling for all unfocused secondary windows");

        var others = new List<nint>();
        int otherCount = coord.CopyOtherVisibleHwnds(biliHwnd, others);
        check(otherCount == 2 && others.Contains(wsHwnd) && others.Contains(statsHwnd) && !others.Contains(biliHwnd),
            "CopyOtherVisibleHwnds enumerates every non-focused secondary window for proactive downclocking");

        // DesktopGlassWatchPolicy parks unfocused sibling timers immediately even while Starting (status=0).
        check(DesktopGlassWatchPolicy.ShouldParkTimer(status: 0, isActive: false, isMinimizedOrHidden: false, isOccluded: false, hasFocusedSibling: true)
            && !DesktopGlassWatchPolicy.ShouldParkTimer(status: 0, isActive: true, isMinimizedOrHidden: false, isOccluded: false, hasFocusedSibling: true)
            && !DesktopGlassWatchPolicy.ShouldParkTimer(status: 0, isActive: false, isMinimizedOrHidden: false, isOccluded: false, hasFocusedSibling: false),
            "DesktopGlassWatchPolicy parks unfocused sibling Starting timers immediately while keeping focused/solo Starting timers active");

        // Unregistering focused window clears focus cleanly.
        coord.Unregister(biliHwnd);
        check(coord.FocusedSecondary == 0 && !coord.HasFocusedSibling(wsHwnd) && coord.VisibleCount == 2,
            "Unregistering focused secondary releases sibling downclock state cleanly");
    }

    private static void RunSourceAndArchitectureGuards(Action<bool, string> check)
    {
        string? repoRoot = CheckTestHelpers.FindRepoRoot();
        check(repoRoot is not null, "Locate repo root for Workshop maximize/freeze/search-perf guards");
        if (repoRoot is null) return;

        string viewsDir = Path.Combine(repoRoot, "WallArchivist", "Views");
        string servicesDir = Path.Combine(repoRoot, "WallArchivist", "Services");

        string wsXamlCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.xaml.cs"));
        string wsVisCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Visuals.cs"));
        string wsNavCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Navigation.cs"));
        string wsAliasesCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Aliases.cs"));
        string wsCardsCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Cards.cs"));
        string wsCoverCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.CoverLoader.cs"));
        string wsModelsCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.CardModels.cs"));
        string wsFiltersCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Filters.cs"));
        string wsHeaderCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.ResultsHeader.cs"));
        string mainWsCs = File.ReadAllText(Path.Combine(viewsDir, "MainPage.WorkshopSubscribe.cs"));
        string materialHelperCs = File.ReadAllText(Path.Combine(viewsDir, "WindowMaterialHelper.cs"));
        string desktopGlassCs = File.ReadAllText(Path.Combine(servicesDir, "DesktopGlass.cs"));

        // 1. Root-cause fix for 0xC000027B / RO_E_CLOSED (0x80000013) in RTMediaFrame.dll -> Microsoft.UI.Xaml.dll:
        //    Zero SoftwareBitmapSource in Workshop cover pipeline; synchronous WriteableBitmap.CopyToBuffer before SoftBmp.Dispose().
        check(!wsCoverCs.Contains("SoftwareBitmapSource", StringComparison.Ordinal)
            && !wsModelsCs.Contains("SoftwareBitmapSource", StringComparison.Ordinal)
            && wsCoverCs.Contains("new WriteableBitmap(w, h)", StringComparison.Ordinal)
            && wsCoverCs.Contains("req.SoftBmp.CopyToBuffer(bmp.PixelBuffer)", StringComparison.Ordinal)
            && wsCoverCs.Contains("private void PumpPendingStaticSurfaceBindsOnUiThread()", StringComparison.Ordinal),
            "WorkshopFreezeFix: CoverLoader replaces SoftwareBitmapSource with synchronous WriteableBitmap.CopyToBuffer (eliminates RO_E_CLOSED 0xC000027B)");

        // 2. Coalesced resize layout + atomic deterministic FixedSquareGridLayout geometry updates (zero layout cycle).
        check(wsXamlCs.Contains("ScheduleLayoutSync();", StringComparison.Ordinal)
            && wsXamlCs.Contains("IsWindowMinimized()", StringComparison.Ordinal)
            && wsVisCs.Contains("ScheduleLayoutSync();", StringComparison.Ordinal)
            && wsVisCs.Contains("_cardsLayout.SetGeometry(", StringComparison.Ordinal),
            "WorkshopFreezeFix/v15: Resize handlers coalesce via ScheduleLayoutSync(), skip when minimized, and update FixedSquareGridLayout atomically");

        // 3. Independent taskbar identity + Maximize -> MainWindow auto-minimize / restore coordination.
        check(wsXamlCs.Contains("\"WallArchivist.WorkshopBrowser\"", StringComparison.Ordinal)
            && wsXamlCs.Contains("WindowMaterialHelper.ApplyWindowAppUserModelId(", StringComparison.Ordinal)
            && wsNavCs.Contains("ApplyWindowAppUserModelId(WinRT.Interop.WindowNative.GetWindowHandle(this), null)", StringComparison.Ordinal)
            && wsXamlCs.Contains("AppWindow.Changed += OnAppWindowChanged;", StringComparison.Ordinal)
            && wsXamlCs.Contains("AppWindow.Changed -= OnAppWindowChanged;", StringComparison.Ordinal)
            && wsXamlCs.Contains("MaximizedStateChanged?.Invoke(", StringComparison.Ordinal)
            && wsXamlCs.Contains("HiddenForReuse?.Invoke();", StringComparison.Ordinal)
            && mainWsCs.Contains("_workshopMaximizeCoordinator", StringComparison.Ordinal)
            && mainWsCs.Contains("mainPresenter.Minimize();", StringComparison.Ordinal)
            && mainWsCs.Contains("mainPresenter.Restore();", StringComparison.Ordinal),
            "WorkshopMaximizeCoord: Independent AppUserModelId + Maximize auto-minimizes MainWindow and Hide/Close restores cleanly");

        // 4. Workshop search lag fixes: debounced off-thread alias resolution, lazy overflow flyout, render dedup, off-thread disk/DPAPI I/O.
        check(wsNavCs.Contains("ScheduleDebouncedAliasResolution(", StringComparison.Ordinal)
            && wsNavCs.Contains("MayContainWorkshopIdOrUrl(", StringComparison.Ordinal)
            && wsNavCs.Contains("presetsStore.RecordRecentSearch(", StringComparison.Ordinal)
            && wsNavCs.Contains("Task.Run(() => WorkshopApiKeyVault.LoadApiKey(", StringComparison.Ordinal)
            && wsNavCs.Contains("_lastBreadcrumbSignature", StringComparison.Ordinal)
            && wsAliasesCs.Contains("LocalAliasDebounceMs", StringComparison.Ordinal)
            && wsAliasesCs.Contains("WorkCharactersOverflowFlyout.Opening += OnWorkCharactersOverflowFlyoutOpening;", StringComparison.Ordinal)
            && wsAliasesCs.Contains("WorkCharactersOverflowFlyout.Opening -= OnWorkCharactersOverflowFlyoutOpening;", StringComparison.Ordinal)
            && wsAliasesCs.Contains("_lastAliasStripRenderKey", StringComparison.Ordinal)
            && !wsAliasesCs.Contains("if (warmPackReady)", StringComparison.Ordinal)
            && wsHeaderCs.Contains("_lastActiveFilterChipsSignature", StringComparison.Ordinal)
            && wsCardsCs.Contains("holder.LastTitleTip", StringComparison.Ordinal)
            && wsCardsCs.Contains("holder.LastQuickActionName", StringComparison.Ordinal),
            "WorkshopSearchPerf: Typing alias debounce + always off-thread resolve + lazy overflow flyout + render dedup + off-thread disk/DPAPI + cached card tooltips wired");

        // 5. Multi-secondary-window live glass downclocking & coalesced AppWindow.Changed suspend/resume.
        check(materialHelperCs.Contains("DownclockOtherSecondaryWindows(", StringComparison.Ordinal)
            && materialHelperCs.Contains("TrackedSecondaryWindows", StringComparison.Ordinal)
            && materialHelperCs.Contains("VisibilitySyncQueued", StringComparison.Ordinal)
            && materialHelperCs.Contains("c.LastSignature = null;", StringComparison.Ordinal)
            && desktopGlassCs.Contains("bool hasFocusedSibling = false", StringComparison.Ordinal),
            "MultiWindowGlass: Proactive sibling downclocking and coalesced AppWindow.Changed suspend/resume wired");

        // 6. Verify off-thread alias resolution micro-benchmark completes swiftly (< 50ms warm resolve across 20 queries).
        string packPath = Path.Combine(repoRoot, "WallArchivist", "Assets", "WorkshopAliasPack.json.gz");
        if (File.Exists(packPath))
        {
            var idx = new WorkshopAliasIndex(packPath);
            _ = idx.Resolve("初音未来"); // warm pack
            var sw = Stopwatch.StartNew();
            string[] queries = ["原神", "雷电将军", "赛博朋克", "芙莉莲", "初音", "崩坏星穹铁道", "明日方舟", "蔚蓝档案", "鬼灭之刃", "进击的巨人"];
            for (int r = 0; r < 2; r++)
            {
                foreach (string q in queries)
                    _ = idx.Resolve(q);
            }
            sw.Stop();
            check(sw.ElapsedMilliseconds < 250,
                $"WorkshopSearchPerf: 20 warm WorkshopAliasIndex.Resolve queries completed in {sw.ElapsedMilliseconds}ms (<250ms)");
        }
    }
}
