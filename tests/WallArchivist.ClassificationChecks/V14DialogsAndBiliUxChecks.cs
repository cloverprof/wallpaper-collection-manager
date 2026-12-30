using System;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace WallArchivist.ClassificationChecks;

internal static class V14DialogsAndBiliUxChecks
{
    public static void Run(Action<bool, string> check)
    {
        var repoRoot = CheckTestHelpers.FindRepoRoot();
        check(repoRoot is not null, "V14DialogsAndBili: Locate repository root");
        if (repoRoot is null) return;

        string viewsDir = Path.Combine(repoRoot, "WallArchivist", "Views");

        CheckBilibiliHarvestWindow(viewsDir, check);
        CheckWorkshopSubscribeDialog(viewsDir, check);
        CheckShareNamingCropperDialogs(viewsDir, check);
        CheckUiTextEncoding(repoRoot, check);
    }

    private static void CheckBilibiliHarvestWindow(string viewsDir, Action<bool, string> check)
    {
        string xaml = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.xaml"));
        string xamlCs = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.xaml.cs"));
        string themeCs = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.Theme.cs"));
        string filterCs = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.FilterBar.cs"));
        string navCs = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.Navigation.cs"));
        string cmdCs = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.Commands.cs"));
        string dlCs = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.DownloadTracker.cs"));
        string restoreCs = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.Restore.cs"));
        string wsCs = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.Workspace.cs"));
        string drawerCs = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.SpaceDrawer.cs"));

        // Glass chrome: Palette + Rim + Top Scrim + RailExecutionDock + TextShadowHelper + GlassControlBrushes + lifecycle cleanup
        check(xaml.Contains("x:Name=\"TopTitleScrim\"", StringComparison.Ordinal)
            && xaml.Contains("x:Name=\"RailExecutionDock\"", StringComparison.Ordinal)
            && themeCs.Contains("UpdateAdaptiveTextScrimBrush(ref _topScrimBrush", StringComparison.Ordinal)
            && themeCs.Contains("ApplyReadabilityTextShadows(", StringComparison.Ordinal)
            && themeCs.Contains("UpdateGlassRimBrush(ref _glassRimBrush", StringComparison.Ordinal)
            && themeCs.Contains("GlassControlBrushes", StringComparison.Ordinal)
            && xamlCs.Contains("_chromeTextShadowHelper?.Clear();", StringComparison.Ordinal)
            && xamlCs.Contains("_chromeTextShadowHelper?.Dispose();", StringComparison.Ordinal),
            "V14DialogsAndBili: BilibiliHarvestWindow wires scrim, rim, rail-docked footer, TextShadowHelper, GlassControlBrushes, and Clear/Dispose lifecycle");

        // No opaque fallback floors in dark branch of BilibiliHarvestWindow.Theme.cs
        check(!themeCs.Contains("Math.Max((int)palette.Panel.A, 212)", StringComparison.Ordinal)
            && !themeCs.Contains("Math.Max((int)palette.Panel.A, 224)", StringComparison.Ordinal)
            && !themeCs.Contains("Math.Max((int)palette.Panel.A, 220)", StringComparison.Ordinal)
            && !themeCs.Contains("Color.FromArgb(228, 20, 26, 36)", StringComparison.Ordinal)
            && !themeCs.Contains("Color.FromArgb(236, 14, 19, 28)", StringComparison.Ordinal),
            "V14DialogsAndBili: BilibiliHarvestWindow removes opaque dark pre-sync and fallback overlay floors");

        // Studio V2 controls adopted in FilterBar & Navigation
        check(filterCs.Contains("new StudioScrubberBar(", StringComparison.Ordinal)
            && filterCs.Contains("new ToggleTileCard(", StringComparison.Ordinal)
            && !filterCs.Contains("new Slider {", StringComparison.Ordinal)
            && !filterCs.Contains("new ToggleSwitch {", StringComparison.Ordinal)
            && navCs.Contains("new NumericScrubPill(", StringComparison.Ordinal)
            && !navCs.Contains("new NumberBox", StringComparison.Ordinal),
            "V14DialogsAndBili: BilibiliHarvestWindow FilterBar/Navigation use StudioScrubberBar, ToggleTileCard, and NumericScrubPill");

        // Hit targets & selectable status/error text (never set IsTextSelectionEnabled on RestoreStatusText inside RestoreStatusButton)
        check(xaml.Contains("x:Name=\"RestoreStatusText\" FontSize=\"12\" VerticalAlignment=\"Center\" />", StringComparison.Ordinal)
            && !xaml.Contains("x:Name=\"RestoreStatusText\" FontSize=\"12\" VerticalAlignment=\"Center\" IsTextSelectionEnabled=\"True\"", StringComparison.Ordinal)
            && System.Text.RegularExpressions.Regex.IsMatch(xaml, @"x:Name=""ProgressStatusText""[^>]*IsTextSelectionEnabled=""True""")
            && xaml.Contains("x:Name=\"QrStatusText\" FontSize=\"13\" FontWeight=\"SemiBold\" LineHeight=\"20\" TextWrapping=\"Wrap\" IsTextSelectionEnabled=\"True\"", StringComparison.Ordinal)
            && !cmdCs.Contains("Width = 26,", StringComparison.Ordinal)
            && !dlCs.Contains("Width = 26,", StringComparison.Ordinal)
            && !restoreCs.Contains("Width = 26,", StringComparison.Ordinal)
            && !System.Text.RegularExpressions.Regex.IsMatch(wsCs, @"\bHeight\s*=\s*24\b")
            && drawerCs.Contains("_drawerFooterSummary = new TextBlock", StringComparison.Ordinal)
            && drawerCs.Contains("IsTextSelectionEnabled = true", StringComparison.Ordinal),
            "V14DialogsAndBili: BilibiliHarvestWindow keeps button labels non-selectable, enables status/QR/drawer text selection, and raises hit targets to >=30 DIP");
    }

