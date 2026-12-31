using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace WallArchivist.ClassificationChecks;

internal static class H8StudioSplitChecks
{
    private const int MaxPartialLines = 900;

    public static void Run(Action<bool, string> check)
    {
        string repoRoot = CheckTestHelpers.RequireRepoRoot();
        string viewsDir = Path.Combine(repoRoot, "WallArchivist", "Views");
        string servicesDir = Path.Combine(repoRoot, "WallArchivist", "Services");

        // 1. Regression fence: StudioV2 split into cohesive partial files, each <= 900 lines
        string[] studioFiles = Directory.GetFiles(viewsDir, "WallpaperConfigPanel.StudioV2*.cs", SearchOption.TopDirectoryOnly)
            .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        check(studioFiles.Length >= 4,
            $"H8 StudioV2 split: Expected >= 4 cohesive partial files (found {studioFiles.Length})");

        foreach (string file in studioFiles)
        {
            int lineCount = File.ReadLines(file).Count();
            string name = Path.GetFileName(file);
            check(lineCount <= MaxPartialLines,
                $"H8 StudioV2 size fence: {name} must be <= {MaxPartialLines} lines (actual: {lineCount})");
        }

        // 1b. H9/s4-045 regression fences: WorkshopBrowserWindow.Screenshot & PersonalDataVaultService cohesive partials, each <= 900 lines
        string[] screenshotFiles = Directory.GetFiles(viewsDir, "WorkshopBrowserWindow.Screenshot*.cs", SearchOption.TopDirectoryOnly)
            .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        check(screenshotFiles.Length >= 3,
            $"s4-045 WorkshopBrowserWindow.Screenshot split: Expected >= 3 cohesive partial files (found {screenshotFiles.Length})");

        foreach (string file in screenshotFiles)
        {
            int lineCount = File.ReadLines(file).Count();
            string name = Path.GetFileName(file);
            check(lineCount <= MaxPartialLines,
                $"s4-045 WorkshopBrowserWindow.Screenshot size fence: {name} must be <= {MaxPartialLines} lines (actual: {lineCount})");
        }

        string[] vaultFiles = Directory.GetFiles(servicesDir, "PersonalDataVaultService*.cs", SearchOption.TopDirectoryOnly)
            .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        check(vaultFiles.Length >= 3,
            $"H9 PersonalDataVaultService split: Expected >= 3 cohesive partial files (found {vaultFiles.Length})");

        foreach (string file in vaultFiles)
        {
            int lineCount = File.ReadLines(file).Count();
            string name = Path.GetFileName(file);
            check(lineCount <= MaxPartialLines,
                $"H9 PersonalDataVaultService size fence: {name} must be <= {MaxPartialLines} lines (actual: {lineCount})");
        }

        // 2. Zero raw Height=30 CJK buttons in WallpaperConfigPanel.Actions.cs; share buttons adopt GlassCompactButtonStyle H=32
        string actionsPath = Path.Combine(viewsDir, "WallpaperConfigPanel.Actions.cs");
        string actionsSrc = File.ReadAllText(actionsPath);
        var rawHeight30ButtonRx = new Regex(@"new\s+Button\s*\{[^}]*\bHeight\s*=\s*30\b", RegexOptions.Singleline);
        check(!rawHeight30ButtonRx.IsMatch(actionsSrc),
            "H8 StudioV2 CJK buttons: 0 raw Height=30 buttons remain in WallpaperConfigPanel.Actions.cs");
        check(actionsSrc.Contains("TryGetAppStyle(\"GlassCompactButtonStyle\")", StringComparison.Ordinal)
              && actionsSrc.Contains("Height = 32,", StringComparison.Ordinal)
              && actionsSrc.Contains("Padding = new Thickness(12, 0, 12, 0)", StringComparison.Ordinal)
              && actionsSrc.Contains("VerticalContentAlignment = VerticalAlignment.Center", StringComparison.Ordinal),
            "H8 StudioV2 CJK buttons: WallpaperConfigPanel.Actions.cs share buttons use GlassCompactButtonStyle with Height=32 and Padding(12,0)");

        // 3. Zero static DO/Brush/InputCursor fields across all touched StudioV2 / Actions / ConfigWindow / Screenshot / Vault files
        string configWindowPath = Path.Combine(viewsDir, "WallpaperConfigWindow.cs");
        string[] touchedFiles = [..studioFiles, actionsPath, configWindowPath, ..screenshotFiles, ..vaultFiles];
        var staticUiObjFieldRx = new Regex(
            @"\bstatic\s+(?:readonly\s+)?(?:SolidColorBrush|LinearGradientBrush|AcrylicBrush|Brush|DependencyObject|Microsoft\.UI\.Input\.InputCursor|InputCursor)\??\s+\w+\s*(?:=|;)");
        foreach (string file in touchedFiles)
        {
            string src = File.ReadAllText(file);
            string name = Path.GetFileName(file);
            check(!staticUiObjFieldRx.IsMatch(src),
                $"H8 static DO guard: 0 static SolidColorBrush/LinearGradientBrush/Brush/DependencyObject/InputCursor fields in {name}");
        }

        // 4. Safe IsTextSelectionEnabled on non-interactive readouts + Tabular numerals (never on drag bar header)
        string framingSrc = File.ReadAllText(Path.Combine(viewsDir, "WallpaperConfigPanel.StudioV2.Framing.cs"));
        string colorLutSrc = File.ReadAllText(Path.Combine(viewsDir, "WallpaperConfigPanel.StudioV2.ColorLut.cs"));
        string configWinSrc = File.ReadAllText(configWindowPath);
        check(framingSrc.Contains("IsTextSelectionEnabled = true", StringComparison.Ordinal)
              && colorLutSrc.Contains("IsTextSelectionEnabled = true", StringComparison.Ordinal)
              && actionsSrc.Contains("IsTextSelectionEnabled = true", StringComparison.Ordinal)
              && actionsSrc.Contains("FontNumeralAlignment.Tabular", StringComparison.Ordinal)
              && configWinSrc.Contains("FontNumeralAlignment.Tabular", StringComparison.Ordinal)
              && !configWinSrc.Contains("IsTextSelectionEnabled = true", StringComparison.Ordinal),
            "H8 typography & selection: Non-interactive StudioV2/Actions readouts are selectable + Tabular; drag-bar title stays non-selectable");

        Console.WriteLine("H8 StudioV2 split & typography checks passed.");
    }
}
