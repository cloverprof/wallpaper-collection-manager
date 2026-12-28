using System;
using System.IO;
using System.Text.Json;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class V14AppearanceAndTagUxChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckTagOrganizerLiveGlassAndLegibility(check);
        CheckAppearanceDialogBrushesAndLayout(check);
        CheckTrack1SourceGuardsAndUiTextParity(check);
        Console.WriteLine("V14 Appearance & TagOrganizer UX checks passed.");
    }

    private static void CheckTagOrganizerLiveGlassAndLegibility(Action<bool, string> check)
    {
        var accent = new ArgbColor(255, 88, 166, 255);

        // 1. Dark liveGlass at Surface=0: zero opaque alpha floor, crisp white text, shadows automatically enabled.
        var darkLiveZero = MakeSignature(isLight: false, surface: 0, liveGlass: true);
        var darkZeroPal = SecondaryGlassSurfacePalette.Compute(darkLiveZero);
        var darkZeroTokens = GlassControlTokens.Compute(darkZeroPal, accent);
        check(darkZeroPal.IsTranslucent
            && darkZeroPal.Panel.A == 0
            && darkZeroPal.Card.A == 0
            && darkZeroTokens.Card.A == 0
            && darkZeroTokens.TextPrimary.A == 255
            && darkZeroTokens.TextPrimary.R >= 240,
            "Track 1 s5-039: Dark liveGlass Surface=0 TagOrganizer has Panel.A=0 and Card.A=0 (no 58..72 opaque floor)");

        // Readability decision at Surface=0 dark liveGlass over bright wallpaper triggers TextShadowHelper.
        var darkZeroEffective = TextReadabilityMath.CompositeOver(
            new RegionVisualStats(0.75, 0.20),
            0.08,
            darkZeroPal.Panel.A / 255d);
        var darkZeroReadability = TextReadabilityMath.Evaluate(
            TextReadabilityMode.Auto,
            darkZeroEffective,
            defaultUseDarkInk: false,
            isLowOpacityTranslucent: true,
            highContrast: false,
            lowMemory: false,
            preferWhiteOnDarkGlass: true,
            darkMode: true,
            preferDarkOnLight: false);
        check(darkZeroReadability.UseShadow && !darkZeroReadability.UseDarkInk,
            "Track 1 s5-039: Dark liveGlass Surface=0 activates TextShadowHelper white-ink legibility over bright wallpapers");

        // 2. Dark liveGlass at Surface=40 scales smoothly without jumps.
        var darkDefaultPal = SecondaryGlassSurfacePalette.Compute(darkLiveZero with
        {
            Material = darkLiveZero.Material with { Surface = 40 }
        });
        check(darkDefaultPal.Panel.A == 80 && darkDefaultPal.Card.A == 77,
            $"Track 1 s5-039: Dark liveGlass Surface=40 scales progressively to Panel.A=80 / Card.A=77 (got {darkDefaultPal.Panel.A}/{darkDefaultPal.Card.A})");

        // 3. Light liveGlass at Surface=0 preserves bright frosted porcelain readability with dark ink.
        var lightZeroPal = SecondaryGlassSurfacePalette.Compute(MakeSignature(isLight: true, surface: 0, liveGlass: true));
        var lightZeroTokens = GlassControlTokens.Compute(lightZeroPal, accent);
        check(lightZeroPal.IsTranslucent
            && lightZeroPal.IsLight
            && lightZeroPal.Panel.A >= 160
            && lightZeroTokens.TextPrimary.R <= 32
            && lightZeroTokens.CardOn.A >= 204,
            "Track 1 s5-039: Light liveGlass Surface=0 stays legible with frosted porcelain surface and dark ink");

        // 4. High Contrast maps cleanly to solid system colors with shadows disabled.
        var hcBg = new ArgbColor(255, 0, 0, 0);
        var hcFg = new ArgbColor(255, 255, 255, 255);
        var hcAc = new ArgbColor(255, 0, 255, 255);
        var hcTokens = GlassControlTokens.Compute(darkZeroPal, accent, isHighContrast: true, hcBg, hcFg, hcAc);
        var hcReadability = TextReadabilityMath.Evaluate(
            TextReadabilityMode.AlwaysShadow,
            darkZeroEffective,
            defaultUseDarkInk: false,
            isLowOpacityTranslucent: true,
            highContrast: true,
            lowMemory: false,
            preferWhiteOnDarkGlass: true,
            darkMode: true,
            preferDarkOnLight: false);
        check(hcTokens.Card == hcBg && hcTokens.Border == hcFg && hcTokens.TextPrimary == hcFg && !hcReadability.UseShadow,
            "Track 1 s5-039: High Contrast uses solid system tokens and disables text shadows");
    }

    private static void CheckAppearanceDialogBrushesAndLayout(Action<bool, string> check)
    {
        var accent = new ArgbColor(255, 86, 222, 219);

        // 1. Dialog GlassControlBrushes (non-live translucent card tokens) stay visibly contrasted in both Dark & Light.
        var darkDialogPal = SecondaryGlassSurfacePalette.Compute(
            MakeSignature(isLight: false, surface: 45, liveGlass: false, finish: WindowFinish.Acrylic));
        var lightDialogPal = SecondaryGlassSurfacePalette.Compute(
            MakeSignature(isLight: true, surface: 45, liveGlass: false, finish: WindowFinish.Acrylic));
        var darkDialogTokens = GlassControlTokens.Compute(darkDialogPal, accent);
        var lightDialogTokens = GlassControlTokens.Compute(lightDialogPal, accent);
        check(darkDialogTokens.Card.A >= 150 && darkDialogTokens.Border.A >= 40 && darkDialogTokens.TextPrimary.R >= 240
            && lightDialogTokens.Card.A >= 160 && lightDialogTokens.Border.A >= 40 && lightDialogTokens.TextPrimary.R <= 32,
            "Track 1 Appearance: Dialog GlassControlBrushes maintain crisp card/border/text contrast in Dark and Light");

        // 2. Appearance interface toggle group: 2 short toggles sit in 2 equal-height cols; long toggle spans 2 cols.
        bool showRailSpan = StudioV2TextMetrics.ShouldSpanFullRow("显示左栏配图");
        bool compactSpan = StudioV2TextMetrics.ShouldSpanFullRow("紧凑页眉");
        bool faceSpan = StudioV2TextMetrics.ShouldSpanFullRow("人脸自动取景（横幅与左栏）");
        bool matureSpan = StudioV2TextMetrics.ShouldSpanFullRow("封面轮换允许敏感分级（大尺度 / R-18）");
        bool unknownSpan = StudioV2TextMetrics.ShouldSpanFullRow("封面轮换允许分级未知");
        check(!showRailSpan && !compactSpan && faceSpan && matureSpan && unknownSpan,
            "Track 1 Appearance: ToggleTileGrid spans long labels (2 cols) and pairs short labels side-by-side");

        ReadOnlySpan<ToggleTileGridLayout.ItemSpec> interfaceSpecs =
        [
            new(true, showRailSpan, 44),
            new(true, compactSpan, 48),
            new(true, faceSpan, 44)
        ];
        Span<ToggleTileGridLayout.Placement> widePlacements = stackalloc ToggleTileGridLayout.Placement[3];
        _ = ToggleTileGridLayout.Arrange(interfaceSpecs, availableWidth: 426.0, widePlacements, out int visCount);
        check(visCount == 3
            && Math.Abs(widePlacements[0].Y - widePlacements[1].Y) < 1e-6
            && Math.Abs(widePlacements[0].Height - 48.0) < 1e-6
            && Math.Abs(widePlacements[1].Height - 48.0) < 1e-6
            && widePlacements[2].Y > widePlacements[0].Y
            && Math.Abs(widePlacements[2].Width - 426.0) < 1e-6,
            "Track 1 Appearance: 2-col ToggleTileGrid equalizes row heights and spans long item full width");

        // 3. Appearance 4-tab wheel navigation clamps cleanly without wrap.
        int accum = 0;
        int tab = 0;
        tab = StudioWorkspaceSelector.StepTabByWheel(ref accum, -120, tab, 4);
        check(tab == 1, "Track 1 Appearance: Wheel down moves from tab 0 to tab 1");
        tab = StudioWorkspaceSelector.StepTabByWheel(ref accum, -360, tab, 4);
        check(tab == 3, "Track 1 Appearance: Wheel down clamps at last Appearance tab (index 3)");
        tab = StudioWorkspaceSelector.StepTabByWheel(ref accum, 480, tab, 4);
        check(tab == 0, "Track 1 Appearance: Wheel up clamps at first Appearance tab (index 0)");
    }

    private static void CheckTrack1SourceGuardsAndUiTextParity(Action<bool, string> check)
    {
        string? repoRoot = CheckTestHelpers.FindRepoRoot();
        check(repoRoot is not null, "Track 1: Locate repository root");
        if (repoRoot is null) return;

        string viewsDir = Path.Combine(repoRoot, "WallArchivist", "Views");

        // 1. Appearance / Materials / PersonalTheme / UiSounds / Icon: zero ToggleSwitch, zero Slider, zero NumberBox.
        string appearanceCs = File.ReadAllText(Path.Combine(viewsDir, "MainPage.Appearance.cs"));
        string materialsCs = File.ReadAllText(Path.Combine(viewsDir, "MainPage.Materials.cs"));
        string personalCs = File.ReadAllText(Path.Combine(viewsDir, "MainPage.PersonalTheme.cs"));
        string uiSoundsCs = File.ReadAllText(Path.Combine(viewsDir, "MainPage.UiSounds.cs"));
        string iconCs = File.ReadAllText(Path.Combine(viewsDir, "MainPage.Icon.cs"));
        string themeCacheCs = File.ReadAllText(Path.Combine(viewsDir, "MainPage.ThemeCache.cs"));

        foreach (var (name, src) in new[]
        {
            ("MainPage.Appearance.cs", appearanceCs),
            ("MainPage.Materials.cs", materialsCs),
            ("MainPage.PersonalTheme.cs", personalCs),
            ("MainPage.UiSounds.cs", uiSoundsCs),
            ("MainPage.Icon.cs", iconCs)
        })
        {
            check(!src.Contains("ToggleSwitch", StringComparison.Ordinal)
                && !src.Contains("new Slider", StringComparison.Ordinal)
                && !src.Contains("NumberBox", StringComparison.Ordinal),
                $"Track 1 {name}: Replaced all ToggleSwitch walls and Slider+NumberBox pairs");
        }

        check(appearanceCs.Contains("GlassControlBrushes _glassBrushes", StringComparison.Ordinal)
            && appearanceCs.Contains("ToggleTileCard", StringComparison.Ordinal)
            && appearanceCs.Contains("ToggleTileGrid", StringComparison.Ordinal)
            && appearanceCs.Contains("StudioScrubberBar", StringComparison.Ordinal)
            && appearanceCs.Contains("SegmentedIconStrip", StringComparison.Ordinal)
            && appearanceCs.Contains("var tabsStrip = new SegmentedIconStrip(", StringComparison.Ordinal)
            && !appearanceCs.Contains("new ToggleButton", StringComparison.Ordinal)
            && appearanceCs.Contains("StudioWorkspaceSelector.StepTabByWheel(", StringComparison.Ordinal)
            && appearanceCs.Contains("VirtualKey.Number1", StringComparison.Ordinal)
            && appearanceCs.Contains("VirtualKey.Number4", StringComparison.Ordinal)
            && appearanceCs.Contains("_tabScrollOffsets", StringComparison.Ordinal)
            && appearanceCs.Contains("IsTextSelectionEnabled = true", StringComparison.Ordinal),
            "Track 1 Appearance: Wires GlassControlBrushes, ToggleTileGrid, StudioScrubberBar, SegmentedIconStrip, wheel/Alt+1..4 tabs, scroll memory, and selectable stats");

        check(materialsCs.Contains("ToggleTileGrid", StringComparison.Ordinal)
            && materialsCs.Contains("StudioScrubberBar", StringComparison.Ordinal)
            && materialsCs.Contains("SegmentedIconStrip", StringComparison.Ordinal)
            && materialsCs.Contains("_glassBrushes", StringComparison.Ordinal),
            "Track 1 Materials: Reuses ToggleTileGrid, StudioScrubberBar, SegmentedIconStrip, and shared _glassBrushes");

        check(personalCs.Contains("ToggleTileCard", StringComparison.Ordinal)
            && personalCs.Contains("StudioScrubberBar", StringComparison.Ordinal)
            && personalCs.Contains("SegmentedIconStrip", StringComparison.Ordinal)
            && personalCs.Contains("IsTextSelectionEnabled = true", StringComparison.Ordinal),
            "Track 1 PersonalTheme: Reuses ToggleTileCard, StudioScrubberBar, SegmentedIconStrip, and selectable metadata");

        check(uiSoundsCs.Contains("ToggleTileCard", StringComparison.Ordinal)
            && uiSoundsCs.Contains("StudioScrubberBar", StringComparison.Ordinal)
            && iconCs.Contains("StudioScrubberBar", StringComparison.Ordinal)
            && themeCacheCs.Contains("SegmentedIconStrip", StringComparison.Ordinal)
            && themeCacheCs.Contains("IsTextSelectionEnabled = true", StringComparison.Ordinal),
            "Track 1 UiSounds/Icon/ThemeCache: Reuses Studio V2 controls and enables text selection");

        // 2. MainPage.TagOrganizer.cs & Actions: s5-039 fix verified — zero bespoke dark-glass floor, full GlassControlBrushes + TextShadowHelper + >=32 DIP targets.
        string tagOrgCs = File.ReadAllText(Path.Combine(viewsDir, "MainPage.TagOrganizer.cs"));
        string tagOrgActionsCs = File.ReadAllText(Path.Combine(viewsDir, "MainPage.TagOrganizer.Actions.cs"));
        check(!tagOrgCs.Contains("70 + surface * 1.46", StringComparison.Ordinal)
            && !tagOrgCs.Contains("68 + surface * 1.44", StringComparison.Ordinal)
            && !tagOrgCs.Contains("58 + surface * 1.32", StringComparison.Ordinal)
            && !tagOrgCs.Contains("72 + surface * 1.44", StringComparison.Ordinal)
            && !tagOrgCs.Contains("_organizerChipBgBrush", StringComparison.Ordinal)
            && !tagOrgCs.Contains("_organizerRestoreBgBrush", StringComparison.Ordinal)
            && tagOrgCs.Contains("GlassControlBrushes _organizerBrushes", StringComparison.Ordinal)
            && tagOrgCs.Contains("SecondaryGlassSurfacePalette.Compute(organizerSig)", StringComparison.Ordinal)
            && tagOrgCs.Contains("LiveGlassAttached = theme.Glass.Attached", StringComparison.Ordinal)
            && tagOrgCs.Contains("WindowMaterialHelper.UpdateGlassRimBrush(", StringComparison.Ordinal)
            && tagOrgCs.Contains("WindowMaterialHelper.ComputeSecondaryReadability(", StringComparison.Ordinal)
            && tagOrgCs.Contains("WindowMaterialHelper.ApplyReadabilityTextShadows(", StringComparison.Ordinal)
            && tagOrgCs.Contains("_organizerTextShadow?.Clear();", StringComparison.Ordinal)
            && tagOrgCs.Contains("_organizerTextShadow?.Dispose();", StringComparison.Ordinal)
            && tagOrgCs.Contains("SegmentedIconStrip", StringComparison.Ordinal)
            && tagOrgCs.Contains("IsTextSelectionEnabled = true", StringComparison.Ordinal)
            && tagOrgCs.Contains("FontNumeralAlignment.Tabular", StringComparison.Ordinal),
            "Track 1 s5-039 TagOrganizer: Drops bespoke dark-glass alpha floor, wires GlassControlBrushes + rim + TextShadowHelper + SegmentedIconStrip + selectable tabular status");

        check(!tagOrgCs.Contains("Height = 24,", StringComparison.Ordinal)
            && !tagOrgCs.Contains("Height = 28,", StringComparison.Ordinal)
            && !tagOrgCs.Contains("MinHeight = 26,", StringComparison.Ordinal)
            && !tagOrgActionsCs.Contains("Height = 28,", StringComparison.Ordinal),
            "Track 1 TagOrganizer: All interactive targets raised to >= 32 DIP");

        // 3. UiText.json stays UTF-8 no-BOM CRLF and all Track 1 UI labels have EN parity.
        string uiTextPath = Path.Combine(repoRoot, "WallArchivist", "Assets", "UiText.json");
        byte[] raw = File.ReadAllBytes(uiTextPath);
        check(raw.Length >= 3 && raw[0] == 0x7B && raw[1] == 0x0D && raw[2] == 0x0A,
            "Track 1: UiText.json preserves UTF-8 no-BOM CRLF (7B 0D 0A)");

        using var doc = JsonDocument.Parse(raw);
        var en = doc.RootElement.GetProperty("English");
        string[] track1Keys =
        [
            "{0}  Alt+{1}",
            "颜色模式",
            "排序方式",
            "网点与颗粒强度",
            "压暗背景",
            "提示音音量",
            "图标缩放",
            "多选赋标",
            "画笔",
            "标签整理",
            "表面不透明度",
            "背景染色",
            "磨砂强度",
            "边缘折射",
            "饱和度",
            "侧栏底板不透明度",
            "侧栏图片不透明度"
        ];
        foreach (string key in track1Keys)
        {
            check(en.TryGetProperty(key, out var val) && !string.IsNullOrWhiteSpace(val.GetString()),
                $"Track 1: UiText.json contains EN translation for '{key}'");
        }
    }

    private static SecondaryThemeSignature MakeSignature(
        bool isLight,
        int surface,
        bool liveGlass,
        WindowFinish finish = WindowFinish.Glass) => new(
        Material: new WindowMaterialSignature(
            IsLight: isLight,
            Finish: finish,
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
