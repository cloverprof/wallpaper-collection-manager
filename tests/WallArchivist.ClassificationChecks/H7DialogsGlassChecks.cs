using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class H7DialogsGlassChecks
{
    public static void Run(Action<bool, string> check)
    {
        string repoRoot = CheckTestHelpers.RequireRepoRoot();
        string viewsDir = Path.Combine(repoRoot, "WallArchivist", "Views");

        CheckLiquidGlassPaletteInvariants(check);
        CheckFourPieceGlassAndLifecycle(viewsDir, check);
        CheckZeroStaticBrushesAndZeroGlareCtas(viewsDir, check);
        CheckGridHeightsAndCjkButtons(viewsDir, check);
        CheckLineHeightTabularAndSelection(viewsDir, check);

        Console.WriteLine("H7 dialogs glass & typography checks passed.");
    }

    private static void CheckLiquidGlassPaletteInvariants(Action<bool, string> check)
    {
        static SecondaryThemeSignature MakeSig(bool isLight, WindowFinish finish, bool translucent, int surface, bool liveGlass) =>
            new(
                Material: new WindowMaterialSignature(
                    IsLight: isLight,
                    Finish: finish,
                    Translucent: translucent,
                    CanvasColor: isLight ? new ArgbColor(255, 245, 247, 251) : new ArgbColor(255, 16, 20, 28),
                    Surface: surface,
                    Frost: 48,
                    Tint: 32,
                    LiveGlassAttached: liveGlass),
                PrimaryColor: new ArgbColor(255, 157, 200, 255),
                SurfaceColor: isLight ? new ArgbColor(255, 250, 251, 254) : new ArgbColor(255, 24, 30, 42),
                SideColor: isLight ? new ArgbColor(255, 240, 244, 250) : new ArgbColor(255, 18, 22, 32),
                TextPrimaryColor: isLight ? new ArgbColor(255, 18, 24, 34) : new ArgbColor(255, 245, 247, 251),
                TextSecondaryColor: isLight ? new ArgbColor(242, 42, 54, 72) : new ArgbColor(242, 218, 227, 240),
                BorderColor: isLight ? new ArgbColor(56, 20, 27, 38) : new ArgbColor(62, 255, 255, 255),
                SelectionColor: new ArgbColor(64, 157, 200, 255));

        // 1. Dark live glass at Surface=0 strictly honors zero opaque slab.
        var darkZero = SecondaryGlassSurfacePalette.Compute(
            MakeSig(isLight: false, WindowFinish.Glass, translucent: true, surface: 0, liveGlass: true));
        check(darkZero.IsTranslucent
            && !darkZero.IsLight
            && darkZero.Panel.A == 0
            && darkZero.Card.A == 0
            && darkZero.PanelSubtle.A == 0
            && darkZero.SpecStrip.A == 0
            && darkZero.PillBackground.A == 0,
            "H7-A Glass Palette: Dark liveGlass Surface=0 guarantees zero opaque slab (Panel/Card/PanelSubtle/SpecStrip/Pill A==0)");

        // 2. Light translucent mode keeps frosted bright backing and dark ink for legibility.
        var lightGlass = SecondaryGlassSurfacePalette.Compute(
            MakeSig(isLight: true, WindowFinish.Glass, translucent: true, surface: 0, liveGlass: true));
        check(lightGlass.IsTranslucent
            && lightGlass.IsLight
            && lightGlass.Panel.A >= 160
            && lightGlass.Card.A >= 160
            && lightGlass.TextPrimary.R < 40
            && lightGlass.TextPrimary.G < 40,
            "H7-A Glass Palette: Light translucent mode preserves white-frost floor and dark ink contrast");

        // 3. Solid / High Contrast mode falls back to non-translucent opaque surfaces cleanly.
        var solidHc = SecondaryGlassSurfacePalette.Compute(
            MakeSig(isLight: false, WindowFinish.Solid, translucent: false, surface: 0, liveGlass: false));
        check(!solidHc.IsTranslucent
            && solidHc.Panel.A == 255
            && solidHc.Card.A == 255
            && solidHc.PanelSubtle.A == 255,
            "H7-A Glass Palette: Solid / HighContrast disables translucency and returns opaque theme surfaces");
    }

    private static void CheckFourPieceGlassAndLifecycle(string viewsDir, Action<bool, string> check)
    {
        string inputCs = File.ReadAllText(Path.Combine(viewsDir, "InputDialog.xaml.cs"));
        string playlistCs = File.ReadAllText(Path.Combine(viewsDir, "PlaylistEditorDialog.xaml.cs"));
        string shareCs = File.ReadAllText(Path.Combine(viewsDir, "WallpaperShareDialogs.cs"));
        string shortcutCs = File.ReadAllText(Path.Combine(viewsDir, "ShortcutHelpDialog.cs"));
        string namingCs = File.ReadAllText(Path.Combine(viewsDir, "WallpaperNamingDialog.cs"));
        string namingPreviewCs = File.ReadAllText(Path.Combine(viewsDir, "WallpaperNamingDialog.Preview.cs"));
        string subCs = string.Concat(
            File.ReadAllText(Path.Combine(viewsDir, "WorkshopSubscribeDialog.cs")),
            File.ReadAllText(Path.Combine(viewsDir, "WorkshopSubscribeDialog.Workflows.cs")),
            File.ReadAllText(Path.Combine(viewsDir, "WorkshopSubscribeDialog.Cards.cs")));

        check(inputCs.Contains("WindowMaterialHelper.ComputeSurfacePalette(", StringComparison.Ordinal)
            && inputCs.Contains("WindowMaterialHelper.UpdateGlassRimBrush(", StringComparison.Ordinal)
            && inputCs.Contains("WindowMaterialHelper.UpdateAdaptiveTextScrimBrush(", StringComparison.Ordinal)
            && inputCs.Contains("WindowMaterialHelper.ApplyReadabilityTextShadows(", StringComparison.Ordinal)
            && inputCs.Contains("ThemeService.Active.ThemeChanged += OnThemeChanged;", StringComparison.Ordinal)
            && inputCs.Contains("ThemeService.Active.ThemeChanged -= OnThemeChanged;", StringComparison.Ordinal)
            && inputCs.Contains("_textShadowHelper?.Dispose();", StringComparison.Ordinal)
            && inputCs.Contains("WindowMaterialHelper.Detach(this, ref _backdrop);", StringComparison.Ordinal),
            "H7-A Glass Lifecycle: InputDialog wires full 4-piece glass, ThemeChanged sync, and clean Detach/Dispose");

        check(playlistCs.Contains("_glassChrome.ApplyToContentDialog(", StringComparison.Ordinal)
            && playlistCs.Contains("ThemeService.Active.ThemeChanged += OnThemeChanged;", StringComparison.Ordinal)
            && playlistCs.Contains("ThemeService.Active.ThemeChanged -= OnThemeChanged;", StringComparison.Ordinal)
            && playlistCs.Contains("WindowMaterialHelper.SetBrushColor(_undoBannerBgBrush", StringComparison.Ordinal)
            && playlistCs.Contains("_glassChrome.Clear();", StringComparison.Ordinal),
            "H7-A Glass Lifecycle: PlaylistEditorDialog wires DialogGlassChrome, owned UndoBanner brushes, ThemeChanged sync, and Clear()");

        check(CountOccurrences(shareCs, "_glassChrome.ApplyToContentDialog(") >= 2
            && CountOccurrences(shareCs, "Opened += (_, _) =>") == 2
            && CountOccurrences(shareCs, "if (!_themeSubscribed && !_dialogClosed)") == 2
            && CountOccurrences(shareCs, "ThemeService.Active.ThemeChanged += OnThemeChanged;") == 2
            && CountOccurrences(shareCs, "ThemeService.Active.ThemeChanged -= OnThemeChanged;") == 2
            && CountOccurrences(shareCs, "Closed += (_, _) =>") == 2
            && shareCs.Contains("scrollViewer: _contentScrollViewer,", StringComparison.Ordinal)
            && shareCs.Contains("scrolledTargets: [_summaryText, _feedbackText]", StringComparison.Ordinal)
            && shareCs.Contains("scrolledTargets: [_headerInfoText, _noteText, _selectionSummaryText, _statusText]", StringComparison.Ordinal)
            && shareCs.Contains("WindowMaterialHelper.UpdateGlassRimBrush(ref _workListRimBrush", StringComparison.Ordinal)
            && CountOccurrences(shareCs, "_glassChrome.Clear();") >= 2,
            "H7-A Glass Lifecycle: WallpaperShareDialogs (Export + Import) wire Opened-scoped ThemeChanged, single Closed cleanup, ScrollViewer scrolledTargets, and owned list rim/bg brushes");

        check(shortcutCs.Contains("glassChrome.WrapDialogContent(", StringComparison.Ordinal)
            && shortcutCs.Contains("glassChrome.ApplyToContentDialog(", StringComparison.Ordinal)
            && shortcutCs.Contains("WindowMaterialHelper.SetBrushColor(cardBgBrush, palette.Card);", StringComparison.Ordinal)
            && shortcutCs.Contains("ThemeService.Active.ThemeChanged += OnThemeChanged;", StringComparison.Ordinal)
            && shortcutCs.Contains("ThemeService.Active.ThemeChanged -= OnThemeChanged;", StringComparison.Ordinal)
            && shortcutCs.Contains("glassChrome.Clear();", StringComparison.Ordinal),
            "H7-A Glass Lifecycle: ShortcutHelpDialog wires DialogGlassChrome, palette-owned card/badge brushes, ThemeChanged sync, and finally cleanup");

        check(namingCs.Contains("_glassChrome.WrapDialogContent(", StringComparison.Ordinal)
            && namingCs.Contains("_glassChrome.ApplyToContentDialog(", StringComparison.Ordinal)
            && namingCs.Contains("Opened += (_, _) =>", StringComparison.Ordinal)
            && namingCs.Contains("if (!_themeSubscribed && !_dialogClosed)", StringComparison.Ordinal)
            && namingCs.Contains("ThemeService.Active.ThemeChanged += OnThemeChanged;", StringComparison.Ordinal)
            && namingCs.Contains("ThemeService.Active.ThemeChanged -= OnThemeChanged;", StringComparison.Ordinal)
            && namingCs.Contains("shadowTargets: [_tabScopeHint, _error],", StringComparison.Ordinal)
            && namingCs.Contains("scrollViewer: _contentScroller,", StringComparison.Ordinal)
            && namingCs.Contains("scrolledTargets: [_prefixPreviewHint, _summary]", StringComparison.Ordinal)
            && namingCs.Contains("_glassChrome.Clear();", StringComparison.Ordinal)
            && namingPreviewCs.Contains("_cardRimBrush = null;", StringComparison.Ordinal),
            "H7-A Glass Lifecycle: WallpaperNamingDialog wires Opened-scoped ThemeChanged, ScrollViewer scrolledTargets separation, and clean Clear/Dispose");

        string shotCs = string.Concat(Directory.GetFiles(viewsDir, "WorkshopSubscribeDialog.Screenshot*.cs").OrderBy(p => p).Select(File.ReadAllText));
        check(subCs.Contains("_glassChrome.WrapDialogContent(", StringComparison.Ordinal)
            && subCs.Contains("_glassChrome.ApplyToContentDialog(", StringComparison.Ordinal)
            && subCs.Contains("WindowMaterialHelper.UpdateGlassRimBrush(ref _cardRimBrush", StringComparison.Ordinal)
            && subCs.Contains("SyncDialogGlassTheme();", StringComparison.Ordinal)
            && subCs.Contains("SyncScreenshotCardBorders();", StringComparison.Ordinal)
            && subCs.Contains("WindowMaterialHelper.SetBrushColor(_reviewNoteFgBrush", StringComparison.Ordinal)
            && subCs.Contains("_cardRimBrush = null;", StringComparison.Ordinal)
            && subCs.Contains("_glassChrome.Clear();", StringComparison.Ordinal)
            && shotCs.Contains("Foreground = _reviewNoteFgBrush,", StringComparison.Ordinal)
            && !shotCs.Contains("RatingMatureInkBrush", StringComparison.Ordinal),
            "H7-A Glass Lifecycle: WorkshopSubscribeDialog wires 4-piece glass chrome, owned reviewNote/card/rim/badge brushes, screenshot border refresh, and cleanup");
    }

    private static void CheckZeroStaticBrushesAndZeroGlareCtas(string viewsDir, Action<bool, string> check)
    {
        string[] csFiles =
        [
            "InputDialog.xaml.cs",
            "PlaylistEditorDialog.xaml.cs",
            "WallpaperShareDialogs.cs",
            "ShortcutHelpDialog.cs",
            "WallpaperNamingDialog.cs",
            "WallpaperNamingDialog.Presets.cs",
            "WallpaperNamingDialog.Preview.cs",
            "WorkshopSubscribeDialog.cs",
            "WorkshopSubscribeDialog.Workflows.cs",
            "WorkshopSubscribeDialog.Cards.cs",
            "WorkshopSubscribeDialog.Screenshot.cs",
            "WorkshopSubscribeDialog.Screenshot.Actions.cs",
            "WorkshopSubscribeDialog.Screenshot.Cards.cs",
            "WorkshopSubscribeDialog.PreviewCache.cs"
        ];

        var staticBrushHits = csFiles
            .Where(name => Regex.IsMatch(
                File.ReadAllText(Path.Combine(viewsDir, name)),
                @"\bstatic\s+(?:readonly\s+)?(?:SolidColorBrush|LinearGradientBrush|AcrylicBrush|Brush|DependencyObject)\b"))
            .ToArray();
        check(staticBrushHits.Length == 0,
            "H7-A Zero Static DOs: Zero static Brush/DependencyObject fields across all H7-A dialog files (" + string.Join(", ", staticBrushHits) + ")");

        string subCs = string.Concat(
            File.ReadAllText(Path.Combine(viewsDir, "WorkshopSubscribeDialog.cs")),
            File.ReadAllText(Path.Combine(viewsDir, "WorkshopSubscribeDialog.Workflows.cs")),
            File.ReadAllText(Path.Combine(viewsDir, "WorkshopSubscribeDialog.Cards.cs")));
        string shotCs = string.Concat(Directory.GetFiles(viewsDir, "WorkshopSubscribeDialog.Screenshot*.cs").OrderBy(p => p).Select(File.ReadAllText));
        check(!subCs.Contains("button.Background = accent;", StringComparison.Ordinal)
            && !shotCs.Contains("_batchSearchScreenshotsButton.Background = primaryBrush;", StringComparison.Ordinal)
            && !shotCs.Contains("pasteCta.Background = accentBrush;", StringComparison.Ordinal)
            && !shotCs.Contains("ColorHelper.FromArgb(255, 220, 38, 38)", StringComparison.Ordinal)
            && !shotCs.Contains("ColorHelper.FromArgb(255, 217, 119, 6)", StringComparison.Ordinal)
            && subCs.Contains("GlassPrimaryButtonStyle", StringComparison.Ordinal)
            && subCs.Contains("GlassHeroPrimaryButtonStyle", StringComparison.Ordinal)
            && shotCs.Contains("GlassPrimaryButtonStyle", StringComparison.Ordinal),
            "H7-A Anti-Glare CTAs: WorkshopSubscribeDialog uses GlassPrimary/GlassHeroPrimary styles and theme brushes (0 raw opaque PrimaryBrush CTAs)");
    }

    private static void CheckGridHeightsAndCjkButtons(string viewsDir, Action<bool, string> check)
    {
        string[] allFiles =
        [
            "InputDialog.xaml",
            "InputDialog.xaml.cs",
            "PlaylistEditorDialog.xaml",
            "PlaylistEditorDialog.xaml.cs",
            "WallpaperShareDialogs.cs",
            "ShortcutHelpDialog.cs",
            "WallpaperNamingDialog.cs",
            "WallpaperNamingDialog.Preview.cs",
            "WorkshopSubscribeDialog.cs",
            "WorkshopSubscribeDialog.Workflows.cs",
            "WorkshopSubscribeDialog.Cards.cs",
            "WorkshopSubscribeDialog.Screenshot.cs",
            "WorkshopSubscribeDialog.Screenshot.Actions.cs",
            "WorkshopSubscribeDialog.Screenshot.Cards.cs"
        ];

        var height34Hits = allFiles
            .Where(name => Regex.IsMatch(File.ReadAllText(Path.Combine(viewsDir, name)), @"\bHeight\s*=\s*""?34""?\b"))
            .ToArray();
        check(height34Hits.Length == 0,
            "H7-A Height Grid: Zero off-grid Height=34 buttons/inputs across all H7-A dialogs (" + string.Join(", ", height34Hits) + ")");

        string inputXaml = File.ReadAllText(Path.Combine(viewsDir, "InputDialog.xaml"));
        string shareCs = File.ReadAllText(Path.Combine(viewsDir, "WallpaperShareDialogs.cs"));
        string subCs = string.Concat(
            File.ReadAllText(Path.Combine(viewsDir, "WorkshopSubscribeDialog.cs")),
            File.ReadAllText(Path.Combine(viewsDir, "WorkshopSubscribeDialog.Workflows.cs")),
            File.ReadAllText(Path.Combine(viewsDir, "WorkshopSubscribeDialog.Cards.cs")));
        string shotCs = string.Concat(Directory.GetFiles(viewsDir, "WorkshopSubscribeDialog.Screenshot*.cs").OrderBy(p => p).Select(File.ReadAllText));

        check(inputXaml.Contains("x:Name=\"InputBox\"", StringComparison.Ordinal)
            && inputXaml.Contains("Height=\"32\"", StringComparison.Ordinal),
            "H7-A Height Grid: InputDialog InputBox aligned to Height=32");

        check(!Regex.IsMatch(shareCs, @"\bHeight\s*=\s*30\b")
            && shareCs.Contains("GlassCompactButtonStyle", StringComparison.Ordinal)
            && !Regex.IsMatch(subCs, @"\bHeight\s*=\s*30\b")
            && subCs.Contains("GlassCompactButtonStyle", StringComparison.Ordinal)
            && !Regex.IsMatch(shotCs, @"\bHeight\s*=\s*30\b")
            && shotCs.Contains("GlassCompactButtonStyle", StringComparison.Ordinal),
            "H7-A CJK Buttons: Zero raw Height=30 CJK buttons in ShareDialogs and WorkshopSubscribeDialog (all >=32 DIP with GlassCompactButtonStyle)");
    }

    private static void CheckLineHeightTabularAndSelection(string viewsDir, Action<bool, string> check)
    {
        string inputXaml = File.ReadAllText(Path.Combine(viewsDir, "InputDialog.xaml"));
        string playlistXaml = File.ReadAllText(Path.Combine(viewsDir, "PlaylistEditorDialog.xaml"));
        string namingCs = File.ReadAllText(Path.Combine(viewsDir, "WallpaperNamingDialog.cs"));
        string namingPreviewCs = File.ReadAllText(Path.Combine(viewsDir, "WallpaperNamingDialog.Preview.cs"));
        string shareCs = File.ReadAllText(Path.Combine(viewsDir, "WallpaperShareDialogs.cs"));
        string subCs = string.Concat(
            File.ReadAllText(Path.Combine(viewsDir, "WorkshopSubscribeDialog.cs")),
            File.ReadAllText(Path.Combine(viewsDir, "WorkshopSubscribeDialog.Workflows.cs")),
            File.ReadAllText(Path.Combine(viewsDir, "WorkshopSubscribeDialog.Cards.cs")));
        string shotCs = string.Concat(Directory.GetFiles(viewsDir, "WorkshopSubscribeDialog.Screenshot*.cs").OrderBy(p => p).Select(File.ReadAllText));

        // 1. Wrapped TextBlocks in InputDialog.xaml & PlaylistEditorDialog.xaml have explicit LineHeight.
        check(Regex.IsMatch(inputXaml, @"x:Name=""DialogTitle""[^>]*LineHeight=""22""")
            && Regex.IsMatch(inputXaml, @"x:Name=""ErrorText""[^>]*LineHeight=""18""")
            && Regex.IsMatch(playlistXaml, @"x:Name=""PlaylistEmptyHint""[^>]*LineHeight=""18""")
            && Regex.IsMatch(playlistXaml, @"x:Name=""WeStatusText""[^>]*LineHeight=""18"""),
            "H7-A LineHeight: All wrapped TextBlocks in InputDialog.xaml and PlaylistEditorDialog.xaml specify explicit LineHeight");

        // 2. Zero half-pixel FontSize in WallpaperNamingDialog.cs & code-created wrapped TextBlocks have LineHeight.
        check(!namingCs.Contains("12.5", StringComparison.Ordinal)
            && namingCs.Contains("LineHeight = size <= 12 ? 18 : size <= 13 ? 19 : 20", StringComparison.Ordinal)
            && shotCs.Contains("LineHeight = 22", StringComparison.Ordinal),
            "H7-A Typography: Zero half-pixel FontSize and explicit LineHeight on code-created wrapped TextBlocks");

        // 3. Tabular numeral alignment across numeric IDs/counts/sizes.
        int subTabular = CountOccurrences(subCs, "FontNumeralAlignment.Tabular");
        int shotTabular = CountOccurrences(shotCs, "FontNumeralAlignment.Tabular");
        int namingTabular = CountOccurrences(namingCs, "FontNumeralAlignment.Tabular")
            + CountOccurrences(namingPreviewCs, "FontNumeralAlignment.Tabular");
        int shareTabular = CountOccurrences(shareCs, "FontNumeralAlignment.Tabular");
        int playlistTabular = CountOccurrences(playlistXaml, "Typography.NumeralAlignment=\"Tabular\"");
        check(subTabular >= 7
            && shotTabular >= 5
            && namingTabular >= 5
            && shareTabular >= 5
            && playlistTabular >= 4,
            $"H7-A Tabular Numerals: Tabular alignment applied across Workshop({subTabular}+{shotTabular}), Naming({namingTabular}), Share({shareTabular}), Playlist({playlistTabular})");

        // 4. Selectable titles/IDs/paths/status without breaking button labels or ListView row interaction.
        var listViewTemplateBlocks = Regex.Matches(playlistXaml, @"<ListView\.ItemTemplate>[\s\S]*?</ListView\.ItemTemplate>");
        bool listViewTemplatesClean = listViewTemplateBlocks.Count == 2
            && listViewTemplateBlocks.All(m => !m.Value.Contains("IsTextSelectionEnabled", StringComparison.Ordinal));
        check(listViewTemplatesClean
            && Regex.IsMatch(playlistXaml, @"x:Name=""PlaybackStatusText""[^>]*IsTextSelectionEnabled=""True""")
            && Regex.IsMatch(playlistXaml, @"x:Name=""WeStatusText""[\s\S]*?IsTextSelectionEnabled=""True""")
            && subCs.Contains("IsTextSelectionEnabled = true", StringComparison.Ordinal)
            && namingCs.Contains("_error.IsTextSelectionEnabled = true;", StringComparison.Ordinal),
            "H7-A Selection: Status/error/title text enables IsTextSelectionEnabled cleanly with zero selection inside ListView.ItemTemplate");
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
