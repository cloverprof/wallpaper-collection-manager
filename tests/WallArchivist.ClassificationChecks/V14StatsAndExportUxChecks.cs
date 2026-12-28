using System;
using System.IO;
using System.Text.Json;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class V14StatsAndExportUxChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckSixTabWheelNavigationMath(check);
        CheckUsageStatsGlassAndUxContracts(check);
        CheckHdExportGlassControlsAndCopyContracts(check);
        CheckUiTextHygieneAndParity(check);
        Console.WriteLine("V14 UsageStats & HdExport UI/UX rollout checks passed.");
    }

    private static void CheckSixTabWheelNavigationMath(Action<bool, string> check)
    {
        int accum = 0;
        int tab = 0;
        tab = StudioWorkspaceSelector.StepTabByWheel(ref accum, -60, tab, 6);
        check(tab == 0 && accum == -60, "Track 2: Partial wheel delta accumulates without switching 6-tab strip");

        tab = StudioWorkspaceSelector.StepTabByWheel(ref accum, -60, tab, 6);
        check(tab == 1 && accum == 0, "Track 2: Full -120 wheel notch advances UsageStats 6-tab strip");

        tab = StudioWorkspaceSelector.StepTabByWheel(ref accum, -960, tab, 6);
        check(tab == 5 && accum == 0, "Track 2: Wheel stepping clamps at tab 5 (Vault) without wrapping");

        tab = StudioWorkspaceSelector.StepTabByWheel(ref accum, 960, tab, 6);
        check(tab == 0 && accum == 0, "Track 2: Wheel stepping clamps at tab 0 (Overview) without wrapping");
    }

    private static void CheckUsageStatsGlassAndUxContracts(Action<bool, string> check)
    {
        string? repoRoot = CheckTestHelpers.FindRepoRoot();
        check(repoRoot is not null, "Track 2: Located repository root");
        if (repoRoot is null) return;

        string viewsDir = Path.Combine(repoRoot, "WallArchivist", "Views");
        string statsCs = File.ReadAllText(Path.Combine(viewsDir, "UsageStatsWindow.cs"));
        string dashCs = File.ReadAllText(Path.Combine(viewsDir, "UsageStatsWindow.Dashboard.cs"));
        string healthCs = File.ReadAllText(Path.Combine(viewsDir, "UsageStatsWindow.Health.cs"));
        string vaultCs = File.ReadAllText(Path.Combine(viewsDir, "UsageStatsWindow.Vault.cs"));

        // 1. Full Liquid Glass contract: Palette + Rim + Adaptive Scrims + TextShadowHelper + GlassControlBrushes + zero dark floor
        check(statsCs.Contains("GlassControlBrushes _glassBrushes = new()", StringComparison.Ordinal)
            && statsCs.Contains("_glassBrushes.Update(", StringComparison.Ordinal)
            && statsCs.Contains("WindowMaterialHelper.UpdateGlassRimBrush(", StringComparison.Ordinal)
            && statsCs.Contains("WindowMaterialHelper.UpdateAdaptiveTextScrimBrush(ref _headerScrimBrush, palette, bottomToTop: false)", StringComparison.Ordinal)
            && statsCs.Contains("WindowMaterialHelper.UpdateAdaptiveTextScrimBrush(ref _footerScrimBrush, palette, bottomToTop: true)", StringComparison.Ordinal)
            && statsCs.Contains("WindowMaterialHelper.ComputeSecondaryReadability(", StringComparison.Ordinal)
            && statsCs.Contains("WindowMaterialHelper.ApplyReadabilityTextShadows(", StringComparison.Ordinal)
            && !statsCs.Contains("Color.FromArgb(52, 8, 13, 22)", StringComparison.Ordinal),
            "Track 2 UsageStats: Implements full Liquid Glass (GlassControlBrushes + specular rim + header/footer scrims + TextShadowHelper) with no forced dark floor");

        // 2. Clean Detach / Hide lifecycle
        check(statsCs.Contains("_textShadowHelper?.Clear();", StringComparison.Ordinal)
            && statsCs.Contains("_textShadowHelper?.Dispose();", StringComparison.Ordinal)
            && statsCs.Contains("_tabSegmentTrack.PointerWheelChanged -= OnTabStripPointerWheelChanged;", StringComparison.Ordinal),
            "Track 2 UsageStats: Clears TextShadowHelper on hide, disposes on close, and unsubscribes wheel handler");

        // 3. Frictionless 6-tab navigation + tabular numerals + 32-DIP hit targets
        check(statsCs.Contains("Typography.SetNumeralAlignment(_root, FontNumeralAlignment.Tabular);", StringComparison.Ordinal)
            && statsCs.Contains("StudioWorkspaceSelector.StepTabByWheel(ref _tabWheelAccum, delta, (int)_activeTab, 6)", StringComparison.Ordinal)
            && statsCs.Contains("VirtualKey.Number6 or VirtualKey.NumberPad6 => 5", StringComparison.Ordinal)
            && statsCs.Contains("e.Key == VirtualKey.Tab", StringComparison.Ordinal)
            && statsCs.Contains("_tabScrollOffsets", StringComparison.Ordinal)
            && statsCs.Contains("IsTextSelectionEnabled = true", StringComparison.Ordinal)
            && !statsCs.Contains("Height = 28,", StringComparison.Ordinal),
            "Track 2 UsageStats: Wires 32-DIP 6-tab bar, wheel switching, Alt+1..6, Ctrl+Tab, scroll memory, root tabular numerals, and selectable footer status");

        // 4. Studio V2 control reuse + selectable stat/backup paths
        check(dashCs.Contains("new SegmentedIconStrip(", StringComparison.Ordinal)
            && dashCs.Contains("RegisterScrolledShadowTarget(", StringComparison.Ordinal)
            && healthCs.Contains("new SegmentedIconStrip(", StringComparison.Ordinal)
            && vaultCs.Contains("new ToggleTileCard(", StringComparison.Ordinal)
            && !vaultCs.Contains("new ToggleSwitch", StringComparison.Ordinal)
            && vaultCs.Contains("new SegmentedIconStrip(", StringComparison.Ordinal),
            "Track 2 UsageStats: Upgrades Dashboard sort, Health sections, Vault import mode to SegmentedIconStrip and AutoBackup toggle to ToggleTileCard");

        check(vaultCs.Contains("Text = vault.AutoBackupDirectory", StringComparison.Ordinal)
            && vaultCs.Split("IsTextSelectionEnabled = true", StringSplitOptions.None).Length - 1 >= 5
            && healthCs.Split("IsTextSelectionEnabled = true", StringSplitOptions.None).Length - 1 >= 3,
            "Track 2 UsageStats: Enables IsTextSelectionEnabled on backup paths, snapshot info, rollback names, and health summaries");
    }

    private static void CheckHdExportGlassControlsAndCopyContracts(Action<bool, string> check)
    {
        string? repoRoot = CheckTestHelpers.FindRepoRoot();
        if (repoRoot is null) return;

        string viewsDir = Path.Combine(repoRoot, "WallArchivist", "Views");
        string xaml = File.ReadAllText(Path.Combine(viewsDir, "WallpaperHdExportWindow.xaml"));
        string cs = File.ReadAllText(Path.Combine(viewsDir, "WallpaperHdExportWindow.xaml.cs"));
        string unpackCs = File.ReadAllText(Path.Combine(viewsDir, "WallpaperHdExportWindow.Unpack.cs"));

        // 1. Full Liquid Glass surface alignment + clean Detach/Hide lifecycle
        check(cs.Contains("GlassControlBrushes _glassBrushes = new()", StringComparison.Ordinal)
            && cs.Contains("_glassBrushes.Update(", StringComparison.Ordinal)
            && cs.Contains("WindowMaterialHelper.UpdateGlassRimBrush(", StringComparison.Ordinal)
            && cs.Contains("WindowMaterialHelper.UpdateAdaptiveTextScrimBrush(ref _topScrimBrush, palette, bottomToTop: false)", StringComparison.Ordinal)
            && cs.Contains("WindowMaterialHelper.UpdateAdaptiveTextScrimBrush(ref _bottomScrimBrush, palette, bottomToTop: true)", StringComparison.Ordinal)
            && cs.Contains("WindowMaterialHelper.ComputeSecondaryReadability(", StringComparison.Ordinal)
            && cs.Contains("WindowMaterialHelper.ApplyReadabilityTextShadows(", StringComparison.Ordinal)
            && !cs.Contains("Color.FromArgb(0x48, 0xFF, 0xFF, 0xFF)", StringComparison.Ordinal)
            && !cs.Contains("_actionBtnDarkBgBrush", StringComparison.Ordinal)
            && !cs.Contains("_unselectedPillDarkBgBrush", StringComparison.Ordinal),
            "Track 2 HdExport: Implements full Liquid Glass (GlassControlBrushes + specular rim + top/bottom scrims + TextShadowHelper) with no forced dark floors");

        check(cs.Contains("_textShadowHelper?.Clear();", StringComparison.Ordinal)
            && cs.Contains("_textShadowHelper?.Dispose();", StringComparison.Ordinal)
            && cs.Contains("_videoTimestampScrubber.Cancel();", StringComparison.Ordinal)
            && cs.Contains("_customWidthPill.Cancel();", StringComparison.Ordinal)
            && cs.Contains("TabSegmentTrack.PointerWheelChanged -= TabSegmentTrack_PointerWheelChanged;", StringComparison.Ordinal),
            "Track 2 HdExport: Clears shadows and cancels scrubbers on HideForReuse, disposes TextShadowHelper and unhooks wheel on close");

        // 2. Studio V2 reusable controls replace raw Slider / TextBoxes / <=4-option tracks
        check(!xaml.Contains("<Slider ", StringComparison.Ordinal)
            && !xaml.Contains("CustomWidthBox", StringComparison.Ordinal)
            && !xaml.Contains("CustomHeightBox", StringComparison.Ordinal)
            && !xaml.Contains("VideoTimestampBox", StringComparison.Ordinal)
            && !xaml.Contains("DelaySecondsBox", StringComparison.Ordinal)
            && !xaml.Contains("FormatSegmentTrack", StringComparison.Ordinal)
            && !xaml.Contains("DelaySegmentTrack", StringComparison.Ordinal)
            && !xaml.Contains("UnpackFilterPanel", StringComparison.Ordinal)
            && !xaml.Contains("Opacity=\"0.78\"", StringComparison.Ordinal)
            && !xaml.Contains("Opacity=\"0.85\"", StringComparison.Ordinal),
            "Track 2 HdExport XAML: Replaces raw Slider/TextBoxes/<=4-option tracks with Studio V2 host slots and removes dimmed glass opacities");

        check(cs.Contains("new StudioScrubberBar(", StringComparison.Ordinal)
            && cs.Split("new NumericScrubPill(", StringSplitOptions.None).Length - 1 >= 3
            && cs.Split("new SegmentedIconStrip(", StringSplitOptions.None).Length - 1 >= 3
            && cs.Contains("Typography.SetNumeralAlignment(Root, FontNumeralAlignment.Tabular);", StringComparison.Ordinal),
            "Track 2 HdExport: Wires StudioScrubberBar (video timestamp), 3 NumericScrubPills (W/H/Delay), and 3 SegmentedIconStrips (Format/Delay/UnpackFilter)");

        // 3. Selectable output paths, filenames, and status/error messages (never inside TitleBarArea drag region)
        check(xaml.Split("IsTextSelectionEnabled=\"True\"", StringSplitOptions.None).Length - 1 >= 11
            && !xaml.Contains("HeaderWallpaperTitle\" FontSize=\"13\" MaxWidth=\"260\"\r\n                               TextTrimming=\"CharacterEllipsis\" IsTextSelectionEnabled=\"True\"", StringComparison.Ordinal)
            && cs.Contains("ExportStatusText.Text = summary + Environment.NewLine + result.OutputPath;", StringComparison.Ordinal)
            && unpackCs.Contains("UnpackProgressText.Text = unpackSummary + \" · \" + folder.Path;", StringComparison.Ordinal),
            "Track 2 HdExport: Makes export output paths, filenames, package metadata, and status/error messages selectable without blocking TitleBarArea drag");
    }

    private static void CheckUiTextHygieneAndParity(Action<bool, string> check)
    {
        string? repoRoot = CheckTestHelpers.FindRepoRoot();
        if (repoRoot is null) return;

        string uiTextPath = Path.Combine(repoRoot, "WallArchivist", "Assets", "UiText.json");
        byte[] raw = File.ReadAllBytes(uiTextPath);
        check(raw.Length >= 3 && raw[0] == 0x7B && raw[1] == 0x0D && raw[2] == 0x0A,
            "Track 2 i18n: UiText.json stays UTF-8 no-BOM with CRLF");

        using var doc = JsonDocument.Parse(raw);
        var en = doc.RootElement.GetProperty("English");
        string[] keys =
        [
            "切换到第 1–6 个标签页",
            "循环切换标签页",
            "延迟",
            "排行榜排序",
            "体检分类",
            "导入方式",
            "素材筛选"
        ];
        foreach (string key in keys)
        {
            check(en.TryGetProperty(key, out var val) && !string.IsNullOrWhiteSpace(val.GetString()),
                $"Track 2 i18n: UiText.json contains EN translation for '{key}'");
        }
    }
}
