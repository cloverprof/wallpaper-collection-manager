using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace WallArchivist.ClassificationChecks;

internal static class H7SecondaryTypographyChecks
{
    public static void Run(Action<bool, string> check)
    {
        string repoRoot = CheckTestHelpers.RequireRepoRoot();
        string viewsDir = Path.Combine(repoRoot, "WallArchivist", "Views");

        CheckNoOffGridHeight34InXaml(viewsDir, check);
        CheckNoOffGridHeight34InCodeBehind(viewsDir, check);
        CheckWrapTextBlocksHaveLineHeight(viewsDir, check);
        CheckFirstRunDismissHitTarget(viewsDir, check);
        CheckSafeTextSelection(viewsDir, check);

        Console.WriteLine("H7 secondary grid & typography checks passed.");
    }

    private static void CheckNoOffGridHeight34InXaml(string viewsDir, Action<bool, string> check)
    {
        string[] xamlFiles =
        [
            "RandomPickDeckWindow.xaml",
            "SimilarWallpapersWindow.xaml",
            "WallpaperHdExportWindow.xaml",
            "ThemeCropperDialog.xaml"
        ];

        foreach (string file in xamlFiles)
        {
            string xml = File.ReadAllText(Path.Combine(viewsDir, file));
            var doc = XDocument.Parse(xml, LoadOptions.SetLineInfo);
            var offenders = doc.Descendants()
                .Where(el => el.Name.LocalName is "Button" or "ToggleButton" or "TextBox" or "ComboBox")
                .Where(el => (string?)el.Attribute("Height") == "34" || (string?)el.Attribute("MinHeight") == "34")
                .Select(el => $"{el.Name.LocalName} '{(string?)el.Attribute(XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml"))}'")
                .ToArray();
            check(offenders.Length == 0,
                $"H7-C grid: 0 Height=\"34\" buttons/inputs in {file} (found: {string.Join(", ", offenders)})");
        }
    }

    private static void CheckNoOffGridHeight34InCodeBehind(string viewsDir, Action<bool, string> check)
    {
        string[] csFiles =
        [
            "MainPage.HeaderCollapse.cs",
            "MainPage.NowPlaying.cs",
            "MainPage.QuickLook.cs",
            "BilibiliHarvestWindow.Workspace.cs"
        ];

        var height34Rx = new Regex(@"\b(?:Height|MinHeight)\s*=\s*34\b");
        foreach (string file in csFiles)
        {
            string src = File.ReadAllText(Path.Combine(viewsDir, file));
            bool hasOffender = height34Rx.IsMatch(src);
            check(!hasOffender,
                $"H7-C grid: 0 Height=34 button/input assignments in {file}");
        }
    }

    private static void CheckWrapTextBlocksHaveLineHeight(string viewsDir, Action<bool, string> check)
    {
        string[] xamlFiles =
        [
            "RandomPickDeckWindow.xaml",
            "SimilarWallpapersWindow.xaml",
            "WallpaperHdExportWindow.xaml",
            "ThemeCropperDialog.xaml",
            "ToastNotificationWindow.xaml",
            "WorkshopBrowserWindow.xaml"
        ];

        XName xName = XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml");
        foreach (string file in xamlFiles)
        {
            string xml = File.ReadAllText(Path.Combine(viewsDir, file));
            var doc = XDocument.Parse(xml, LoadOptions.SetLineInfo);
            var offenders = doc.Descendants()
                .Where(el => el.Name.LocalName == "TextBlock")
                .Where(el => (string?)el.Attribute("TextWrapping") == "Wrap")
                .Where(el => string.IsNullOrWhiteSpace((string?)el.Attribute("LineHeight")))
                .Select(el => (string?)el.Attribute(xName) ?? (string?)el.Attribute("Text") ?? "<unnamed>")
                .ToArray();
            check(offenders.Length == 0,
                $"H7-C typography: 0 WrapNoLH TextBlocks in {file} (found: {string.Join(", ", offenders)})");
        }

        // Targeted check on MainPage.xaml ThemeWallpaperRow TextBlock (L17).
        var mainDoc = XDocument.Parse(File.ReadAllText(Path.Combine(viewsDir, "MainPage.xaml")));
        var themeRowBlock = mainDoc.Descendants()
            .Where(el => el.Name.LocalName == "DataTemplate" && (string?)el.Attribute(XName.Get("Key", "http://schemas.microsoft.com/winfx/2006/xaml")) == "ThemeWallpaperRow")
            .SelectMany(el => el.Descendants())
            .FirstOrDefault(el => el.Name.LocalName == "TextBlock" && (string?)el.Attribute("TextWrapping") == "Wrap");
        check(themeRowBlock is not null && !string.IsNullOrWhiteSpace((string?)themeRowBlock.Attribute("LineHeight")),
            "H7-C typography: MainPage.xaml ThemeWallpaperRow wrapped TextBlock specifies LineHeight");
    }

    private static void CheckFirstRunDismissHitTarget(string viewsDir, Action<bool, string> check)
    {
        XName xName = XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml");
        var mainDoc = XDocument.Parse(File.ReadAllText(Path.Combine(viewsDir, "MainPage.xaml")));
        var dismissBtn = mainDoc.Descendants()
            .FirstOrDefault(el => el.Name.LocalName == "Button" && (string?)el.Attribute(xName) == "FirstRunDismissButton");
        double w = double.TryParse((string?)dismissBtn?.Attribute("Width"), out double pw) ? pw : 0;
        double h = double.TryParse((string?)dismissBtn?.Attribute("Height"), out double ph) ? ph : 0;
        check(w >= 32 && h >= 32,
            $"H7-C hit target: MainPage.xaml FirstRunDismissButton is >= 32x32 (actual: {w}x{h})");
    }

    private static void CheckSafeTextSelection(string viewsDir, Action<bool, string> check)
    {
        XName xName = XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml");

        (string File, string[] RequiredSelectable)[] targets =
        [
            ("RandomPickDeckWindow.xaml", ["PkProgressBadgeText", "PkSubtitleText", "EmptyStateTitle", "EmptyStateSubtitle", "PkWinnerHeading", "PkRunnerUpText", "FooterHintText", "FooterStatsText"]),
            ("SimilarWallpapersWindow.xaml", ["ShortcutsHeading", "ShortcutsBody", "ScanSummaryText", "GroupDiffSummaryText", "EmptyStateTitle", "EmptyStateSubtitle", "StatusTextBlock", "FooterHintText"])
        ];

        foreach (var (file, requiredNames) in targets)
        {
            var doc = XDocument.Parse(File.ReadAllText(Path.Combine(viewsDir, file)));
            var byName = doc.Descendants()
                .Where(el => el.Name.LocalName == "TextBlock")
                .Where(el => el.Attribute(xName) is not null)
                .ToDictionary(el => (string)el.Attribute(xName)!, el => el);

            var missing = requiredNames
                .Where(name => !byName.TryGetValue(name, out var el) || (string?)el.Attribute("IsTextSelectionEnabled") != "True")
                .ToArray();
            check(missing.Length == 0,
                $"H7-C selection: Required metadata/title/status TextBlocks selectable in {file} (missing: {string.Join(", ", missing)})");

            // Never enable text selection inside interactive Buttons / ToggleButtons (excluding popup Flyout contents).
            var insideButtons = doc.Descendants()
                .Where(el => el.Name.LocalName == "TextBlock" && (string?)el.Attribute("IsTextSelectionEnabled") == "True")
                .Where(el => el.Ancestors()
                    .TakeWhile(a => a.Name.LocalName is not ("Flyout" or "MenuFlyout" or "ContentDialog"))
                    .Any(a => a.Name.LocalName is "Button" or "ToggleButton" or "HyperlinkButton"))
                .Select(el => (string?)el.Attribute(xName) ?? "<unnamed>")
                .ToArray();
            check(insideButtons.Length == 0,
                $"H7-C selection: 0 IsTextSelectionEnabled TextBlocks nested inside Button/ToggleButton in {file} (found: {string.Join(", ", insideButtons)})");
        }
    }
}
