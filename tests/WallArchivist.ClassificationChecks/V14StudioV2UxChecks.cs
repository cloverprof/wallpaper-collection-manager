using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class V14StudioV2UxChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckGlassSurfaceAndMigration(check);
        CheckGlassTokensAndSpecularRim(check);
        CheckDefaultTabAndNavigation(check);
        CheckToggleTileGridAndMetrics(check);
        CheckScrubMathAndZeroAlloc(check);
        CheckColorTintPad2DMath(check);
        CheckWorkspaceActiveDots(check);
        CheckSourceHygieneAndUiTextParity(check);
        Console.WriteLine("V14 Studio V2 UX checks passed.");
    }

    private static void CheckGlassSurfaceAndMigration(Action<bool, string> check)
    {
        var tempDir = Directory.CreateTempSubdirectory("wa-studio-v2-mig-");
        try
        {
            // 1. Fresh default = 0.40, full 0..1 range
            var freshPrefs = new WallpaperConfigWindowPreferences();
            check(Math.Abs(freshPrefs.Opacity - 0.40) < 1e-6 && Math.Abs(freshPrefs.SurfaceOpacity - 0.40) < 1e-6,
                "Studio V2 P0: Default SurfaceOpacity is 0.40");

            // 2. One-time migration: v1 file with legacy default 0.78 -> 0.40
            string cfgFile = Path.Combine(tempDir.FullName, "wallpaper-config.json");
            File.WriteAllText(cfgFile, """
            {
              "Version": 1,
              "Preferences": {
                "DisplayMode": 0,
                "Opacity": 0.78,
                "AlwaysOnTop": true
              }
            }
            """);
            var migratedStore = new WallpaperConfigStore(tempDir.FullName);
            var migratedPrefs = migratedStore.GetPreferences();
            check(Math.Abs(migratedPrefs.SurfaceOpacity - 0.40) < 1e-6,
                "Studio V2 P0: Legacy v1 default Opacity=0.78 migrates once to 0.40");

            // 3. v1 file with explicit user value (0.65) stays untouched
            File.WriteAllText(cfgFile, """
            {
              "Version": 1,
              "Preferences": {
                "DisplayMode": 0,
                "Opacity": 0.65,
                "AlwaysOnTop": false
              }
            }
            """);
            var keptStore = new WallpaperConfigStore(tempDir.FullName);
            check(Math.Abs(keptStore.GetPreferences().SurfaceOpacity - 0.65) < 1e-6,
                "Studio V2 P0: Legacy v1 user-chosen Opacity=0.65 is preserved without migration");

            // 4. After saving at v2, an explicit user choice of 0.78 or 0.0 is preserved
            keptStore.SavePreferences(new WallpaperConfigWindowPreferences { Opacity = 0.78 });
            check(Math.Abs(new WallpaperConfigStore(tempDir.FullName).GetPreferences().SurfaceOpacity - 0.78) < 1e-6,
                "Studio V2 P0: Post-migration v2 explicit Opacity=0.78 is preserved across restart");

            keptStore.SavePreferences(new WallpaperConfigWindowPreferences { Opacity = 0.0 });
            check(Math.Abs(new WallpaperConfigStore(tempDir.FullName).GetPreferences().SurfaceOpacity - 0.0) < 1e-6,
                "Studio V2 P0: Opacity=0.0 persists cleanly with no 0.25 or 0.55 clamp floor");

            // 5. SecondaryGlassSurfacePalette dark live-glass has ZERO opaque floor at Surface=0 and ~80 at Surface=40
            var darkLiveSig = MakeSignature(isLight: false, surface: 0, liveGlass: true);
            var darkZero = SecondaryGlassSurfacePalette.Compute(darkLiveSig);
            var darkDefault = SecondaryGlassSurfacePalette.Compute(darkLiveSig with
            {
                Material = darkLiveSig.Material with { Surface = 40 }
            });
            check(darkZero.IsTranslucent && darkZero.Panel.A == 0 && darkZero.Card.A == 0,
                "Studio V2 P0: Dark live-glass Surface=0 has Panel.A=0 and Card.A=0 (no opaque floor)");
            check(darkDefault.Panel.A == 80 && darkDefault.Card.A == 77,
                $"Studio V2 P0: Dark live-glass default Surface=40 resolves Panel.A=80, Card.A=77 (got {darkDefault.Panel.A}/{darkDefault.Card.A})");
        }
        finally
        {
            try { tempDir.Delete(recursive: true); } catch { }
        }
    }

    private static void CheckGlassTokensAndSpecularRim(Action<bool, string> check)
    {
        var accent = new ArgbColor(255, 88, 166, 255);
        var darkSig = MakeSignature(isLight: false, surface: 40, liveGlass: true);
        var darkPal = SecondaryGlassSurfacePalette.Compute(darkSig);
        var darkTokens = GlassControlTokens.Compute(darkPal, accent);
        check(darkTokens.Card == darkPal.Card
            && darkTokens.CardOn.A == 46
            && darkTokens.BorderHover.A == 150
            && darkTokens.AccentFill.A == 96
            && darkTokens.Track.A == 40
            && darkTokens.Tick.A == 90,
            "Studio V2 P0: Dark GlassControlTokens derive exact spec alphas from palette");

        var lightPal = SecondaryGlassSurfacePalette.Compute(MakeSignature(isLight: true, surface: 40, liveGlass: true));
        var lightTokens = GlassControlTokens.Compute(lightPal, accent);
        check(lightTokens.CardOn.A >= 204 && lightTokens.CardOn.R >= 220 && lightTokens.Track.A == 30 && lightTokens.KnobBorder.A > 0,
            "Studio V2 P0: Light GlassControlTokens use clean luminous porcelain CardOn with 1px knob border");

        var hcBg = new ArgbColor(255, 0, 0, 0);
        var hcFg = new ArgbColor(255, 255, 255, 255);
        var hcAc = new ArgbColor(255, 0, 255, 255);
        var hcTokens = GlassControlTokens.Compute(darkPal, accent, isHighContrast: true, hcBg, hcFg, hcAc);
        check(hcTokens.Card == hcBg && hcTokens.Border == hcFg && hcTokens.TextPrimary == hcFg && hcTokens.Accent == hcAc,
            "Studio V2 P0: High Contrast maps GlassControlTokens to solid SystemColor equivalents");

        // Specular rim: 3-stop gradient on dark translucent, solid on light/opaque/HC
        var (dTop, dMid, dBot) = GlassControlTokens.ComputeSpecularRimStops(darkPal, isHighContrast: false);
        check(dTop.A == 99 && dMid.A == 62 && dBot.A == 34,
            $"Studio V2 P0: Dark translucent specular rim computes 3-stop alpha 99/62/34 (got {dTop.A}/{dMid.A}/{dBot.A})");

        var (lTop, lMid, lBot) = GlassControlTokens.ComputeSpecularRimStops(lightPal, isHighContrast: false);
        var (hTop, hMid, hBot) = GlassControlTokens.ComputeSpecularRimStops(darkPal, isHighContrast: true);
        var opaquePal = SecondaryGlassSurfacePalette.Compute(darkSig with { Material = darkSig.Material with { Translucent = false } });
        var (oTop, oMid, oBot) = GlassControlTokens.ComputeSpecularRimStops(opaquePal, isHighContrast: false);
        check(lTop == lMid && lMid == lBot && hTop == hMid && hMid == hBot && oTop == oMid && oMid == oBot,
            "Studio V2 P0: Light, High Contrast, and opaque specular rims render visually solid");
    }

    private static void CheckDefaultTabAndNavigation(Action<bool, string> check)
    {
        var selector = new StudioWorkspaceSelector(capacity: 32);

        WallpaperPropertyDefinition[] decorativeOnly =
        [
            new() { Key = "grp1", Type = "group", Section = "custom", Label = "Header" },
            new() { Key = "txt1", Type = "text", Section = "custom", Label = "Note" },
            new() { Key = "div1", Type = "divider", Section = "custom", Label = "" },
            new() { Key = "volume", Type = "slider", Section = "playback", Label = "Volume" }
        ];
        WallpaperPropertyDefinition[] withCustomValue =
        [
            ..decorativeOnly,
            new() { Key = "hair_sway", Type = "bool", Section = "custom", Label = "发丝微动" }
        ];

        check(selector.ResolveDefault("wp-no-custom", decorativeOnly) == StudioWorkspaceTab.Frame,
            "Studio V2 §3.1: Wallpapers without custom value props open on Frame");
        check(selector.ResolveDefault("wp-custom", withCustomValue) == StudioWorkspaceTab.Props,
            "Studio V2 §3.1: Wallpapers with >=1 custom value prop open on Props");

        selector.RecordManualSelection("wp-custom", StudioWorkspaceTab.Fx);
        check(selector.ResolveDefault("wp-custom", withCustomValue) == StudioWorkspaceTab.Fx,
            "Studio V2 §3.1: Session manual pick overrides default ladder for the same wallpaper");
        check(selector.ResolveDefault("wp-other", withCustomValue) == StudioWorkspaceTab.Props,
            "Studio V2 §3.1: Session manual pick does not affect other wallpapers");

        // LRU cap 32: insert 32 more distinct keys -> wp-custom should be evicted
        for (int i = 0; i < 32; i++)
            selector.RecordManualSelection($"wp-lru-{i}", StudioWorkspaceTab.Color);
        check(selector.Count == 32 && !selector.TryGetManualSelection("wp-custom", out _),
            "Studio V2 §3.1: Session memo enforces LRU cap of 32");

        // Wheel stepping: down (-120) = next, up (+120) = prev, no wrap
        int accum = 0;
        int tab = 0;
        tab = StudioWorkspaceSelector.StepTabByWheel(ref accum, -60, tab, 4);
        check(tab == 0 && accum == -60, "Studio V2 §3.2: Partial wheel delta accumulates without switching");
        tab = StudioWorkspaceSelector.StepTabByWheel(ref accum, -60, tab, 4);
        check(tab == 1 && accum == 0, "Studio V2 §3.2: -120 wheel delta switches to next tab");
        tab = StudioWorkspaceSelector.StepTabByWheel(ref accum, -600, tab, 4);
        check(tab == 3 && accum == 0, "Studio V2 §3.2: Wheel stepping clamps at last tab without wrapping");
        tab = StudioWorkspaceSelector.StepTabByWheel(ref accum, 600, tab, 4);
        check(tab == 0 && accum == 0, "Studio V2 §3.2: Wheel stepping clamps at first tab without wrapping");

        selector.Clear();
        check(selector.Count == 0, "Studio V2 §3.1: Clear empties session memo on dispose");
    }

    private static void CheckToggleTileGridAndMetrics(Action<bool, string> check)
    {
        // CJK weighting & span rules
        check(Math.Abs(StudioV2TextMetrics.ComputeWeightedLength("发丝微动") - 4.0) < 1e-6
            && Math.Abs(StudioV2TextMetrics.ComputeWeightedLength("A B") - 1.4) < 1e-6,
            "Studio V2 §2.2: CJK weight = 1.0, Latin = 0.55, space = 0.3");

        check(StudioV2TextMetrics.ShouldSpanFullRow("总开关")
            && StudioV2TextMetrics.ShouldSpanFullRow("主开关控制")
            && StudioV2TextMetrics.ShouldSpanFullRow("Enable All Effects")
            && StudioV2TextMetrics.ShouldSpanFullRow("长发、发带与侧脸微动")
            && !StudioV2TextMetrics.ShouldSpanFullRow("头顶发丝"),
            "Studio V2 §2.2: Master keywords and >9 CJK-weight labels span 2 columns; short labels stay 1 column");

        check(StudioV2TextMetrics.ShouldUseSegmentedStrip(["横向", "竖向", "网格"])
            && StudioV2TextMetrics.ShouldUseSegmentedStrip(["底部", "顶部", "四周", "全屏"])
            && !StudioV2TextMetrics.ShouldUseSegmentedStrip(["填充", "适应", "拉伸", "居中", "自由"])
            && !StudioV2TextMetrics.ShouldUseSegmentedStrip(["超长选项描述超过六个汉字", "短"]),
            "Studio V2 §2.5: SegmentedIconStrip applies strictly to 2..4 options with weight <= 6");

        // ToggleTileGrid 2-col layout + live reflow + odd orphan spans full width cleanly
        ReadOnlySpan<ToggleTileGridLayout.ItemSpec> specs =
        [
            new(true, true, 44),   // 0: master span-2
            new(true, false, 44),  // 1: left
            new(false, false, 44), // 2: Collapsed (skipped!)
            new(true, false, 48),  // 3: right (reflows next to 1!)
            new(true, false, 44)   // 4: odd orphan -> spans full row
        ];
        Span<ToggleTileGridLayout.Placement> placements = stackalloc ToggleTileGridLayout.Placement[5];
        double totalH = ToggleTileGridLayout.Arrange(specs, availableWidth: 360.0, placements, out int visCount);
        double expectedColW = (360.0 - 6.0) / 2.0; // 177
        check(visCount == 4
            && placements[0].IsPlaced && Math.Abs(placements[0].Width - 360.0) < 1e-6 && placements[0].Y == 0
            && placements[1].IsPlaced && Math.Abs(placements[1].X) < 1e-6 && Math.Abs(placements[1].Width - expectedColW) < 1e-6 && placements[1].Height == 48
            && !placements[2].IsPlaced
            && placements[3].IsPlaced && Math.Abs(placements[3].X - (expectedColW + 6.0)) < 1e-6 && placements[3].Y == placements[1].Y
            && placements[4].IsPlaced && Math.Abs(placements[4].X) < 1e-6 && Math.Abs(placements[4].Width - 360.0) < 1e-6
            && Math.Abs(totalH - (44 + 6 + 48 + 6 + 44)) < 1e-6,
            "Studio V2 §2.2: ToggleTileGrid reflows across Collapsed items, equalizes row height, and spans odd orphans cleanly");

        // Narrow <320 DIP switches to 1 column
        _ = ToggleTileGridLayout.Arrange(specs, availableWidth: 280.0, placements, out _);
        check(Math.Abs(placements[1].Width - 280.0) < 1e-6 && placements[3].Y > placements[1].Y,
            "Studio V2 §2.2: ToggleTileGrid drops to 1 column when width < 320 DIP");

        // Zero-allocation hot-path check on layout arrange
        var arrSpecs = specs.ToArray();
        var arrOut = new ToggleTileGridLayout.Placement[arrSpecs.Length];
        _ = ToggleTileGridLayout.Arrange(arrSpecs, 360.0, arrOut, out _); // warm JIT
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
            _ = ToggleTileGridLayout.Arrange(arrSpecs, 360.0, arrOut, out _);
        long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        check(allocDelta == 0, $"Studio V2 §4.3: ToggleTileGridLayout.Arrange allocates 0 bytes across 1000 passes (actual {allocDelta}B)");
    }

    private static void CheckScrubMathAndZeroAlloc(Action<bool, string> check)
    {
        // Relative drag & Shift fine drag
        double normal = ScrubMath.ApplyRelativeDrag(50.0, deltaX: 20.0, trackWidth: 200.0, min: 0.0, max: 100.0, fine: false);
        double fine = ScrubMath.ApplyRelativeDrag(50.0, deltaX: 20.0, trackWidth: 200.0, min: 0.0, max: 100.0, fine: true);
        check(Math.Abs(normal - 60.0) < 1e-6 && Math.Abs(fine - 51.0) < 1e-6,
            "Studio V2 §2.1: Relative drag computes normal 1x and Shift 0.1x deltas accurately");

        // Signed bipolar fill expands from neutral 0/reset; positive unipolar (0..100, default 88) fills 0..value with neutral tick
        var (s1, e1, tick1, tf1) = ScrubMath.ComputeFillSpan(-100, 100, 0, -50);
        var (s2, e2, tick2, _) = ScrubMath.ComputeFillSpan(0, 100, 0, 40);
        var (s3, e3, tick3, tf3) = ScrubMath.ComputeFillSpan(0, 100, 88, 88);
        check(tick1 && Math.Abs(tf1 - 0.5) < 1e-6 && Math.Abs(s1 - 0.25) < 1e-6 && Math.Abs(e1 - 0.5) < 1e-6
            && !tick2 && Math.Abs(s2) < 1e-6 && Math.Abs(e2 - 0.4) < 1e-6
            && tick3 && Math.Abs(tf3 - 0.88) < 1e-6 && Math.Abs(s3) < 1e-6 && Math.Abs(e3 - 0.88) < 1e-6,
            "Studio V2 §2.3: Signed bipolar expands from neutral tick; positive unipolar fills proportionally 0..value");

        // Angle soft-snap at 0/±45/±90/±180 within 4°; Alt disables
        check(ScrubMath.ApplyAngleSoftSnap(43.0, altDisablesSnap: false) == 45.0
            && ScrubMath.ApplyAngleSoftSnap(-87.0, altDisablesSnap: false) == -90.0
            && ScrubMath.ApplyAngleSoftSnap(3.5, altDisablesSnap: false) == 0.0
            && ScrubMath.ApplyAngleSoftSnap(177.0, altDisablesSnap: false) == 180.0
            && ScrubMath.ApplyAngleSoftSnap(43.0, altDisablesSnap: true) == 43.0
            && ScrubMath.ApplyAngleSoftSnap(30.0, altDisablesSnap: false) == 30.0,
            "Studio V2 §2.4: Dynamic fog angle pill soft-snaps at 0/±45/±90/±180 within 4° and bypasses on Alt");

        // Numeric input parser
        check(ScrubMath.TryParseNumericInput(" −12.5% ", out double p1) && Math.Abs(p1 - (-12.5)) < 1e-6
            && ScrubMath.TryParseNumericInput("2.5 px", out double p2) && Math.Abs(p2 - 2.5) < 1e-6
            && ScrubMath.TryParseNumericInput("45°", out double p3) && Math.Abs(p3 - 45.0) < 1e-6
            && !ScrubMath.TryParseNumericInput("NaN", out _),
            "Studio V2 §2.3: Numeric inline parser accepts %, °, px, Unicode minus and rejects NaN");

        // Zero-allocation drag hot-path check
        _ = ScrubMath.SnapToStep(ScrubMath.ApplyRelativeDrag(50, 1, 200, 0, 100, false), 0, 100, 1);
        _ = ScrubMath.ComputeFillSpan(-100, 100, 0, 12);
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        double acc = 0;
        for (int i = 0; i < 10_000; i++)
        {
            double raw = ScrubMath.ApplyRelativeDrag(acc, 0.5, 240.0, -100, 100, (i & 1) == 0);
            acc = ScrubMath.SnapToStep(raw, -100, 100, 1);
            var span = ScrubMath.ComputeFillSpan(-100, 100, 0, acc);
            if (span.EndFraction < 0) break;
        }
        long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        check(allocDelta == 0, $"Studio V2 §4.3: ScrubMath drag hot path allocates 0 bytes across 10,000 moves (actual {allocDelta}B)");
    }

    private static void CheckColorTintPad2DMath(Action<bool, string> check)
    {
        const double w = 320.0, h = 120.0;
        // Top-left = cool (-100) + magenta (+100); bottom-right = warm (+100) + green (-100)
        check(Math.Abs(ColorTintPadMath.TempToX(-100, w)) < 1e-6
            && Math.Abs(ColorTintPadMath.TempToX(100, w) - w) < 1e-6
            && Math.Abs(ColorTintPadMath.TintToY(100, h)) < 1e-6
            && Math.Abs(ColorTintPadMath.TintToY(-100, h) - h) < 1e-6,
            "Studio V2 §2.6: ColorTintPad2D maps X=-100..+100 and Y=+100(top)..-100(bottom)");

        var (snapT, snapTi) = ColorTintPadMath.PositionToTempTint(w / 2 + 2.5, h / 2 - 2.5, w, h);
        var (farT, farTi) = ColorTintPadMath.PositionToTempTint(w / 2 + 20.0, h / 2 - 15.0, w, h);
        check(snapT == 0 && snapTi == 0 && farT > 0 && farTi > 0,
            "Studio V2 §2.6: ColorTintPad2D soft-snaps to (0,0) within 4 DIP and tracks outside");

        var (fineT, fineTi) = ColorTintPadMath.ApplyRelativeFineDrag(10, 20, deltaX: 16.0, deltaY: 12.0, w, h);
        check(Math.Abs(fineT - 11.0) < 1e-6 && Math.Abs(fineTi - 18.0) < 1e-6,
            "Studio V2 §2.6: ColorTintPad2D Shift fine drag applies 0.1x relative delta with inverted Y (+tint top)");

        // Zero-allocation 2D pad drag math check
        _ = ColorTintPadMath.PositionToTempTint(100, 50, w, h);
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10_000; i++)
        {
            var (t, ti) = ColorTintPadMath.PositionToTempTint((i % 320), (i % 120), w, h);
            _ = ColorTintPadMath.TempToX(t, w) + ColorTintPadMath.TintToY(ti, h);
        }
        long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        check(allocDelta == 0, $"Studio V2 §4.3: ColorTintPadMath drag hot path allocates 0 bytes across 10,000 moves (actual {allocDelta}B)");
    }

    private static void CheckWorkspaceActiveDots(Action<bool, string> check)
    {
        WallpaperPropertyDefinition[] defs =
        [
            new() { Key = "alignment", Type = "combo", Section = "alignment", Label = "Alignment", DefaultValue = JsonValue.Create(0) },
            new() { Key = "alignmentz", Type = "slider", Section = "alignment", Label = "Zoom", DefaultValue = JsonValue.Create(100) },
            new() { Key = "schemecolor", Type = "color", Section = "color", Label = "Scheme", DefaultValue = JsonValue.Create("0 0 0") },
            new() { Key = "wec_e", Type = "bool", Section = "color", Label = "Color", DefaultValue = JsonValue.Create(false) },
            new() { Key = "wec_brs", Type = "slider", Section = "color", Label = "Brightness", DefaultValue = JsonValue.Create(50) },
            new() { Key = "wcc_v", Type = "combolutfilters", Section = "color", Label = "LUT", DefaultValue = JsonValue.Create("") },
            new() { Key = "custom_flag", Type = "bool", Section = "custom", Label = "Custom", DefaultValue = JsonValue.Create(false) }
        ];
        Dictionary<string, JsonNode?> MakeDefaults() => new(StringComparer.OrdinalIgnoreCase)
        {
            ["alignment"] = JsonValue.Create(0),
            ["alignmentz"] = JsonValue.Create(100),
            ["schemecolor"] = JsonValue.Create("0 0 0"),
            ["wec_e"] = JsonValue.Create(false),
            ["wec_brs"] = JsonValue.Create(50),
            ["wcc_v"] = JsonValue.Create(""),
            ["custom_flag"] = JsonValue.Create(false)
        };

        var defaults = MakeDefaults();
        var values = MakeDefaults();
        var fx = WallpaperFxProfile.CreateDefault();

        var neutral = StudioWorkspaceDots.Compute(defs, values, defaults, fx);
        check(!neutral.Frame && !neutral.Color && !neutral.Fx && !neutral.Props,
            "Studio V2 §3.3: Neutral wallpaper shows zero active dots");

        // Hidden wec_brs while wec_e=false must NOT light Color dot
        values["wec_brs"] = JsonValue.Create(75);
        check(!StudioWorkspaceDots.Compute(defs, values, defaults, fx).Color,
            "Studio V2 §3.3: Color dot stays off when wec_e is false");

        values["wec_e"] = JsonValue.Create(true);
        values["alignmentz"] = JsonValue.Create(115);
        values["custom_flag"] = JsonValue.Create(true);
        fx.Enabled = true;
        fx.Temperature = 18;
        var active = StudioWorkspaceDots.Compute(defs, values, defaults, fx);
        check(active.Frame && active.Color && active.Fx && active.Props,
            "Studio V2 §3.3: Active dots light up independently for Frame, Color, Fx, and Props");
    }

    private static void CheckSourceHygieneAndUiTextParity(Action<bool, string> check)
    {
        var repoRoot = CheckTestHelpers.FindRepoRoot();
        check(repoRoot is not null, "Studio V2: Locate repository root");
        if (repoRoot is null) return;

        string controlsDir = Path.Combine(repoRoot, "WallArchivist", "Controls");
        string viewsDir = Path.Combine(repoRoot, "WallArchivist", "Views");

        // 1. All 5 reusable controls + brushes + gesture exist with zero static DependencyObjects / zero ThemeService subscriptions in tiles/pills/strips/pad
        string[] controlFiles =
        [
            "GlassControlBrushes.cs",
            "ScrubGesture.cs",
            "ToggleTileCard.cs",
            "ToggleTileGrid.cs",
            "NumericScrubPill.cs",
            "SegmentedIconStrip.cs",
            "ColorTintPad2D.cs"
        ];
        foreach (string file in controlFiles)
        {
            string full = Path.Combine(controlsDir, file);
            check(File.Exists(full), $"Studio V2: WallArchivist/Controls/{file} exists");
            string src = File.ReadAllText(full);
            check(!src.Contains("static readonly SolidColorBrush", StringComparison.Ordinal)
                && !src.Contains("static SolidColorBrush", StringComparison.Ordinal)
                && !src.Contains("ThemeService.Active.ThemeChanged", StringComparison.Ordinal),
                $"Studio V2 §4.2: Controls/{file} has zero static DependencyObjects and zero ThemeService subscriptions");
        }

        // 2. Single PaintSurface tint path, no legacy 55..100 opaque floor
        string workspacesCs = File.ReadAllText(Path.Combine(viewsDir, "WallpaperConfigPanel.Workspaces.cs"));
        check(workspacesCs.Contains("SecondaryGlassSurfacePalette.Compute(local)", StringComparison.Ordinal)
            && !workspacesCs.Contains("Math.Clamp(_surfaceBar.Value, 55, 100)", StringComparison.Ordinal)
            && !workspacesCs.Contains("132 + 123", StringComparison.Ordinal)
            && workspacesCs.Contains("WindowMaterialHelper.ApplyReadabilityTextShadows(", StringComparison.Ordinal)
            && workspacesCs.Contains("WindowMaterialHelper.UpdateAdaptiveTextScrimBrush(", StringComparison.Ordinal)
            && workspacesCs.Contains("MaxShadowTargets = 16", StringComparison.Ordinal)
            && workspacesCs.Contains("IScrubSource", StringComparison.Ordinal)
            && workspacesCs.Contains("DetachWiredScrubSources()", StringComparison.Ordinal),
            "Studio V2 P0/P1: WallpaperConfigPanel routes tint through SecondaryGlassSurfacePalette, wires shadows/scrims/IScrubSource, and detaches on rebuild");

        // 3. Hide/Show and Dispose leak hygiene
        string panelCs = File.ReadAllText(Path.Combine(viewsDir, "WallpaperConfigPanel.cs"));
        check(panelCs.Contains("_panelTextShadow?.Clear();", StringComparison.Ordinal)
            && panelCs.Contains("_panelTextShadow?.Dispose();", StringComparison.Ordinal)
            && panelCs.Contains("DetachWiredScrubSources();", StringComparison.Ordinal)
            && panelCs.Contains("_workspaceSelector.Clear();", StringComparison.Ordinal)
            && panelCs.Contains("0, 100, 1, 40", StringComparison.Ordinal),
            "Studio V2 §4.4: WallpaperConfigPanel clears shadows on hide, disposes/detaches on close, and uses 0..100 default 40");

        // 4. Specular rim + 0..1 opacity clamp + live-glass attach resync + QA #54 guards
        string windowCs = File.ReadAllText(Path.Combine(viewsDir, "WallpaperConfigWindow.cs"));
        check(windowCs.Contains("_expandedRimBrush", StringComparison.Ordinal)
            && windowCs.Contains("Math.Clamp(opacity, 0.0, 1.0)", StringComparison.Ordinal)
            && !windowCs.Contains("Math.Clamp(opacity, .55, 1.0)", StringComparison.Ordinal)
            && windowCs.Contains("_attachedPanel?.NotifyHostMaterialChanged();", StringComparison.Ordinal)
            && windowCs.IndexOf("AppWindow.Show();", StringComparison.Ordinal) < windowCs.IndexOf("_attachedPanel?.OnHostWindowShown();", StringComparison.Ordinal),
            "Studio V2 P0: WallpaperConfigWindow uses 3-stop _expandedRimBrush, 0..1 clamp, attaches live-glass post-Show, and notifies panel");

        string gestureCs = File.ReadAllText(Path.Combine(controlsDir, "ScrubGesture.cs"));
        string padCs = File.ReadAllText(Path.Combine(controlsDir, "ColorTintPad2D.cs"));
        check(gestureCs.Contains("ScheduleDeferredTypeEdit();", StringComparison.Ordinal)
            && padCs.Contains("if (_temp != _preDragTemp || _tint != _preDragTint)", StringComparison.Ordinal)
            && !workspacesCs.Contains("Height = 28,", StringComparison.Ordinal),
            "Studio V2 QA #54: Deferred pill type-edit preserves double-click reset, ColorTintPad2D skips no-op commit, and tab buttons stretch cleanly");

        // 5. StudioScrubberBar restyled in place using ScrubGesture + IScrubSource
        string scrubberCs = File.ReadAllText(Path.Combine(viewsDir, "StudioScrubberBar.cs"));
        check(scrubberCs.Contains("internal sealed class StudioScrubberBar : UserControl, IScrubSource", StringComparison.Ordinal)
            && scrubberCs.Contains("ScrubGesture", StringComparison.Ordinal)
            && scrubberCs.Contains("PillHeight = 32.0", StringComparison.Ordinal),
            "Studio V2 §2.3: StudioScrubberBar restyled in place to 32-DIP pill with ScrubGesture and IScrubSource");

        // 6. UiText.json UTF-8 no-BOM + CRLF + Studio V2 EN entries
        string uiTextPath = Path.Combine(repoRoot, "WallArchivist", "Assets", "UiText.json");
        byte[] raw = File.ReadAllBytes(uiTextPath);
        check(raw.Length >= 3 && raw[0] == 0x7B && raw[1] == 0x0D && raw[2] == 0x0A,
            "Studio V2 §4.6: UiText.json remains UTF-8 without BOM and CRLF (7B 0D 0A)");

        using var doc = JsonDocument.Parse(raw);
        var en = doc.RootElement.GetProperty("English");
        string[] requiredKeys =
        [
            "恢复默认",
            "色温",
            "色调",
            "色温与色调",
            "色温 {0}，色调 {1}",
            "{0}  Alt+{1}",
            "调节浮窗玻璃底板浓度（0%–100%）：越低越通透，文字由阴影与卡片底保证可读。",
            "原始对齐参数",
            "速度",
            "尺度",
            "大小",
            "角度",
            "间距",
            "缩放",
            "X",
            "Y"
        ];
        foreach (string key in requiredKeys)
        {
            check(en.TryGetProperty(key, out var val) && !string.IsNullOrWhiteSpace(val.GetString()),
                $"Studio V2 §4.6: UiText.json contains EN translation for '{key}'");
        }
    }

    private static SecondaryThemeSignature MakeSignature(bool isLight, int surface, bool liveGlass) => new(
        Material: new WindowMaterialSignature(
            IsLight: isLight,
            Finish: WindowFinish.Glass,
            Translucent: true,
            CanvasColor: isLight ? new ArgbColor(255, 246, 248, 252) : new ArgbColor(255, 16, 20, 28),
            Surface: surface,
            Frost: 50,
            Tint: 50,
            LiveGlassAttached: liveGlass),
        PrimaryColor: new ArgbColor(255, 88, 166, 255),
        SurfaceColor: new ArgbColor(255, 24, 28, 36),
        SideColor: new ArgbColor(255, 18, 22, 30),
        TextPrimaryColor: isLight ? new ArgbColor(255, 18, 24, 34) : new ArgbColor(255, 245, 247, 251),
        TextSecondaryColor: isLight ? new ArgbColor(242, 42, 54, 72) : new ArgbColor(242, 218, 227, 240),
        BorderColor: new ArgbColor(62, 255, 255, 255),
        SelectionColor: new ArgbColor(54, 88, 166, 255));
}
