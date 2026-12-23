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

        // 7. Live wall_glass.dll root glaze enforces readability floors and participates in signature equality.
        var sigLiveDark = sigGlassDark with { LiveGlassAttached = true };
        check(sigLiveDark != sigGlassDark,
            "Flipping LiveGlassAttached invalidates WindowMaterialSignature so Sync swaps FrostedBackdrop <-> GlassUnderlay");

        var sigLiveDarkZero = sigLiveDark with { Surface = 0, Frost = 31, Tint = 0 };
        var liveDarkZeroBg = sigLiveDarkZero.ComputeRootBackgroundColor(WindowFinish.Glass);
        check(liveDarkZeroBg.A == 112 && liveDarkZeroBg.R == darkCanvas.R && liveDarkZeroBg.G == darkCanvas.G && liveDarkZeroBg.B == darkCanvas.B,
            "Live wall_glass.dll dark root glaze enforces readable 112 alpha floor even at Surface=0");

        var liveDarkBg = sigLiveDark.ComputeRootBackgroundColor(WindowFinish.Glass);
        check(liveDarkBg.A > liveDarkZeroBg.A && liveDarkBg.A < 240,
            "Live wall_glass.dll dark root glaze scales monotonically above Surface=0 floor");

        var liveDarkBright = sigLiveDarkZero with { BackdropLuma = 0.85 };
        var liveDarkCalm = sigLiveDarkZero with { BackdropLuma = 0.15 };
        check(liveDarkBright.ComputeRootBackgroundColor(WindowFinish.Glass).A == 138
            && liveDarkCalm.ComputeRootBackgroundColor(WindowFinish.Glass).A == 96
            && liveDarkBright.ComputeRootBackgroundColor(WindowFinish.Glass).A > liveDarkZeroBg.A,
            "Live wall_glass.dll dark root glaze adapts up over bright wallpapers and relaxes over dark ones");

        var liveLightLow = new WindowMaterialSignature(
            IsLight: true, Finish: WindowFinish.Glass, Translucent: true,
            CanvasColor: lightCanvas, Surface: 0, Frost: 31, Tint: 45, LiveGlassAttached: true);
        check(liveLightLow.ComputeRootBackgroundColor(WindowFinish.Glass).A == 148,
            "Live wall_glass.dll light root glaze enforces readable 148 alpha floor at Surface=0");

        var liveLightDarkDesktop = liveLightLow with { BackdropLuma = 0.15 };
        check(liveLightDarkDesktop.ComputeRootBackgroundColor(WindowFinish.Glass).A == 168,
            "Live wall_glass.dll light root glaze boosts alpha over dark backdrops");

        check((sigLiveDark with { Refraction = 25 }) != sigLiveDark
            && (sigLiveDark with { Saturation = 25 }) != sigLiveDark
            && (sigLiveDark with { BackdropLuma = 0.8 }) != sigLiveDark,
            "Refraction, Saturation, and BackdropLuma invalidate WindowMaterialSignature cleanly");

        // 8. SecondaryGlassSurfacePalette keeps readable floors at Surface=0 and stays airy (never ~232 pseudo-solid).
        var darkSec = new SecondaryThemeSignature(sigLiveDark, accentA, surface, side, textPrimary, textSecondary, border, selection);
        var darkPalette = SecondaryGlassSurfacePalette.Compute(darkSec);
        check(darkPalette.IsTranslucent && !darkPalette.IsLight,
            "Dark glass signature produces translucent dark SecondaryGlassSurfacePalette");
        check(darkPalette.Panel.A is >= 115 and <= 165 && darkPalette.Card.A is >= 95 and <= 145 && darkPalette.SpecStrip.A <= 160,
            "Dark glass Panel/Card/SpecStrip stay translucent and readable (never ~232 pseudo-solid)");
        check(darkPalette.BorderHairline.A >= 56 && darkPalette.TextPrimary.A == 255 && darkPalette.TextSecondary.A >= 240,
            "Dark glass palette keeps crisp hairline rim and high-legibility text alphas");

        var darkZeroPalette = SecondaryGlassSurfacePalette.Compute(darkSec with { Material = sigLiveDarkZero });
        var darkBrightPalette = SecondaryGlassSurfacePalette.Compute(darkSec with { Material = liveDarkBright });
        check(darkZeroPalette.Panel.A >= 110 && darkZeroPalette.Card.A >= 90 && darkZeroPalette.PillBackground.A >= 130,
            "Dark glass palette keeps readable Panel/Card/Pill floors even at Surface=0, Tint=0");
        check(darkBrightPalette.Panel.A > darkZeroPalette.Panel.A && darkBrightPalette.Card.A > darkZeroPalette.Card.A,
            "Dark glass palette boosts surface alpha automatically when BackdropLuma is bright");

        var lightSig = new WindowMaterialSignature(
            IsLight: true, Finish: WindowFinish.Glass, Translucent: true,
            CanvasColor: lightCanvas, Surface: 38, Frost: 31, Tint: 45, LiveGlassAttached: true);
        var lightPalette = SecondaryGlassSurfacePalette.Compute(darkSec with { Material = lightSig });
        check(lightPalette.IsTranslucent && lightPalette.IsLight,
            "Light glass signature produces translucent light SecondaryGlassSurfacePalette");
        check(lightPalette.Panel.A is >= 155 and <= 195 && lightPalette.Card.A is >= 140 and <= 185 && lightPalette.PanelSubtle.A <= 125,
            "Light glass Panel/Card/PanelSubtle stay airy instead of 230-242 pseudo-solid");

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
        check(highSurfacePalette.Panel.A > darkPalette.Panel.A && darkPalette.Panel.A > lowSurfacePalette.Panel.A
            && highSurfacePalette.Card.A > darkPalette.Card.A && darkPalette.Card.A > lowSurfacePalette.Card.A,
            "SecondaryGlassSurfacePalette scales Panel and Card opacity monotonically with Surface/Frost");

        // 9. Contrast sanity: worst-case Surface=0, Tint=0 dark chrome over pure white stays readable (>= 0.63).
        double zeroCardCombo = 1d - (1d - liveDarkZeroBg.A / 255d) * (1d - darkZeroPalette.Card.A / 255d);
        double zeroPanelCombo = 1d - (1d - liveDarkZeroBg.A / 255d) * (1d - darkZeroPalette.Panel.A / 255d);
        double defaultPanelCombo = 1d - (1d - liveDarkBg.A / 255d) * (1d - darkPalette.Panel.A / 255d);
        check(zeroCardCombo >= 0.63 && zeroPanelCombo >= 0.67 && defaultPanelCombo <= 0.84,
            "Combined root+surface dark glaze stays readable even at Surface=0 and translucent at default Surface=38");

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
    }
}
