using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class H9OverlayFeedbackChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckTargetPolicy(check);
        CheckExclusionStateMachine(check);
        CheckToastNeutralSurfaceStyle(check);
        CheckProductionWiring(check);
        Console.WriteLine("H9 live-glass overlay feedback exclusion & neutral toast surface checks passed.");
    }

    private static void CheckTargetPolicy(Action<bool, string> check)
    {
        const uint myPid = 4242;
        const uint foreignPid = 9999;

        check(LiveGlassOverlayTargetPolicy.ShouldExcludeWindow(
                hwnd: 0x1001, ownerPid: myPid, currentPid: myPid, isChildWindow: false,
                className: LiveGlassOverlayTargetPolicy.WindowedPopupClassName, isRegisteredOverlay: false),
            "H9 Policy: Own-PID top-level Xaml_WindowedPopupClass (MenuFlyout/Flyout/ComboBox/ToolTip) is excluded");

        check(LiveGlassOverlayTargetPolicy.ShouldExcludeWindow(
                hwnd: 0x1002, ownerPid: myPid, currentPid: myPid, isChildWindow: false,
                className: "WinUIDesktopWin32WindowClass", isRegisteredOverlay: true),
            "H9 Policy: Own-PID top-level registered overlay (ToastNotificationWindow) is excluded");

        check(!LiveGlassOverlayTargetPolicy.ShouldExcludeWindow(
                hwnd: 0x1003, ownerPid: myPid, currentPid: myPid, isChildWindow: false,
                className: "WinUIDesktopWin32WindowClass", isRegisteredOverlay: false),
            "H9 Policy: Unregistered WinUIDesktopWin32WindowClass (MainWindow / secondary windows) is untouched");

        check(!LiveGlassOverlayTargetPolicy.ShouldExcludeWindow(
                hwnd: 0x1004, ownerPid: foreignPid, currentPid: myPid, isChildWindow: false,
                className: LiveGlassOverlayTargetPolicy.WindowedPopupClassName, isRegisteredOverlay: true),
            "H9 Policy: Foreign-process windows are never excluded even with matching class name");

        check(!LiveGlassOverlayTargetPolicy.ShouldExcludeWindow(
                hwnd: 0x1005, ownerPid: myPid, currentPid: myPid, isChildWindow: true,
                className: LiveGlassOverlayTargetPolicy.WindowedPopupClassName, isRegisteredOverlay: true),
            "H9 Policy: Child HWNDs (WS_CHILD) are never passed to SetWindowDisplayAffinity");

        check(!LiveGlassOverlayTargetPolicy.ShouldExcludeWindow(
                hwnd: 0, ownerPid: myPid, currentPid: myPid, isChildWindow: false,
                className: LiveGlassOverlayTargetPolicy.WindowedPopupClassName, isRegisteredOverlay: true)
            && !LiveGlassOverlayTargetPolicy.ShouldExcludeWindow(
                hwnd: 0x1006, ownerPid: 0, currentPid: myPid, isChildWindow: false,
                className: LiveGlassOverlayTargetPolicy.WindowedPopupClassName, isRegisteredOverlay: true),
            "H9 Policy: Zero HWND or zero owner PID is rejected cleanly");
    }

    private static void CheckExclusionStateMachine(Action<bool, string> check)
    {
        const uint myPid = 4242;
        const uint otherPid = 7777;
        nint mainHost = 0xA001;
        nint secondaryHost = 0xA002;
        nint toastHwnd = 0xB001;
        nint menuPopup = 0xC001;
        nint subMenuPopup = 0xC002;
        nint comboPopup = 0xC003;

        var state = new LiveGlassOverlayExclusionState();
        var toExclude = new List<nint>();
        var toRestore = new List<nint>();

        // 1. Live glass off (Solid / LowMemory / startup): registering toast records it without applying exclusion; popups ignored.
        check(!state.IsLiveGlassActive && !state.RegisterOverlay(toastHwnd) && state.RegisteredOverlayCount == 1 && state.ExcludedCount == 0,
            "H9 State: Registering ToastNotificationWindow while live glass is inactive defers exclusion");
        check(!state.TryTrackPopupCandidate(menuPopup, myPid, myPid, isChildWindow: false, LiveGlassOverlayTargetPolicy.WindowedPopupClassName)
            && state.ExcludedCount == 0,
            "H9 State: Popup candidates are untouched while live glass is inactive");

        // 2. MainWindow attaches live glass -> transitions active and excludes pre-registered toast immediately.
        state.SetGlassHostActive(mainHost, active: true, out bool becameActive, out bool becameInactive, toExclude, toRestore);
        check(becameActive && !becameInactive && state.IsLiveGlassActive
            && toExclude.SequenceEqual([toastHwnd]) && toRestore.Count == 0 && state.IsExcluded(toastHwnd),
            "H9 State: First live-glass host activation transitions active and excludes already-open ToastNotificationWindow");

        // 3. Repeated activation of the same host and repeated sync of the same toast are strictly idempotent.
        state.SetGlassHostActive(mainHost, active: true, out becameActive, out becameInactive, toExclude, toRestore);
        check(!becameActive && !becameInactive && toExclude.Count == 0 && toRestore.Count == 0
            && !state.RegisterOverlay(toastHwnd) && !state.SyncRegisteredOverlay(toastHwnd),
            "H9 State: Repeated activation and overlay registration are idempotent (no P/Invoke churn)");

        // 4. Popup tracking while live glass is active: excludes own-PID Xaml_WindowedPopupClass once; ignores hosts, foreign PIDs, and non-popup windows.
        check(state.TryTrackPopupCandidate(menuPopup, myPid, myPid, isChildWindow: false, LiveGlassOverlayTargetPolicy.WindowedPopupClassName)
            && !state.TryTrackPopupCandidate(menuPopup, myPid, myPid, isChildWindow: false, LiveGlassOverlayTargetPolicy.WindowedPopupClassName)
            && state.TryTrackPopupCandidate(subMenuPopup, myPid, myPid, isChildWindow: false, LiveGlassOverlayTargetPolicy.WindowedPopupClassName)
            && !state.TryTrackPopupCandidate(mainHost, myPid, myPid, isChildWindow: false, LiveGlassOverlayTargetPolicy.WindowedPopupClassName)
            && !state.TryTrackPopupCandidate(0xD001, otherPid, myPid, isChildWindow: false, LiveGlassOverlayTargetPolicy.WindowedPopupClassName)
            && !state.TryTrackPopupCandidate(0xD002, myPid, myPid, isChildWindow: false, "WinUIDesktopWin32WindowClass"),
            "H9 State: Tracks MenuFlyout + cascading submenu popups idempotently while never touching host, foreign, or regular windows");

        // 5. Failed Win32 apply on early CREATE rolls back so subsequent SHOW retries and succeeds.
        check(state.TryTrackPopupCandidate(comboPopup, myPid, myPid, isChildWindow: false, LiveGlassOverlayTargetPolicy.WindowedPopupClassName)
            && state.IsExcluded(comboPopup),
            "H9 State: ComboBox popup is tracked on initial candidate event");
        state.RollbackExcluded(comboPopup);
        check(!state.IsExcluded(comboPopup)
            && state.TryTrackPopupCandidate(comboPopup, myPid, myPid, isChildWindow: false, LiveGlassOverlayTargetPolicy.WindowedPopupClassName),
            "H9 State: RollbackExcluded allows retry on EVENT_OBJECT_SHOW if early SetWindowDisplayAffinity failed");

        // 6. Destroyed popup prunes cleanly without disturbing other overlays.
        state.OnWindowDestroyed(subMenuPopup);
        check(!state.IsExcluded(subMenuPopup) && state.IsExcluded(menuPopup) && state.IsExcluded(comboPopup) && state.IsExcluded(toastHwnd),
            "H9 State: OnWindowDestroyed prunes destroyed popup HWND cleanly");

        // 7. Secondary live-glass window activates while MainWindow hides -> exclusion stays active without flicker.
        state.SetGlassHostActive(secondaryHost, active: true, out becameActive, out becameInactive, toExclude, toRestore);
        check(!becameActive && !becameInactive && state.ActiveGlassHostCount == 2,
            "H9 State: Adding secondary live-glass host keeps exclusion active seamlessly");
        state.SetGlassHostActive(mainHost, active: false, out becameActive, out becameInactive, toExclude, toRestore);
        check(!becameActive && !becameInactive && state.IsLiveGlassActive && state.ActiveGlassHostCount == 1
            && toRestore.Count == 0 && state.IsExcluded(toastHwnd) && state.IsExcluded(menuPopup),
            "H9 State: Hiding MainWindow while secondary live-glass window remains active keeps overlays excluded");

        // 8. Last live-glass host stops (Solid / LowMemory / HighContrast / hide) -> restores WDA_NONE on all excluded overlays while remembering open toast.
        state.SetGlassHostActive(secondaryHost, active: false, out becameActive, out becameInactive, toExclude, toRestore);
        check(!becameActive && becameInactive && !state.IsLiveGlassActive && state.ExcludedCount == 0
            && state.RegisteredOverlayCount == 1
            && toRestore.Count == 3
            && toRestore.Contains(toastHwnd) && toRestore.Contains(menuPopup) && toRestore.Contains(comboPopup),
            "H9 State: Deactivating last live-glass host transitions inactive and restores WDA_NONE on all excluded overlays");

        // 9. Re-activating live glass while toast is still open immediately re-excludes toast; closing toast unregisters it.
        state.SetGlassHostActive(mainHost, active: true, out becameActive, out becameInactive, toExclude, toRestore);
        check(becameActive && toExclude.SequenceEqual([toastHwnd]) && state.IsExcluded(toastHwnd),
            "H9 State: Re-activating live glass automatically re-excludes still-open registered overlays");
        check(state.UnregisterOverlay(toastHwnd) && !state.IsRegisteredOverlay(toastHwnd) && !state.IsExcluded(toastHwnd),
            "H9 State: UnregisterOverlay removes closed toast from both registered and excluded sets");

        // 10. Dead-host pruning transitions inactive and restores remaining alive popups; ResetAll clears everything.
        check(state.TryTrackPopupCandidate(menuPopup, myPid, myPid, isChildWindow: false, LiveGlassOverlayTargetPolicy.WindowedPopupClassName),
            "H9 State: Tracks popup under active host before prune test");
        bool prunedToInactive = state.PruneDeadWindows(h => h == menuPopup, toRestore);
        check(prunedToInactive && !state.IsLiveGlassActive && toRestore.SequenceEqual([menuPopup]) && state.ExcludedCount == 0,
            "H9 State: PruneDeadWindows recovers cleanly if a glass host HWND disappears without Stop");

        state.SetGlassHostActive(mainHost, active: true, out _, out _, toExclude, toRestore);
        _ = state.RegisterOverlay(toastHwnd);
        state.ResetAll(toRestore);
        check(!state.IsLiveGlassActive && state.RegisteredOverlayCount == 0 && state.ExcludedCount == 0
            && toRestore.SequenceEqual([toastHwnd]),
            "H9 State: ResetAll clears all tracking and returns active overlays for WDA_NONE cleanup");
    }

    private static void CheckToastNeutralSurfaceStyle(Action<bool, string> check)
    {
        var hcBg = new ArgbColor(255, 0, 0, 0);

        static int ChannelSpread(ArgbColor c) =>
            Math.Max(c.R, Math.Max(c.G, c.B)) - Math.Min(c.R, Math.Min(c.G, c.B));

        // Dark translucent with extreme user glass sliders (Surface=0, Frost=0, Tint=0) still gets neutral frosted charcoal.
        var darkExtreme = ToastSurfaceStyle.Compute(
            isLight: false, translucent: true, highContrast: false, acrylicSupported: true,
            frost: 0, tint: 0, highContrastBackground: hcBg);
        check(darkExtreme.UseFrostedBackdrop
            && darkExtreme.BackdropFinish == WindowFinish.Acrylic
            && darkExtreme.BackdropFrost >= 48
            && darkExtreme.BackdropTint >= 38
            && ChannelSpread(darkExtreme.BackdropBaseColor) <= 12
            && ChannelSpread(darkExtreme.RootBackgroundColor) <= 12
            && darkExtreme.RootBackgroundColor.A is >= 140 and <= 200,
            "H9 ToastSurface: Dark translucent toast uses neutral frosted charcoal independent of artworkTint and clamps extreme zero sliders");

        // Light translucent uses crisp neutral frosted white.
        var lightTranslucent = ToastSurfaceStyle.Compute(
            isLight: true, translucent: true, highContrast: false, acrylicSupported: true,
            frost: 31, tint: 0, highContrastBackground: hcBg);
        check(lightTranslucent.UseFrostedBackdrop
            && lightTranslucent.BackdropFinish == WindowFinish.Acrylic
            && lightTranslucent.BackdropBaseColor.R >= 244 && lightTranslucent.BackdropBaseColor.G >= 244 && lightTranslucent.BackdropBaseColor.B >= 244
            && ChannelSpread(lightTranslucent.BackdropBaseColor) <= 8
            && ChannelSpread(lightTranslucent.RootBackgroundColor) <= 8
            && lightTranslucent.RootBackgroundColor.A is >= 180 and <= 220,
            "H9 ToastSurface: Light translucent toast uses clean neutral white frost independent of artworkTint");

        // Solid / Low-Memory and Acrylic-unsupported fall back to opaque neutral dark/light with no backdrop.
        var solidDark = ToastSurfaceStyle.Compute(
            isLight: false, translucent: false, highContrast: false, acrylicSupported: true,
            frost: 50, tint: 50, highContrastBackground: hcBg);
        var noAcrylicLight = ToastSurfaceStyle.Compute(
            isLight: true, translucent: true, highContrast: false, acrylicSupported: false,
            frost: 50, tint: 50, highContrastBackground: hcBg);
        check(!solidDark.UseFrostedBackdrop && solidDark.RootBackgroundColor.A == 255 && ChannelSpread(solidDark.RootBackgroundColor) <= 12
            && !noAcrylicLight.UseFrostedBackdrop && noAcrylicLight.RootBackgroundColor.A == 255 && ChannelSpread(noAcrylicLight.RootBackgroundColor) <= 8,
            "H9 ToastSurface: Solid / Low-Memory / non-Acrylic modes fall back to opaque neutral dark/light without DWM backdrop");

        // High Contrast strictly preserves system window background and disables backdrop.
        var hcCustom = new ArgbColor(255, 16, 0, 32);
        var hcStyle = ToastSurfaceStyle.Compute(
            isLight: false, translucent: true, highContrast: true, acrylicSupported: true,
            frost: 50, tint: 50, highContrastBackground: hcCustom);
        check(!hcStyle.UseFrostedBackdrop && hcStyle.RootBackgroundColor == hcCustom && hcStyle.BackdropFinish == WindowFinish.Solid,
            "H9 ToastSurface: High Contrast disables frosted backdrop and preserves system BackgroundBrush color");
    }

    private static void CheckProductionWiring(Action<bool, string> check)
    {
        string? repoRoot = CheckTestHelpers.FindRepoRoot();
        check(repoRoot is not null, "H9 Wiring: Located repository root");
        if (repoRoot is null) return;

        string exclusionCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Services", "LiveGlassOverlayExclusion.cs"));
        string desktopGlassCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Services", "DesktopGlass.cs"));
        string toastCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "ToastNotificationWindow.xaml.cs"));
        string flyoutsCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Services", "UiFlyouts.cs"));
        string materialHelperCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "WindowMaterialHelper.cs"));

        check(exclusionCs.Contains("WdaExcludeFromCapture = 0x00000011", StringComparison.Ordinal)
            && exclusionCs.Contains("WdaNone = 0x00000000", StringComparison.Ordinal)
            && exclusionCs.Contains("SetWinEventHook(", StringComparison.Ordinal)
            && exclusionCs.Contains("UnhookWinEvent(", StringComparison.Ordinal)
            && exclusionCs.Contains("EnumThreadWindows(", StringComparison.Ordinal)
            && exclusionCs.Contains("static readonly WinEventDelegate WinEventCallback", StringComparison.Ordinal)
            && exclusionCs.Contains("static readonly EnumWindowsProc ThreadEnumCallback", StringComparison.Ordinal)
            && exclusionCs.Contains("State.RollbackExcluded(hwnd);", StringComparison.Ordinal)
            && exclusionCs.Contains("if (IsWindow(hwnd))", StringComparison.Ordinal),
            "H9 Wiring: LiveGlassOverlayExclusion uses GC-rooted WinEvent/Enum delegates, PID-scoped hook, WDA_EXCLUDEFROMCAPTURE/WDA_NONE, and IsWindow/rollback guards");

        check(desktopGlassCs.Contains("LiveGlassOverlayExclusion.SetGlassHostActive(handle, active: true);", StringComparison.Ordinal)
            && desktopGlassCs.Contains("LiveGlassOverlayExclusion.SetGlassHostActive(previousWindow, active: false);", StringComparison.Ordinal)
            && desktopGlassCs.Contains("LiveGlassOverlayExclusion.SetGlassHostActive(window, active: false);", StringComparison.Ordinal)
            && desktopGlassCs.Contains("LiveGlassOverlayExclusion.SetGlassHostActive(detachedWindow, active: false);", StringComparison.Ordinal),
            "H9 Wiring: DesktopGlass reports live-glass host active/inactive transitions across Apply, ArmRestoreExclusionGuard, failure detach, and Stop");

        check(toastCs.Contains("LiveGlassOverlayExclusion.RegisterOverlayWindow(_hwnd);", StringComparison.Ordinal)
            && toastCs.Contains("LiveGlassOverlayExclusion.SyncOverlayWindow(_hwnd);", StringComparison.Ordinal)
            && toastCs.Contains("LiveGlassOverlayExclusion.UnregisterOverlayWindow(_hwnd);", StringComparison.Ordinal)
            && toastCs.Contains("WindowMaterialHelper.SyncNeutralOverlay(this, RootCard, ref _backdrop);", StringComparison.Ordinal),
            "H9 Wiring: ToastNotificationWindow registers/syncs/unregisters overlay exclusion before show and renders via SyncNeutralOverlay");

        check(flyoutsCs.Contains("flyout.Opening += OnFlyoutOpening;", StringComparison.Ordinal)
            && flyoutsCs.Contains("flyout.Opened += OnFlyoutOpened;", StringComparison.Ordinal)
            && flyoutsCs.Contains("LiveGlassOverlayExclusion.SyncProcessPopups();", StringComparison.Ordinal)
            && !flyoutsCs.Contains("ShouldConstrainToRootBounds = true", StringComparison.Ordinal),
            "H9 Wiring: UiFlyouts triggers LiveGlassOverlayExclusion.SyncProcessPopups on Opening/Opened while preserving native windowed DesktopAcrylicBackdrop placement");

        check(materialHelperCs.Contains("internal static void SyncNeutralOverlay(", StringComparison.Ordinal)
            && materialHelperCs.Contains("ToastSurfaceStyle.Compute(", StringComparison.Ordinal),
            "H9 Wiring: WindowMaterialHelper exposes SyncNeutralOverlay backed by ToastSurfaceStyle");
    }
}
