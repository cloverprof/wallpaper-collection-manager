using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class H10BiliUnauthChecks
{
    public static void Run(Action<bool, string> check)
    {
        string repoRoot = CheckTestHelpers.RequireRepoRoot();
        string viewsDir = Path.Combine(repoRoot, "WallArchivist", "Views");

        string xamlPath = Path.Combine(viewsDir, "BilibiliHarvestWindow.xaml");
        string xamlCsPath = Path.Combine(viewsDir, "BilibiliHarvestWindow.xaml.cs");
        string authCsPath = Path.Combine(viewsDir, "BilibiliHarvestWindow.AuthAndScan.cs");
        string themeCsPath = Path.Combine(viewsDir, "BilibiliHarvestWindow.Theme.cs");
        string uiTextPath = Path.Combine(repoRoot, "WallArchivist", "Assets", "UiText.json");

        string xaml = File.ReadAllText(xamlPath);
        string xamlCs = File.ReadAllText(xamlCsPath);
        string authCs = File.ReadAllText(authCsPath);
        string themeCs = File.ReadAllText(themeCsPath);
        var xamlDoc = XDocument.Parse(xaml);

        CheckCenteredOnboardingLayout(xamlDoc, authCs, themeCs, check);
        CheckSkeletonPreviewVisibilityAndCleanup(xamlDoc, xamlCs, authCs, themeCs, check);
        CheckRefreshQrContrastAndEpochFix(xamlDoc, authCs, themeCs, check);
        CheckHelpButtonDarkLightParity(themeCs, check);
        CheckUiTextParityAndEncoding(uiTextPath, repoRoot, check);

        Console.WriteLine("H10-B BilibiliHarvestWindow V3 unauth onboarding, skeleton, RefreshQr & HelpButton parity checks passed.");
    }

    private static void CheckCenteredOnboardingLayout(
        XDocument xamlDoc,
        string authCs,
        string themeCs,
        Action<bool, string> check)
    {
        var stack = CheckTestHelpers.FindXamlByName(xamlDoc, "SourceOverlayStack");
        var topCard = CheckTestHelpers.FindXamlByName(xamlDoc, "TopPanelCard");
        var qrFrame = CheckTestHelpers.FindXamlByName(xamlDoc, "QrCodeFrame");

        check(stack is not null
            && CheckTestHelpers.XamlAttr(stack, "HorizontalAlignment") == "Center"
            && topCard is not null
            && CheckTestHelpers.XamlAttr(topCard, "MaxWidth") == "720"
            && qrFrame is not null
            && CheckTestHelpers.XamlAttr(qrFrame, "Width") == "200"
            && CheckTestHelpers.XamlAttr(qrFrame, "Height") == "200",
            "H10-B V3-1: SourceOverlayStack centers TopPanelCard (MaxWidth=720) with crisp 200x200 QrCodeFrame");

        string metricsBody = CheckTestHelpers.ExtractMethodBody(authCs, "internal static OnboardingOverlayMetrics ComputeCenteredOnboardingMetrics(");
        string boundsBody = CheckTestHelpers.ExtractMethodBody(authCs, "private void UpdateSourceOverlayBounds()");
        check(metricsBody.Contains("Math.Clamp(availW - 32.0, 320.0, 720.0)", StringComparison.Ordinal)
            && metricsBody.Contains("availH * 0.38", StringComparison.Ordinal)
            && metricsBody.Contains("200.0", StringComparison.Ordinal)
            && metricsBody.Contains("9.0 / 16.0", StringComparison.Ordinal)
            && boundsBody.Contains("IsCenteredOnboardingOverlay()", StringComparison.Ordinal)
            && boundsBody.Contains("SourceOverlayStack.HorizontalAlignment = HorizontalAlignment.Center;", StringComparison.Ordinal)
            && boundsBody.Contains("SourceOverlayStack.HorizontalAlignment = HorizontalAlignment.Left;", StringComparison.Ordinal)
            && boundsBody.Contains("new Thickness(16, 52, 16, 16)", StringComparison.Ordinal),
            "H10-B V3-1: UpdateSourceOverlayBounds centers unauth onboarding near 38% height and restores top-left drawer when logged in or over active results");

        // Preserve Light-mode bleed-through BodyGrid guard.
        string overlayVisBody = CheckTestHelpers.ExtractMethodBody(themeCs, "private void UpdateOverlayBodyVisibility()");
        check(overlayVisBody.Contains("IsDarkLowSurfaceLiveGlass() || IsTranslucentOverlayBackdrop()", StringComparison.Ordinal)
            && overlayVisBody.Contains("BodyGrid.Opacity = hideBodyForOverlay ? 0.0 : 1.0;", StringComparison.Ordinal)
            && overlayVisBody.Contains("BodyGrid.IsHitTestVisible = !hideBodyForOverlay;", StringComparison.Ordinal),
            "H10-B V3-1: BodyGrid translucent/Light bleed-through guard remains intact");
    }

    private static void CheckSkeletonPreviewVisibilityAndCleanup(
        XDocument xamlDoc,
        string xamlCs,
        string authCs,
        string themeCs,
        Action<bool, string> check)
    {
        var section = CheckTestHelpers.FindXamlByName(xamlDoc, "OnboardingSkeletonSection");
        var caption = CheckTestHelpers.FindXamlByName(xamlDoc, "OnboardingSkeletonCaption");
        var grid = CheckTestHelpers.FindXamlByName(xamlDoc, "OnboardingSkeletonGrid");
        bool allSixCardsPresent = Enumerable.Range(0, 6).All(i =>
        {
            var card = CheckTestHelpers.FindXamlByName(xamlDoc, $"OnboardingSkeletonCard{i}");
            return card is not null
                && CheckTestHelpers.XamlAttr(card, "CornerRadius") == "10"
                && CheckTestHelpers.XamlAttr(card, "Grid.Row") == (i / 3).ToString()
                && CheckTestHelpers.XamlAttr(card, "Grid.Column") == (i % 3).ToString();
        });

        check(section is not null
            && CheckTestHelpers.XamlAttr(section, "Visibility") == "Collapsed"
            && CheckTestHelpers.XamlAttr(section, "IsHitTestVisible") == "False"
            && caption is not null
            && grid is not null
            && CheckTestHelpers.XamlAttr(grid, "Opacity") == "0.35"
            && allSixCardsPresent,
            "H10-B V3-2: 3x2 16:9 OnboardingSkeletonGrid (Opacity=0.35, CornerRadius=10, IsHitTestVisible=False) defaults Collapsed below login card");

        string initSkeletonBody = CheckTestHelpers.ExtractMethodBody(themeCs, "private void InitializeOnboardingSkeletonBrushes()");
        check(initSkeletonBody.Contains("card.Background = _cardBrush;", StringComparison.Ordinal)
            && initSkeletonBody.Contains("card.BorderBrush = _borderHairlineBrush;", StringComparison.Ordinal)
            && !themeCs.Contains("static readonly SolidColorBrush", StringComparison.Ordinal)
            && !themeCs.Contains("static readonly Border", StringComparison.Ordinal)
            && !initSkeletonBody.Contains("Storyboard", StringComparison.Ordinal)
            && !initSkeletonBody.Contains("DispatcherTimer", StringComparison.Ordinal)
            && themeCs.Contains("OnboardingSkeletonCaption.Foreground = _textSecondaryBrush;", StringComparison.Ordinal)
            && themeCs.Contains("OnboardingSkeletonCaption,", StringComparison.Ordinal),
            "H10-B V3-2: Skeleton cards use window-owned _cardBrush (zero static DOs, zero animations/timers) and caption uses _textSecondaryBrush with readability shadow");

        string isCenteredBody = ExtractExpressionMethodBody(authCs, "private bool IsCenteredOnboardingOverlay()");
        string shouldShowBody = ExtractExpressionMethodBody(authCs, "private bool ShouldShowOnboardingSkeleton()");
        string sourceVisBody = CheckTestHelpers.ExtractMethodBody(authCs, "private void UpdateSourcePanelVisibility()");
        string modeVisBody = CheckTestHelpers.ExtractMethodBody(authCs, "private void UpdateModeVisuals()");
        string chromeVisBody = CheckTestHelpers.ExtractMethodBody(xamlCs, "private void UpdateProgressiveChromeVisibility()");
        string localizedBody = CheckTestHelpers.ExtractMethodBody(xamlCs, "private void ApplyLocalizedText()");

        check(isCenteredBody.Contains("_sourcePanelExpanded", StringComparison.Ordinal)
            && isCenteredBody.Contains("!HasActiveWorkbenchContent()", StringComparison.Ordinal)
            && isCenteredBody.Contains("_account is not { IsLoggedIn: true }", StringComparison.Ordinal)
            && shouldShowBody.Contains("IsCenteredOnboardingOverlay()", StringComparison.Ordinal)
            && shouldShowBody.Contains("_mode == HarvestMode.BuiltIn", StringComparison.Ordinal)
            && sourceVisBody.Contains("UpdateSourceOverlayBounds();", StringComparison.Ordinal)
            && modeVisBody.Contains("UpdateSourceOverlayBounds();", StringComparison.Ordinal)
            && chromeVisBody.Contains("UpdateSourceOverlayBounds();", StringComparison.Ordinal)
            && localizedBody.Contains("UiText.Get(\"扫码后这里会列出收藏夹封面\")", StringComparison.Ordinal),
            "H10-B V3-2: Skeleton visibility is gated to unauth empty QR onboarding and hides immediately on login, scan start, mode switch, or results");
    }

    private static void CheckRefreshQrContrastAndEpochFix(
        XDocument xamlDoc,
        string authCs,
        string themeCs,
        Action<bool, string> check)
    {
        var refreshBtn = CheckTestHelpers.FindXamlByName(xamlDoc, "RefreshQrButton");
        var refreshIcon = CheckTestHelpers.FindXamlByName(xamlDoc, "RefreshQrIcon");
        var refreshLabel = CheckTestHelpers.FindXamlByName(xamlDoc, "RefreshQrLabel");

        check(refreshBtn is not null
            && refreshIcon is not null
            && refreshLabel is not null
            && CheckTestHelpers.XamlAttr(refreshBtn, "Height") == "32"
            && (CheckTestHelpers.XamlAttr(refreshBtn, "Style")?.Contains("GlassCompactButtonStyle", StringComparison.Ordinal) == true)
            && themeCs.Contains("RefreshQrButton.Foreground = _textSecondaryBrush;", StringComparison.Ordinal)
            && themeCs.Contains("RefreshQrIcon.Foreground = _textSecondaryBrush;", StringComparison.Ordinal)
            && themeCs.Contains("RefreshQrLabel.Foreground = _textSecondaryBrush;", StringComparison.Ordinal),
            "H10-B V3-3: RefreshQrButton uses 32 DIP GlassCompactButtonStyle with owned _textSecondaryBrush foreground");

        // Verify ComputeSurfacePalette TextSecondary opacity >= 0.85 in both Dark live glass and Light mode.
        var darkSig = new SecondaryThemeSignature(
            Material: new WindowMaterialSignature(
                IsLight: false, Finish: WindowFinish.Glass, Translucent: true,
                CanvasColor: new ArgbColor(255, 16, 20, 28),
                Surface: 0, Frost: 45, Tint: 45, LiveGlassAttached: true,
                BackdropLuma: 0.25),
            PrimaryColor: new ArgbColor(255, 96, 165, 250),
            SurfaceColor: new ArgbColor(255, 24, 28, 36),
            SideColor: new ArgbColor(255, 20, 24, 32),
            TextPrimaryColor: new ArgbColor(255, 245, 247, 251),
            TextSecondaryColor: new ArgbColor(238, 214, 223, 236),
            BorderColor: new ArgbColor(62, 255, 255, 255),
            SelectionColor: new ArgbColor(54, 255, 255, 255));
        var lightSig = darkSig with
        {
            Material = darkSig.Material with { IsLight = true, Surface = 40, BackdropLuma = 0.75 }
        };
        var darkPal = SecondaryGlassSurfacePalette.Compute(darkSig);
        var lightPal = SecondaryGlassSurfacePalette.Compute(lightSig);
        check(darkPal.TextSecondary.A / 255.0 >= 0.85
            && lightPal.TextSecondary.A / 255.0 >= 0.85,
            $"H10-B V3-3: TextSecondary alpha stays >= 0.85 in Dark ({darkPal.TextSecondary.A}/255) and Light ({lightPal.TextSecondary.A}/255)");

        // Verify RefreshQrCodeAsync does not invalidate its own epoch when starting polling (root cause of permanently disabled-grey button).
        string refreshBody = CheckTestHelpers.ExtractMethodBody(authCs, "private async Task RefreshQrCodeAsync()");
        string startPollBody = CheckTestHelpers.ExtractMethodBody(authCs, "private void StartQrPolling(");
        check(refreshBody.Contains("StartQrPolling(res.QrcodeKey, invalidateEpoch: false);", StringComparison.Ordinal)
            && refreshBody.Contains("RefreshQrButton.IsEnabled = true;", StringComparison.Ordinal)
            && refreshBody.Contains("RenderBgraPixels(8, 3,", StringComparison.Ordinal)
            && startPollBody.Contains("StopQrPollingCore(invalidateEpoch);", StringComparison.Ordinal),
            "H10-B V3-3: RefreshQrCodeAsync preserves epoch across StartQrPolling and renders crisp scale-8 QR pixels");
    }

    private static string ExtractExpressionMethodBody(string source, string signatureMarker)
    {
        int start = source.IndexOf(signatureMarker, StringComparison.Ordinal);
        if (start < 0) return "";
        int semi = source.IndexOf(';', start);
        return semi > start ? source[start..(semi + 1)] : "";
    }

    private static void CheckHelpButtonDarkLightParity(string themeCs, Action<bool, string> check)
    {
        string contrastBody = CheckTestHelpers.ExtractMethodBody(themeCs, "private void ApplyTopBarButtonContrast(");
        check(!contrastBody.Contains("_tourChrome.HelpButton.Background = _cardHoverBrush", StringComparison.Ordinal)
            && !contrastBody.Contains("_tourChrome.HelpButton.BorderBrush = _borderHairlineBrush", StringComparison.Ordinal)
            && contrastBody.Contains("_tourChrome.HelpButton.Background = _transparentBrush;", StringComparison.Ordinal)
            && contrastBody.Contains("_tourChrome.HelpButton.BorderBrush = _transparentBrush;", StringComparison.Ordinal)
            && contrastBody.Contains("_tourChrome.HelpButton.BorderThickness = new Microsoft.UI.Xaml.Thickness(0);", StringComparison.Ordinal),
            "H10-B V3-4: '?' HelpButton stays a bare/ghost transparent glyph button in both Dark and Light modes");
    }

    private static void CheckUiTextParityAndEncoding(string uiTextPath, string repoRoot, Action<bool, string> check)
    {
        byte[] raw = File.ReadAllBytes(uiTextPath);
        bool hasBom = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF;
        string text = Encoding.UTF8.GetString(raw);
        bool hasBareLf = Regex.IsMatch(text, @"(?<!\r)\n");
        check(!hasBom && !hasBareLf,
            "H10-B V3-5: UiText.json remains UTF-8 no-BOM with pure CRLF line endings");

        using var doc = JsonDocument.Parse(text);
        var english = doc.RootElement.GetProperty("English");
        bool hasCaptionKey = english.TryGetProperty("扫码后这里会列出收藏夹封面", out var enVal)
            && enVal.GetString() == "Your Bilibili favorite covers will appear here after signing in";
        check(hasCaptionKey,
            "H10-B V3-5: UiText.json pairs '扫码后这里会列出收藏夹封面' with its EN translation");

        string appDir = Path.Combine(repoRoot, "WallArchivist");
        var sources = Directory.EnumerateFiles(appDir, "*.*", SearchOption.AllDirectories)
            .Where(f => (f.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                && !f.Contains("\\bin\\", StringComparison.OrdinalIgnoreCase)
                && !f.Contains("\\obj\\", StringComparison.OrdinalIgnoreCase))
            .Select(File.ReadAllText)
            .ToArray();
        var orphans = doc.RootElement.GetProperty("Resources").EnumerateObject()
            .Select(p => p.Name)
            .Where(name => !sources.Any(s => s.Contains(name, StringComparison.Ordinal)))
            .ToArray();
        check(orphans.Length == 0,
            $"H10-B V3-5: UiText.json has 0 orphan Resource keys (found: {string.Join(", ", orphans.Take(5))})");
    }
}
