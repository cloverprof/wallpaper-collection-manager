using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class H6RemainingUiP2Checks
{
    public static void Run(Action<bool, string> check)
    {
        string repoRoot = CheckTestHelpers.RequireRepoRoot();
        string appDir = Path.Combine(repoRoot, "WallArchivist");
        string viewsDir = Path.Combine(appDir, "Views");

        CheckWorkshopVisualsAndQueue(viewsDir, check);
        CheckBilibiliA11yPluralHeightAndLightContrast(viewsDir, check);
        CheckTagOrganizerEmptyScanCtaAndBreakpoint(viewsDir, check);
        CheckUiTextParityAndZeroOrphans(appDir, check);

        Console.WriteLine("H6 remaining UI P2 polish checks passed.");
    }

    private static void CheckWorkshopVisualsAndQueue(string viewsDir, Action<bool, string> check)
    {
        string visualsSrc = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Visuals.cs"));
        string queueSrc = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Queue.cs"));

        // 1. Zero static SolidColorBrush or DependencyObject fields in WorkshopBrowserWindow.Visuals.cs.
        bool hasStaticBrushOrDo = Regex.IsMatch(
            visualsSrc,
            @"\bstatic\s+(?:readonly\s+)?(?:SolidColorBrush|LinearGradientBrush|AcrylicBrush|Brush|DependencyObject)\b");
        string updateOpticsBody = CheckTestHelpers.ExtractMethodBody(visualsSrc, "private void UpdateOptics(");
        check(!hasStaticBrushOrDo
            && visualsSrc.Contains("private readonly SolidColorBrush _hoverBorderBrush", StringComparison.Ordinal)
            && visualsSrc.Contains("private readonly SolidColorBrush InstalledCheckBrush", StringComparison.Ordinal)
            && updateOpticsBody.Contains("WindowMaterialHelper.SetBrushColor(_hoverBorderBrush", StringComparison.Ordinal)
            && updateOpticsBody.Contains("WindowMaterialHelper.SetBrushColor(InstalledCheckBrush", StringComparison.Ordinal),
            "H6-B Workshop Visuals: Zero static SolidColorBrush/DependencyObject fields; owned brushes updated in-place in UpdateOptics");

        // 2. WorkshopBrowserWindow.Queue.cs uses MetricFormat.Size and removes WallpaperDiskSize.FormatCompact.
        string formatQueueSizeBody = CheckTestHelpers.ExtractMethodBody(queueSrc, "private static string FormatQueueSize(");
        check(queueSrc.Contains("MetricFormat.Size(", StringComparison.Ordinal)
            && !queueSrc.Contains("WallpaperDiskSize.FormatCompact", StringComparison.Ordinal)
            && formatQueueSizeBody.Contains("MetricFormat.Size(bytes)", StringComparison.Ordinal)
            && formatQueueSizeBody.Contains("size.HasValue ? size.FullText : \"0.0 MB\"", StringComparison.Ordinal),
            "H6-B Workshop Queue: Disk-space display unified on MetricFormat.Size (zero WallpaperDiskSize.FormatCompact)");

        var zeroBytes = MetricFormat.Size(0L);
        var negativeBytes = MetricFormat.Size(-4096L);
        var sevenMb = MetricFormat.Size(7L * 1024 * 1024);
        var oneGb = MetricFormat.Size(1024L * 1024 * 1024);
        var oneHalfGb = MetricFormat.Size(1536L * 1024 * 1024);
        check(!zeroBytes.HasValue
            && !negativeBytes.HasValue
            && sevenMb.HasValue && sevenMb.FullText == "7.0 MB"
            && oneGb.HasValue && oneGb.FullText == "1.00 GB"
            && oneHalfGb.HasValue && oneHalfGb.FullText == "1.50 GB",
            $"H6-B Workshop Queue: MetricFormat.Size boundary cases (0/neg empty, 7 MiB='{sevenMb.FullText}', 1 GiB='{oneGb.FullText}', 1.5 GiB='{oneHalfGb.FullText}')");
    }

    private static void CheckBilibiliA11yPluralHeightAndLightContrast(string viewsDir, Action<bool, string> check)
    {
        string xamlSrc = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.xaml"));
        string xamlCs = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.xaml.cs"));
        string themeCs = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.Theme.cs"));
        string authCs = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.AuthAndScan.cs"));

        // 1. NarrowRailToggleButton a11y (ToolTip + AutomationProperties.Name in ApplyLocalizedText).
        string localizeBody = CheckTestHelpers.ExtractMethodBody(xamlCs, "private void ApplyLocalizedText()");
        check(localizeBody.Contains("ToolTipService.SetToolTip(NarrowRailToggleButton,", StringComparison.Ordinal)
            && localizeBody.Contains("AutomationProperties.SetName(NarrowRailToggleButton,", StringComparison.Ordinal),
            "H6-B Bilibili a11y: NarrowRailToggleButton sets both ToolTip and AutomationProperties.Name in ApplyLocalizedText()");

        // 2. EN singular vs plural version link ("1 other version ▾" when totalCandidates == 2 vs "{0} other versions ▾").
        string enSingular = BilibiliCompareViewModel.FormatAlternativeVersionsLink(2, isOwned: false, englishOverride: true);
        string enPlural = BilibiliCompareViewModel.FormatAlternativeVersionsLink(3, isOwned: false, englishOverride: true);
        string zhSingular = BilibiliCompareViewModel.FormatAlternativeVersionsLink(2, isOwned: false, englishOverride: false);
        string zhPlural = BilibiliCompareViewModel.FormatAlternativeVersionsLink(4, isOwned: false, englishOverride: false);
        string ownedEmpty = BilibiliCompareViewModel.FormatAlternativeVersionsLink(2, isOwned: true, englishOverride: true);
        string singleEmpty = BilibiliCompareViewModel.FormatAlternativeVersionsLink(1, isOwned: false, englishOverride: true);
        string defaultSingular = BilibiliCompareViewModel.FormatAlternativeVersionsLink(2, isOwned: false, englishOverride: null);
        string defaultPlural = BilibiliCompareViewModel.FormatAlternativeVersionsLink(3, isOwned: false, englishOverride: null);
        string defaultOwnedEmpty = BilibiliCompareViewModel.FormatAlternativeVersionsLink(2, isOwned: true, englishOverride: null);
        string defaultSingleEmpty = BilibiliCompareViewModel.FormatAlternativeVersionsLink(1, isOwned: false, englishOverride: null);
        string expectedDefaultSingular = UiText.IsEnglish ? "1 other version ▾" : "另有 1 个版本 ▾";
        string expectedDefaultPlural = UiText.IsEnglish ? "2 other versions ▾" : "另有 2 个版本 ▾";
        check(enSingular == "1 other version ▾"
            && enPlural == "2 other versions ▾"
            && zhSingular == "另有 1 个版本 ▾"
            && zhPlural == "另有 3 个版本 ▾"
            && ownedEmpty == ""
            && singleEmpty == ""
            && defaultSingular == expectedDefaultSingular
            && defaultPlural == expectedDefaultPlural
            && defaultOwnedEmpty == ""
            && defaultSingleEmpty == "",
            $"H6-B Bilibili plural: EN singular='{enSingular}', EN plural='{enPlural}', ZH singular='{zhSingular}', ZH plural='{zhPlural}', default(null)='{defaultSingular}'/'{defaultPlural}'");

        // 3. Zero off-grid Height="34" in BilibiliHarvestWindow.xaml.
        check(!xamlSrc.Contains("Height=\"34\"", StringComparison.Ordinal),
            "H6-B Bilibili grid: Zero off-grid Height=\"34\" remains in BilibiliHarvestWindow.xaml");

        // 4. Light-mode ApplyTopBarButtonContrast does not clobber GlassPrimaryButtonStyle.
        string contrastBody = CheckTestHelpers.ExtractMethodBody(themeCs, "private void ApplyTopBarButtonContrast(");
        string sourceVisBody = CheckTestHelpers.ExtractMethodBody(authCs, "private void UpdateSourcePanelVisibility()");
        check(contrastBody.Contains("GlassPrimaryButtonStyle", StringComparison.Ordinal)
            && contrastBody.Contains("CompactRescanButton.ClearValue(", StringComparison.Ordinal)
            && sourceVisBody.Contains("RefreshTopBarButtonContrast();", StringComparison.Ordinal),
            "H6-B Bilibili Light contrast: ApplyTopBarButtonContrast preserves GlassPrimaryButtonStyle and refreshes on style toggle");
    }

    private static void CheckTagOrganizerEmptyScanCtaAndBreakpoint(string viewsDir, Action<bool, string> check)
    {
        string actionsCs = File.ReadAllText(Path.Combine(viewsDir, "MainPage.TagOrganizer.Actions.cs"));

        // 1. Inline empty-state ObjectElement scan CTA (zero stacked chrome bars, uses GlassPrimaryButtonStyle / GlassCompactButtonStyle).
        string scanBtnBody = CheckTestHelpers.ExtractMethodBody(actionsCs, "private Button CreateOrganizerObjectScanButton()");
        string scanRunBody = CheckTestHelpers.ExtractMethodBody(actionsCs, "private async Task RunOrganizerObjectElementScanAsync()");
        int awaitIdx = scanRunBody.IndexOf("await OpenVisualObjectScanDialogAsync();", StringComparison.Ordinal);
        string beforeAwait = awaitIdx >= 0 ? scanRunBody[..awaitIdx] : "";
        string afterAwait = awaitIdx >= 0 ? scanRunBody[awaitIdx..] : "";
        check(actionsCs.Contains("TagOrganizerDimension.ObjectElement", StringComparison.Ordinal)
            && actionsCs.Contains("CreateOrganizerObjectScanButton()", StringComparison.Ordinal)
            && actionsCs.Contains("OpenVisualObjectScanDialogAsync()", StringComparison.Ordinal)
            && actionsCs.Contains("GlassPrimaryButtonStyle", StringComparison.Ordinal)
            && actionsCs.Contains("GlassCompactButtonStyle", StringComparison.Ordinal)
            && actionsCs.Contains("UiText.Get(\"识别物体/元素\")", StringComparison.Ordinal),
            "H6-B TagOrganizer: Inline empty-state ObjectElement scan CTA wired via GlassPrimary/Compact button style");

        // 1b. Lifecycle guards before & after await + try/catch on async void click lambda.
        bool hasLifecycleGuard(string segment) =>
            segment.Contains("!CanTouchUi", StringComparison.Ordinal)
            && segment.Contains("!IsLoaded", StringComparison.Ordinal)
            && segment.Contains("App.Current.IsExiting", StringComparison.Ordinal)
            && segment.Contains("XamlRoot is null", StringComparison.Ordinal);
        check(awaitIdx >= 0
            && hasLifecycleGuard(beforeAwait)
            && hasLifecycleGuard(afterAwait)
            && afterAwait.Contains("if (_tagOrganizer.IsActive)", StringComparison.Ordinal)
            && scanBtnBody.Contains("try", StringComparison.Ordinal)
            && scanBtnBody.Contains("COMException", StringComparison.Ordinal)
            && scanBtnBody.Contains("ObjectDisposedException", StringComparison.Ordinal)
            && scanBtnBody.Contains("catch (Exception ex)", StringComparison.Ordinal),
            "H6-B TagOrganizer: RunOrganizerObjectElementScanAsync guards before/after await and click lambda wraps async void in try/catch");

        // 2. Narrow-width breakpoint tuned above 720 DIP for 7 dimensions (ZH + EN).
        check(TagOrganizerLayout.CollapseDimensionsBreakpoint >= 840.0
            && TagOrganizerLayout.CollapseDimensionsBreakpointEnglish >= 1080.0
            && TagOrganizerLayout.ShouldCollapseDimensions(800.0, isEnglish: false)
            && !TagOrganizerLayout.ShouldCollapseDimensions(TagOrganizerLayout.CollapseDimensionsBreakpoint, isEnglish: false)
            && TagOrganizerLayout.ShouldCollapseDimensions(1079.0, isEnglish: true)
            && !TagOrganizerLayout.ShouldCollapseDimensions(TagOrganizerLayout.CollapseDimensionsBreakpointEnglish, isEnglish: true)
            && actionsCs.Contains("TagOrganizerLayout.ShouldCollapseDimensions(width, UiText.IsEnglish)", StringComparison.Ordinal),
            $"H6-B TagOrganizer breakpoint: Tuned for 7 dimensions (ZH={TagOrganizerLayout.CollapseDimensionsBreakpoint}, EN={TagOrganizerLayout.CollapseDimensionsBreakpointEnglish})");
    }

    private static void CheckUiTextParityAndZeroOrphans(string appDir, Action<bool, string> check)
    {
        string jsonPath = Path.Combine(appDir, "Assets", "UiText.json");
        byte[] bytes = File.ReadAllBytes(jsonPath);
        bool hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        string text = Encoding.UTF8.GetString(bytes);
        int bareLf = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n' && (i == 0 || text[i - 1] != '\r'))
                bareLf++;
        }
        check(!hasBom && bareLf == 0,
            $"H6-B UiText.json: UTF-8 no-BOM and pure CRLF (hasBom={hasBom}, bareLf={bareLf})");

        using var doc = JsonDocument.Parse(text);
        var english = doc.RootElement.GetProperty("English");
        var resources = doc.RootElement.GetProperty("Resources");

        (string Zh, string ExpectedEn)[] newPairs =
        [
            ("另有 1 个版本", "1 other version"),
            ("展开或收起左侧视频列表", "Toggle left video list"),
            ("识别物体/元素", "Scan objects"),
            ("当前尚无物体/元素识别结果，点击执行本地离线识别。", "No object & element scan results yet. Click to run a local offline scan.")
        ];
        foreach (var (zh, expectedEn) in newPairs)
        {
            bool paired = english.TryGetProperty(zh, out var val) && val.GetString() == expectedEn;
            check(paired, $"H6-B UiText.json: Paired EN/ZH entry '{zh}' => '{expectedEn}'");
        }

        // Verify zero Resource keys missing EN translation and zero orphan Resource keys.
        var allAppSource = Directory.EnumerateFiles(appDir, "*.*", SearchOption.AllDirectories)
            .Where(f => (f.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                && !f.Contains("\\bin\\", StringComparison.OrdinalIgnoreCase)
                && !f.Contains("\\obj\\", StringComparison.OrdinalIgnoreCase))
            .Select(File.ReadAllText)
            .ToArray();

        int missingEnFromResources = 0;
        int orphanResources = 0;
        foreach (var prop in resources.EnumerateObject())
        {
            string zhVal = prop.Value.GetString() ?? "";
            if (!english.TryGetProperty(zhVal, out var enVal) || string.IsNullOrWhiteSpace(enVal.GetString()))
                missingEnFromResources++;
            if (!allAppSource.Any(src => src.Contains(prop.Name, StringComparison.Ordinal)))
                orphanResources++;
        }
        check(missingEnFromResources == 0 && orphanResources == 0,
            $"H6-B UiText.json: 100% EN/ZH Resource parity and 0 orphan Resource keys (missingEn={missingEnFromResources}, orphans={orphanResources})");
    }
}
