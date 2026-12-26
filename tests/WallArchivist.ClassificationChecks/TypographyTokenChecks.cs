using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class TypographyTokenChecks
{
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace XNs = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static readonly Regex XamlDecimalFontSizeRegex = new(
        @"FontSize\s*=\s*""\d+\.\d+""|Property=""FontSize""\s+Value=""\d+\.\d+""",
        RegexOptions.Compiled);

    private static readonly Regex CsDecimalFontSizeRegex = new(
        @"\bFontSize\s*=\s*(?:[^;\r\n,}]*?\?\s*)?\d+\.\d+\b|\bFontSize\s*=\s*[^;\r\n,}]*?:\s*\d+\.\d+\b",
        RegexOptions.Compiled);

    public static void Run(Action<bool, string> check)
    {
        string repoRoot = FindRepoRoot();
        string tokensPath = Path.Combine(repoRoot, "WallArchivist", "Styles", "TypographyTokens.xaml");
        string appXamlPath = Path.Combine(repoRoot, "WallArchivist", "App.xaml");

        check(File.Exists(tokensPath), "TypographyTokens.xaml exists under WallArchivist/Styles/");

        var tokensDoc = XDocument.Load(tokensPath);
        var root = tokensDoc.Root!;
        var doubles = root.Elements(XNs + "Double")
            .ToDictionary(
                e => e.Attribute(XNs + "Key")?.Value ?? "",
                e => double.Parse(e.Value.Trim(), CultureInfo.InvariantCulture),
                StringComparer.Ordinal);

        (string Key, double Expected)[] expectedScale =
        [
            ("WaFontSizeMicro", 11),
            ("WaFontSizeCaption", 12),
            ("WaFontSizeControl", 13),
            ("WaFontSizeBody", 14),
            ("WaFontSizeSection", 15),
            ("WaFontSizeKpi", 20),
            ("WaFontSizeDisplay", 28)
        ];

        foreach (var (key, expected) in expectedScale)
        {
            check(doubles.TryGetValue(key, out double actual)
                  && actual == expected
                  && actual == Math.Truncate(actual),
                $"TypographyTokens defines integer token {key}={expected}");
        }

        // Verify CJK line-height ratios stay within 1.35x-1.55x on body/caption/control/section.
        (string SizeKey, string LineKey)[] cjkPairs =
        [
            ("WaFontSizeCaption", "WaLineHeightCaption"),
            ("WaFontSizeControl", "WaLineHeightControl"),
            ("WaFontSizeBody", "WaLineHeightBody"),
            ("WaFontSizeSection", "WaLineHeightSection")
        ];
        foreach (var (sizeKey, lineKey) in cjkPairs)
        {
            double ratio = doubles[lineKey] / doubles[sizeKey];
            check(ratio >= 1.35 && ratio <= 1.55,
                $"TypographyTokens {lineKey}/{sizeKey} ratio ({ratio:0.00}x) is within 1.35x-1.55x CJK band");
        }

        var styles = root.Elements(XamlNs + "Style")
            .ToDictionary(e => e.Attribute(XNs + "Key")?.Value ?? "", e => e, StringComparer.Ordinal);

        string[] requiredStyles =
        [
            "WaDisplayTitleTextStyle",
            "WaSectionTitleTextStyle",
            "WaCardTitleTextStyle",
            "WaBodyTextStyle",
            "WaCaptionTextStyle",
            "WaTabularCounterTextStyle"
        ];
        foreach (string styleKey in requiredStyles)
        {
            check(styles.TryGetValue(styleKey, out var styleEl)
                  && string.Equals(styleEl.Attribute("TargetType")?.Value, "TextBlock", StringComparison.Ordinal),
                $"TypographyTokens defines reusable TextBlock style {styleKey}");
        }

        var displaySetters = GetSetterMap(styles["WaDisplayTitleTextStyle"]);
        check(displaySetters.TryGetValue("CharacterSpacing", out string? displayTracking)
              && int.TryParse(displayTracking, NumberStyles.Integer, CultureInfo.InvariantCulture, out int trackingVal)
              && trackingVal < 0,
            "WaDisplayTitleTextStyle sets negative optical CharacterSpacing");

        var tabularSetters = GetSetterMap(styles["WaTabularCounterTextStyle"]);
        check(tabularSetters.TryGetValue("Typography.NumeralAlignment", out string? numAlign)
              && string.Equals(numAlign, "Tabular", StringComparison.Ordinal),
            "WaTabularCounterTextStyle enforces Typography.NumeralAlignment=Tabular");

        // Verify App.xaml merges Styles/TypographyTokens.xaml
        var appDoc = XDocument.Load(appXamlPath);
        bool merged = appDoc.Descendants(XamlNs + "ResourceDictionary")
            .Any(rd => string.Equals(rd.Attribute("Source")?.Value, "ms-appx:///Styles/TypographyTokens.xaml", StringComparison.Ordinal));
        check(merged, "App.xaml merges ms-appx:///Styles/TypographyTokens.xaml");

        // Verify zero fractional/half-pixel FontSize assignments across Styles/ and Views/
        var fractionalViolations = new List<string>();
        string[] scanDirs =
        [
            Path.Combine(repoRoot, "WallArchivist", "Styles"),
            Path.Combine(repoRoot, "WallArchivist", "Views")
        ];
        foreach (string dir in scanDirs)
        {
            foreach (string file in Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories))
            {
                string ext = Path.GetExtension(file);
                if (!ext.Equals(".xaml", StringComparison.OrdinalIgnoreCase)
                    && !ext.Equals(".cs", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string content = File.ReadAllText(file);
                var regex = ext.Equals(".xaml", StringComparison.OrdinalIgnoreCase)
                    ? XamlDecimalFontSizeRegex
                    : CsDecimalFontSizeRegex;
                var match = regex.Match(content);
                if (match.Success)
                {
                    fractionalViolations.Add($"{Path.GetFileName(file)}: {match.Value}");
                }
            }
        }
        check(fractionalViolations.Count == 0,
            $"Zero half-pixel FontSize literals remain in Styles/ and Views/ (found {fractionalViolations.Count}: {string.Join("; ", fractionalViolations.Take(5))})");

        // Behavioral check: CardLayoutSpec font sizes are exact integers across all densities.
        foreach (CardDensity density in Enum.GetValues<CardDensity>())
        {
            double[] sizes =
            [
                CardLayoutSpec.TitleFontSize(density),
                CardLayoutSpec.MetaFontSize(density),
                CardLayoutSpec.FolderTitleFontSize(density),
                CardLayoutSpec.FolderMetaFontSize(density)
            ];
            check(sizes.All(s => s == Math.Truncate(s)),
                $"CardLayoutSpec font sizes for {density} are exact integers ({string.Join("/", sizes)})");
        }

        // Verify tabular numeral adoption across primary counter/scrubber views
        string[] tabularFiles =
        [
            Path.Combine("Views", "UsageStatsWindow.Dashboard.cs"),
            Path.Combine("Views", "UsageStatsWindow.Health.cs"),
            Path.Combine("Views", "UsageStatsWindow.Vault.cs"),
            Path.Combine("Views", "WallpaperHdExportWindow.xaml"),
            Path.Combine("Views", "WallpaperHdExportWindow.xaml.cs"),
            Path.Combine("Views", "WallpaperItem.Layout.cs"),
            Path.Combine("Views", "BilibiliHarvestWindow.xaml"),
            Path.Combine("Views", "StudioScrubberBar.cs"),
            Path.Combine("Views", "WallpaperConfigPanel.StudioV2.cs")
        ];
        foreach (string rel in tabularFiles)
        {
            string src = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", rel));
            bool hasTabular = src.Contains("FontNumeralAlignment.Tabular", StringComparison.Ordinal)
                              || src.Contains("NumeralAlignment=\"Tabular\"", StringComparison.Ordinal);
            check(hasTabular, $"{rel} configures Tabular numeral alignment on numeric readouts");
        }

        Console.WriteLine("Typography token & integer scale checks passed.");
    }

    private static Dictionary<string, string> GetSetterMap(XElement style) =>
        style.Elements(XamlNs + "Setter")
            .ToDictionary(
                s => s.Attribute("Property")?.Value ?? "",
                s => s.Attribute("Value")?.Value ?? "",
                StringComparer.Ordinal);

    private static string FindRepoRoot()
    {
        for (string? dir = AppContext.BaseDirectory; dir is not null; dir = Directory.GetParent(dir)?.FullName)
        {
            if (File.Exists(Path.Combine(dir, "WallArchivist", "WallArchivist.csproj")))
                return dir;
        }
        throw new DirectoryNotFoundException("Could not locate WallArchivist repository root.");
    }
}
