using System.Globalization;
using System.Text.Json;

namespace WallArchivist.ClassificationChecks;

internal static class EnUiPolishW16Checks
{
    public static void Run(Action<bool, string> check)
    {
        var root = CheckTestHelpers.FindRepoDirectory("WallArchivist", "Assets", "UiText.json");
        check(root is not null, "W16 EN UI: Located repository root");
        if (root is null) return;

        string appDir = Path.Combine(root.FullName, "WallArchivist");
        string jsonPath = Path.Combine(appDir, "Assets", "UiText.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
        var en = doc.RootElement.GetProperty("English");

        // UI-W16-1: Concise EN rail batch label + ellipsis trimming + compact padding
        string selectGroupEn = en.GetProperty("全选本组").GetString() ?? "";
        check(selectGroupEn == "Select group" && selectGroupEn.Length <= 14,
            $"UI-W16-1: '全选本组' EN label fits 368 DIP left rail without clipping ('{selectGroupEn}')");

        string biliXaml = File.ReadAllText(Path.Combine(appDir, "Views", "BilibiliHarvestWindow.xaml"));
        check(biliXaml.Contains("BatchSelectGroupLabel", StringComparison.Ordinal)
            && biliXaml.Contains("BatchDeselectGroupLabel", StringComparison.Ordinal)
            && biliXaml.Contains("BatchLookupGroupLabel", StringComparison.Ordinal)
            && biliXaml.Contains("Value=\"6,4\"", StringComparison.Ordinal),
            "UI-W16-1: RailBatchBar buttons wrap labels in TextTrimming TextBlocks with compact 6,4 padding");

        // UI-W16-2: UsageStatsWindow avoids initial keyboard focus rectangle on Refresh while preserving HighContrast
        string usageStatsCs = File.ReadAllText(Path.Combine(appDir, "Views", "UsageStatsWindow.cs"));
        check(usageStatsCs.Contains("!ThemeService.Active.IsHighContrast", StringComparison.Ordinal)
            && usageStatsCs.Contains("activeTabBtn.Focus(FocusState.Pointer)", StringComparison.Ordinal),
            "UI-W16-2: UsageStatsWindow applies Pointer initial focus to active tab (preserving HighContrast & Tab nav)");

        // UI-W16-3: High-contrast checked foreground on GlassGhostToggleStyle & RandomPickDeck batch pills
        string glassControlsXaml = File.ReadAllText(Path.Combine(appDir, "Styles", "GlassControls.xaml"));
        int checkedIdx = glassControlsXaml.IndexOf("x:Name=\"Checked\"", StringComparison.Ordinal);
        int checkedEndIdx = glassControlsXaml.IndexOf("x:Name=\"CheckedDisabled\"", StringComparison.Ordinal);
        string checkedSection = checkedIdx >= 0 && checkedEndIdx > checkedIdx
            ? glassControlsXaml[checkedIdx..checkedEndIdx]
            : "";
        check(!checkedSection.Contains("{ThemeResource PrimaryBrush}", StringComparison.Ordinal)
            && !checkedSection.Contains("{StaticResource PrimaryBrush}", StringComparison.Ordinal)
            && checkedSection.Contains("{ThemeResource TextPrimaryBrush}", StringComparison.Ordinal),
            "UI-W16-3: GlassGhostToggleStyle Checked states use TextPrimaryBrush instead of rosy-on-rosy PrimaryBrush");

        string deckCs = File.ReadAllText(Path.Combine(appDir, "Views", "RandomPickDeckWindow.xaml.cs"));
        check(deckCs.Contains("btn.Foreground = _textPrimaryBrush;", StringComparison.Ordinal)
            && deckCs.Contains("ScopeBadgeText.Foreground = _textPrimaryBrush;", StringComparison.Ordinal),
            "UI-W16-3: RandomPickDeckWindow batch pills and scope badge keep high-contrast _textPrimaryBrush foreground");

        // UI-W16-4: Bilibili Open video contrast + :N0 tabular thousands formatting
        string wsCs = File.ReadAllText(Path.Combine(appDir, "Views", "BilibiliHarvestWindow.Workspace.cs"));
        check(wsCs.Contains("Foreground = _textPrimaryBrush", StringComparison.Ordinal)
            && wsCs.Contains("_wsOpenVideoBtn.Foreground = _textPrimaryBrush;", StringComparison.Ordinal),
            "UI-W16-4a: BilibiliHarvestWindow Open video link uses high-contrast _textPrimaryBrush with zero dark alpha floor");

        string authScanCs = File.ReadAllText(Path.Combine(appDir, "Views", "BilibiliHarvestWindow.AuthAndScan.cs"));
        string compareVmCs = File.ReadAllText(Path.Combine(appDir, "Services", "BilibiliCompareViewModel.cs"));
        string execBarCs = File.ReadAllText(Path.Combine(appDir, "Views", "BilibiliHarvestWindow.ExecutionBar.cs"));
        string spaceDrawerCs = File.ReadAllText(Path.Combine(appDir, "Views", "BilibiliHarvestWindow.SpaceDrawer.cs"));
        string keepEn = en.GetProperty("保留 {0:N0} 条").GetString() ?? "";
        string removeEn = en.GetProperty("待移出 {0:N0} 条").GetString() ?? "";
        string subEn = en.GetProperty("待订阅 {0:N0} 项").GetString() ?? "";
        check(string.Format(CultureInfo.InvariantCulture, keepEn, 2288) == "2,288 videos to keep"
            && string.Format(CultureInfo.InvariantCulture, removeEn, 1234) == "1,234 videos to remove"
            && string.Format(CultureInfo.InvariantCulture, subEn, 1024) == "1,024 pending subscriptions"
            && authScanCs.Contains("FormatSourceSummaryPill(", StringComparison.Ordinal)
            && compareVmCs.Contains("ToString(\"N0\"", StringComparison.Ordinal)
            && execBarCs.Contains("exec.KeptVideoCount:N0", StringComparison.Ordinal)
            && spaceDrawerCs.Contains("exec.KeptVideoCount:N0", StringComparison.Ordinal),
            "UI-W16-4b: BilibiliHarvestWindow source total and execution counts format with :N0 thousands separators");

        // UI-W16-5: ThemeCropperDialog helper text contrast & GPU readability shadows over LiveGlass
        string cropperCs = File.ReadAllText(Path.Combine(appDir, "Views", "ThemeCropperDialog.xaml.cs"));
        check(cropperCs.Contains("HintText.Foreground = _helperTextBrush;", StringComparison.Ordinal)
            && cropperCs.Contains("PreviewHint.Foreground = _helperTextBrush;", StringComparison.Ordinal)
            && cropperCs.Contains("WindowMaterialHelper.ApplyReadabilityTextShadows", StringComparison.Ordinal)
            && cropperCs.Contains("_textShadowHelper?.Dispose()", StringComparison.Ordinal),
            "UI-W16-5: ThemeCropperDialog lifts helper text contrast from palette + GPU readability text shadows");

        // UI-W16-6: Tag organizer Sentence case parity
        string tagOrgEn = en.GetProperty("标签整理").GetString() ?? "";
        string tagOrgFailEn = en.GetProperty("标签整理失败").GetString() ?? "";
        check(tagOrgEn == "Tag organizer" && tagOrgFailEn == "Tag organizer failed",
            $"UI-W16-6: Rail item uses Sentence case ('{tagOrgEn}', '{tagOrgFailEn}')");
    }
}
