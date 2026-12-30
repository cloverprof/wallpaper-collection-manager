namespace WallArchivist.Services;

/// <summary>
/// Immutable snapshot of all properties applied to a DesktopAcrylicController.
/// Comparing against the last applied snapshot eliminates redundant WinRT COM mutations
/// that otherwise trigger DWM acrylic surface re-composition flashes.
/// </summary>
internal readonly record struct BackdropPaintState(
    ArgbColor FallbackColor,
    ArgbColor TintColor,
    float TintOpacity,
    float LuminosityOpacity)
{
    internal static readonly ArgbColor White = new(255, 255, 255, 255);
    internal static readonly ArgbColor Black = new(255, 0, 0, 0);

    internal static BackdropPaintState Compute(
        WindowFinish finish,
        int frostPercent,
        int tintPercent,
        ArgbColor baseColor,
        bool light)
    {
        float frost = Math.Clamp(frostPercent, 0, 100) / 100f;
        float tint = Math.Clamp(tintPercent, 0, 100) / 100f;
        bool clear = finish == WindowFinish.Blur;
        bool glass = finish == WindowFinish.Glass;
        var tintColor = clear ? (light ? White : Black) : baseColor;
        // Windows chooses the actual kernel. Adjust the wash and luminosity of the frosting.
        float tintOpacity = clear ? tint * .18f : glass ? tint * .46f : .19f + tint * .67f;
        float luminosityOpacity = clear ? .04f + frost * .48f : glass ? .08f + frost * .72f : .31f + frost * .65f;
        return new BackdropPaintState(baseColor, tintColor, tintOpacity, luminosityOpacity);
    }
}

/// <summary>
/// Monotonic, readability-guarded optical parameters derived from the user's main-window
/// AppearanceSettings for text-heavy secondary windows. Preserves slider binding while
/// preventing extreme refraction waves, neon saturation, or zero-dimming washouts behind text.
/// </summary>
internal readonly record struct SecondaryGlassLook(
    int Frost,
    int Tint,
    int Refraction,
    int Saturation)
{
    internal static SecondaryGlassLook Compute(int frost, int tint, int refraction, int saturation, bool isLight)
    {
        int clampedFrost = Math.Clamp(frost, 0, 100);
        int clampedTint = Math.Clamp(tint, 0, 100);
        int clampedRefraction = Math.Clamp(refraction, 0, 100);
        int clampedSaturation = Math.Clamp(saturation, 0, 100);

        int safeFrost = Math.Clamp(36 + (int)Math.Round(clampedFrost * 0.64), 36, 100);
        int safeTint = isLight
            ? Math.Clamp(38 + (int)Math.Round(clampedTint * 0.62), 38, 100)
            : Math.Clamp(28 + (int)Math.Round(clampedTint * 0.72), 28, 100);
        int safeRefraction = (int)Math.Round(clampedRefraction * 0.45);
        int safeSaturation = (int)Math.Round(clampedSaturation * 0.60);

        return new SecondaryGlassLook(safeFrost, safeTint, safeRefraction, safeSaturation);
    }

    internal static SecondaryGlassLook Compute(AppearanceSettings settings, bool isLight) =>
        Compute(settings.Frost, settings.Tint, settings.Refraction, settings.Saturation, isLight);
}

/// <summary>
/// Captures every appearance input that affects a secondary window's DWM backdrop,
/// live DComp glass attachment state, and root glaze.
/// </summary>
internal readonly record struct WindowMaterialSignature(
    bool IsLight,
    WindowFinish Finish,
    bool Translucent,
    ArgbColor CanvasColor,
    int Surface,
    int Frost,
    int Tint,
    bool LiveGlassAttached = false,
    double? BackdropLuma = null,
    int Refraction = 69,
    int Saturation = 62,
    bool LiveGlassRequested = false)
{
    private static double GentleCurve(double t) => 0.55 * t + 0.45 * t * t;

    private static int LerpInt(int from, int to, double t) =>
        Math.Clamp((int)Math.Round(from + (to - from) * Math.Clamp(t, 0d, 1d)), 0, 255);

    internal ArgbColor ComputeRootBackgroundColor(WindowFinish effectiveFinish) =>
        ComputeRootBackgroundColor(effectiveFinish, LiveGlassAttached);

    internal ArgbColor ComputeRootBackgroundColor(WindowFinish effectiveFinish, bool liveGlassAttached)
    {
        bool effectiveTranslucent = effectiveFinish != WindowFinish.Solid && Translucent;
        if (!effectiveTranslucent)
            return CanvasColor;

        double s = Math.Clamp(Surface, 0, 100) / 100d;
        double curved = GentleCurve(s);
        int opacity;
        if (liveGlassAttached)
        {
            if (IsLight)
            {
                int lightFloor = BackdropLuma is { } ll && double.IsFinite(ll)
                    ? LerpInt(168, 138, (Math.Clamp(ll, 0d, 1d) - 0.30) / 0.40)
                    : 148;
                opacity = LerpInt(lightFloor, 244, curved);
            }
            else
            {
                // Dark live liquid glass strictly honors the user's Surface slider (Surface=0 -> 0 alpha,
                // matching MainPage.Materials.cs without forcing a dark opacity floor).
                opacity = LerpInt(0, 240, curved);
                return new ArgbColor((byte)Math.Clamp(opacity, 0, 255), 0, 0, 0);
            }
        }
        else
        {
            int body = effectiveFinish switch
            {
                WindowFinish.Blur => 75,
                WindowFinish.Glass => 58,
                _ => 92
            };
            opacity = body + (int)((248 - body) * s);
            if (IsLight)
                opacity = Math.Max(134, opacity);
        }
        return new ArgbColor((byte)Math.Clamp(opacity, 0, 255), CanvasColor.R, CanvasColor.G, CanvasColor.B);
    }
}

