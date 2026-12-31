using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class H3AppWideCohesionChecks
{
    public static void Run(Action<bool, string> check)
    {
        string srcRoot = NativeImageStreamGuardChecks.FindProductionSourceRoot();
        string viewsDir = Path.Combine(srcRoot, "Views");
        string vmDir = Path.Combine(srcRoot, "ViewModels");

        // 1. MainPage §2a: Bright-card eased 8-stop #0B0E14 bottom-45% scrim & adaptive .74 peak
        check(CardLayoutSpec.CleanOverlayTitle == new ArgbColor(0xFF, 0xF6, 0xF8, 0xFB)
              && CardLayoutSpec.CleanOverlayMeta == new ArgbColor(0xFF, 0xE3, 0xE7, 0xEE)
              && CardLayoutSpec.CleanOverlayScrimTint == new ArgbColor(0xFF, 0x0B, 0x0E, 0x14)
              && Math.Abs(CardLayoutSpec.CleanOverlayScrimHeightRatio - 0.45) < 1e-6
              && Math.Abs(CardLayoutSpec.CleanOverlayBrightLumaThreshold - 0.62) < 1e-6
              && Math.Abs(CardLayoutSpec.CleanOverlayStandardPeakAlpha - 0.64) < 1e-6
              && Math.Abs(CardLayoutSpec.CleanOverlayBrightPeakAlpha - 0.74) < 1e-6,
            "H3-C §2a: CleanOverlay scrim tokens lock #0B0E14 tint, 45% height, .62 threshold, .64/.74 peaks, #F6F8FB title & solid #E3E7EE meta");

        double[] expectedStandardStops = [0.00, 0.02, 0.06, 0.13, 0.23, 0.36, 0.50, 0.64];
        bool standardStopsMatch = CardLayoutSpec.CleanOverlayScrimAlphas.Length == 8
            && CardLayoutSpec.CleanOverlayScrimAlphas
                .Zip(expectedStandardStops, (a, b) => Math.Abs(a - b) < 1e-6)
                .All(ok => ok);
        bool brightStopsMonotonic = CardLayoutSpec.CleanOverlayBrightScrimAlphas.Length == 8
            && Math.Abs(CardLayoutSpec.CleanOverlayBrightScrimAlphas[0] - 0.0) < 1e-6
            && Math.Abs(CardLayoutSpec.CleanOverlayBrightScrimAlphas[7] - 0.74) < 1e-6
            && Enumerable.Range(1, 7).All(i => CardLayoutSpec.CleanOverlayBrightScrimAlphas[i] > CardLayoutSpec.CleanOverlayBrightScrimAlphas[i - 1]);
        check(standardStopsMatch && brightStopsMonotonic,
            "H3-C §2a: CleanOverlay scrim curves have 8 eased stops (standard peak .64, adaptive bright peak .74)");

        byte darkCover = CardLayoutSpec.PackRegionLuma(0.25, 0.05);
        byte midCover = CardLayoutSpec.PackRegionLuma(0.60, 0.05);
        byte snowCover = CardLayoutSpec.PackRegionLuma(0.85, 0.05);
        check(!CardLayoutSpec.UsesBrightCoverScrim(null)
              && !CardLayoutSpec.UsesBrightCoverScrim(darkCover)
              && !CardLayoutSpec.UsesBrightCoverScrim(midCover)
              && CardLayoutSpec.UsesBrightCoverScrim(snowCover),
            "H3-C §2a: UsesBrightCoverScrim activates strictly when bottom-30% mean luma > 0.62");

        string wpItemXaml = File.ReadAllText(Path.Combine(viewsDir, "WallpaperItem.xaml"));
        string wpLayoutCs = File.ReadAllText(Path.Combine(viewsDir, "WallpaperItem.Layout.cs"));
        check(wpItemXaml.Contains("x:Name=\"CleanScrimHost\"", StringComparison.Ordinal)
              && wpItemXaml.Contains("Height=\"55*\"", StringComparison.Ordinal)
              && wpItemXaml.Contains("Height=\"45*\"", StringComparison.Ordinal)
              && wpItemXaml.Contains("x:Name=\"CleanScrim\"", StringComparison.Ordinal),
            "H3-C §2a: WallpaperItem.xaml positions CleanScrim over the exact bottom 45% (top 55% untouched)");

        check(wpLayoutCs.Contains("ConditionalWeakTable<DispatcherQueue, CleanOverlayBrushHost>", StringComparison.Ordinal)
              && !wpLayoutCs.Contains("private static readonly LinearGradientBrush CleanBrightCoverScrimBrush", StringComparison.Ordinal)
              && !wpLayoutCs.Contains("private static readonly LinearGradientBrush CleanMediumBrightCoverScrimBrush", StringComparison.Ordinal)
              && wpLayoutCs.Contains("CardLayoutSpec.UsesBrightCoverScrim(_coverBottomLuma)", StringComparison.Ordinal)
              && !wpLayoutCs.Contains("? 0.62 : 1.0", StringComparison.Ordinal),
            "H3-C §2a: WallpaperItem caches exactly 2 per-host scrim brushes (zero static DependencyObjects) and removes 0.62 meta opacity");

        // 2. MainPage §2b: Sticky compact header fade (140ms) + TopTitleScrim (alpha .58 -> 0) + 20px overhang + no 1px divider
        string mainPageXaml = File.ReadAllText(Path.Combine(viewsDir, "MainPage.xaml"));
        string headerCollapseCs = File.ReadAllText(Path.Combine(viewsDir, "MainPage.HeaderCollapse.cs"));
        check(mainPageXaml.Contains("x:Name=\"CollapsedSurface\" Grid.RowSpan=\"3\"", StringComparison.Ordinal)
              && !mainPageXaml.Contains("x:Name=\"CollapsedSurface\" VerticalAlignment=\"Top\" IsHitTestVisible=\"False\"\r\n                                BorderThickness=\"0,0,0,1\"", StringComparison.Ordinal)
              && !mainPageXaml.Contains("x:Name=\"CollapsedSurface\" VerticalAlignment=\"Top\" IsHitTestVisible=\"False\"\n                                BorderThickness=\"0,0,0,1\"", StringComparison.Ordinal)
              && mainPageXaml.Contains("x:Name=\"LibraryCaption\"", StringComparison.Ordinal)
              && mainPageXaml.Contains("Typography.NumeralAlignment=\"Tabular\"", StringComparison.Ordinal),
            "H3-C §2b: MainPage.xaml CollapsedSurface spans Grid.RowSpan=3 with zero 1px divider and Tabular caption");

        // Verify WCAG >= 4.5:1 on white art (#FFFFFF) under dark TopTitleScrim (#0B0E14 @ alpha 0.58) with white text
        double alpha = 148.0 / 255.0;
        double cr = CompositeOverWhite(0x0B, alpha);
        double cg = CompositeOverWhite(0x0E, alpha);
        double cb = CompositeOverWhite(0x14, alpha);
        double bgLuma = RelativeLuminance(cr, cg, cb);
        double contrastRatio = (1.0 + 0.05) / (bgLuma + 0.05);
        check(contrastRatio >= 4.5,
            $"H3-C §2b: Dark TopTitleScrim alpha 0.58 over pure white achieves WCAG >= 4.5:1 ({contrastRatio:0.00}:1)");

        check(headerCollapseCs.Contains("CompactHeroFadeDurationMs = 140", StringComparison.Ordinal)
              && headerCollapseCs.Contains("CompactHeaderScrimOverhangPx = 20.0", StringComparison.Ordinal)
              && headerCollapseCs.Contains("CompactHeaderTitleFontSize = 14.0", StringComparison.Ordinal)
              && headerCollapseCs.Contains("CompactHeaderCaptionFontSize = 12.0", StringComparison.Ordinal)
              && headerCollapseCs.Contains("SyncCompactHeroOpacity(", StringComparison.Ordinal)
              && headerCollapseCs.Contains("CreateCubicBezierEasingFunction(", StringComparison.Ordinal)
              && headerCollapseCs.Contains("CollapsedSurface.BorderThickness = new Thickness(0);", StringComparison.Ordinal)
              && headerCollapseCs.Contains("ApplyBannerTextShadow(collapsed: true);", StringComparison.Ordinal),
            "H3-C §2b: MainPage.HeaderCollapse wires 140ms hero fade, 20px TopTitleScrim overhang, 14/12 Tabular typography, and text shadows");

        // 3. MainPage card formatting (Opus §1: MetricFormat.Size, inline non-G rating token, no WE star/approval)
        var defaultSlots = CardLayoutSpec.ResolveSingleCardMetaSlots(
            showType: true, typeLabel: "场景", showSize: true, diskSizeLabel: "7.0 MB",
            showRating: true, rating: ArchiveRating.Adult, sortBadge: null, sortedByDiskSize: false);
        var safeSlots = CardLayoutSpec.ResolveSingleCardMetaSlots(
            showType: true, typeLabel: "场景", showSize: true, diskSizeLabel: "7.0 MB",
            showRating: true, rating: ArchiveRating.Safe, sortBadge: null, sortedByDiskSize: false);
        var sizeSortedSlots = CardLayoutSpec.ResolveSingleCardMetaSlots(
            showType: true, typeLabel: "场景", showSize: true, diskSizeLabel: "111.2 MB",
            showRating: true, rating: ArchiveRating.Mild, sortBadge: null, sortedByDiskSize: true);
        var subsSortedSlots = CardLayoutSpec.ResolveSingleCardMetaSlots(
            showType: true, typeLabel: "场景", showSize: true, diskSizeLabel: "7.0 MB",
            showRating: true, rating: ArchiveRating.Adult, sortBadge: "3.6万 订阅", sortedByDiskSize: false);

        check(defaultSlots.TypeToken == "场景" && defaultSlots.SizeToken == "7.0 MB" && !defaultSlots.BoldSize
              && defaultSlots.RightRating.HasValue && defaultSlots.RightRating.Tone == RatingInkTone.Adult
              && !defaultSlots.TrailingLeftRating.HasValue
              && !safeSlots.RightRating.HasValue && !safeSlots.TrailingLeftRating.HasValue
              && sizeSortedSlots.BoldSize && sizeSortedSlots.RightRating.Tone == RatingInkTone.Mature
              && subsSortedSlots.RightSortBadge == "3.6万 订阅" && !subsSortedSlots.RightRating.HasValue
              && subsSortedSlots.TrailingLeftRating.HasValue && subsSortedSlots.TrailingLeftRating.Tone == RatingInkTone.Adult,
            "H3-C §1: ResolveSingleCardMetaSlots places non-G rating in MetaRight (hiding G), bolds size on DiskSize sort, and shifts rating to MetaLeft on sortBadge");

        string mainVmClassification = File.ReadAllText(Path.Combine(vmDir, "MainViewModel.Classification.cs"));
        check(mainVmClassification.Contains("MetricFormat.Size(bytes).FullText", StringComparison.Ordinal)
              && mainVmClassification.Contains("MetricFormat.Size(folder.TotalBytes).FullText", StringComparison.Ordinal)
              && !mainVmClassification.Contains("WallpaperDiskSize.FormatCompact(", StringComparison.Ordinal)
              && !mainVmClassification.Contains("🏆 精选", StringComparison.Ordinal),
            "H3-C §1: MainViewModel uses MetricFormat.Size and suppresses WE star/approval on owned library cards");

        // 4. Glare Primary CTA Sweep: zero remaining AccentButtonStyle outside BilibiliHarvest*
        var strayAccentFiles = new List<string>();
        foreach (string ext in new[] { "*.cs", "*.xaml" })
        {
            foreach (string path in Directory.EnumerateFiles(srcRoot, ext, SearchOption.AllDirectories))
            {
                if (path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                    || path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                    continue;
                string name = Path.GetFileName(path);
                if (name.StartsWith("BilibiliHarvest", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (File.ReadAllText(path).Contains("AccentButtonStyle", StringComparison.Ordinal))
                    strayAccentFiles.Add(Path.GetRelativePath(srcRoot, path));
            }
        }
        check(strayAccentFiles.Count == 0,
            "H3-C CTA Sweep: Zero non-Bilibili AccentButtonStyle sites remain (" + string.Join(", ", strayAccentFiles) + ")");

        string similarCardsCs = File.ReadAllText(Path.Combine(viewsDir, "SimilarWallpapersWindow.Cards.cs"));
        check(similarCardsCs.Contains("GlassPrimaryButtonStyle", StringComparison.Ordinal)
              && !similarCardsCs.Contains("keepOnlyButton.Background = _accentBrush", StringComparison.Ordinal)
              && similarCardsCs.Contains("MetricFormat.Size(snapshot.DiskBytes)", StringComparison.Ordinal)
              && similarCardsCs.Contains("IsTextSelectionEnabled = true", StringComparison.Ordinal)
              && similarCardsCs.Contains("FontNumeralAlignment.Tabular", StringComparison.Ordinal),
            "H3-C CTA + Metrics: SimilarWallpapersWindow uses GlassPrimaryButtonStyle, MetricFormat.Size, Tabular & IsTextSelectionEnabled");

        // 5. CJK Button Padding & Hit-Target Sweep
        string nowPlayingCs = File.ReadAllText(Path.Combine(viewsDir, "MainPage.NowPlaying.cs"));
        string studioV2Cs = File.ReadAllText(Path.Combine(viewsDir, "WallpaperConfigPanel.StudioV2.cs"));
        string configWindowCs = File.ReadAllText(Path.Combine(viewsDir, "WallpaperConfigWindow.cs"));
        string playlistXaml = File.ReadAllText(Path.Combine(viewsDir, "PlaylistEditorDialog.xaml"));
        string poolsCs = File.ReadAllText(Path.Combine(viewsDir, "RandomPickDeckWindow.Pools.cs"));
        string screenshotSubCs = string.Concat(Directory.GetFiles(viewsDir, "WorkshopBrowserWindow.Screenshot*.cs").OrderBy(p => p).Select(File.ReadAllText));

        check(nowPlayingCs.Contains("GlassCompactButtonStyle", StringComparison.Ordinal)
              && studioV2Cs.Contains("GlassCompactButtonStyle", StringComparison.Ordinal)
              && !studioV2Cs.Contains("UiText.Get(\"复制 Base64\"), Height = 28", StringComparison.Ordinal)
              && !studioV2Cs.Contains("UiText.Get(\"复制 JSON\"), Height = 28", StringComparison.Ordinal)
              && (configWindowCs.Contains("Width = 30,\r\n            Height = 30", StringComparison.Ordinal)
                  || configWindowCs.Contains("Width = 30,\n            Height = 30", StringComparison.Ordinal)),
            "H3-C CJK Sweep: NowPlaying, StudioV2, and WallpaperConfigWindow adopt >=30 DIP CJK-safe button styles");

        check(playlistXaml.Contains("x:Name=\"UndoBannerButton\" Grid.Column=\"1\" Height=\"30\"", StringComparison.Ordinal)
              && playlistXaml.Contains("Style=\"{StaticResource GlassCompactButtonStyle}\"", StringComparison.Ordinal)
              && !playlistXaml.Contains("Width=\"28\" Height=\"28\"", StringComparison.Ordinal)
              && !poolsCs.Contains("Height = 28", StringComparison.Ordinal)
              && poolsCs.Contains("GlassCompactButtonStyle", StringComparison.Ordinal)
              && screenshotSubCs.Contains("GlassCompactButtonStyle", StringComparison.Ordinal),
            "H3-C CJK Sweep: PlaylistEditorDialog, RandomPickDeckWindow.Pools, and WorkshopBrowserWindow.Screenshot eliminate <30 DIP CJK buttons");

        // 6. Secondary Windows Metrics & 4-Piece Glass Parity
        string usageDashCs = File.ReadAllText(Path.Combine(viewsDir, "UsageStatsWindow.Dashboard.cs"));
        string usageHealthCs = File.ReadAllText(Path.Combine(viewsDir, "UsageStatsWindow.Health.cs"));
        string deckCs = File.ReadAllText(Path.Combine(viewsDir, "RandomPickDeckWindow.xaml.cs"));
        string setsXaml = File.ReadAllText(Path.Combine(viewsDir, "WallpaperSetsView.xaml"));
        string setsVisualsCs = File.ReadAllText(Path.Combine(viewsDir, "WallpaperSetsView.Visuals.cs"));
        string shortcutCs = File.ReadAllText(Path.Combine(viewsDir, "ShortcutHelpDialog.cs"));
        string inputCs = File.ReadAllText(Path.Combine(viewsDir, "InputDialog.xaml.cs"));
        string toastCs = File.ReadAllText(Path.Combine(viewsDir, "ToastNotificationWindow.xaml.cs"));
        string playlistCs = File.ReadAllText(Path.Combine(viewsDir, "PlaylistEditorDialog.xaml.cs"));
        string namingCs = File.ReadAllText(Path.Combine(viewsDir, "WallpaperNamingDialog.cs"));
        string shareCs = File.ReadAllText(Path.Combine(viewsDir, "WallpaperShareDialogs.cs"));
        string wsBrowserCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.xaml.cs"));
        string dialogGlassCs = File.ReadAllText(Path.Combine(viewsDir, "DialogGlassChrome.cs"));

        check(usageDashCs.Contains("BuildProgressBar(ratio, barBrush, height: 3)", StringComparison.Ordinal)
              && usageHealthCs.Contains("BuildProgressBar(ratio, _accentBrush, height: 3)", StringComparison.Ordinal)
              && usageHealthCs.Contains("MetricFormat.Size(", StringComparison.Ordinal),
            "H3-C Metrics: UsageStatsWindow renders restrained 3px proportional bars in Facets & Health list rows with MetricFormat.Size");

        check(deckCs.Contains("BuildStructuredMetaRow(", StringComparison.Ordinal)
              && deckCs.Contains("MetricFormat.Size(", StringComparison.Ordinal)
              && deckCs.Contains("FontNumeralAlignment.Tabular", StringComparison.Ordinal)
              && deckCs.Contains("IsTextSelectionEnabled = true", StringComparison.Ordinal)
              && setsVisualsCs.Contains("MetricFormat.Size(", StringComparison.Ordinal)
              && setsXaml.Contains("Typography.NumeralAlignment=\"Tabular\"", StringComparison.Ordinal)
              && setsXaml.Contains("IsTextSelectionEnabled=\"True\"", StringComparison.Ordinal)
              && shortcutCs.Contains("FontNumeralAlignment.Tabular", StringComparison.Ordinal)
              && shortcutCs.Contains("IsTextSelectionEnabled = true", StringComparison.Ordinal),
            "H3-C Metrics: RandomPickDeck, WallpaperSetsView, and ShortcutHelpDialog enforce Tabular MetricFormat & IsTextSelectionEnabled");

        check(!dialogGlassCs.Contains("static readonly", StringComparison.Ordinal)
              && dialogGlassCs.Contains("WindowMaterialHelper.UpdateGlassRimBrush(", StringComparison.Ordinal)
              && dialogGlassCs.Contains("WindowMaterialHelper.UpdateAdaptiveTextScrimBrush(", StringComparison.Ordinal)
              && dialogGlassCs.Contains("WindowMaterialHelper.ApplyReadabilityTextShadows(", StringComparison.Ordinal)
              && dialogGlassCs.Contains("_shadowHost.Loaded += ShadowHost_Loaded;", StringComparison.Ordinal)
              && dialogGlassCs.Contains("scrolledTargets: _scrolledTargets", StringComparison.Ordinal),
            "H3-C Glass Parity: DialogGlassChrome delegates Rim/Scrim/TextShadow, re-syncs shadows on Loaded (XamlRoot!=null), and supports scrolledTargets");

        string setsCs = File.ReadAllText(Path.Combine(viewsDir, "WallpaperSetsView.xaml.cs"));
        check(playlistXaml.Contains("x:Name=\"DialogRootGrid\"", StringComparison.Ordinal)
              && playlistXaml.Contains("x:Name=\"TopScrim\"", StringComparison.Ordinal)
              && !playlistCs.Contains("WrapDialogContent(", StringComparison.Ordinal)
              && playlistCs.Contains("_glassChrome.ApplyToContentDialog(", StringComparison.Ordinal)
              && shortcutCs.Contains("scrollViewer: scroll", StringComparison.Ordinal)
              && shortcutCs.Contains("scrolledTargets: shadowTargets", StringComparison.Ordinal)
              && inputCs.Contains("bool needsShadowSync = RootGrid.XamlRoot is not null && !_shadowsSynced;", StringComparison.Ordinal)
              && configWindowCs.Contains("_root.Loaded += OnRootLoaded;", StringComparison.Ordinal)
              && configWindowCs.Contains("bool needsShadowSync = _root.XamlRoot is not null && !_shadowsSynced;", StringComparison.Ordinal)
              && setsCs.Contains("ApplySetsChromeTheme();", StringComparison.Ordinal)
              && wpLayoutCs.Contains("private void ResetMetaRightToDefaultInk(", StringComparison.Ordinal)
              && wpLayoutCs.Contains("ResetMetaRightToDefaultInk(FontWeights.SemiBold);", StringComparison.Ordinal),
            "H3-C P0/P1 Guards: PlaylistEditorDialog avoids live-Content reparent crash; Loaded shadow re-sync + scrolledTargets wired; WallpaperItem resets MetaRightText.Foreground on recycle");

        check(configWindowCs.Contains("UpdateGlassRimBrush(", StringComparison.Ordinal)
              && configWindowCs.Contains("UpdateAdaptiveTextScrimBrush(", StringComparison.Ordinal)
              && configWindowCs.Contains("ApplyReadabilityTextShadows(", StringComparison.Ordinal)
              && setsVisualsCs.Contains("UpdateGlassRimBrush(", StringComparison.Ordinal)
              && setsVisualsCs.Contains("UpdateAdaptiveTextScrimBrush(", StringComparison.Ordinal)
              && setsVisualsCs.Contains("ApplyReadabilityTextShadows(", StringComparison.Ordinal)
              && inputCs.Contains("UpdateGlassRimBrush(", StringComparison.Ordinal)
              && inputCs.Contains("UpdateAdaptiveTextScrimBrush(", StringComparison.Ordinal)
              && inputCs.Contains("ApplyReadabilityTextShadows(", StringComparison.Ordinal)
              && toastCs.Contains("UpdateGlassRimBrush(", StringComparison.Ordinal)
              && toastCs.Contains("UpdateAdaptiveTextScrimBrush(", StringComparison.Ordinal)
              && toastCs.Contains("ApplyReadabilityTextShadows(", StringComparison.Ordinal)
              && shortcutCs.Contains("DialogGlassChrome", StringComparison.Ordinal)
              && playlistCs.Contains("DialogGlassChrome", StringComparison.Ordinal)
              && namingCs.Contains("DialogGlassChrome", StringComparison.Ordinal)
              && shareCs.Contains("DialogGlassChrome", StringComparison.Ordinal)
              && wsBrowserCs.Contains("UpdateGlassRimBrush(", StringComparison.Ordinal)
              && wsBrowserCs.Contains("UpdateAdaptiveTextScrimBrush(", StringComparison.Ordinal)
              && wsBrowserCs.Contains("ApplyReadabilityTextShadows(", StringComparison.Ordinal),
            "H3-C Glass Parity: All 9 target secondary windows & dialogs complete 4-piece glass parity (Rim/Scrim/TextShadow)");

        Console.WriteLine("H3 app-wide cohesion checks passed.");
    }

    private static double CompositeOverWhite(byte channel, double alpha) =>
        (channel * alpha + 255.0 * (1.0 - alpha)) / 255.0;

    private static double RelativeLuminance(double r, double g, double b)
    {
        static double Linearize(double c) => c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        return 0.2126 * Linearize(r) + 0.7152 * Linearize(g) + 0.0722 * Linearize(b);
    }
}
