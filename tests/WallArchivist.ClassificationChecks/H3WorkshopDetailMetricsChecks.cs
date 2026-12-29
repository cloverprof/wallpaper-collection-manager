using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class H3WorkshopDetailMetricsChecks
{
    public static void Run(Action<bool, string> check)
    {
        var repoRoot = CheckTestHelpers.FindRepoDirectory("WallArchivist", "Views", "WorkshopBrowserWindow.xaml");
        check(repoRoot is not null, "H3-B Workshop: locate repository root");
        if (repoRoot is null) return;

        string viewsDir = Path.Combine(repoRoot.FullName, "WallArchivist", "Views");
        string detailCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Detail.cs"));
        string cardsCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Cards.cs"));
        string cardModelsCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.CardModels.cs"));
        string visualsCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Visuals.cs"));
        string filtersCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Filters.cs"));
        string dockCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Dock.cs"));
        string navCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Navigation.cs"));
        string headerCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.ResultsHeader.cs"));
        string pickerCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.CreatorPicker.cs"));
        string xamlPath = Path.Combine(viewsDir, "WorkshopBrowserWindow.xaml");
        string xamlRaw = File.ReadAllText(xamlPath);
        XDocument xamlDoc = CheckTestHelpers.LoadXaml(xamlPath);

        CheckDetailDrawerFooterAndLabels(detailCs, check);
        CheckGridCardsComparativeMetricsAndRating(cardsCs, cardModelsCs, visualsCs, xamlDoc, check);
        CheckFiltersHitTargetsOpacityAndPrimaryCta(filtersCs, cardsCs, dockCs, navCs, detailCs, headerCs, pickerCs, xamlRaw, xamlDoc, check);
        CheckWorkshopMetricFormatContract(check);
    }

    private static void CheckDetailDrawerFooterAndLabels(string detailCs, Action<bool, string> check)
    {
        string initBody = CheckTestHelpers.ExtractMethodBody(detailCs, "private void InitializeDetailDrawer()");
        string updateBody = CheckTestHelpers.ExtractMethodBody(detailCs, "private void UpdateDetailActions(");
        string clearBody = CheckTestHelpers.ExtractMethodBody(detailCs, "private void ClearDetailContent()");
        string bindBody = CheckTestHelpers.ExtractMethodBody(detailCs, "private void BindDetail(");

        // 1. Row 1 hero primary CTA: GlassHeroPrimaryButtonStyle (H=36, full width, no opaque override).
        check(initBody.Contains("GlassHeroPrimaryButtonStyle", StringComparison.Ordinal)
            && !initBody.Contains("WsSearchSubmitButtonStyle", StringComparison.Ordinal)
            && !initBody.Contains("ApplyPrimaryActionStyleBrushes", StringComparison.Ordinal)
            && !initBody.Contains("Height = 34", StringComparison.Ordinal),
            "H3-B Detail: Row 1 primary CTA uses GlassHeroPrimaryButtonStyle (H=36) without opaque brush override");

        // 2. Verb-grouped 3-row symmetric footer (gaps 8px, footer padding 12):
        //    Row 2 (navigate): 打开工坊页 | 本地目录 (full-width span when not installed)
        //    Row 3 (copy): 复制链接 | 复制名称 + 工坊号
        int footerIdx = initBody.IndexOf("var heroPrimaryStyle", StringComparison.Ordinal);
        string footerSection = footerIdx >= 0 ? initBody[footerIdx..] : "";
        check(footerIdx >= 0
            && footerSection.Contains("GlassCompactButtonStyle", StringComparison.Ordinal)
            && footerSection.Contains("var navigateRow = new Grid { ColumnSpacing = 8 };", StringComparison.Ordinal)
            && footerSection.Contains("var copyRow = new Grid { ColumnSpacing = 8 };", StringComparison.Ordinal)
            && footerSection.Contains("Padding = new Thickness(12),", StringComparison.Ordinal)
            && footerSection.Contains("Spacing = 8,", StringComparison.Ordinal)
            && footerSection.Contains("Children = { _detailPrimaryActionBtn, navigateRow, copyRow }", StringComparison.Ordinal)
            && footerSection.Contains("UiText.Get(\"复制名称 + 工坊号\")", StringComparison.Ordinal)
            && !detailCs.Contains("复制壁纸名 + 工坊号", StringComparison.Ordinal)
            && !detailCs.Contains("复制壁纸名 + 号", StringComparison.Ordinal)
            && !footerSection.Contains("Height = 30", StringComparison.Ordinal)
            && !footerSection.Contains("Height = 28", StringComparison.Ordinal),
            "H3-B Detail: Verb-grouped 3-row symmetric footer (8px gaps, 12px padding, GlassCompactButtonStyle, 复制名称 + 工坊号)");

        // 3. No orphan row when not installed: 打开工坊页 spans both columns (2) when uninstalled, 1 when installed.
        check(initBody.Contains("Grid.SetColumnSpan(_detailOpenPageBtn, 2);", StringComparison.Ordinal)
            && updateBody.Contains("Grid.SetColumnSpan(_detailOpenPageBtn, 1);", StringComparison.Ordinal)
            && updateBody.Contains("Grid.SetColumnSpan(_detailOpenPageBtn, 2);", StringComparison.Ordinal)
            && clearBody.Contains("Grid.SetColumnSpan(_detailOpenPageBtn, 2);", StringComparison.Ordinal),
            "H3-B Detail: navigateRow collapses orphan stub via Grid.SetColumnSpan(2) when not installed");

        // 4. Stat label fix + openCollectionBtn CJK clip fix + MetricFormat.Size consistency.
        check(bindBody.Contains("AddStatRow(UiText.Get(\"年龄分级\"), RatingLabel(item.Rating));", StringComparison.Ordinal)
            && !bindBody.Contains("AddStatRow(UiText.Get(\"年龄分级过滤\")", StringComparison.Ordinal)
            && bindBody.Contains("MetricFormat.Size(item.FileSizeBytes)", StringComparison.Ordinal)
            && bindBody.Contains("Style = (Style)Application.Current.Resources[\"GlassCompactButtonStyle\"]", StringComparison.Ordinal)
            && !bindBody.Contains("Height = 28", StringComparison.Ordinal),
            "H3-B Detail: Fixes 年龄分级 stat label, uses MetricFormat.Size, and upgrades openCollectionBtn to GlassCompactButtonStyle");
    }

    private static void CheckGridCardsComparativeMetricsAndRating(
        string cardsCs,
        string cardModelsCs,
        string visualsCs,
        XDocument xamlDoc,
        Action<bool, string> check)
    {
        // 1. Cover rating chip removed; inline non-G rating token wired on Line 1 via CardMetricSlot + GlassControlBrushes.
        check(!cardsCs.Contains("RatingBadge", StringComparison.Ordinal)
            && !cardModelsCs.Contains("RatingBadge", StringComparison.Ordinal)
            && cardsCs.Contains("CardMetricSlot.ApplyRatingToken(", StringComparison.Ordinal)
            && cardsCs.Contains("MetricFormat.WorkshopRatingToken(item.Rating)", StringComparison.Ordinal)
            && cardsCs.Contains("_glassControls.RatingAdultInk", StringComparison.Ordinal)
            && cardsCs.Contains("_glassControls.RatingMatureInk", StringComparison.Ordinal),
            "H3-B Cards: Cover rating chip cut; Line 1 uses inline non-G rating ink token (RatingAdultInk / RatingMatureInk)");

        // 2. Line 1 identity ({Author} left, {Type Res} right) + Line 2 2-slot Tabular metrics (1*:Auto) via MetricFormat/CardMetricSlot.
        string bindCardBody = CheckTestHelpers.ExtractMethodBody(cardsCs, "private void BindCard(");
        check(cardsCs.Contains("new CardMetricSlot(TextAlignment.Left", StringComparison.Ordinal)
            && cardsCs.Contains("new CardMetricSlot(TextAlignment.Right", StringComparison.Ordinal)
            && cardsCs.Contains("subsSlot.TextBlock.Inlines.Add(approvalGapRun);", StringComparison.Ordinal)
            && cardsCs.Contains("subsSlot.TextBlock.Inlines.Add(approvalRun);", StringComparison.Ordinal)
            && bindCardBody.Contains("MetricFormat.Subs(item.Subscriptions", StringComparison.Ordinal)
            && bindCardBody.Contains("MetricFormat.Approval(item.VotesUp, item.VotesDown", StringComparison.Ordinal)
            && bindCardBody.Contains("MetricFormat.Size(item.FileSizeBytes)", StringComparison.Ordinal)
            && bindCardBody.Contains("FormatCardSpec(item)", StringComparison.Ordinal)
            && bindCardBody.Contains("holder.ApprovalGapRun.Text = subs.HasValue && approval.HasValue ? \"  \" : \"\";", StringComparison.Ordinal)
            && !bindCardBody.Contains("WallpaperDiskSize.FormatCompact", StringComparison.Ordinal)
            && !cardsCs.Contains("MetricBestInk", StringComparison.Ordinal)
            && !cardsCs.Contains("GroupMetricHighlights", StringComparison.Ordinal)
            && !cardsCs.Contains("MetricComparisonGroup", StringComparison.Ordinal),
            "H3-B Cards: Line 2 uses 2 fixed Tabular CardMetricSlots (Subs + Approval Run | Size) with zero group-best ink or 3px metric bars");

        // 3. Caption height fits 2-line title + Line 1 + Line 2 without CJK clipping.
        var capMatch = Regex.Match(visualsCs, @"CardCaptionHeight\s*=\s*(\d+)");
        bool captionHeightOk = capMatch.Success
            && int.TryParse(capMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int capH)
            && capH >= 80;
        check(captionHeightOk
            && cardsCs.Contains("MaxLines = 2,", StringComparison.Ordinal)
            && cardsCs.Contains("LineHeight = 18,", StringComparison.Ordinal),
            "H3-B Cards: Caption height >= 80 DIP with 2-line title (LineHeight=18) + Line 1 + Line 2");

        // 4. Card selection checkbox: 30x30 hit wrapper with 18x18 visual box centered inside.
        XElement? selectStyle = CheckTestHelpers.FindXamlByKey(xamlDoc, "WsCardSelectCheckBoxStyle");
        string selectStyleXml = selectStyle?.ToString() ?? "";
        check(selectStyle is not null
            && selectStyleXml.Contains("Width=\"30\"", StringComparison.Ordinal)
            && selectStyleXml.Contains("Height=\"30\"", StringComparison.Ordinal)
            && selectStyleXml.Contains("Width=\"18\"", StringComparison.Ordinal)
            && selectStyleXml.Contains("Height=\"18\"", StringComparison.Ordinal)
            && cardsCs.Contains("WsCardSelectCheckBoxStyle", StringComparison.Ordinal)
            && !cardsCs.Contains("Width = 20, Height = 20", StringComparison.Ordinal),
            "H3-B Cards: Card selection checkbox has 30x30 hit wrapper with centered 18x18 visual box");
    }

    private static void CheckFiltersHitTargetsOpacityAndPrimaryCta(
        string filtersCs,
        string cardsCs,
        string dockCs,
        string navCs,
        string detailCs,
        string headerCs,
        string pickerCs,
        string xamlRaw,
        XDocument xamlDoc,
        Action<bool, string> check)
    {
        // 1. Filters MB inputs upgraded to GlassCompactTextBoxStyle (H=32, Padding 8,0).
        check(filtersCs.Contains("GlassCompactTextBoxStyle", StringComparison.Ordinal)
            && filtersCs.Contains("Padding = new Thickness(8, 0, 8, 0)", StringComparison.Ordinal)
            && !filtersCs.Contains("Padding = new Thickness(8, 5, 6, 5)", StringComparison.Ordinal),
            "H3-B Filters: _customMinMbBox / _customMaxMbBox use GlassCompactTextBoxStyle (H=32, Padding 8,0)");

        // 2. Sweep <30 DIP interactive controls in C# partials (Buttons / ToggleButtons).
        static bool HasSub30InteractiveHeight(string src)
        {
            // Match standalone Height = 20..29 (excluding LineHeight, MinHeight of ProgressBar=3, etc.)
            foreach (Match m in Regex.Matches(src, @"(?<![A-Za-z])Height\s*=\s*(\d+)"))
            {
                int val = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                if (val is >= 20 and < 30)
                {
                    // Allow decorative non-interactive Border/Avatar (e.g. sealBorder) only if line mentions Border/Ellipse
                    int lineStart = src.LastIndexOf('\n', Math.Max(0, m.Index - 1)) + 1;
                    int lineEnd = src.IndexOf('\n', m.Index);
                    string line = lineEnd > lineStart ? src[lineStart..lineEnd] : src[lineStart..];
                    if (line.Contains("sealBorder", StringComparison.Ordinal)
                        || line.Contains("Border", StringComparison.Ordinal))
                        continue;
                    return true;
                }
            }
            return false;
        }

        check(!HasSub30InteractiveHeight(filtersCs)
            && !HasSub30InteractiveHeight(cardsCs)
            && !HasSub30InteractiveHeight(dockCs)
            && !HasSub30InteractiveHeight(navCs)
            && !HasSub30InteractiveHeight(detailCs),
            "H3-B HitTargets: Zero <30 DIP interactive controls remain across Filters/Cards/Dock/Navigation/Detail");

        // 3. Sweep <30 DIP interactive buttons/toggles in WorkshopBrowserWindow.xaml.
        bool anySub30XamlButton = false;
        foreach (XElement el in xamlDoc.Descendants())
        {
            string name = el.Name.LocalName;
            if (name is "Button" or "ToggleButton")
            {
                string? hAttr = CheckTestHelpers.XamlAttr(el, "Height");
                if (hAttr is not null && double.TryParse(hAttr, NumberStyles.Float, CultureInfo.InvariantCulture, out double h) && h < 30.0)
                    anySub30XamlButton = true;
            }
            else if (name == "Style")
            {
                string? targetType = CheckTestHelpers.XamlAttr(el, "TargetType");
                if (targetType is "Button" or "ToggleButton" or "CheckBox")
                {
                    foreach (XElement setter in el.Elements().Where(e => e.Name.LocalName == "Setter"))
                    {
                        if (CheckTestHelpers.XamlAttr(setter, "Property") == "Height"
                            && double.TryParse(CheckTestHelpers.XamlAttr(setter, "Value"), NumberStyles.Float, CultureInfo.InvariantCulture, out double sh)
                            && sh < 30.0)
                        {
                            anySub30XamlButton = true;
                        }
                    }
                }
            }
        }
        check(!anySub30XamlButton,
            "H3-B HitTargets: Zero <30 DIP Button/ToggleButton/CheckBox elements or styles remain in WorkshopBrowserWindow.xaml");

        // 4. Zero Opacity < 0.85 on TextBlock elements in WorkshopBrowserWindow.xaml.
        bool anyLowOpacityText = false;
        foreach (XElement tb in xamlDoc.Descendants().Where(e => e.Name.LocalName == "TextBlock"))
        {
            string? opAttr = CheckTestHelpers.XamlAttr(tb, "Opacity");
            if (opAttr is not null
                && double.TryParse(opAttr, NumberStyles.Float, CultureInfo.InvariantCulture, out double op)
                && op < 0.85)
            {
                anyLowOpacityText = true;
            }
        }
        check(!anyLowOpacityText,
            "H3-B Opacity: Zero TextBlock elements with Opacity < 0.85 remain in WorkshopBrowserWindow.xaml");

        // 5. Primary CTA alignment: ResultsHeader drops opaque OKLCH slab, WsSearchSubmitButtonStyle inherits GlassPrimaryButtonStyle, zero AccentButtonStyle.
        XElement? submitStyle = CheckTestHelpers.FindXamlByKey(xamlDoc, "WsSearchSubmitButtonStyle");
        string? submitBasedOn = submitStyle is not null ? CheckTestHelpers.XamlAttr(submitStyle, "BasedOn") : null;
        check(!headerCs.Contains("_primaryActionBgBrush", StringComparison.Ordinal)
            && !headerCs.Contains("ApplyPrimaryActionStyleBrushes", StringComparison.Ordinal)
            && submitBasedOn is not null && submitBasedOn.Contains("GlassPrimaryButtonStyle", StringComparison.Ordinal)
            && pickerCs.Contains("GlassPrimaryButtonStyle", StringComparison.Ordinal)
            && !xamlRaw.Contains("AccentButtonStyle", StringComparison.Ordinal),
            "H3-B PrimaryCTA: ResultsHeader, XAML, and CreatorPicker align with GlassPrimaryButtonStyle (zero opaque slab / AccentButtonStyle)");
    }

    private static void CheckWorkshopMetricFormatContract(Action<bool, string> check)
    {
        var subs = MetricFormat.Subs(36_000UL, hasCount: true, englishOverride: false);
        var approved = MetricFormat.Approval(94, 6, hasVoteCounts: true, englishOverride: false);
        var smallSample = MetricFormat.Approval(9, 0, hasVoteCounts: true, englishOverride: false);
        var sizeMb = MetricFormat.Size(21L * 1024 * 1024);
        var gToken = MetricFormat.WorkshopRatingToken(WallpaperContentRating.Everyone);
        var pgToken = MetricFormat.WorkshopRatingToken(WallpaperContentRating.Questionable);
        var r18Token = MetricFormat.WorkshopRatingToken(WallpaperContentRating.Mature);

        check(subs.Number == "3.6万" && subs.Unit == "订阅" && subs.UnitRunText == " 订阅"
            && approved.HasValue && approved.Number == "94%"
            && !smallSample.HasValue && smallSample.Tooltip == "+9 / -0"
            && sizeMb.Number == "21.0" && sizeMb.Unit == "MB"
            && !gToken.HasValue
            && pgToken.HasValue && pgToken.Tone == RatingInkTone.Mature
            && r18Token.HasValue && r18Token.Tone == RatingInkTone.Adult,
            "H3-B MetricFormat: Workshop card metrics enforce 3.6万 订阅, VoteCount>=10 honesty gate, 21.0 MB, and non-G inline rating tokens");
    }
}