/// <summary>
/// Unified translucent surface palette for all standalone secondary windows
/// (BilibiliHarvestWindow, RandomPickDeckWindow, ThemeCropperDialog, UsageStatsWindow,
/// WallpaperConfigWindow, WallpaperHdExportWindow, and future WorkshopBrowserWindow).
/// Responds to Surface, Frost, Light/Dark mode, and Solid/Low-Memory fallback.
/// </summary>
internal readonly record struct SecondaryGlassSurfacePalette(
    bool IsTranslucent,
    bool IsLight,
    ArgbColor Panel,
    ArgbColor PanelSubtle,
    ArgbColor Card,
    ArgbColor CardHover,
    ArgbColor SpecStrip,
    ArgbColor CoverFallback,
    ArgbColor BadgeOverlay,
    ArgbColor TextPrimary,
    ArgbColor TextSecondary,
    ArgbColor BorderHairline,
    ArgbColor TabActiveBackground,
    ArgbColor PillBackground,
    ArgbColor PillBorder)
{
    private static byte LerpByte(int from, int to, double t) =>
        (byte)Math.Clamp((int)Math.Round(from + (to - from) * Math.Clamp(t, 0d, 1d)), 0, 255);

    internal static SecondaryGlassSurfacePalette Compute(SecondaryThemeSignature signature)
    {
        var mat = signature.Material;
        bool translucent = mat.Translucent && mat.Finish != WindowFinish.Solid;
        if (!translucent)
        {
            var sideOpaque = new ArgbColor(255, signature.SideColor.R, signature.SideColor.G, signature.SideColor.B);
            var surfaceOpaque = new ArgbColor(255, signature.SurfaceColor.R, signature.SurfaceColor.G, signature.SurfaceColor.B);
            var canvasOpaque = new ArgbColor(255, mat.CanvasColor.R, mat.CanvasColor.G, mat.CanvasColor.B);
            return new SecondaryGlassSurfacePalette(
                IsTranslucent: false,
                IsLight: mat.IsLight,
                Panel: surfaceOpaque,
                PanelSubtle: sideOpaque,
                Card: surfaceOpaque,
                CardHover: signature.SelectionColor,
                SpecStrip: sideOpaque,
                CoverFallback: sideOpaque,
                BadgeOverlay: new ArgbColor(196, 0, 0, 0),
                TextPrimary: signature.TextPrimaryColor,
                TextSecondary: signature.TextSecondaryColor,
                BorderHairline: signature.BorderColor,
                TabActiveBackground: signature.SelectionColor,
                PillBackground: canvasOpaque,
                PillBorder: signature.BorderColor);
        }

        double s = Math.Clamp(mat.Surface, 0, 100) / 100d;
        double f = Math.Clamp(mat.Frost, 0, 100) / 100d;
        double t = 0.55 * s + 0.45 * f;

        if (mat.IsLight)
        {
            int lightBoost = mat.BackdropLuma is { } ll && double.IsFinite(ll)
                ? (int)Math.Round(Math.Clamp((0.55 - ll) / 0.40, 0d, 1d) * 20d)
                : (mat.LiveGlassAttached ? 6 : 0);
            byte panelA = (byte)Math.Min(228, LerpByte(164, 218, t) + lightBoost);
            byte cardA = (byte)Math.Min(218, LerpByte(160, 210, t) + lightBoost);
            byte hoverA = (byte)Math.Min(238, cardA + 24);
            byte stripA = (byte)Math.Min(222, LerpByte(158, 212, t) + lightBoost);
            byte pillA = LerpByte(148, 218, s);
            byte subtleA = LerpByte(96, 134, t);
            return new SecondaryGlassSurfacePalette(
                IsTranslucent: true,
                IsLight: true,
                Panel: new ArgbColor(panelA, 248, 250, 253),
                PanelSubtle: new ArgbColor(subtleA, 236, 241, 248),
                Card: new ArgbColor(cardA, 252, 253, 255),
                CardHover: new ArgbColor(hoverA, 255, 255, 255),
                SpecStrip: new ArgbColor(stripA, 232, 238, 246),
                CoverFallback: new ArgbColor(196, 224, 230, 238),
                BadgeOverlay: new ArgbColor(186, 15, 23, 42),
                TextPrimary: new ArgbColor(255, 18, 24, 34),
                TextSecondary: new ArgbColor(242, 42, 54, 72),
                BorderHairline: new ArgbColor(56, 20, 27, 38),
                TabActiveBackground: new ArgbColor(40, 20, 27, 38),
                PillBackground: new ArgbColor(pillA, 240, 244, 250),
                PillBorder: new ArgbColor(100, 20, 30, 50));
        }

        if (mat.LiveGlassAttached)
        {
            // Dark live liquid glass: 100% honors user's Surface slider on pure black base.
            // At Surface = 0, Panel/Card/SpecStrip/PillBackground/PanelSubtle base alpha all drop to 0
            // so the desktop liquid glass shines through cleanly while text, rims, and local hover remain crisp.
            byte livePanelA = LerpByte(0, 200, s);
            byte liveCardA = LerpByte(0, 192, s);
            byte liveHoverA = LerpByte(28, 220, s);
            byte liveStripA = LerpByte(0, 196, s);
            byte livePillA = LerpByte(0, 212, s);
            byte liveSubtleA = LerpByte(0, 64, s);
            return new SecondaryGlassSurfacePalette(
                IsTranslucent: true,
                IsLight: false,
                Panel: new ArgbColor(livePanelA, 0, 0, 0),
                PanelSubtle: new ArgbColor(liveSubtleA, 255, 255, 255),
                Card: new ArgbColor(liveCardA, 0, 0, 0),
                CardHover: new ArgbColor(liveHoverA, 255, 255, 255),
                SpecStrip: new ArgbColor(liveStripA, 0, 0, 0),
                CoverFallback: new ArgbColor(LerpByte(36, 184, s), 0, 0, 0),
                BadgeOverlay: new ArgbColor(186, 0, 0, 0),
                TextPrimary: new ArgbColor(255, 245, 247, 251),
                TextSecondary: new ArgbColor(242, 218, 227, 240),
                BorderHairline: new ArgbColor(62, 255, 255, 255),
                TabActiveBackground: new ArgbColor(54, 255, 255, 255),
                PillBackground: new ArgbColor(livePillA, 0, 0, 0),
                PillBorder: new ArgbColor(108, 255, 255, 255));
        }

        // Non-live dark translucent fallback (Acrylic / Blur / Glass waiting on frame 1):
        // keep smooth translucency scaling without dark live-glass interference.
        int darkBoost = mat.BackdropLuma is { } dl && double.IsFinite(dl)
            ? (int)Math.Round(Math.Clamp((dl - 0.45) / 0.40, 0d, 1d) * 26d)
            : 0;
        byte darkPanelA = (byte)Math.Min(216, LerpByte(148, 190, t) + darkBoost);
        byte darkCardA = (byte)Math.Min(208, LerpByte(150, 188, t) + darkBoost);
        byte darkHoverA = (byte)Math.Min(226, darkCardA + 28);
        byte darkStripA = (byte)Math.Min(210, LerpByte(146, 188, t) + darkBoost);
        byte darkPillA = LerpByte(132, 212, s);
        byte darkSubtleA = LerpByte(40, 68, t);
        return new SecondaryGlassSurfacePalette(
            IsTranslucent: true,
            IsLight: false,
            Panel: new ArgbColor(darkPanelA, 18, 24, 34),
            PanelSubtle: new ArgbColor(darkSubtleA, 255, 255, 255),
            Card: new ArgbColor(darkCardA, 20, 27, 38),
            CardHover: new ArgbColor(darkHoverA, 32, 43, 58),
            SpecStrip: new ArgbColor(darkStripA, 28, 39, 54),
            CoverFallback: new ArgbColor(184, 22, 28, 36),
            BadgeOverlay: new ArgbColor(186, 0, 0, 0),
            TextPrimary: new ArgbColor(255, 245, 247, 251),
            TextSecondary: new ArgbColor(242, 218, 227, 240),
            BorderHairline: new ArgbColor(62, 255, 255, 255),
            TabActiveBackground: new ArgbColor(54, 255, 255, 255),
            PillBackground: new ArgbColor(darkPillA, 16, 20, 30),
            PillBorder: new ArgbColor(108, 255, 255, 255));
    }
}

