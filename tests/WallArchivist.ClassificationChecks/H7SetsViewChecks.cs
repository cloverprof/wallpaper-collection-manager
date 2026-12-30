using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class H7SetsViewChecks
{
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace XNs = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static readonly Regex StaticBrushOrDoFieldRegex = new(
        @"\bstatic\s+(?:readonly\s+)?(?:SolidColorBrush|LinearGradientBrush|AcrylicBrush|Brush|DependencyObject)\s+\w+\s*(?:=|;)",
        RegexOptions.Compiled);

    private static readonly Regex CsWrapTextBlockRegex = new(
        @"new\s+TextBlock\s*\{[^{}]*TextWrapping\s*=\s*TextWrapping\.Wrap[^{}]*\}",
        RegexOptions.Compiled | RegexOptions.Singleline);

    public static void Run(Action<bool, string> check)
    {
        string repoRoot = CheckTestHelpers.RequireRepoRoot();
        string viewsDir = Path.Combine(repoRoot, "WallArchivist", "Views");

        CheckOwnedBrushesAndPalette(viewsDir, check);
        CheckGridHeightsAndCjkSafety(viewsDir, check);
        CheckWrappedLineHeights(viewsDir, check);
        CheckTabularAndTextSelection(viewsDir, check);

        Console.WriteLine("H7 WallpaperSetsView brushes & typography checks passed.");
    }

    private static void CheckOwnedBrushesAndPalette(string viewsDir, Action<bool, string> check)
    {
        string[] csFiles =
        [
            "WallpaperSetsView.Visuals.cs",
            "WallpaperSetsView.xaml.cs",
            "WallpaperSetsView.SmartSets.cs",
            "WallpaperSetsView.Import.cs"
        ];

        foreach (string file in csFiles)
        {
            string src = File.ReadAllText(Path.Combine(viewsDir, file));
            check(!StaticBrushOrDoFieldRegex.IsMatch(src),
                $"H7-B Brushes: Zero static SolidColorBrush/DependencyObject fields in {file}");
        }

        string visualsSrc = File.ReadAllText(Path.Combine(viewsDir, "WallpaperSetsView.Visuals.cs"));
        string smartSetsSrc = File.ReadAllText(Path.Combine(viewsDir, "WallpaperSetsView.SmartSets.cs"));

        string[] legacyStatics =
        [
            "s_cardFallback",
            "s_metaFallback",
            "s_coverBadgeBgFallback",
            "s_coverBadgeFgFallback",
            "s_hoverBorderFallback"
        ];
        check(legacyStatics.All(name => !visualsSrc.Contains(name, StringComparison.Ordinal)),
            "H7-B Brushes: All 5 legacy static fallback brush fields removed from WallpaperSetsView.Visuals.cs");

        string[] ownedFields =
        [
            "_setCardBrush",
            "_setSecondaryMetaBrush",
            "_setCoverBadgeBgBrush",
            "_setCoverBadgeFgBrush",
            "_setHoverBorderBrush"
        ];
        string applyChromeBody = CheckTestHelpers.ExtractMethodBody(visualsSrc, "private void ApplySetsChromeTheme()");
        string applyEmptyBody = CheckTestHelpers.ExtractMethodBody(visualsSrc, "private void ApplyEmptyCardTheme()");
        string detailLoadedBody = CheckTestHelpers.ExtractMethodBody(visualsSrc, "private void SetDetail_Loaded(");
        string sectionLoadedBody = CheckTestHelpers.ExtractMethodBody(smartSetsSrc, "private void SectionHeaderText_Loaded(");
        string capturePaletteBody = CheckTestHelpers.ExtractMethodBody(visualsSrc, "internal static SecondaryGlassSurfacePalette CapturePalette()");

        foreach (string field in ownedFields)
        {
            check(visualsSrc.Contains($"private readonly SolidColorBrush {field} = new();", StringComparison.Ordinal)
                  && applyChromeBody.Contains($"WindowMaterialHelper.SetBrushColor({field},", StringComparison.Ordinal),
                $"H7-B Brushes: Per-instance owned {field} declared and updated in-place via WindowMaterialHelper.SetBrushColor");
        }

        check(applyEmptyBody.Contains("DirectoryEmptyCard.Background = _setCardBrush;", StringComparison.Ordinal)
              && applyEmptyBody.Contains("DirectoryEmptyIcon.Foreground = _setSecondaryMetaBrush;", StringComparison.Ordinal)
              && detailLoadedBody.Contains("detail.Foreground = _setSecondaryMetaBrush;", StringComparison.Ordinal)
              && sectionLoadedBody.Contains("tb.Foreground = _setSecondaryMetaBrush;", StringComparison.Ordinal),
            "H7-B Brushes: WallpaperSetsView binds empty card, row detail, and section headers to owned brushes (0 per-row alloc)");

        check(capturePaletteBody.Contains("LiveGlassAttached = !highContrast && theme.Glass.Attached", StringComparison.Ordinal)
              && capturePaletteBody.Contains("Translucent = !highContrast && theme.Translucent", StringComparison.Ordinal)
              && applyEmptyBody.Contains("if (_isDisposed || App.Current.IsExiting) return;", StringComparison.Ordinal)
              && applyChromeBody.Contains("if (_isDisposed || App.Current.IsExiting) return;", StringComparison.Ordinal)
              && applyChromeBody.Contains("!_isUnloaded && SetsRootGrid.XamlRoot is not null", StringComparison.Ordinal),
            "H7-B Brushes: Palette honors Dark live glass (surface=0), Light, High Contrast, and unload/shutdown guards");

        // Behavioral verification of SecondaryGlassSurfacePalette across Dark surface=0, Light, and High Contrast (opaque).
        var baseMat = new WindowMaterialSignature(
            IsLight: false,
            Finish: WindowFinish.Glass,
            Translucent: true,
            CanvasColor: new ArgbColor(255, 16, 25, 43),
            Surface: 0,
            Frost: 24,
            Tint: 12,
            LiveGlassAttached: true,
            BackdropLuma: 0.4,
            Refraction: 0,
            Saturation: 100,
            LiveGlassRequested: true);
        var baseSig = new SecondaryThemeSignature(
            Material: baseMat,
            PrimaryColor: new ArgbColor(255, 157, 200, 255),
            SurfaceColor: new ArgbColor(255, 27, 38, 59),
            SideColor: new ArgbColor(255, 21, 31, 51),
            TextPrimaryColor: new ArgbColor(255, 240, 245, 255),
            TextSecondaryColor: new ArgbColor(255, 171, 189, 220),
            BorderColor: new ArgbColor(40, 221, 230, 255),
            SelectionColor: new ArgbColor(255, 37, 54, 82));

        var darkZero = SecondaryGlassSurfacePalette.Compute(baseSig);
        var lightGlass = SecondaryGlassSurfacePalette.Compute(baseSig with
        {
            Material = baseMat with { IsLight = true, Surface = 0 }
        });
        var highContrastOpaque = SecondaryGlassSurfacePalette.Compute(baseSig with
        {
            Material = baseMat with { Translucent = false, LiveGlassAttached = false }
        });

        check(darkZero.IsTranslucent && !darkZero.IsLight && darkZero.Card.A == 0,
            $"H7-B Palette: Dark live glass surface=0 keeps Card alpha at 0 (actual A={darkZero.Card.A})");
        check(lightGlass.IsTranslucent && lightGlass.IsLight && lightGlass.Card.A >= 160,
            $"H7-B Palette: Light translucent preserves frosted card veil (actual A={lightGlass.Card.A})");
        check(!highContrastOpaque.IsTranslucent && highContrastOpaque.Card.A == 255,
            $"H7-B Palette: High-contrast / opaque mode resolves solid card surface (actual A={highContrastOpaque.Card.A})");
    }

    private static void CheckGridHeightsAndCjkSafety(string viewsDir, Action<bool, string> check)
    {
        string xamlPath = Path.Combine(viewsDir, "WallpaperSetsView.xaml");
        string xamlText = File.ReadAllText(xamlPath);
        var doc = XDocument.Load(xamlPath);

        check(!xamlText.Contains("Height=\"34\"", StringComparison.Ordinal)
              && !doc.Descendants().Any(e => string.Equals(e.Attribute("Height")?.Value, "34", StringComparison.Ordinal)),
            "H7-B Grid: Zero off-grid Height=\"34\" controls remain in WallpaperSetsView.xaml");

        string[] height32Names =
        [
            "SetDirectorySearchBorder",
            "SetSortMode",
            "SetPickerSearchBorder",
            "SetSourceSearchBorder"
        ];
        foreach (string name in height32Names)
        {
            var el = FindByName(doc, name);
            check(el is not null && string.Equals(el.Attribute("Height")?.Value, "32", StringComparison.Ordinal),
                $"H7-B Grid: {name} aligned to on-grid Height=\"32\"");
        }

        string[] embeddedSearchNames = ["SetDirectorySearch", "SetPickerSearch", "SetSourceSearch"];
        foreach (string name in embeddedSearchNames)
        {
            var el = FindByName(doc, name);
            check(el is not null
                  && string.Equals(el.Attribute("Height")?.Value, "30", StringComparison.Ordinal)
                  && string.Equals(el.Attribute("FontSize")?.Value, "13", StringComparison.Ordinal)
                  && string.Equals(el.Attribute("Padding")?.Value, "30,0,8,0", StringComparison.Ordinal),
                $"H7-B CJK: {name} fits 30 DIP inside 32 DIP border with zero top/bottom padding squeeze");
        }

        var sortCombo = FindByName(doc, "SetSortMode");
        check(sortCombo is not null
              && string.Equals(sortCombo.Attribute("VerticalContentAlignment")?.Value, "Center", StringComparison.Ordinal)
              && string.Equals(sortCombo.Attribute("Padding")?.Value, "10,0,8,0", StringComparison.Ordinal),
            "H7-B CJK: SetSortMode centers CJK text with zero top/bottom padding squeeze");

        string[] heroCtas = ["AddPickedButton", "UseSourceFolderButton", "ImportIntoSetButton"];
        foreach (string name in heroCtas)
        {
            var el = FindByName(doc, name);
            check(el is not null
                  && (el.Attribute("Style")?.Value.Contains("GlassHeroPrimaryButtonStyle", StringComparison.Ordinal) ?? false),
                $"H7-B CTA: {name} uses GlassHeroPrimaryButtonStyle (36 DIP hero tier)");
        }
    }

    private static void CheckWrappedLineHeights(string viewsDir, Action<bool, string> check)
    {
        string xamlPath = Path.Combine(viewsDir, "WallpaperSetsView.xaml");
        var doc = XDocument.Load(xamlPath);

        var wrappedTextBlocks = doc.Descendants(XamlNs + "TextBlock")
            .Where(tb => string.Equals(tb.Attribute("TextWrapping")?.Value, "Wrap", StringComparison.Ordinal))
            .ToArray();

        check(wrappedTextBlocks.Length >= 7,
            $"H7-B LineHeight: Found all {wrappedTextBlocks.Length} TextWrapping=\"Wrap\" TextBlocks in WallpaperSetsView.xaml");

        foreach (var tb in wrappedTextBlocks)
        {
            string label = tb.Attribute(XNs + "Name")?.Value
                ?? tb.Attribute("Text")?.Value
                ?? "<unnamed TextBlock>";
            string? lhRaw = tb.Attribute("LineHeight")?.Value;
            string? fsRaw = tb.Attribute("FontSize")?.Value;
            double fontSize = fsRaw is not null
                ? double.Parse(fsRaw, CultureInfo.InvariantCulture)
                : 14.0;
            bool parsedLh = lhRaw is not null
                && double.TryParse(lhRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out double lineHeight);
            double lhVal = parsedLh ? double.Parse(lhRaw!, CultureInfo.InvariantCulture) : 0;
            double ratio = fontSize > 0 ? lhVal / fontSize : 0;
            check(parsedLh && lhVal == Math.Truncate(lhVal) && ratio >= 1.40 && ratio <= 1.55,
                $"H7-B LineHeight: Wrapped TextBlock '{label}' has explicit integer LineHeight={lhRaw ?? "<missing>"} for FontSize={fontSize} ({ratio:0.00}x in 1.4x-1.55x)");
        }

        // Also check code-behind wrapped TextBlocks in WallpaperSetsView.*.cs
        string[] csFiles =
        [
            "WallpaperSetsView.xaml.cs",
            "WallpaperSetsView.SmartSets.cs",
            "WallpaperSetsView.Visuals.cs",
            "WallpaperSetsView.Import.cs"
        ];
        int csWrapCount = 0;
        foreach (string file in csFiles)
        {
            string src = File.ReadAllText(Path.Combine(viewsDir, file));
            foreach (Match m in CsWrapTextBlockRegex.Matches(src))
            {
                csWrapCount++;
                check(m.Value.Contains("LineHeight =", StringComparison.Ordinal),
                    $"H7-B LineHeight: Code-behind wrapped TextBlock in {file} specifies explicit LineHeight");
            }
        }
        check(csWrapCount >= 3,
            $"H7-B LineHeight: Verified all {csWrapCount} code-behind wrapped TextBlocks in WallpaperSetsView.*.cs");
    }

    private static void CheckTabularAndTextSelection(string viewsDir, Action<bool, string> check)
    {
        string xamlPath = Path.Combine(viewsDir, "WallpaperSetsView.xaml");
        var doc = XDocument.Load(xamlPath);

        // Numeric readouts must enforce Tabular numeral alignment.
        string[] tabularNamed =
        [
            "SetPlaylistSelectionText",
            "PickedCount",
            "ImportSourceLocation",
            "ImportRulesSummary",
            "SetStatusText"
        ];
        foreach (string name in tabularNamed)
        {
            var el = FindByName(doc, name);
            check(el is not null
                  && string.Equals(el.Attribute("Typography.NumeralAlignment")?.Value, "Tabular", StringComparison.Ordinal),
                $"H7-B Tabular: {name} enforces Typography.NumeralAlignment=\"Tabular\"");
        }

        // Template-bound numeric readouts (Detail, ShortcutHint, CountLabel) must enforce Tabular.
        string[] boundNumericTexts = ["{x:Bind Detail}", "{x:Bind ShortcutHint}", "{x:Bind CountLabel}"];
        foreach (string binding in boundNumericTexts)
        {
            var tb = doc.Descendants(XamlNs + "TextBlock")
                .FirstOrDefault(e => string.Equals(e.Attribute("Text")?.Value, binding, StringComparison.Ordinal));
            check(tb is not null
                  && string.Equals(tb.Attribute("Typography.NumeralAlignment")?.Value, "Tabular", StringComparison.Ordinal),
                $"H7-B Tabular: Bound readout {binding} enforces Typography.NumeralAlignment=\"Tabular\"");
        }

        // Set titles / descriptions / status readouts support text selection without breaking buttons or breadcrumbs.
        string[] selectableNamed =
        [
            "DirectoryEmpty",
            "ImportSourceLocation",
            "ImportRulesSummary",
            "SetStatusText",
            "SetPlaylistSelectionText"
        ];
        foreach (string name in selectableNamed)
        {
            var el = FindByName(doc, name);
            check(el is not null
                  && string.Equals(el.Attribute("IsTextSelectionEnabled")?.Value, "True", StringComparison.Ordinal),
                $"H7-B Selection: {name} enables IsTextSelectionEnabled=\"True\"");
        }

        // Ensure interactive Button and BreadcrumbBar TextBlocks do NOT enable text selection (preserves click handling).
        bool buttonHasSelectableText = doc.Descendants(XamlNs + "Button")
            .Descendants(XamlNs + "TextBlock")
            .Any(tb => string.Equals(tb.Attribute("IsTextSelectionEnabled")?.Value, "True", StringComparison.Ordinal));
        bool breadcrumbHasSelectableText = doc.Descendants(XamlNs + "BreadcrumbBar")
            .Descendants(XamlNs + "TextBlock")
            .Any(tb => string.Equals(tb.Attribute("IsTextSelectionEnabled")?.Value, "True", StringComparison.Ordinal));
        check(!buttonHasSelectableText && !breadcrumbHasSelectableText,
            "H7-B Selection: Interactive Button and BreadcrumbBar TextBlocks keep text selection off so clicks are never intercepted");
    }

    private static XElement? FindByName(XDocument doc, string name) =>
        doc.Descendants().FirstOrDefault(e => string.Equals(e.Attribute(XNs + "Name")?.Value, name, StringComparison.Ordinal));
}
