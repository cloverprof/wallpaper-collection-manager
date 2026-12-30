using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class H8BrushesAndP2Checks
{
    private static readonly XNamespace XNs = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static readonly Regex StaticBrushOrUiObjectFieldRegex = new(
        @"\bstatic\s+(?:readonly\s+)?(?:SolidColorBrush|LinearGradientBrush|AcrylicBrush|Brush|DependencyObject|Microsoft\.UI\.Input\.InputCursor|InputCursor)\??\s+\w+\s*(?:=|;)",
        RegexOptions.Compiled);

    public static void Run(Action<bool, string> check)
    {
        string repoRoot = CheckTestHelpers.RequireRepoRoot();
        string viewsDir = Path.Combine(repoRoot, "WallArchivist", "Views");
        string servicesDir = Path.Combine(repoRoot, "WallArchivist", "Services");
        string scriptsDir = Path.Combine(repoRoot, "scripts");

        CheckWallpaperItemZeroStaticBrushes(viewsDir, check);
        CheckThemeCropperButtonParity(viewsDir, check);
        CheckNowPlayingCommentSynced(viewsDir, check);
        CheckWallpaperSetsDeadBrushesRemoved(viewsDir, check);
        CheckVisualObjectScannerSingleSnapshot(servicesDir, check);
        CheckBuildInstallerObjectPackGuard(scriptsDir, check);

        Console.WriteLine("H8 WallpaperItem brushes & P2 nit checks passed.");
    }

    private static void CheckWallpaperItemZeroStaticBrushes(string viewsDir, Action<bool, string> check)
    {
        string[] wallpaperItemFiles =
        [
            "WallpaperItem.Layout.cs",
            "WallpaperItem.xaml.cs",
            "WallpaperItem.GlyphShadow.cs"
        ];

        foreach (string file in wallpaperItemFiles)
        {
            string src = File.ReadAllText(Path.Combine(viewsDir, file));
            check(!StaticBrushOrUiObjectFieldRegex.IsMatch(src),
                $"H8-C Brushes: Zero static SolidColorBrush/Brush/DependencyObject/InputCursor fields in {file}");
        }

        string layoutSrc = File.ReadAllText(Path.Combine(viewsDir, "WallpaperItem.Layout.cs"));
        check(layoutSrc.Contains("private sealed class WallpaperItemBrushPalette", StringComparison.Ordinal)
              && layoutSrc.Contains("ConditionalWeakTable<DispatcherQueue, CleanOverlayBrushHost>", StringComparison.Ordinal)
              && layoutSrc.Contains("public WallpaperItemBrushPalette Card { get; }", StringComparison.Ordinal)
              && layoutSrc.Contains("WindowMaterialHelper.SetBrushColor(OrganizerDarkBgAccentBrush,", StringComparison.Ordinal)
              && layoutSrc.Contains("WindowMaterialHelper.SetBrushColor(OrganizerLightBgAccentBrush,", StringComparison.Ordinal)
              && layoutSrc.Contains("public void ResetOrganizerAccent()", StringComparison.Ordinal),
            "H8-C Brushes: WallpaperItem.Layout.cs hosts all card & organizer brushes in DispatcherQueue-scoped WallpaperItemBrushPalette updated in-place via SetBrushColor");

        // Ensure runtime hot methods in WallpaperItem.Layout.cs never allocate SolidColorBrush per card/frame.
        string[] hotMethods =
        [
            "private void ApplyOverlaySurfaceBrushes(",
            "private void ApplyCleanOverlayBrushes(",
            "private void SyncHoverAndFocusVisuals(",
            "private void ApplyCardLayoutAndBadges(",
            "private Brush ResolveDefaultMetaBrush()",
            "internal void SetOrganizerDisplay("
        ];
        foreach (string sig in hotMethods)
        {
            string body = CheckTestHelpers.ExtractMethodBody(layoutSrc, sig);
            check(!body.Contains("new SolidColorBrush", StringComparison.Ordinal)
                  && !body.Contains("new LinearGradientBrush", StringComparison.Ordinal),
                $"H8-C Brushes: Hot method '{sig}' allocates zero brushes per card/frame");
        }

        // Verify TagOrganizer readable accent computation remains valid for both dark & light card surfaces.
        var sampleAccent = new RgbColor(0x55, 0x99, 0xFF);
        var darkAccent = TagOrganizerState.ComputeReadableAccent(sampleAccent, isLightSurface: false);
        var lightAccent = TagOrganizerState.ComputeReadableAccent(sampleAccent, isLightSurface: true);
        check(darkAccent != default && lightAccent != default && darkAccent != lightAccent,
            "H8-C Brushes: TagOrganizer readable accent resolves distinct non-empty dark/light surface inks");
    }

    private static void CheckThemeCropperButtonParity(string viewsDir, Action<bool, string> check)
    {
        string xamlPath = Path.Combine(viewsDir, "ThemeCropperDialog.xaml");
        var doc = XDocument.Load(xamlPath);

        XElement? Find(string name) =>
            doc.Descendants().FirstOrDefault(e => string.Equals(e.Attribute(XNs + "Name")?.Value, name, StringComparison.Ordinal));

        var reset = Find("ResetButton");
        var cancel = Find("CancelButton");
        var apply = Find("ApplyButton");

        check(reset is not null && cancel is not null && apply is not null,
            "H8-C P2: ThemeCropperDialog.xaml contains ResetButton, CancelButton, and ApplyButton");

        check(string.Equals(reset?.Attribute("Height")?.Value, "32", StringComparison.Ordinal)
              && string.Equals(cancel?.Attribute("Height")?.Value, "32", StringComparison.Ordinal)
              && string.Equals(apply?.Attribute("Height")?.Value, "32", StringComparison.Ordinal),
            "H8-C P2: ThemeCropperDialog footer sibling buttons share Height=\"32\"");

        check(string.Equals(reset?.Attribute("Padding")?.Value, "14,0", StringComparison.Ordinal)
              && string.Equals(reset?.Attribute("VerticalContentAlignment")?.Value, "Center", StringComparison.Ordinal)
              && string.Equals(cancel?.Attribute("Padding")?.Value, "14,0", StringComparison.Ordinal)
              && string.Equals(cancel?.Attribute("VerticalContentAlignment")?.Value, "Center", StringComparison.Ordinal),
            "H8-C P2: ThemeCropperDialog ResetButton/CancelButton use zero vertical padding squeeze and center alignment (zero CJK clipping)");
    }

    private static void CheckNowPlayingCommentSynced(string viewsDir, Action<bool, string> check)
    {
        string nowPlayingSrc = File.ReadAllText(Path.Combine(viewsDir, "MainPage.NowPlaying.cs"));
        check(!nowPlayingSrc.Contains("34x34", StringComparison.Ordinal)
              && nowPlayingSrc.Contains("Compact 32x32 thumbnail", StringComparison.Ordinal),
            "H8-C P2: MainPage.NowPlaying.cs thumbnail comment matches 32x32 control size");
    }

    private static void CheckWallpaperSetsDeadBrushesRemoved(string viewsDir, Action<bool, string> check)
    {
        string visualsSrc = File.ReadAllText(Path.Combine(viewsDir, "WallpaperSetsView.Visuals.cs"));
        string[] removedFields = ["_setCoverBadgeBgBrush", "_setCoverBadgeFgBrush", "_setHoverBorderBrush"];
        check(removedFields.All(f => !visualsSrc.Contains(f, StringComparison.Ordinal)),
            "H8-C P2: Dead unread owned brush fields removed from WallpaperSetsView.Visuals.cs");
    }

    private static void CheckVisualObjectScannerSingleSnapshot(string servicesDir, Action<bool, string> check)
    {
        string scannerSrc = File.ReadAllText(Path.Combine(servicesDir, "VisualObjectScanner.cs"));
        string scanBody = CheckTestHelpers.ExtractMethodBody(scannerSrc, "internal static async Task<VisualObjectScanReport> ScanWithWicAsync(");

        int snapIdx = scanBody.IndexOf("var localSnapshot = index.Snapshot();", StringComparison.Ordinal);
        int countIdx = snapIdx >= 0
            ? scanBody.IndexOf("int indexedTotal = localSnapshot.Count;", snapIdx, StringComparison.Ordinal)
            : -1;
        check(snapIdx >= 0 && countIdx > snapIdx && !scanBody.Contains("index.Count", StringComparison.Ordinal),
            "H8-C P2: VisualObjectScanner reads indexedTotal from a single localSnapshot.Count without re-reading index.Count");
    }

    private static void CheckBuildInstallerObjectPackGuard(string scriptsDir, Action<bool, string> check)
    {
        string script = File.ReadAllText(Path.Combine(scriptsDir, "build-installer.ps1"));
        int guardLineIdx = script.IndexOf("$objectPackItemsProp.Value -isnot [pscustomobject]", StringComparison.Ordinal);
        int propsCountIdx = script.IndexOf("@($objectPackItemsProp.Value.PSObject.Properties).Count -eq 0", StringComparison.Ordinal);

        check(guardLineIdx >= 0 && propsCountIdx > guardLineIdx,
            "H8-C P2: scripts/build-installer.ps1 guards CommunityObjectPack items with -isnot [pscustomobject] before property count check");
    }
}