/// <summary>
/// Captures both the window material signature and resolved secondary-window palette colors so
/// spurious ThemeChanged notifications (e.g. MainWindow's DesktopGlass capture-state polling)
/// become zero-allocation no-ops instead of rebuilding brushes and repaints.
/// </summary>
internal readonly record struct SecondaryThemeSignature(
    WindowMaterialSignature Material,
    ArgbColor PrimaryColor,
    ArgbColor SurfaceColor,
    ArgbColor SideColor,
    ArgbColor TextPrimaryColor,
    ArgbColor TextSecondaryColor,
    ArgbColor BorderColor,
    ArgbColor SelectionColor);

internal enum RowListSyncKind
{
    NoOp,
    AppendTail,
    RemoveAt,
    ReplaceAll
}

internal readonly record struct RowListSyncPlan(RowListSyncKind Kind, int Index);

/// <summary>
/// Computes the minimal structural update needed to reconcile an observable row list
/// against a target sequence without needlessly clearing realized virtualized rows.
/// </summary>
internal static class RowListSyncPlanner
{
    internal static RowListSyncPlan Plan<TKey>(
        IReadOnlyList<TKey> current,
        IReadOnlyList<TKey> target,
        IEqualityComparer<TKey>? comparer = null)
    {
        comparer ??= EqualityComparer<TKey>.Default;
        int curCount = current.Count;
        int tgtCount = target.Count;

        if (curCount == tgtCount)
        {
            for (int i = 0; i < curCount; i++)
            {
                if (!comparer.Equals(current[i], target[i]))
                    return new RowListSyncPlan(RowListSyncKind.ReplaceAll, 0);
            }
            return new RowListSyncPlan(RowListSyncKind.NoOp, 0);
        }

        if (curCount < tgtCount)
        {
            for (int i = 0; i < curCount; i++)
            {
                if (!comparer.Equals(current[i], target[i]))
                    return new RowListSyncPlan(RowListSyncKind.ReplaceAll, 0);
            }
            return new RowListSyncPlan(RowListSyncKind.AppendTail, curCount);
        }

        if (curCount == tgtCount + 1)
        {
            int mismatch = -1;
            int ti = 0;
            for (int ci = 0; ci < curCount; ci++)
            {
                if (ti < tgtCount && comparer.Equals(current[ci], target[ti]))
                {
                    ti++;
                }
                else if (mismatch < 0)
                {
                    mismatch = ci;
                }
                else
                {
                    return new RowListSyncPlan(RowListSyncKind.ReplaceAll, 0);
                }
            }
            if (mismatch >= 0 && ti == tgtCount)
                return new RowListSyncPlan(RowListSyncKind.RemoveAt, mismatch);
        }

        return new RowListSyncPlan(RowListSyncKind.ReplaceAll, 0);
    }
}

