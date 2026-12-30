using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class H10DeckSetsChecks
{
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace XNs = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static readonly Regex StaticBrushOrDoFieldRegex = new(
        @"\bstatic\s+(?:readonly\s+)?(?:SolidColorBrush|LinearGradientBrush|AcrylicBrush|Brush|DependencyObject)\s+\w+\s*(?:=|;)",
        RegexOptions.Compiled);

    public static void Run(Action<bool, string> check)
    {
        string repoRoot = CheckTestHelpers.RequireRepoRoot();
        string viewsDir = Path.Combine(repoRoot, "WallArchivist", "Views");

        CheckV1RandomPickDeck(viewsDir, check);
        CheckV2WallpaperSetsView(viewsDir, check);
        CheckHygieneAndZeroStaticDos(viewsDir, check);

        Console.WriteLine("H10 V1 (RandomPickDeck) & V2 (WallpaperSetsView) polish checks passed.");
    }

    private static void CheckV1RandomPickDeck(string viewsDir, Action<bool, string> check)
    {
        string deckCs = File.ReadAllText(Path.Combine(viewsDir, "RandomPickDeckWindow.xaml.cs"));
        string buildDeckCardBody = CheckTestHelpers.ExtractMethodBody(deckCs, "private Border BuildDeckCard(");
        string buildPkDuelBody = CheckTestHelpers.ExtractMethodBody(deckCs, "private Border BuildPkDuelCard(");
        string buildPkWinnerBody = CheckTestHelpers.ExtractMethodBody(deckCs, "private Border BuildPkWinnerCard(");
        string metaRowBody = CheckTestHelpers.ExtractMethodBody(deckCs, "private Grid? BuildStructuredMetaRow(");
        string applyThemeBody = CheckTestHelpers.ExtractMethodBody(deckCs, "private bool ApplyThemeResources()");

        check(!deckCs.Contains("BuildBadgeStrip(", StringComparison.Ordinal)
              && !deckCs.Contains("MakePill(", StringComparison.Ordinal)
              && !buildDeckCardBody.Contains("topLeftBadges", StringComparison.Ordinal)
              && !buildPkDuelBody.Contains("BuildBadgeStrip", StringComparison.Ordinal)
              && !buildPkWinnerBody.Contains("BuildBadgeStrip", StringComparison.Ordinal),
            "H10 V1: Duplicate top-left cover corner badge strip removed from Deck, PK duel, and PK winner cards");

        check(buildDeckCardBody.Contains("var pinButton = new Button", StringComparison.Ordinal)
              && buildDeckCardBody.Contains("HorizontalAlignment = HorizontalAlignment.Right", StringComparison.Ordinal)
              && buildDeckCardBody.Contains("VerticalAlignment = VerticalAlignment.Top", StringComparison.Ordinal)
              && buildDeckCardBody.Contains("MinWidth = 30", StringComparison.Ordinal)
              && buildDeckCardBody.Contains("MinHeight = 30", StringComparison.Ordinal)
              && buildDeckCardBody.Contains("Height = 30", StringComparison.Ordinal)
              && buildDeckCardBody.Contains("artHost.Children.Add(pinButton);", StringComparison.Ordinal),
            "H10 V1: Top-right pin button preserved on Deck art with >= 30x30 hit target");

        check(metaRowBody.Contains("MetricFormat.Size(", StringComparison.Ordinal)
              && metaRowBody.Contains("CardMetricSlot(TextAlignment.Right", StringComparison.Ordinal)
              && metaRowBody.Contains("MetricFormat.RatingToken(", StringComparison.Ordinal)
              && metaRowBody.Contains("ApplyRatingToken(ratingBlock, ratingToken, _ratingAdultInkBrush, _ratingMatureInkBrush)", StringComparison.Ordinal)
              && (applyThemeBody.Contains("SetBrushColor(\r\n                _ratingAdultInkBrush,", StringComparison.Ordinal)
                  || applyThemeBody.Contains("SetBrushColor(\n                _ratingAdultInkBrush,", StringComparison.Ordinal)),
            "H10 V1: Footer row renders type, right-aligned Tabular size, and theme-aware Dark/Light/HC inline rating token");

        check(applyThemeBody.Contains("0xB3, 0x1B, 0x1B", StringComparison.Ordinal)
              && applyThemeBody.Contains("0x8F, 0x4F, 0x00", StringComparison.Ordinal)
              && applyThemeBody.Contains("0xFF, 0x8A, 0x80", StringComparison.Ordinal)
              && applyThemeBody.Contains("0xFF, 0xC8, 0x70", StringComparison.Ordinal),
            "H10 V1: Owned rating ink brushes switch cleanly between Light (#B31B1B/#8F4F00) and Dark (#FF8A80/#FFC870)");

        // Behavioral verification of inline rating tokens (hides Safe/Unknown, displays non-G tokens in both modes).
        var gLocal = MetricFormat.RatingToken(ArchiveRating.Safe, RatingLabelMode.Local4Tier);
        var gWe = MetricFormat.RatingToken(ArchiveRating.Safe, RatingLabelMode.WeNative);
        var uLocal = MetricFormat.RatingToken(ArchiveRating.Unknown, RatingLabelMode.Local4Tier);
        var mildWe = MetricFormat.RatingToken(ArchiveRating.Mild, RatingLabelMode.WeNative);
        var adultWe = MetricFormat.RatingToken(ArchiveRating.Adult, RatingLabelMode.WeNative);
        var mildLocal = MetricFormat.RatingToken(ArchiveRating.Mild, RatingLabelMode.Local4Tier);
        var nsfwLocal = MetricFormat.RatingToken(ArchiveRating.Nsfw, RatingLabelMode.Local4Tier);

        check(!gLocal.HasValue && !gWe.HasValue && !uLocal.HasValue
              && mildWe.HasValue && mildWe.Tone == RatingInkTone.Mature
              && adultWe.HasValue && adultWe.Tone == RatingInkTone.Adult
              && mildLocal.HasValue && mildLocal.Tone == RatingInkTone.Mature
              && nsfwLocal.HasValue && nsfwLocal.Tone == RatingInkTone.Adult,
            "H10 V1: MetricFormat.RatingToken hides Safe/Unknown and emits proper Mature/Adult tokens across both display modes");
    }

    private static void CheckV2WallpaperSetsView(string viewsDir, Action<bool, string> check)
    {
        string xamlPath = Path.Combine(viewsDir, "WallpaperSetsView.xaml");
        string setsCs = File.ReadAllText(Path.Combine(viewsDir, "WallpaperSetsView.xaml.cs"));
        string visualsCs = File.ReadAllText(Path.Combine(viewsDir, "WallpaperSetsView.Visuals.cs"));
        var doc = XDocument.Load(xamlPath);

        // 1. 64px eased alpha-feathered hero transition scrim (α=0 at top & bottom edges -> zero y≈190 seam)
        var topScrim = FindByName(doc, "SetsTopScrim");
        string featheredBody = CheckTestHelpers.ExtractMethodBody(visualsCs, "private static Brush? UpdateFeatheredHeroScrimBrush(");
        string applyChromeBody = CheckTestHelpers.ExtractMethodBody(visualsCs, "private void ApplySetsChromeTheme()");
        check(topScrim is not null
              && string.Equals(topScrim.Attribute("Height")?.Value, "64", StringComparison.Ordinal)
              && applyChromeBody.Contains("SetsTopScrim.Background = UpdateFeatheredHeroScrimBrush(ref _setsTopScrimBrush, palette);", StringComparison.Ordinal)
              && featheredBody.Contains("(0.00, 0.00)", StringComparison.Ordinal)
              && featheredBody.Contains("(1.00, 0.00)", StringComparison.Ordinal),
            "H10 V2: SetsTopScrim uses 64px eased alpha-feathered fade (α=0 at top & bottom edges) eliminating y≈190 seam");

        // 2. Redundant secondary '壁纸集' breadcrumb row collapsed at root Directory
        var breadcrumbRow = FindByName(doc, "SetsBreadcrumbRow");
        string refreshNavBody = CheckTestHelpers.ExtractMethodBody(setsCs, "private void RefreshNavigation()");
        check(breadcrumbRow is not null
              && string.Equals(breadcrumbRow.Attribute("Visibility")?.Value, "Collapsed", StringComparison.Ordinal)
              && refreshNavBody.Contains("bool showBreadcrumbRow = path.Length > 0 || _page != Page.Directory;", StringComparison.Ordinal)
              && refreshNavBody.Contains("SetsBreadcrumbRow.Visibility = showBreadcrumbRow ? Visibility.Visible : Visibility.Collapsed;", StringComparison.Ordinal),
            "H10 V2: Redundant root '壁纸集' header/breadcrumb row is collapsed on root Directory and shown only in subfolders/subpages");

        // 3. Orphan '多选' row eliminated; '多选' + '+ 新建' merged cleanly into SetFilterBar
        var dirPanel = FindByName(doc, "DirectoryPanel");
        var folderActions = FindByName(doc, "FolderActions");
        var filterBar = FindByName(doc, "SetFilterBar");
        var selectBtn = FindByName(doc, "SelectSetRowsButton");
        var newSetBtn = FindByName(doc, "NewSetButton");

        check(dirPanel is not null
              && folderActions is not null
              && ReferenceEquals(folderActions.Parent, dirPanel)
              && string.Equals(folderActions.Attribute("Grid.Row")?.Value, "0", StringComparison.Ordinal)
              && string.Equals(folderActions.Attribute("Visibility")?.Value, "Collapsed", StringComparison.Ordinal),
            "H10 V2: DirectoryPanel Row 0 holds only FolderActions (collapsed at root); orphan '多选' row eliminated");

        check(filterBar is not null
              && selectBtn is not null
              && newSetBtn is not null
              && ReferenceEquals(selectBtn.Parent, filterBar)
              && ReferenceEquals(newSetBtn.Parent, filterBar)
              && string.Equals(selectBtn.Attribute("Grid.Column")?.Value, "4", StringComparison.Ordinal)
              && string.Equals(newSetBtn.Attribute("Grid.Column")?.Value, "5", StringComparison.Ordinal)
              && string.Equals(newSetBtn.Attribute("Height")?.Value, "32", StringComparison.Ordinal)
              && (newSetBtn.Attribute("Style")?.Value.Contains("GlassCompactButtonStyle", StringComparison.Ordinal) ?? false)
              && newSetBtn.Descendants(XamlNs + "FontIcon").Any(i => string.Equals(i.Attribute("Glyph")?.Value, "\uE710", StringComparison.Ordinal))
              && newSetBtn.Descendants(XamlNs + "TextBlock").Any(t => string.Equals(t.Attribute("Text")?.Value, "{StaticResource Text_New}", StringComparison.Ordinal)),
            "H10 V2: SetFilterBar merges '多选' (Col 4) and '+ 新建' ghost icon+label GlassCompactButtonStyle H=32 (Col 5) cleanly in one toolbar row");

        // 4. Empty-state CTA deduplication
        string refreshDirBody = CheckTestHelpers.ExtractMethodBody(setsCs, "private void RefreshDirectory()");
        check(string.Equals(newSetBtn?.Attribute("Visibility")?.Value, "Collapsed", StringComparison.Ordinal)
              && refreshDirBody.Contains("bool hasAnyRootSets = _loaded && !inFolder && _store.OrderedUnifiedEntries().Length > 0;", StringComparison.Ordinal)
              && refreshDirBody.Contains("bool showEmptyCreateCta = !inFolder && rows.Length == 0 && query.Length == 0 && _loaded;", StringComparison.Ordinal)
              && refreshDirBody.Contains("DirectoryEmptyActionButton.Visibility = showEmptyCreateCta ? Visibility.Visible : Visibility.Collapsed;", StringComparison.Ordinal)
              && refreshDirBody.Contains("NewSetButton.Visibility = !inFolder && hasAnyRootSets && !showEmptyCreateCta", StringComparison.Ordinal),
            "H10 V2: Toolbar '+ 新建' is hidden whenever the sets list is empty so only the empty-state CTA renders");
    }

    private static void CheckHygieneAndZeroStaticDos(string viewsDir, Action<bool, string> check)
    {
        string[] csFiles =
        [
            "RandomPickDeckWindow.xaml.cs",
            "RandomPickDeckWindow.Pools.cs",
            "WallpaperSetsView.xaml.cs",
            "WallpaperSetsView.Visuals.cs",
            "WallpaperSetsView.SmartSets.cs",
            "WallpaperSetsView.Import.cs"
        ];
        foreach (string file in csFiles)
        {
            string src = File.ReadAllText(Path.Combine(viewsDir, file));
            check(!StaticBrushOrDoFieldRegex.IsMatch(src),
                $"H10 Hygiene: Zero static Brush/DependencyObject fields in {file}");
        }

        string[] xamlFiles = ["RandomPickDeckWindow.xaml", "WallpaperSetsView.xaml"];
        foreach (string file in xamlFiles)
        {
            string path = Path.Combine(viewsDir, file);
            string raw = File.ReadAllText(path);
            var doc = XDocument.Load(path);
            check(!raw.Contains("Height=\"34\"", StringComparison.Ordinal)
                  && !doc.Descendants().Any(e => string.Equals(e.Attribute("Height")?.Value, "34", StringComparison.Ordinal)),
                $"H10 Hygiene: Zero off-grid Height=\"34\" in {file}");
        }
    }

    private static XElement? FindByName(XDocument doc, string name) =>
        doc.Descendants().FirstOrDefault(e => string.Equals(e.Attribute(XNs + "Name")?.Value, name, StringComparison.Ordinal));
}
