using System.IO;
using System.Text.RegularExpressions;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class DockAndStudioSidebarChecks
{
    public static void Run(Action<bool, string> check)
    {
        // 1. Pure Dock positioning & overlay rail opacity math
        var work = new WindowPlacementMath.Bounds(0, 0, 2560, 1390);
        var outer = new WindowPlacementMath.Bounds(0, 0, 2560, 1440);
        var dock = WindowPlacementMath.DockRelative(work, outer, (int)Math.Round(360 * 1.25));
        check(dock.Width == 450 && dock.Height == 1390 && dock.X == 2110 && dock.Y == 0,
            "DockRelative anchors 360 DIP (450px @125% DPI) flush to right work-area edge");

        var overlayDefaults = new AppearanceSettings();
        foreach (var finish in new[] { WindowFinish.Glass, WindowFinish.Acrylic, WindowFinish.Blur, WindowFinish.Mica, WindowFinish.Solid })
        {
            var overlayRail = RailTransparencyMath.Compute(backdropAvailable: false, finish, overlayDefaults);
            check(!overlayRail.IsTranslucent && overlayRail.PaneAlphaTop == 255 && overlayRail.PaneAlphaMid == 255 && overlayRail.PaneAlphaBottom == 255,
                $"Overlay nav drawer ({finish}) remains strictly opaque (RailOverlayOpaque) for readability over gallery");
        }

        // 2. Source-level UI regression guards for Dock Mode & Studio Right-Sidebar fixes
        var repoRoot = LocateRepoRoot();
        check(repoRoot is not null, "Locate repository root for Dock/Studio sidebar regression checks");
        if (repoRoot is null) return;

        string mainPageXaml = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "MainPage.xaml"));
        check(Regex.IsMatch(mainPageXaml, @"<SplitView\s+x:Name=""Shell""[^>]*DisplayMode=""Overlay""[^>]*IsPaneOpen=""False"""),
            "MainPage.xaml defaults Shell SplitView to Overlay + IsPaneOpen=False so Dock Mode never launches with drawer stuck open");

        string mainPageShell = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "MainPage.Shell.cs"));
        int closeBeforeOverlay = mainPageShell.IndexOf("if (!inline && Shell.IsPaneOpen)", StringComparison.Ordinal);
        int assignDisplayMode = mainPageShell.IndexOf("Shell.DisplayMode = next;", StringComparison.Ordinal);
        check(closeBeforeOverlay >= 0 && assignDisplayMode > closeBeforeOverlay,
            "MainPage.Shell.UpdateRail closes Shell.IsPaneOpen before switching Inline -> Overlay");
        check(mainPageShell.Contains("bool captionBeside = integrated && !small && !sidebarDocked;", StringComparison.Ordinal),
            "MainPage.Shell excludes docked Studio right-sidebar from Masthead caption right reserve");

        string mainPageMaterials = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "MainPage.Materials.cs"));
        check(mainPageMaterials.Contains("WallpaperConfigSidebarHost?.Visibility == Visibility.Visible", StringComparison.Ordinal)
              && mainPageMaterials.Contains("!sidebarDocked", StringComparison.Ordinal),
            "MainPage.Materials suppresses CaptionShade when Studio right-sidebar occupies top-right corner");

        string mainPageHeader = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "MainPage.HeaderCollapse.cs"));
        check(mainPageHeader.Contains("SyncTitleBarCaptionForActiveSurface()", StringComparison.Ordinal)
              && mainPageHeader.Contains("bool sidebarDocked = WallpaperConfigSidebarHost?.Visibility == Visibility.Visible;", StringComparison.Ordinal),
            "MainPage.HeaderCollapse syncs native titlebar caption button ink for docked Studio right-sidebar (Light & Dark)");

        string mainPageConfig = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "MainPage.WallpaperConfig.cs"));
        check(mainPageConfig.Contains("ShouldFallbackConfigToFloating() || ConfigStore.GetPreferences().DisplayMode == WallpaperConfigDisplayMode.Floating", StringComparison.Ordinal),
            "MainPage.WallpaperConfig rail trailing icon honestly indicates floating fallback in Dock Mode");
        check(mainPageConfig.Contains("private async void WallpaperConfigButton_Click", StringComparison.Ordinal)
              && mainPageConfig.Contains("CloseNavigation();", StringComparison.Ordinal),
            "WallpaperConfigButton_Click dismisses Dock Overlay nav drawer before opening Studio V2");
        check(mainPageConfig.Contains("panel.SetSidebarDockAvailable(!ShouldFallbackConfigToFloating());", StringComparison.Ordinal),
            "MainPage.WallpaperConfig syncs sidebar dock availability to Studio V2 panel");

        string configPanel = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "WallpaperConfigPanel.cs"));
        check(configPanel.Contains("SetFloatingChromeAvailable(bool isFloating)", StringComparison.Ordinal)
              && (configPanel.Contains("if (!isFloating)\r\n            EndPeek();", StringComparison.Ordinal)
                  || configPanel.Contains("if (!isFloating)\n            EndPeek();", StringComparison.Ordinal)),
            "WallpaperConfigPanel.SetFloatingChromeAvailable clears active peek when docked in right sidebar");
        check(configPanel.Contains("_windowOptionsButton.Visibility = _peekButton.Visibility = floatingChrome;", StringComparison.Ordinal)
              && configPanel.Contains("_windowOptionsButton.IsEnabled = _peekButton.IsEnabled = _isFloatingMode;", StringComparison.Ordinal),
            "WallpaperConfigPanel hides and disables _peekButton & floating chrome when docked in right sidebar");
        check(configPanel.Contains("if (!_isFloatingMode)", StringComparison.Ordinal)
              && configPanel.Contains("_peekButton.IsChecked = false;", StringComparison.Ordinal),
            "WallpaperConfigPanel._peekButton.Click guards against firing PeekChanged when docked");
        check(configPanel.Contains("Background = TransparentBrush;", StringComparison.Ordinal)
              && configPanel.Contains("SyncHostSurfaceBackground()", StringComparison.Ordinal),
            "WallpaperConfigPanel uses transparent surface when docked so WallpaperConfigSidebarHost renders without y=44 seam");
        check(configPanel.Contains("ColumnSpacing = 0,", StringComparison.Ordinal)
              && configPanel.Contains("Margin = new Thickness(0, 0, 8, 0),", StringComparison.Ordinal),
            "WallpaperConfigPanel header avoids 8 DIP phantom left indent when thumbnail collapses at <360 DIP");

        Console.WriteLine("Dock and Studio sidebar checks passed.");
    }

    private static string? LocateRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "WallArchivist", "Views", "MainPage.xaml")))
            dir = dir.Parent;
        return dir?.FullName;
    }
}