/// <summary>
/// Normalized argument tuple sent to wall_glass.dll's wa_glass_apply ABI.
/// Used to skip redundant calls that would force rf-glass to invalidate and re-blur.
/// </summary>
internal readonly record struct DesktopGlassApplyKey(
    nint Hwnd,
    int Dark,
    int Frost,
    int Tint,
    int Bend,
    int Saturation,
    int Freeze)
{
    internal static DesktopGlassApplyKey Create(
        nint hwnd,
        bool day,
        int frost,
        int tint,
        int bend,
        int saturation,
        bool freezeBehind,
        int currentStatus,
        bool preserveProcessFreeze) =>
        new(
            hwnd,
            day ? 0 : 1,
            frost,
            tint,
            bend,
            saturation,
            freezeBehind && (currentStatus > 0 || preserveProcessFreeze) ? 1 : 0);
}

/// <summary>
/// Separates live-glass intent ("keep wall_glass.dll attached while waiting for frame 1"),
/// non-destructive suspend ("pause watch timer without detaching DComp/DXGI target on temporary
/// hide or secondary-window yield"), presentation ("swap SystemBackdrop to GlassUnderlay only
/// once Status &gt; 0"), and permanent teardown ("stop only when live glass is disabled or finish changes").
/// </summary>
internal readonly record struct DesktopGlassStepDecision(
    bool WantsLive,
    bool AttachOrApply,
    bool UseGlassUnderlay,
    bool StopGlass,
    bool SuspendGlass = false)
{
    internal static DesktopGlassStepDecision Evaluate(
        WindowFinish finish,
        bool realtimeGlass,
        bool hidden,
        bool secondaryYielded,
        bool applySucceeded,
        int glassStatus)
    {
        bool liveEnabled = finish == WindowFinish.Glass && realtimeGlass;
        if (!liveEnabled)
            return new DesktopGlassStepDecision(WantsLive: false, AttachOrApply: false, UseGlassUnderlay: false, StopGlass: true, SuspendGlass: false);

        if (hidden || secondaryYielded)
        {
            // Temporarily hidden/minimized or yielded to a foreground secondary window:
            // suspend polling without detaching wall_glass.dll or swapping SystemBackdrop so
            // DComp/DXGI targets and Composition handles are reused without churn.
            return new DesktopGlassStepDecision(
                WantsLive: false,
                AttachOrApply: false,
                UseGlassUnderlay: glassStatus > 0,
                StopGlass: false,
                SuspendGlass: true);
        }

        bool liveReady = applySucceeded && glassStatus > 0;
        return new DesktopGlassStepDecision(WantsLive: true, AttachOrApply: true, UseGlassUnderlay: liveReady, StopGlass: false, SuspendGlass: false);
    }
}

/// <summary>
/// Deterministic watch-timer polling cadence for <see cref="DesktopGlass"/>.
/// Uses responsive foreground polling while backing off cleanly when a window is not in the foreground,
/// and parks steady-state polling completely when unfocused, minimized/hidden, or fully occluded.
/// </summary>
internal static class DesktopGlassWatchPolicy
{
    internal const int StartingForegroundIntervalMs = 400;
    internal const int StartingBackgroundIntervalMs = 1600;
    internal const int RunningForegroundIntervalMs = 2400;
    internal const int RunningBackgroundIntervalMs = 4800;

    internal static int ComputeIntervalMs(int status, bool isForeground) => status <= 0
        ? (isForeground ? StartingForegroundIntervalMs : StartingBackgroundIntervalMs)
        : (isForeground ? RunningForegroundIntervalMs : RunningBackgroundIntervalMs);

    /// <summary>
    /// Returns true when the <see cref="DesktopGlass"/> status watcher can safely stop ticking
    /// without losing responsiveness (e.g. minimized/hidden, unfocused while already Running,
    /// unfocused and fully occluded while Starting, or unfocused while a sibling glass window
    /// owns foreground focus). Wakes immediately on window reactivation.
    /// </summary>
    internal static bool ShouldParkTimer(
        int status,
        bool isActive,
        bool isMinimizedOrHidden,
        bool isOccluded,
        bool hasFocusedSibling = false) =>
        isMinimizedOrHidden
        || (!isActive && status > 0)
        || (!isActive && isOccluded)
        || (!isActive && hasFocusedSibling);

    /// <summary>
    /// Returns true only when a secondary window may write its LookParams to rf-glass during Sync().
    /// Already-attached unfocused secondary windows MUST NOT call wa_glass_apply while MainWindow
    /// (or another foreground window) owns rf-glass's process-global LookParams; instead they defer
    /// resync until Activated.
    /// </summary>
    internal static bool ShouldApplySecondaryLookInSync(bool isActive, bool alreadyAttached) =>
        isActive || !alreadyAttached;
}

internal readonly record struct WindowBoundsRect(int Left, int Top, int Right, int Bottom)
{
    internal int Width => Right - Left;
    internal int Height => Bottom - Top;
    internal bool IsValid => Width > 0 && Height > 0;
}

internal static class DesktopGlassOcclusionMath
{
    internal static bool IsFullyOccluded(in WindowBoundsRect target, in WindowBoundsRect foreground) =>
        target.IsValid
        && foreground.IsValid
        && foreground.Left <= target.Left
        && foreground.Top <= target.Top
        && foreground.Right >= target.Right
        && foreground.Bottom >= target.Bottom;
}

/// <summary>
/// Tracks visible vs focused secondary live-glass windows so MainWindow only yields while a
/// secondary live-glass window is actually active in the foreground, and preserves process-wide
/// freeze-when-behind whenever unfocused secondary windows remain visible side-by-side.
/// </summary>
internal sealed class SecondaryLiveGlassCoordinator
{
    private readonly HashSet<nint> _visible = [];
    private nint _focused;

    internal int VisibleCount => _visible.Count;
    internal bool HasVisibleSecondary => _visible.Count > 0;
    internal nint FocusedSecondary => _focused;
    internal bool ShouldYieldMainWindow => _focused != 0 && _visible.Contains(_focused);

