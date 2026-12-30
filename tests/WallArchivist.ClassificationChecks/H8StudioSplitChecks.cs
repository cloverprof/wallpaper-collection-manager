using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace WallArchivist.ClassificationChecks;

internal static class H8StudioSplitChecks
{
    private const int MaxStudioV2PartialLines = 950;

    public static void Run(Action<bool, string> check)
    {
        string repoRoot = CheckTestHelpers.RequireRepoRoot();
        string viewsDir = Path.Combine(repoRoot, "WallArchivist", "Views");

        // 1. Regression fence: StudioV2 split into cohesive partial files, each <= 950 lines
        string[] studioFiles = Directory.GetFiles(viewsDir, "WallpaperConfigPanel.StudioV2*.cs", SearchOption.TopDirectoryOnly)
            .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        check(studioFiles.Length >= 4,
            $"H8 StudioV2 split: Expected >= 4 cohesive partial files (found {studioFiles.Length})");

        foreach (string file in studioFiles)
        {
            int lineCount = File.ReadLines(file).Count();
            string name = Path.GetFileName(file);
            check(lineCount <= MaxStudioV2PartialLines,
                $"H8 StudioV2 size fence: {name} must be <= {MaxStudioV2PartialLines} lines (actual: {lineCount})");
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

        // 3. Zero static SolidColorBrush fields across all touched StudioV2 / Actions / ConfigWindow files
        string configWindowPath = Path.Combine(viewsDir, "WallpaperConfigWindow.cs");
        string[] touchedFiles = [..studioFiles, actionsPath, configWindowPath];
        var staticBrushRx = new Regex(@"\bstatic\b[^\r\n;]*\bSolidColorBrush\b");
        foreach (string file in touchedFiles)
        {
            string src = File.ReadAllText(file);
            string name = Path.GetFileName(file);
            check(!staticBrushRx.IsMatch(src),
                $"H8 static DO guard: 0 static SolidColorBrush fields in {name}");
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
