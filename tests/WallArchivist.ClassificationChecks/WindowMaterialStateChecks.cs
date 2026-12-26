using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class WindowMaterialStateChecks
{
    public static void Run(Action<bool, string> check)
    {
        var darkCanvas = new ArgbColor(255, 7, 29, 41);
        var lightCanvas = new ArgbColor(255, 233, 246, 247);

        // 1. BackdropPaintState deterministic equality and finish-specific math.
        var acrylic1 = BackdropPaintState.Compute(WindowFinish.Acrylic, frostPercent: 31, tintPercent: 45, darkCanvas, light: false);
        var acrylic2 = BackdropPaintState.Compute(WindowFinish.Acrylic, frostPercent: 31, tintPercent: 45, darkCanvas, light: false);
        var acrylicLightFlag = BackdropPaintState.Compute(WindowFinish.Acrylic, frostPercent: 31, tintPercent: 45, darkCanvas, light: true);
        check(acrylic1 == acrylic2,
            "Identical Acrylic backdrop inputs produce equal BackdropPaintState");
        check(acrylic1 == acrylicLightFlag,
            "Acrylic tint color derives from base color so irrelevant light-flag flips stay equal");
        check(acrylic1.FallbackColor == darkCanvas && acrylic1.TintColor == darkCanvas,
            "Acrylic uses base canvas color for both FallbackColor and TintColor");

        var acrylicDifferentFrost = BackdropPaintState.Compute(WindowFinish.Acrylic, frostPercent: 55, tintPercent: 45, darkCanvas, light: false);
        var acrylicDifferentTint = BackdropPaintState.Compute(WindowFinish.Acrylic, frostPercent: 31, tintPercent: 70, darkCanvas, light: false);
        var glassState = BackdropPaintState.Compute(WindowFinish.Glass, frostPercent: 31, tintPercent: 45, darkCanvas, light: false);
        check(acrylic1 != acrylicDifferentFrost,
            "Changing frost percent changes BackdropPaintState");
        check(acrylic1 != acrylicDifferentTint,
            "Changing tint percent changes BackdropPaintState");
        check(acrylic1 != glassState,
            "Changing WindowFinish from Acrylic to Glass changes BackdropPaintState");

        // 2. Blur finish switches TintColor between Black (dark) and White (light).
        var blurDark = BackdropPaintState.Compute(WindowFinish.Blur, frostPercent: 30, tintPercent: 40, darkCanvas, light: false);
        var blurLight = BackdropPaintState.Compute(WindowFinish.Blur, frostPercent: 30, tintPercent: 40, darkCanvas, light: true);
        check(blurDark.TintColor == BackdropPaintState.Black && blurLight.TintColor == BackdropPaintState.White && blurDark != blurLight,
            "Blur finish uses Black tint in dark mode and White tint in light mode");

        // 3. Out-of-range frost/tint percentages clamp identically to [0, 100].
        var clampedLow = BackdropPaintState.Compute(WindowFinish.Glass, frostPercent: -10, tintPercent: -5, darkCanvas, light: false);
        var zeroBound = BackdropPaintState.Compute(WindowFinish.Glass, frostPercent: 0, tintPercent: 0, darkCanvas, light: false);
        var clampedHigh = BackdropPaintState.Compute(WindowFinish.Glass, frostPercent: 150, tintPercent: 200, darkCanvas, light: false);
        var hundredBound = BackdropPaintState.Compute(WindowFinish.Glass, frostPercent: 100, tintPercent: 100, darkCanvas, light: false);
        check(clampedLow == zeroBound && clampedHigh == hundredBound,
            "BackdropPaintState clamps out-of-range frost and tint percentages cleanly");

        // 4. WindowMaterialSignature & ComputeRootBackgroundColor.
        var sigGlassDark = new WindowMaterialSignature(
            IsLight: false, Finish: WindowFinish.Glass, Translucent: true,
            CanvasColor: darkCanvas, Surface: 38, Frost: 31, Tint: 45);
        var sigGlassDarkCopy = new WindowMaterialSignature(
            IsLight: false, Finish: WindowFinish.Glass, Translucent: true,
            CanvasColor: darkCanvas, Surface: 38, Frost: 31, Tint: 45);
        check(sigGlassDark == sigGlassDarkCopy,
            "Identical WindowMaterialSignature values compare equal (spurious ThemeChanged skips Sync)");

        var solidBg = sigGlassDark.ComputeRootBackgroundColor(WindowFinish.Solid);
        check(solidBg == darkCanvas,
            "Solid effective finish returns opaque CanvasColor");

        var nonTranslucentSig = sigGlassDark with { Translucent = false };
        check(nonTranslucentSig.ComputeRootBackgroundColor(WindowFinish.Glass) == darkCanvas,
            "Translucent=false returns opaque CanvasColor");

        var glassDarkBg = sigGlassDark.ComputeRootBackgroundColor(WindowFinish.Glass);
        byte expectedGlassAlpha = (byte)(58 + (int)((248 - 58) * 38 / 100d));
        check(glassDarkBg == new ArgbColor(expectedGlassAlpha, darkCanvas.R, darkCanvas.G, darkCanvas.B),
            "Dark Glass root glaze alpha matches exact surface formula");

        var lightGlassLowSurface = new WindowMaterialSignature(
            IsLight: true, Finish: WindowFinish.Glass, Translucent: true,
            CanvasColor: lightCanvas, Surface: 0, Frost: 31, Tint: 45);
        var lightBg = lightGlassLowSurface.ComputeRootBackgroundColor(WindowFinish.Glass);
        check(lightBg.A == 134 && lightBg.R == lightCanvas.R && lightBg.G == lightCanvas.G && lightBg.B == lightCanvas.B,
            "Light mode translucent root glaze enforces minimum 134 alpha floor");

        // 5. SecondaryThemeSignature equality distinguishes accent/palette changes from spurious storms.
        var accentA = new ArgbColor(255, 86, 222, 219);
        var accentB = new ArgbColor(255, 151, 171, 255);
        var surface = new ArgbColor(200, 18, 30, 42);
        var side = new ArgbColor(255, 12, 24, 34);
        var textPrimary = new ArgbColor(255, 245, 247, 251);
        var textSecondary = new ArgbColor(255, 200, 212, 224);
        var border = new ArgbColor(32, 255, 255, 255);
        var selection = new ArgbColor(255, 25, 58, 66);

        var sec1 = new SecondaryThemeSignature(sigGlassDark, accentA, surface, side, textPrimary, textSecondary, border, selection);
        var sec2 = new SecondaryThemeSignature(sigGlassDarkCopy, accentA, surface, side, textPrimary, textSecondary, border, selection);
        var secAccentChanged = sec1 with { PrimaryColor = accentB };
        check(sec1 == sec2,
            "SecondaryThemeSignature matches across identical ThemeChanged storms");
        check(sec1 != secAccentChanged && sec1.Material == secAccentChanged.Material,
            "Accent-only theme change invalidates SecondaryThemeSignature without invalidating WindowMaterialSignature");

        // 6. RowListSyncPlanner prevents unnecessary ItemsRepeater clears during scan & re-search.
        var emptyPlan = RowListSyncPlanner.Plan<string>([], [], StringComparer.Ordinal);
        check(emptyPlan.Kind == RowListSyncKind.NoOp,
            "Empty current and empty target produces NoOp");

        var samePlan = RowListSyncPlanner.Plan(["a", "b", "c"], ["a", "b", "c"], StringComparer.Ordinal);
        check(samePlan.Kind == RowListSyncKind.NoOp,
            "Identical sequence (scan complete / ExecuteActions) produces NoOp without clearing rows");

        var appendPlan = RowListSyncPlanner.Plan(["a", "b"], ["a", "b", "c", "d"], StringComparer.Ordinal);
        check(appendPlan.Kind == RowListSyncKind.AppendTail && appendPlan.Index == 2,
            "Strict prefix growth produces AppendTail starting at current count");

        var appendFromEmpty = RowListSyncPlanner.Plan<string>([], ["a", "b"], StringComparer.Ordinal);
        check(appendFromEmpty.Kind == RowListSyncKind.AppendTail && appendFromEmpty.Index == 0,
            "Empty-to-populated produces AppendTail from index 0");

        var removeFirst = RowListSyncPlanner.Plan(["a", "b", "c"], ["b", "c"], StringComparer.Ordinal);
        var removeMid = RowListSyncPlanner.Plan(["a", "b", "c"], ["a", "c"], StringComparer.Ordinal);
        var removeLast = RowListSyncPlanner.Plan(["a", "b", "c"], ["a", "b"], StringComparer.Ordinal);
        check(removeFirst == new RowListSyncPlan(RowListSyncKind.RemoveAt, 0)
            && removeMid == new RowListSyncPlan(RowListSyncKind.RemoveAt, 1)
            && removeLast == new RowListSyncPlan(RowListSyncKind.RemoveAt, 2),
            "Single-item removal (e.g. re-searched item moved buckets) produces targeted RemoveAt");

        var tabSwitch = RowListSyncPlanner.Plan(["a", "b"], ["x", "y"], StringComparer.Ordinal);
        var reorder = RowListSyncPlanner.Plan(["a", "b", "c"], ["a", "c", "b"], StringComparer.Ordinal);
        var multiRemove = RowListSyncPlanner.Plan(["a", "b", "c"], ["a"], StringComparer.Ordinal);
        check(tabSwitch.Kind == RowListSyncKind.ReplaceAll
            && reorder.Kind == RowListSyncKind.ReplaceAll
            && multiRemove.Kind == RowListSyncKind.ReplaceAll,
            "Tab switches, reorders, and multi-item removals fall back cleanly to ReplaceAll");

        // 7. Live wall_glass.dll dark mode strictly honors Surface=0 (alpha=0, matching MainPage.Materials.cs),
        // while Light mode retains white-frost readability floors.
        var sigLiveDark = sigGlassDark with { LiveGlassAttached = true };
        check(sigLiveDark != sigGlassDark,
            "Flipping LiveGlassAttached invalidates WindowMaterialSignature so Sync swaps FrostedBackdrop <-> GlassUnderlay");

        var sigLiveDarkZero = sigLiveDark with { Surface = 0, Frost = 31, Tint = 0 };
        var liveDarkZeroBg = sigLiveDarkZero.ComputeRootBackgroundColor(WindowFinish.Glass);
        check(liveDarkZeroBg.A == 0 && liveDarkZeroBg.R == 0 && liveDarkZeroBg.G == 0 && liveDarkZeroBg.B == 0,
            "Live wall_glass.dll dark root glaze respects Surface=0 with zero opacity floor (pure transparent black base)");

        var liveDarkBg = sigLiveDark.ComputeRootBackgroundColor(WindowFinish.Glass);
        check(liveDarkBg.A > liveDarkZeroBg.A && liveDarkBg.A < 240,
            "Live wall_glass.dll dark root glaze scales monotonically from 0 as Surface increases");

        var liveDarkBright = sigLiveDarkZero with { BackdropLuma = 0.85 };
        var liveDarkCalm = sigLiveDarkZero with { BackdropLuma = 0.15 };
        check(liveDarkBright.ComputeRootBackgroundColor(WindowFinish.Glass).A == 0
            && liveDarkCalm.ComputeRootBackgroundColor(WindowFinish.Glass).A == 0,
            "Live wall_glass.dll dark root glaze never re-introduces a dark floor at Surface=0 regardless of BackdropLuma");

        var liveLightLow = new WindowMaterialSignature(
            IsLight: true, Finish: WindowFinish.Glass, Translucent: true,
            CanvasColor: lightCanvas, Surface: 0, Frost: 31, Tint: 45, LiveGlassAttached: true);
        check(liveLightLow.ComputeRootBackgroundColor(WindowFinish.Glass).A == 148,
            "Live wall_glass.dll light root glaze preserves readable 148 white-frost floor at Surface=0");

        var liveLightDarkDesktop = liveLightLow with { BackdropLuma = 0.15 };
        check(liveLightDarkDesktop.ComputeRootBackgroundColor(WindowFinish.Glass).A == 168,
            "Live wall_glass.dll light root glaze boosts white-frost alpha over dark backdrops");

        check((sigLiveDark with { Refraction = 25 }) != sigLiveDark
            && (sigLiveDark with { Saturation = 25 }) != sigLiveDark
            && (sigLiveDark with { BackdropLuma = 0.8 }) != sigLiveDark,
            "Refraction, Saturation, and BackdropLuma invalidate WindowMaterialSignature cleanly");

        // 8. SecondaryGlassSurfacePalette: dark LiveGlassAttached honors Surface=0 (0 alpha on pure black),
        // while Light mode and non-live dark fallback preserve crisp readability.
        var darkSec = new SecondaryThemeSignature(sigLiveDark, accentA, surface, side, textPrimary, textSecondary, border, selection);
        var darkPalette = SecondaryGlassSurfacePalette.Compute(darkSec);
        check(darkPalette.IsTranslucent && !darkPalette.IsLight,
            "Dark live-glass signature produces translucent dark SecondaryGlassSurfacePalette");
        check(darkPalette.Panel.A is > 0 and <= 200 && darkPalette.Card.A is > 0 and <= 192 && darkPalette.SpecStrip.A is > 0 and <= 196,
            $"Dark live-glass Panel/Card/SpecStrip scale smoothly with Surface (got {darkPalette.Panel.A}/{darkPalette.Card.A}/{darkPalette.SpecStrip.A})");
        check(darkPalette.BorderHairline.A >= 56 && darkPalette.TextPrimary.A == 255 && darkPalette.TextSecondary.A >= 240,
            "Dark live-glass palette keeps crisp hairline rim and high-legibility text alphas");

        var darkZeroPalette = SecondaryGlassSurfacePalette.Compute(darkSec with { Material = sigLiveDarkZero });
        var darkBrightPalette = SecondaryGlassSurfacePalette.Compute(darkSec with { Material = liveDarkBright });
        check(darkZeroPalette.Panel.A == 0 && darkZeroPalette.Card.A == 0 && darkZeroPalette.SpecStrip.A == 0
            && darkZeroPalette.PillBackground.A == 0 && darkZeroPalette.PanelSubtle.A == 0
            && darkZeroPalette.Panel is { R: 0, G: 0, B: 0 } && darkZeroPalette.Card is { R: 0, G: 0, B: 0 },
            $"Dark live-glass Surface=0 produces true zero-alpha Panel/Card/SpecStrip/Pill on pure black (got {darkZeroPalette.Panel.A}/{darkZeroPalette.Card.A}/{darkZeroPalette.SpecStrip.A})");
        check(darkBrightPalette.Panel.A == 0 && darkBrightPalette.Card.A == 0,
            "Dark live-glass Surface=0 stays true transparent even when BackdropLuma is bright");

        var lightSig = new WindowMaterialSignature(
            IsLight: true, Finish: WindowFinish.Glass, Translucent: true,
            CanvasColor: lightCanvas, Surface: 38, Frost: 31, Tint: 45, LiveGlassAttached: true);
        var lightPalette = SecondaryGlassSurfacePalette.Compute(darkSec with { Material = lightSig });
        check(lightPalette.IsTranslucent && lightPalette.IsLight,
            "Light glass signature produces translucent light SecondaryGlassSurfacePalette");
        check(lightPalette.Panel.A is >= 164 and <= 228 && lightPalette.Card.A is >= 160 and <= 218 && lightPalette.SpecStrip.A is >= 158 and <= 222 && lightPalette.PanelSubtle.A <= 125,
            $"Light glass Panel/Card/SpecStrip stay airy within white-frost bounds (got {lightPalette.Panel.A}/{lightPalette.Card.A}/{lightPalette.SpecStrip.A})");

        // Explicit Surface=0, Frost=0 checks: non-live dark fallback keeps Acrylic readability, Light keeps white frost.
        var darkExtremeSig = sigGlassDark with { Surface = 0, Frost = 0, Tint = 0, LiveGlassAttached = false, BackdropLuma = null };
        var darkExtremePalette = SecondaryGlassSurfacePalette.Compute(darkSec with { Material = darkExtremeSig });
        check(darkExtremePalette.Panel.A >= 148 && darkExtremePalette.Card.A >= 150 && darkExtremePalette.SpecStrip.A >= 146,
            $"Non-live dark translucent fallback keeps Panel>=148, Card>=150, SpecStrip>=146 (got {darkExtremePalette.Panel.A}/{darkExtremePalette.Card.A}/{darkExtremePalette.SpecStrip.A})");

        var lightExtremeSig = lightSig with { Surface = 0, Frost = 0, Tint = 0, LiveGlassAttached = false, BackdropLuma = null };
        var lightExtremePalette = SecondaryGlassSurfacePalette.Compute(darkSec with { Material = lightExtremeSig });
        check(lightExtremePalette.Panel.A >= 164 && lightExtremePalette.Card.A >= 160 && lightExtremePalette.SpecStrip.A >= 158,
            $"Light translucent Surface=0, Frost=0 preserves Panel>=164, Card>=160, SpecStrip>=158 (got {lightExtremePalette.Panel.A}/{lightExtremePalette.Card.A}/{lightExtremePalette.SpecStrip.A})");

        var solidSec = darkSec with { Material = sigGlassDark with { Finish = WindowFinish.Solid, Translucent = false } };
        var solidPalette = SecondaryGlassSurfacePalette.Compute(solidSec);
        check(!solidPalette.IsTranslucent
            && solidPalette.Panel.A == 255
            && solidPalette.Card.A == 255
            && solidPalette.SpecStrip.A == 255
            && solidPalette.PillBackground.A == 255,
            "Solid / Low-Memory fallback produces strictly opaque SecondaryGlassSurfacePalette");

        var highSurfacePalette = SecondaryGlassSurfacePalette.Compute(
            darkSec with { Material = sigLiveDark with { Surface = 95, Frost = 85 } });
        var lowSurfacePalette = SecondaryGlassSurfacePalette.Compute(
            darkSec with { Material = sigLiveDark with { Surface = 0, Frost = 0 } });
        check(lowSurfacePalette.Panel.A == 0 && lowSurfacePalette.Card.A == 0 && lowSurfacePalette.SpecStrip.A == 0,
            "Low-surface live-glass dark palette honors Surface=0 with Panel=0, Card=0, SpecStrip=0");
        check(highSurfacePalette.Panel.A > darkPalette.Panel.A && darkPalette.Panel.A > lowSurfacePalette.Panel.A
            && highSurfacePalette.Card.A > darkPalette.Card.A && darkPalette.Card.A > lowSurfacePalette.Card.A,
            "SecondaryGlassSurfacePalette scales Panel and Card opacity monotonically with Surface");

        // 9. Transparency & contrast sanity: dark live-glass Surface=0 is truly transparent (0.00), while default Surface=38 is balanced translucent.
        double zeroCardCombo = 1d - (1d - liveDarkZeroBg.A / 255d) * (1d - darkZeroPalette.Card.A / 255d);
        double zeroPanelCombo = 1d - (1d - liveDarkZeroBg.A / 255d) * (1d - darkZeroPalette.Panel.A / 255d);
        double defaultPanelCombo = 1d - (1d - liveDarkBg.A / 255d) * (1d - darkPalette.Panel.A / 255d);
        check(zeroCardCombo == 0d && zeroPanelCombo == 0d && defaultPanelCombo is > 0.35 and <= 0.75,
            $"Dark live-glass is truly transparent at Surface=0 and balanced translucent at Surface=38 (got {zeroCardCombo:F2}/{zeroPanelCombo:F2}/{defaultPanelCombo:F2})");

        // 10. SecondaryGlassLook softens extreme refraction/saturation and enforces frost/tint floors monotonically.
        var extremeLook = SecondaryGlassLook.Compute(frost: 0, tint: 0, refraction: 69, saturation: 68, isLight: false);
        var defaultLook = SecondaryGlassLook.Compute(frost: 31, tint: 45, refraction: 69, saturation: 68, isLight: false);
        var maxLook = SecondaryGlassLook.Compute(frost: 100, tint: 100, refraction: 100, saturation: 100, isLight: false);
        var zeroBendLook = SecondaryGlassLook.Compute(frost: 0, tint: 0, refraction: 0, saturation: 0, isLight: false);
        check(extremeLook.Frost >= 36 && extremeLook.Tint >= 28 && extremeLook.Refraction <= 32 && extremeLook.Saturation <= 42,
            "SecondaryGlassLook prevents zero-frost/zero-tint washouts and tempers extreme refraction and saturation");
        check(zeroBendLook.Refraction == 0 && zeroBendLook.Saturation == 0,
            "SecondaryGlassLook preserves exact zero when user disables refraction or saturation");
        check(maxLook.Frost >= defaultLook.Frost && defaultLook.Frost > extremeLook.Frost
            && maxLook.Tint > defaultLook.Tint && defaultLook.Tint > extremeLook.Tint
            && maxLook.Refraction >= defaultLook.Refraction && defaultLook.Refraction > zeroBendLook.Refraction
            && maxLook.Saturation >= defaultLook.Saturation && defaultLook.Saturation > zeroBendLook.Saturation,
            "SecondaryGlassLook remains strictly monotonic with MainWindow sliders");

        // 11. DesktopGlassStepDecision regression: starting wall_glass.dll (Status=0) MUST NOT be stopped!
        var coldStartStep = DesktopGlassStepDecision.Evaluate(
            WindowFinish.Glass, realtimeGlass: true, hidden: false, secondaryYielded: false, applySucceeded: true, glassStatus: 0);
        check(coldStartStep is { WantsLive: true, AttachOrApply: true, UseGlassUnderlay: false, StopGlass: false },
            "Cold-start Glass (Status=0) keeps FrostedBackdrop temporarily without stopping wall_glass.dll");

        var readySessionStep = DesktopGlassStepDecision.Evaluate(
            WindowFinish.Glass, realtimeGlass: true, hidden: false, secondaryYielded: false, applySucceeded: true, glassStatus: 1);
        var readyAffinityStep = DesktopGlassStepDecision.Evaluate(
            WindowFinish.Glass, realtimeGlass: true, hidden: false, secondaryYielded: false, applySucceeded: true, glassStatus: 2);
        check(readySessionStep is { WantsLive: true, UseGlassUnderlay: true, StopGlass: false }
            && readyAffinityStep is { WantsLive: true, UseGlassUnderlay: true, StopGlass: false },
            "Glass swaps to GlassUnderlay and stays alive once wall_glass.dll reports Status 1 or 2");

        var yieldedStep = DesktopGlassStepDecision.Evaluate(
            WindowFinish.Glass, realtimeGlass: true, hidden: false, secondaryYielded: true, applySucceeded: false, glassStatus: 1);
        var yieldedStartingStep = DesktopGlassStepDecision.Evaluate(
            WindowFinish.Glass, realtimeGlass: true, hidden: false, secondaryYielded: true, applySucceeded: false, glassStatus: 0);
        check(yieldedStep is { WantsLive: false, AttachOrApply: false, UseGlassUnderlay: true, StopGlass: false, SuspendGlass: true }
            && yieldedStartingStep is { WantsLive: false, AttachOrApply: false, UseGlassUnderlay: false, StopGlass: false, SuspendGlass: true },
            "Yielding MainWindow to a secondary window suspends polling non-destructively without detaching wall_glass.dll or churning SystemBackdrop");

        var resumedStep = DesktopGlassStepDecision.Evaluate(
            WindowFinish.Glass, realtimeGlass: true, hidden: false, secondaryYielded: false, applySucceeded: true, glassStatus: 0);
        check(resumedStep is { WantsLive: true, AttachOrApply: true, UseGlassUnderlay: false, StopGlass: false, SuspendGlass: false },
            "Resuming MainWindow before frame 1 keeps wall_glass.dll alive until frame 1 completes");

        var failedApplyStep = DesktopGlassStepDecision.Evaluate(
            WindowFinish.Glass, realtimeGlass: true, hidden: false, secondaryYielded: false, applySucceeded: false, glassStatus: -1);
        check(failedApplyStep is { WantsLive: true, UseGlassUnderlay: false, StopGlass: false, SuspendGlass: false },
            "Failed Apply keeps Failed latch intact instead of calling Stop() and triggering retry storms");

        var acrylicStep = DesktopGlassStepDecision.Evaluate(
            WindowFinish.Acrylic, realtimeGlass: true, hidden: false, secondaryYielded: false, applySucceeded: false, glassStatus: 1);
        var hiddenStep = DesktopGlassStepDecision.Evaluate(
            WindowFinish.Glass, realtimeGlass: true, hidden: true, secondaryYielded: false, applySucceeded: false, glassStatus: 1);
        var disabledStep = DesktopGlassStepDecision.Evaluate(
            WindowFinish.Glass, realtimeGlass: false, hidden: false, secondaryYielded: false, applySucceeded: false, glassStatus: 1);
        check(acrylicStep is { StopGlass: true, SuspendGlass: false, UseGlassUnderlay: false }
            && disabledStep is { StopGlass: true, SuspendGlass: false, UseGlassUnderlay: false }
            && hiddenStep is { StopGlass: false, SuspendGlass: true, UseGlassUnderlay: true },
            "Switching finish or disabling RealtimeGlass stops wall_glass.dll, while temporary hide suspends non-destructively");

        // 12. DesktopGlassSessionState dedup cache, freeze upgrade, non-destructive suspend/resume, and failure latch.
        var session = new DesktopGlassSessionState();
        nint mainHwnd = 0x1001;
        // Exact user appearance.json profile: frost=31, tint=0, refraction=69, saturation=68, freezeBehind=true, dark mode.
        var coldKey = DesktopGlassApplyKey.Create(
            mainHwnd, day: false, frost: 31, tint: 0, bend: 69, saturation: 68,
            freezeBehind: true, currentStatus: session.Status, preserveProcessFreeze: false);
        check(coldKey == new DesktopGlassApplyKey(mainHwnd, Dark: 1, Frost: 31, Tint: 0, Bend: 69, Saturation: 68, Freeze: 0)
            && !session.ShouldSkipApply(coldKey),
            "Cold start creates exact optical key with Freeze=0 and does not skip initial apply");

        session.RecordApplySuccess(coldKey, out bool isNewMain);
        check(isNewMain && session.Window == mainHwnd && session.Status == 0 && !session.Attached,
            "Initial RecordApplySuccess tracks hwnd while awaiting first frame");
        check(session.ShouldSkipApply(coldKey),
            "Storm Apply calls with identical starting key hit dedup cache without tearing down session");

        // Background checks never consume the foreground timeout budget.
        for (int i = 0; i < DesktopGlassSessionState.ForegroundTimeoutChecks + 5; i++)
        {
            bool bgHandled = session.RecordCheck(0, isForeground: false, out bool bgChanged, out bool bgFailed, out nint bgDetached);
            check(!bgHandled && !bgChanged && !bgFailed && bgDetached == 0 && !session.Failed,
                "Background Status=0 checks never falsely time out wall_glass.dll");
        }

        // First frame arrives.
        bool frameHandled = session.RecordCheck(1, isForeground: true, out bool frameChanged, out bool frameFailed, out nint frameDetached);
        check(frameHandled && frameChanged && !frameFailed && frameDetached == 0 && session.Attached && session.ReportedStatus == 1,
            "Status=1 transition marks DesktopGlass Attached=true");

        var warmKey = DesktopGlassApplyKey.Create(
            mainHwnd, day: false, frost: 31, tint: 0, bend: 69, saturation: 68,
            freezeBehind: true, currentStatus: session.Status, preserveProcessFreeze: false);
        check(warmKey.Freeze == 1 && !session.ShouldSkipApply(warmKey),
            "First frame upgrades Freeze from 0 to 1 and bypasses dedup cache once");
        session.RecordApplySuccess(warmKey, out bool isNewAfterUpgrade);
        check(!isNewAfterUpgrade && session.Status == 1 && session.Attached && session.ShouldSkipApply(warmKey),
            "Freeze upgrade preserves Status=1 and caches warm key against ThemeChanged storms");

        // Non-destructive Suspend() keeps Window & Status=1 warm while clearing LastApplied and ignoring checks.
        bool suspended = session.Suspend();
        check(suspended && session.Suspended && session.Window == mainHwnd && session.Status == 1 && session.Attached && !session.ShouldSkipApply(warmKey),
            "Suspend() preserves Window and Status=1 without detaching while forcing next Apply to resync LookParams");
        bool suspendedCheck = session.RecordCheck(-1, isForeground: true, out _, out bool suspendedFailed, out nint suspendedDetached);
        check(!suspendedCheck && !suspendedFailed && suspendedDetached == 0 && session.Suspended,
            "Suspended DesktopGlass ignores stale watch ticks cleanly");

        // Resuming from Suspend() preserves Status=1 without resetting to Starting or re-allocating SwapChain.
        session.RecordApplySuccess(warmKey, out bool isNewOnResume, out bool wasSuspendedOnResume);
        check(!isNewOnResume && wasSuspendedOnResume && !session.Suspended && session.Status == 1 && session.Attached,
            "Resuming from Suspend() reports wasSuspended=true, isNewWindow=false, and keeps Status=1");
        bool syncedRunning = session.SyncNativeStatusOnResume(1, out nint noDetach);
        check(syncedRunning && noDetach == 0 && session.Status == 1 && session.Attached,
            "SyncNativeStatusOnResume(1) keeps Attached=true on normal resume");

        // If a GPU device reset happened while hidden and native re-attached in Starting(0), SyncNativeStatusOnResume(0)
        // safely downgrades Status=0 so FrostedBackdrop stays shown until frame 1 arrives.
        session.Suspend();
        session.RecordApplySuccess(warmKey, out _, out _);
        bool syncedStarting = session.SyncNativeStatusOnResume(0, out nint noDetachStart);
        check(syncedStarting && noDetachStart == 0 && session.Status == 0 && !session.Attached && !session.Failed,
            "SyncNativeStatusOnResume(0) gracefully downgrades to Starting after hidden GPU reset");

        // Permanent Stop(failed:false) clears Window, Status, Failed, Suspended, and LastApplied cache.
        nint stoppedHwnd = session.Stop(failed: false);
        check(stoppedHwnd == mainHwnd && session.Window == 0 && !session.Attached && !session.Failed && !session.Suspended && session.LastApplied is null,
            "Stop(failed:false) clears Window, Status, Failed, Suspended, and LastApplied cache");
        var resumeKey = DesktopGlassApplyKey.Create(
            mainHwnd, day: false, frost: 31, tint: 0, bend: 69, saturation: 68,
            freezeBehind: true, currentStatus: session.Status, preserveProcessFreeze: true);
        check(resumeKey.Freeze == 1 && !session.ShouldSkipApply(resumeKey),
            "Re-attaching after explicit Stop re-applies full MainWindow optics with Freeze=1");

        // Foreground timeout latches Failed=true and returns hwnd to detach.
        session.RecordApplySuccess(resumeKey, out bool isNewResume);
        check(isNewResume && session.Status == 0, "Resume starts fresh await-frame state");
        bool timedOut = false;
        nint timedOutHwnd = 0;
        for (int i = 0; i <= DesktopGlassSessionState.ForegroundTimeoutChecks; i++)
            session.RecordCheck(0, isForeground: true, out _, out timedOut, out timedOutHwnd);
        check(timedOut && timedOutHwnd == mainHwnd && session.Failed && session.ReportedStatus == -1 && session.Window == 0 && session.LastApplied is null,
            "Foreground Status=0 timeout latches Failed=true and reports detached hwnd");

        // Switching off Glass and back clears Failed latch.
        session.Stop(failed: false);
        check(!session.Failed && session.ReportedStatus == 0,
            "Explicit Stop(failed:false) clears Failed latch for subsequent Glass retry");

        // Negative native status latches failure immediately.
        session.RecordApplySuccess(resumeKey, out _);
        bool negHandled = session.RecordCheck(-1, isForeground: false, out _, out bool negFailed, out nint negHwnd);
        check(negHandled && negFailed && negHwnd == mainHwnd && session.Failed && session.ReportedStatus == -1,
            "Negative wa_glass_status immediately latches Failed=true and detaches hwnd");
    }
}