    internal bool ContainsVisible(nint hwnd) => hwnd != 0 && _visible.Contains(hwnd);
    internal bool Contains(nint hwnd) => ContainsVisible(hwnd);

    /// <summary>
    /// Returns true when another visible secondary live-glass window currently owns foreground focus,
    /// signaling that <paramref name="hwnd"/> should immediately downclock/park its watcher.
    /// </summary>
    internal bool HasFocusedSibling(nint hwnd) =>
        _focused != 0 && _focused != hwnd && _visible.Contains(_focused);

    /// <summary>
    /// Copies all visible secondary HWNDs other than <paramref name="focusedHwnd"/> into
    /// <paramref name="destination"/> so they can be proactively downclocked on focus handoff.
    /// </summary>
    internal int CopyOtherVisibleHwnds(nint focusedHwnd, List<nint> destination)
    {
        destination.Clear();
        foreach (nint hwnd in _visible)
        {
            if (hwnd != 0 && hwnd != focusedHwnd)
                destination.Add(hwnd);
        }
        return destination.Count;
    }

    internal bool HasMultipleVisibleGlassWindows(bool mainWindowVisible) =>
        _visible.Count >= 2 || (mainWindowVisible && _visible.Count >= 1);

    internal bool RegisterVisible(nint hwnd, bool isFocused)
    {
        if (hwnd == 0) return false;
        _visible.Add(hwnd);
        if (isFocused)
            _focused = hwnd;
        return true;
    }

    internal void SetFocus(nint hwnd, bool isFocused)
    {
        if (hwnd == 0) return;
        if (isFocused)
        {
            if (_visible.Contains(hwnd))
                _focused = hwnd;
        }
        else if (_focused == hwnd)
        {
            _focused = 0;
        }
    }

    internal bool Unregister(nint hwnd)
    {
        if (hwnd == 0) return false;
        bool removed = _visible.Remove(hwnd);
        if (_focused == hwnd)
            _focused = 0;
        return removed;
    }

    internal void Prune(Func<nint, bool> isAlive)
    {
        if (_visible.Count == 0)
        {
            _focused = 0;
            return;
        }
        _visible.RemoveWhere(h => h == 0 || !isAlive(h));
        if (_focused != 0 && !_visible.Contains(_focused))
            _focused = 0;
    }
}

/// <summary>
/// Pure-.NET state machine coordinating MainWindow auto-minimize when a secondary window
/// (e.g. WorkshopBrowserWindow) maximizes and clean MainWindow restore on hide/close,
/// without double-minimizing, stealing focus, or restoring behind another active maximized workbench.
/// </summary>
internal sealed class SecondaryMaximizeCoordinator
{
    private bool _autoMinimizedMain;

    internal bool HasAutoMinimizedMain => _autoMinimizedMain;

    internal bool OnSecondaryMaximizedChanged(bool isMaximized, bool isSecondaryVisible, bool mainCanMinimize)
    {
        if (isMaximized && isSecondaryVisible && mainCanMinimize)
        {
            _autoMinimizedMain = true;
            return true;
        }
        return false;
    }

    internal bool OnSecondaryHiddenOrClosed(bool mainIsMinimized, bool otherMaximizedSecondaryVisible)
    {
        if (!_autoMinimizedMain) return false;
        _autoMinimizedMain = false;
        return mainIsMinimized && !otherMaximizedSecondaryVisible;
    }

    internal void Reset() => _autoMinimizedMain = false;
}

/// <summary>
/// Pure state machine behind DesktopGlass tracking dedup cache, attachment, capture status,
/// non-destructive hide/yield suspension, focus-parked polling, foreground timeout counting,
/// and failure latch for offline regression testing.
/// </summary>
internal sealed class DesktopGlassSessionState
{
    internal const int ForegroundTimeoutChecks = 22;

    internal nint Window { get; private set; }
    internal int Status { get; private set; }
    internal bool Failed { get; private set; }
    internal bool Suspended { get; private set; }
    internal bool WatchParked { get; private set; }
    internal int Checks { get; private set; }
    internal DesktopGlassApplyKey? LastApplied { get; private set; }
    internal bool Attached => Window != 0 && !Failed && Status > 0;
    internal int ReportedStatus => Failed ? -1 : Status;

    internal bool ShouldSkipApply(DesktopGlassApplyKey key) =>
        !Suspended && Window == key.Hwnd && LastApplied == key;

    internal bool RecordApplySuccess(DesktopGlassApplyKey key, out bool isNewWindow, out bool wasSuspended)
    {
        wasSuspended = Suspended;
        Suspended = false;
        WatchParked = false;
        LastApplied = key;
        isNewWindow = Window != key.Hwnd;
        if (isNewWindow)
        {
            Window = key.Hwnd;
            Checks = 0;
            Status = 0;
        }
        return true;
    }

    internal bool RecordApplySuccess(DesktopGlassApplyKey key, out bool isNewWindow) =>
        RecordApplySuccess(key, out isNewWindow, out _);

    /// <summary>
    /// Synchronizes cached status with native wa_glass_status after resuming from a non-destructive
    /// Suspend() so a GPU device reset or pre-frame-1 hide cannot leave stale Running state.
    /// </summary>
    internal bool SyncNativeStatusOnResume(int nativeStatus, out nint detachedWindow)
    {
        detachedWindow = 0;
        if (Window == 0) return false;
        if (nativeStatus < 0)
        {
            detachedWindow = Stop(failed: true);
            return false;
        }
        Status = nativeStatus;
        Checks = 0;
        WatchParked = false;
        return true;
    }