    private static void CheckWorkshopSubscribeDialog(string viewsDir, Action<bool, string> check)
    {
        string subCs = string.Concat(
            File.ReadAllText(Path.Combine(viewsDir, "WorkshopSubscribeDialog.cs")),
            File.ReadAllText(Path.Combine(viewsDir, "WorkshopSubscribeDialog.Workflows.cs")),
            File.ReadAllText(Path.Combine(viewsDir, "WorkshopSubscribeDialog.Cards.cs")));
        string shotCs = string.Concat(Directory.GetFiles(viewsDir, "WorkshopSubscribeDialog.Screenshot*.cs").OrderBy(p => p).Select(File.ReadAllText));

        int subCount = CountOccurrences(subCs, "IsTextSelectionEnabled = true");
        int shotCount = CountOccurrences(shotCs, "IsTextSelectionEnabled = true");
        check(subCount >= 7, $"V14DialogsAndBili: WorkshopSubscribeDialog.cs enables selectable text (count={subCount})");
        check(shotCount >= 11, $"V14DialogsAndBili: WorkshopSubscribeDialog.Screenshot.cs enables selectable text (count={shotCount})");

        // Never enable IsTextSelectionEnabled inside MakeScreenshotButtonContent (preserves button click hit-testing)
        int helperIdx = shotCs.IndexOf("private static StackPanel MakeScreenshotButtonContent(", StringComparison.Ordinal);
        int endIdx = helperIdx >= 0 ? shotCs.IndexOf("private static void ApplyGlassToolbarButtonStyle(", helperIdx, StringComparison.Ordinal) : -1;
        string helperBody = helperIdx >= 0 && endIdx > helperIdx ? shotCs[helperIdx..endIdx] : "";
        check(helperBody.Length > 0 && !helperBody.Contains("IsTextSelectionEnabled", StringComparison.Ordinal),
            "V14DialogsAndBili: WorkshopSubscribeDialog button labels keep IsTextSelectionEnabled off for hit-testing");
    }

    private static void CheckShareNamingCropperDialogs(string viewsDir, Action<bool, string> check)
    {
        string shareCs = File.ReadAllText(Path.Combine(viewsDir, "WallpaperShareDialogs.cs"));
        string namingCs = File.ReadAllText(Path.Combine(viewsDir, "WallpaperNamingDialog.cs"));
        string namingPreviewCs = File.ReadAllText(Path.Combine(viewsDir, "WallpaperNamingDialog.Preview.cs"));
        string cropperXaml = File.ReadAllText(Path.Combine(viewsDir, "ThemeCropperDialog.xaml"));
        string cropperCs = File.ReadAllText(Path.Combine(viewsDir, "ThemeCropperDialog.xaml.cs"));

        int shareSel = CountOccurrences(shareCs, "IsTextSelectionEnabled = true");
        check(shareSel >= 6 && !shareCs.Contains("MinHeight = 26", StringComparison.Ordinal),
            $"V14DialogsAndBili: WallpaperShareDialogs enables selectable summaries/errors and raises row height (count={shareSel})");

        int namingSel = CountOccurrences(namingCs, "IsTextSelectionEnabled = true")
            + CountOccurrences(namingPreviewCs, "IsTextSelectionEnabled = true");
        check(namingSel >= 10
            && namingPreviewCs.Contains("GlassControlBrushes", StringComparison.Ordinal)
            && namingPreviewCs.Contains("UpdateGlassRimBrush", StringComparison.Ordinal)
            && !namingPreviewCs.Contains("Color.FromArgb(200, 20, 27, 38)", StringComparison.Ordinal)
            && !namingPreviewCs.Contains("Color.FromArgb(184, 245, 247, 251)", StringComparison.Ordinal),
            $"V14DialogsAndBili: WallpaperNamingDialog adopts GlassControlBrushes, rim, and selectable preview/hints (count={namingSel})");

        check(cropperXaml.Contains("x:Name=\"TitleBarScrim\"", StringComparison.Ordinal)
            && cropperXaml.Contains("x:Name=\"FooterScrim\"", StringComparison.Ordinal)
            && CountOccurrences(cropperXaml, "IsTextSelectionEnabled=\"True\"") >= 5
            && cropperCs.Contains("UpdateGlassRimBrush(ref _glassRimBrush", StringComparison.Ordinal)
            && cropperCs.Contains("UpdateAdaptiveTextScrimBrush(ref _topScrimBrush", StringComparison.Ordinal)
            && cropperCs.Contains("UpdateAdaptiveTextScrimBrush(ref _bottomScrimBrush", StringComparison.Ordinal)
            && !cropperCs.Contains("Color.FromArgb(255, side.R, side.G, side.B)", StringComparison.Ordinal),
            "V14DialogsAndBili: ThemeCropperDialog wires rim/scrims, selectable metadata, and translucent mock pane");
    }

    private static void CheckUiTextEncoding(string repoRoot, Action<bool, string> check)
    {
        string path = Path.Combine(repoRoot, "WallArchivist", "Assets", "UiText.json");
        byte[] raw = File.ReadAllBytes(path);
        bool noBomCrlf = raw.Length >= 3 && raw[0] == 0x7B && raw[1] == 0x0D && raw[2] == 0x0A;
        using var _ = JsonDocument.Parse(raw);
        check(noBomCrlf, "V14DialogsAndBili: UiText.json preserves UTF-8 no-BOM CRLF and valid JSON");
    }

    private static int CountOccurrences(string text, string needle)
    {
        int count = 0, idx = 0;
        while ((idx = text.IndexOf(needle, idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += needle.Length;
        }
        return count;
    }
}