    /// <summary>
    /// Stops steady-state polling while the window is unfocused or occluded without clearing
    /// <see cref="LastApplied"/> or detaching native targets. Returning focus from an external app
    /// wakes via read-only <see cref="ResumeWatch"/> with zero GPU blur invalidation.
    /// </summary>
    internal bool ParkWatch()
    {
        if (Window == 0 || Failed || Suspended) return false;
        WatchParked = true;
        Checks = 0;
        return true;
    }

    /// <summary>
    /// Resumes from <see cref="ParkWatch"/> using a read-only native <c>wa_glass_status</c> query
    /// (zero <c>wa_glass_apply</c> / GPU blur churn).
    /// </summary>
    internal bool ResumeWatch(int nativeStatus, out bool statusChanged, out bool failedNow, out nint detachedWindow)
    {
        statusChanged = false;
        failedNow = false;
        detachedWindow = 0;
        if (Window == 0 || Failed || Suspended) return false;
        WatchParked = false;
        Checks = 0;
        if (nativeStatus < 0)
        {
            detachedWindow = Stop(failed: true);
            failedNow = true;
            return true;
        }
        if (Status != nativeStatus)
        {
            Status = nativeStatus;
            statusChanged = true;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Invalidates the process-global LookParams dedup key without detaching or changing attachment state,
    /// so the next Apply() re-synchronizes this window's optics once another window has modified rf-glass.
    /// </summary>
    internal void InvalidateAppliedCache() => LastApplied = null;

    /// <summary>
    /// Pauses status polling while keeping the attached HWND and native DComp/DXGI target warm.
    /// Clears LastApplied so the next Apply() re-synchronizes LookParams and freeze-behind state.
    /// </summary>
    internal bool Suspend()
    {
        if (Window == 0 || Failed) return false;
        Suspended = true;
        WatchParked = false;
        Checks = 0;
        LastApplied = null;
        return true;
    }

    internal bool RecordCheck(int state, bool isForeground, out bool statusChanged, out bool failedNow, out nint detachedWindow)
    {
        statusChanged = false;
        failedNow = false;
        detachedWindow = 0;
        if (Window == 0 || Suspended) return false;
        if (state < 0 || (state == 0 && isForeground && ++Checks > ForegroundTimeoutChecks))
        {
            detachedWindow = Stop(failed: true);
            failedNow = true;
            return true;
        }
        if (Status == state)
            return false;
        Status = state;
        Checks = 0;
        statusChanged = true;
        return true;
    }

    internal nint Stop(bool failed = false)
    {
        nint previousWindow = Window;
        Window = 0;
        Status = 0;
        Failed = failed;
        Suspended = false;
        WatchParked = false;
        Checks = 0;
        LastApplied = null;
        return previousWindow;
    }
}

internal enum RestoreExclusionGuardAction
{
    None,
    SetExcludeFromCapture,
    ScheduleRelease,
    ClearAffinityNow,
    AbandonWithoutClearing
}

/// <summary>
/// Pure-.NET state machine guarding <c>CaptureMode::Session</c> live-glass windows
/// (<c>wa_glass_status == 1</c>) against WGC self-capture feedback loops during DWM's
/// minimize-to-restore transition animation. Arms temporary <c>WDA_EXCLUDEFROMCAPTURE</c>
/// while minimized/hidden so DWM's animated transition visual clone cannot capture the
/// window's own live glass SwapChain, then restores <c>WDA_NONE</c> after the transition
/// settles (unless native fell back to <c>CaptureMode::Affinity</c>, <c>status == 2</c>).
/// </summary>
internal sealed class DesktopGlassRestoreExclusionGuard
{
    internal const int SessionCaptureStatus = 1;
    internal const int AffinityCaptureStatus = 2;
    internal const int RestoreAnimationHoldMs = 350;
    internal const int NoAnimationSettleMs = 80;

    internal nint ArmedHwnd { get; private set; }
    internal bool IsArmed => ArmedHwnd != 0;
    internal bool ReleasePending { get; private set; }

    internal RestoreExclusionGuardAction Arm(nint hwnd, int nativeStatus)
    {
        if (hwnd == 0 || nativeStatus != SessionCaptureStatus)
            return RestoreExclusionGuardAction.None;

        ReleasePending = false;
        if (ArmedHwnd == hwnd)
            return RestoreExclusionGuardAction.None;

        ArmedHwnd = hwnd;
        return RestoreExclusionGuardAction.SetExcludeFromCapture;
    }

    internal void OnSuspend()
    {
        ReleasePending = false;
    }

    internal RestoreExclusionGuardAction OnResumed(
        nint hwnd,
        int nativeStatus,
        bool animationsEnabled,
        out int delayMs,
        out nint hwndToClear)
    {
        delayMs = 0;
        hwndToClear = 0;
        if (ArmedHwnd == 0)
            return RestoreExclusionGuardAction.None;

        if (hwnd != 0 && ArmedHwnd != hwnd)
        {
            hwndToClear = ArmedHwnd;
            ArmedHwnd = 0;
            ReleasePending = false;
            return RestoreExclusionGuardAction.ClearAffinityNow;
        }

        if (nativeStatus == AffinityCaptureStatus)
        {
            ArmedHwnd = 0;
            ReleasePending = false;
            return RestoreExclusionGuardAction.AbandonWithoutClearing;
        }

        if (nativeStatus < 0)
        {
            hwndToClear = ArmedHwnd;
            ArmedHwnd = 0;
            ReleasePending = false;
            return RestoreExclusionGuardAction.ClearAffinityNow;
        }

        ReleasePending = true;
        delayMs = animationsEnabled ? RestoreAnimationHoldMs : NoAnimationSettleMs;
        return RestoreExclusionGuardAction.ScheduleRelease;
    }

    internal RestoreExclusionGuardAction OnReleaseTimerElapsed(int nativeStatus, out nint hwndToClear)
    {
        hwndToClear = 0;
        ReleasePending = false;
        if (ArmedHwnd == 0)
            return RestoreExclusionGuardAction.None;

        nint armed = ArmedHwnd;
        ArmedHwnd = 0;
        if (nativeStatus == AffinityCaptureStatus)
            return RestoreExclusionGuardAction.AbandonWithoutClearing;

        hwndToClear = armed;
        return RestoreExclusionGuardAction.ClearAffinityNow;
    }

    internal nint OnStop()
    {
        nint armed = ArmedHwnd;
        ArmedHwnd = 0;
        ReleasePending = false;
        return armed;
    }
}

/// <summary>
/// Pure-.NET target filter determining whether a Win32 HWND is a floating overlay owned by
/// this process that must be excluded from <c>wall_glass.dll</c> desktop capture while live
/// glass is active. Only matches top-level windows belonging to our own PID that are either
/// explicitly registered overlays (e.g. <c>ToastNotificationWindow</c>) or WinUI 3 windowed
/// popups (<c>Xaml_WindowedPopupClass</c>: MenuFlyout, Flyout, ComboBox, ToolTip, TeachingTip).
/// Never matches foreign-process windows, child HWNDs, or normal application windows.
/// </summary>
internal static class LiveGlassOverlayTargetPolicy
{
    internal const string WindowedPopupClassName = "Xaml_WindowedPopupClass";

    internal static bool ShouldExcludeWindow(
        nint hwnd,
        uint ownerPid,
        uint currentPid,
        bool isChildWindow,
        ReadOnlySpan<char> className,
        bool isRegisteredOverlay)
    {
        if (hwnd == 0 || ownerPid == 0 || ownerPid != currentPid || isChildWindow)
            return false;
        if (isRegisteredOverlay)
            return true;
        return className.Equals(WindowedPopupClassName.AsSpan(), StringComparison.Ordinal);
    }

    internal static bool ShouldExcludeWindow(
        nint hwnd,
        uint ownerPid,
        uint currentPid,
        bool isChildWindow,
        string? className,
        bool isRegisteredOverlay) =>
        ShouldExcludeWindow(hwnd, ownerPid, currentPid, isChildWindow, className.AsSpan(), isRegisteredOverlay);
}

/// <summary>
/// Pure-.NET state machine coordinating <c>WDA_EXCLUDEFROMCAPTURE</c> on floating overlays
/// (<c>ToastNotificationWindow</c> + <c>Xaml_WindowedPopupClass</c>) while any live-glass
/// host window (<c>MainWindow</c> or secondary window) is actively capturing the desktop,
/// and restoring <c>WDA_NONE</c> cleanly whenever live glass turns off or all live-glass
/// windows hide/minimize.
/// </summary>
internal sealed class LiveGlassOverlayExclusionState
{
    private readonly HashSet<nint> _activeGlassHosts = [];
    private readonly HashSet<nint> _registeredOverlays = [];
    private readonly HashSet<nint> _excludedHwnds = [];

    internal bool IsLiveGlassActive => _activeGlassHosts.Count > 0;
    internal int ActiveGlassHostCount => _activeGlassHosts.Count;
    internal int RegisteredOverlayCount => _registeredOverlays.Count;
    internal int ExcludedCount => _excludedHwnds.Count;

    internal bool IsActiveGlassHost(nint hwnd) => hwnd != 0 && _activeGlassHosts.Contains(hwnd);
    internal bool IsRegisteredOverlay(nint hwnd) => hwnd != 0 && _registeredOverlays.Contains(hwnd);
    internal bool IsExcluded(nint hwnd) => hwnd != 0 && _excludedHwnds.Contains(hwnd);

    internal void SetGlassHostActive(
        nint hostHwnd,
        bool active,
        out bool transitionToActive,
        out bool transitionToInactive,
        List<nint> hwndsToApplyExclude,
        List<nint> hwndsToRestoreNone)
    {
        transitionToActive = false;
        transitionToInactive = false;
        hwndsToApplyExclude.Clear();
        hwndsToRestoreNone.Clear();
        if (hostHwnd == 0)
            return;

        bool wasActive = _activeGlassHosts.Count > 0;
        if (active)
        {
            _activeGlassHosts.Add(hostHwnd);
            // Host windows manage their own capture affinity via wall_glass.dll / restore guard.
            _excludedHwnds.Remove(hostHwnd);
            _registeredOverlays.Remove(hostHwnd);
        }
        else
        {
            _activeGlassHosts.Remove(hostHwnd);
        }

        bool isNowActive = _activeGlassHosts.Count > 0;
        if (!wasActive && isNowActive)
        {
            transitionToActive = true;
            foreach (nint overlay in _registeredOverlays)
            {
                if (overlay != 0 && !_activeGlassHosts.Contains(overlay) && _excludedHwnds.Add(overlay))
                    hwndsToApplyExclude.Add(overlay);
            }
        }
        else if (wasActive && !isNowActive)
        {
            transitionToInactive = true;
            foreach (nint excluded in _excludedHwnds)
            {
                if (excluded != 0)
                    hwndsToRestoreNone.Add(excluded);
            }
            _excludedHwnds.Clear();
        }
    }

    internal bool RegisterOverlay(nint overlayHwnd)
    {
        if (overlayHwnd == 0 || _activeGlassHosts.Contains(overlayHwnd))
            return false;
        _registeredOverlays.Add(overlayHwnd);
        return IsLiveGlassActive && _excludedHwnds.Add(overlayHwnd);
    }

    internal bool SyncRegisteredOverlay(nint overlayHwnd)
    {
        if (overlayHwnd == 0 || _activeGlassHosts.Contains(overlayHwnd))
            return false;
        if (!_registeredOverlays.Contains(overlayHwnd))
            _registeredOverlays.Add(overlayHwnd);
        return IsLiveGlassActive && _excludedHwnds.Add(overlayHwnd);
    }

    internal bool UnregisterOverlay(nint overlayHwnd)
    {
        if (overlayHwnd == 0)
            return false;
        _registeredOverlays.Remove(overlayHwnd);
        return _excludedHwnds.Remove(overlayHwnd);
    }

    internal bool TryTrackPopupCandidate(
        nint hwnd,
        uint ownerPid,
        uint currentPid,
        bool isChildWindow,
        ReadOnlySpan<char> className)
    {
        if (!IsLiveGlassActive || hwnd == 0 || _activeGlassHosts.Contains(hwnd) || _excludedHwnds.Contains(hwnd))
            return false;
        bool isRegistered = _registeredOverlays.Contains(hwnd);
        if (!LiveGlassOverlayTargetPolicy.ShouldExcludeWindow(hwnd, ownerPid, currentPid, isChildWindow, className, isRegistered))
            return false;
        return _excludedHwnds.Add(hwnd);
    }

    internal bool TryTrackPopupCandidate(
        nint hwnd,
        uint ownerPid,
        uint currentPid,
        bool isChildWindow,
        string? className) =>
        TryTrackPopupCandidate(hwnd, ownerPid, currentPid, isChildWindow, className.AsSpan());

    internal void RollbackExcluded(nint hwnd)
    {
        if (hwnd != 0)
            _excludedHwnds.Remove(hwnd);
    }

    internal void OnWindowDestroyed(nint hwnd)
    {
        if (hwnd == 0)
            return;
        _excludedHwnds.Remove(hwnd);
        _registeredOverlays.Remove(hwnd);
    }

    internal bool PruneDeadWindows(Func<nint, bool> isWindowAlive, List<nint> hwndsToRestoreNone)
    {
        hwndsToRestoreNone.Clear();
        bool wasActive = _activeGlassHosts.Count > 0;
        _activeGlassHosts.RemoveWhere(h => h == 0 || !isWindowAlive(h));
        _registeredOverlays.RemoveWhere(h => h == 0 || !isWindowAlive(h));
        _excludedHwnds.RemoveWhere(h => h == 0 || !isWindowAlive(h));

        bool isNowActive = _activeGlassHosts.Count > 0;
        if (wasActive && !isNowActive)
        {
            foreach (nint excluded in _excludedHwnds)
            {
                if (excluded != 0)
                    hwndsToRestoreNone.Add(excluded);
            }
            _excludedHwnds.Clear();
            return true;
        }
        return false;
    }

    internal void ResetAll(List<nint> hwndsToRestoreNone)
    {
        hwndsToRestoreNone.Clear();
        foreach (nint excluded in _excludedHwnds)
        {
            if (excluded != 0)
                hwndsToRestoreNone.Add(excluded);
        }
        _excludedHwnds.Clear();
        _registeredOverlays.Clear();
        _activeGlassHosts.Clear();
    }
}

/// <summary>
/// Neutral frosted dark/light surface specification for transient floating overlays
/// (<c>ToastNotificationWindow</c>) so they never inherit saturated <c>artworkTint</c>
/// canvas colors or ultra-low Surface=0 opacity that would wash out or amplify blue tint.
/// </summary>
internal readonly record struct ToastSurfaceStyle(
    bool UseFrostedBackdrop,
    WindowFinish BackdropFinish,
    int BackdropFrost,
    int BackdropTint,
    ArgbColor BackdropBaseColor,
    ArgbColor RootBackgroundColor)
{
    internal static readonly ArgbColor NeutralDarkBackdropBase = new(255, 24, 27, 32);
    internal static readonly ArgbColor NeutralDarkFrostedGlaze = new(168, 24, 27, 32);
    internal static readonly ArgbColor NeutralDarkOpaque = new(255, 28, 32, 38);

    internal static readonly ArgbColor NeutralLightBackdropBase = new(255, 246, 247, 250);
    internal static readonly ArgbColor NeutralLightFrostedGlaze = new(196, 248, 249, 251);
    internal static readonly ArgbColor NeutralLightOpaque = new(255, 248, 249, 251);

    internal static ToastSurfaceStyle Compute(
        bool isLight,
        bool translucent,
        bool highContrast,
        bool acrylicSupported,
        int frost,
        int tint,
        ArgbColor highContrastBackground)
    {
        if (highContrast)
        {
            return new ToastSurfaceStyle(
                UseFrostedBackdrop: false,
                BackdropFinish: WindowFinish.Solid,
                BackdropFrost: 0,
                BackdropTint: 0,
                BackdropBaseColor: highContrastBackground,
                RootBackgroundColor: highContrastBackground);
        }

        if (!translucent || !acrylicSupported)
        {
            var opaque = isLight ? NeutralLightOpaque : NeutralDarkOpaque;
            return new ToastSurfaceStyle(
                UseFrostedBackdrop: false,
                BackdropFinish: WindowFinish.Solid,
                BackdropFrost: 0,
                BackdropTint: 0,
                BackdropBaseColor: opaque,
                RootBackgroundColor: opaque);
        }

        return new ToastSurfaceStyle(
            UseFrostedBackdrop: true,
            BackdropFinish: WindowFinish.Acrylic,
            BackdropFrost: Math.Clamp(frost, 48, 82),
            BackdropTint: Math.Clamp(tint, 38, 68),
            BackdropBaseColor: isLight ? NeutralLightBackdropBase : NeutralDarkBackdropBase,
            RootBackgroundColor: isLight ? NeutralLightFrostedGlaze : NeutralDarkFrostedGlaze);
    }
}
