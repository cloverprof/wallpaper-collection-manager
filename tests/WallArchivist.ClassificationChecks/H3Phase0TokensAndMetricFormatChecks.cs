using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class H3Phase0TokensAndMetricFormatChecks
{
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace XNs = "http://schemas.microsoft.com/winfx/2006/xaml";

    public static void Run(Action<bool, string> check)
    {
        CheckGlassControlsXaml(check);
        CheckGlassControlTokensAndNoStaticDo(check);
        CheckMetricFormatSubs(check);
        CheckMetricFormatSize(check);
        CheckMetricFormatApprovalAndRating(check);
        CheckMetricComparisonGroup(check);
        CheckUiTextPhase0Keys(check);
        Console.WriteLine("H3 Phase 0 tokens, styles, and MetricFormat checks passed.");
    }

    private static void CheckGlassControlsXaml(Action<bool, string> check)
    {
        string repoRoot = CheckTestHelpers.RequireRepoRoot();
        string xamlPath = Path.Combine(repoRoot, "WallArchivist", "Styles", "GlassControls.xaml");
        var doc = XDocument.Load(xamlPath);
        var root = doc.Root!;

        // 1. Dark Primary CTA rest/hover/pressed alphas (pressed MUST dim below rest: #30 < #40 < #55)
        //    and top-level LinearGradientBrush Fresnel rim mutated in-place by SyncGlassControlBrushes
        var topBrushes = root.Elements(XamlNs + "SolidColorBrush")
            .ToDictionary(e => e.Attribute(XNs + "Key")?.Value ?? "", e => e.Attribute("Color")?.Value ?? "", StringComparer.Ordinal);
        check(topBrushes.GetValueOrDefault("GlassPrimaryBgBrush") == "#409DC8FF"
            && topBrushes.GetValueOrDefault("GlassPrimaryHoverBgBrush") == "#559DC8FF"
            && topBrushes.GetValueOrDefault("GlassPrimaryPressedBgBrush") == "#309DC8FF"
            && topBrushes.GetValueOrDefault("GlassPrimaryFgBrush") == "#F4F8FF"
            && !topBrushes.ContainsKey("GlassPrimaryBorderBrush"),
            "Phase 0: GlassControls.xaml clamps Dark Primary CTA (#40/#55/#30 sink) and removes flat #A8 top-level SolidColorBrush border");

        var topRim = root.Elements(XamlNs + "LinearGradientBrush")
            .FirstOrDefault(e => e.Attribute(XNs + "Key")?.Value == "GlassPrimaryBorderBrush");
        var topRimStops = topRim?.Elements(XamlNs + "GradientStop").ToArray() ?? [];
        check(topRim is not null
            && topRimStops.Length == 2
            && topRimStops[0].Attribute("Color")?.Value == "#669DC8FF"
            && topRimStops[1].Attribute("Color")?.Value == "#209DC8FF",
            "Phase 0: Top-level GlassPrimaryBorderBrush is a LinearGradientBrush Fresnel rim (#669DC8FF -> #209DC8FF)");

        // 2. ThemeDictionaries: RatingAdult/Mature/MetricBest ink brushes across Default/Light/HighContrast
        var themeDicts = root.Element(XamlNs + "ResourceDictionary.ThemeDictionaries")?
            .Elements(XamlNs + "ResourceDictionary")
            .ToDictionary(e => e.Attribute(XNs + "Key")?.Value ?? "", e => e, StringComparer.Ordinal);
        check(themeDicts is not null
            && themeDicts.ContainsKey("Default")
            && themeDicts.ContainsKey("Light")
            && themeDicts.ContainsKey("HighContrast"),
            "Phase 0: GlassControls.xaml defines Default, Light, and HighContrast ThemeDictionaries");

        if (themeDicts is not null)
        {
            var darkDict = themeDicts["Default"];
            foreach (string themeKey in new[] { "Default", "Light", "HighContrast" })
            {
                var td = themeDicts[themeKey];
                var keys = td.Elements().Select(e => e.Attribute(XNs + "Key")?.Value ?? "").ToHashSet(StringComparer.Ordinal);
                check(!keys.Contains("GlassPrimaryBorderBrush")
                    && keys.Contains("RatingAdultInkBrush")
                    && keys.Contains("RatingMatureInkBrush")
                    && keys.Contains("MetricBestInkBrush"),
                    $"Phase 0: ThemeDictionary '{themeKey}' provides RatingAdultInkBrush, RatingMatureInkBrush, MetricBestInkBrush (and leaves GlassPrimaryBorderBrush top-level)");
            }

            var darkInks = darkDict.Elements(XamlNs + "SolidColorBrush")
                .ToDictionary(e => e.Attribute(XNs + "Key")?.Value ?? "", e => e.Attribute("Color")?.Value ?? "", StringComparer.Ordinal);
            check(darkInks["RatingAdultInkBrush"] == "#FF8A80"
                && darkInks["RatingMatureInkBrush"] == "#FFC870"
                && darkInks["MetricBestInkBrush"] == "#9DC8FF",
                "Phase 0: Dark ink brushes match Opus locked crimson #FF8A80, amber #FFC870, and MetricBest #9DC8FF");
        }

        // 3. Styles: GlassPrimaryButtonStyle, GlassHeroPrimaryButtonStyle (H=36), GlassCompactButtonStyle (H=32, Padding=12,0, MinWidth=56)
        var styles = root.Elements(XamlNs + "Style")
            .ToDictionary(e => e.Attribute(XNs + "Key")?.Value ?? "", e => e, StringComparer.Ordinal);

        check(styles.ContainsKey("GlassPrimaryButtonStyle")
            && styles.ContainsKey("GlassHeroPrimaryButtonStyle")
            && styles.ContainsKey("GlassCompactButtonStyle"),
            "Phase 0: GlassControls.xaml exports GlassPrimaryButtonStyle, GlassHeroPrimaryButtonStyle, and GlassCompactButtonStyle");

        var primarySetters = GetSetterMap(styles["GlassPrimaryButtonStyle"]);
        check(primarySetters.GetValueOrDefault("Height") == "32"
            && primarySetters.GetValueOrDefault("Padding") == "14,0"
            && primarySetters.GetValueOrDefault("FontSize") == "13"
            && primarySetters.GetValueOrDefault("FontWeight") == "SemiBold"
            && primarySetters.GetValueOrDefault("BorderBrush") == "{StaticResource GlassPrimaryBorderBrush}"
            && primarySetters.GetValueOrDefault("VerticalContentAlignment") == "Center",
            "Phase 0: GlassPrimaryButtonStyle sets H=32, Padding=14,0, FontSize=13 SemiBold, StaticResource Fresnel border, VCA=Center");

        var heroStyle = styles["GlassHeroPrimaryButtonStyle"];
        var heroSetters = GetSetterMap(heroStyle);
        check(heroStyle.Attribute("BasedOn")?.Value == "{StaticResource GlassPrimaryButtonStyle}"
            && heroSetters.GetValueOrDefault("Height") == "36"
            && heroSetters.GetValueOrDefault("MinHeight") == "36",
            "Phase 0: GlassHeroPrimaryButtonStyle inherits GlassPrimaryButtonStyle with Height=36");

        var compactSetters = GetSetterMap(styles["GlassCompactButtonStyle"]);
        check(compactSetters.GetValueOrDefault("Height") == "32"
            && compactSetters.GetValueOrDefault("MinWidth") == "56"
            && compactSetters.GetValueOrDefault("Padding") == "12,0"
            && compactSetters.GetValueOrDefault("FontSize") == "13"
            && compactSetters.GetValueOrDefault("CornerRadius") == "6"
            && compactSetters.GetValueOrDefault("VerticalContentAlignment") == "Center",
            "Phase 0: GlassCompactButtonStyle sets H=32, MinWidth=56, Padding=12,0, FontSize=13, CornerRadius=6, VCA=Center");
    }

    private static void CheckGlassControlTokensAndNoStaticDo(Action<bool, string> check)
    {
        var accent = new ArgbColor(255, 0x9D, 0xC8, 0xFF);
        var darkSig = MakeThemeSignature(isLight: false);
        var darkPal = SecondaryGlassSurfacePalette.Compute(darkSig);
        var darkTokens = GlassControlTokens.Compute(darkPal, accent);

        check(darkTokens.RatingAdultInk == new ArgbColor(255, 0xFF, 0x8A, 0x80)
            && darkTokens.RatingMatureInk == new ArgbColor(255, 0xFF, 0xC8, 0x70)
            && ContrastRatio(darkTokens.RatingAdultInk, new ArgbColor(255, 0x1B, 0x26, 0x3B)) >= 4.5
            && ContrastRatio(darkTokens.RatingMatureInk, new ArgbColor(255, 0x1B, 0x26, 0x3B)) >= 4.5
            && ContrastRatio(darkTokens.MetricBestInk, new ArgbColor(255, 0x1B, 0x26, 0x3B)) >= 4.5,
            "Phase 0: Dark GlassControlTokens Rating & MetricBest inks pass WCAG >= 4.5:1");

        var lightSig = MakeThemeSignature(isLight: true);
        var lightPal = SecondaryGlassSurfacePalette.Compute(lightSig);
        var lightTokens = GlassControlTokens.Compute(lightPal, accent);
        var lightSurface = new ArgbColor(255, 0xEF, 0xF2, 0xF8);
        check(ContrastRatio(lightTokens.RatingAdultInk, lightSurface) >= 4.5
            && ContrastRatio(lightTokens.RatingMatureInk, lightSurface) >= 4.5
            && ContrastRatio(lightTokens.MetricBestInk, lightSurface) >= 4.5,
            "Phase 0: Light GlassControlTokens Rating & MetricBest inks pass WCAG >= 4.5:1 even with bright accent input");

        // Dark accent passed to Dark mode still lifts MetricBestInk to WCAG >= 4.5:1
        var liftedDarkBest = GlassControlTokens.ComputeMetricBestInk(isLight: false, new ArgbColor(255, 0x18, 0x26, 0x42));
        check(ContrastRatio(liftedDarkBest, new ArgbColor(255, 0x1B, 0x26, 0x3B)) >= 4.5,
            "Phase 0: Dark MetricBestInk lifts overly dark custom accents to >= 4.5:1");

        // Primary CTA token derivation
        var darkCta = GlassControlTokens.ComputePrimaryCta(isLight: false, isTranslucent: true, accent);
        check(darkCta.Background.A == 0x40
            && darkCta.HoverBackground.A == 0x55
            && darkCta.PressedBackground.A == 0x30
            && darkCta.PressedBackground.A < darkCta.Background.A
            && darkCta.RimTop.A == 0x66
            && darkCta.RimBottom.A == 0x20
            && darkCta.Foreground == new ArgbColor(255, 0xF4, 0xF8, 0xFF),
            "Phase 0: Dark Primary CTA computes #40 rest / #55 hover / #30 dim press and #66->#20 Fresnel rim");

        var lightCta = GlassControlTokens.ComputePrimaryCta(isLight: true, isTranslucent: true, new ArgbColor(255, 0x15, 0x55, 0xA0));
        check(lightCta.Background.A >= 0xEB && lightCta.Foreground == new ArgbColor(255, 255, 255, 255),
            "Phase 0: Light Primary CTA uses crisp accessible accent surface with white foreground");

        // Guard: zero static DependencyObjects / Brush fields in GlassControlBrushes.cs & CardMetricText.cs
        string repoRoot = CheckTestHelpers.RequireRepoRoot();
        var staticBrushRegex = new Regex(@"\bstatic\s+(?:readonly\s+)?(?:SolidColorBrush|LinearGradientBrush|Brush|TextBlock|Run)\b");
        foreach (string rel in new[] { Path.Combine("WallArchivist", "Controls", "GlassControlBrushes.cs"), Path.Combine("WallArchivist", "Controls", "CardMetricText.cs") })
        {
            string src = File.ReadAllText(Path.Combine(repoRoot, rel));
            check(!staticBrushRegex.IsMatch(src), $"Phase 0: Zero static DependencyObjects in {Path.GetFileName(rel)}");
        }

        // Guard: CardMetricSlot stretches horizontally + uses TextAlignment so empty <10-vote slots remain hoverable for tooltips
        string cardMetricSrc = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Controls", "CardMetricText.cs"));
        check(cardMetricSrc.Contains("HorizontalAlignment = HorizontalAlignment.Stretch", StringComparison.Ordinal)
            && cardMetricSrc.Contains("TextAlignment = textAlignment", StringComparison.Ordinal),
            "Phase 0: CardMetricSlot stretches horizontally with TextAlignment so empty approval tooltip stays hoverable");

        // Guard: MainPage.Materials.cs SyncGlassControlBrushes wires GlassControlTokens.ComputePrimaryCta,
        // mutates GlassPrimaryBorderBrush GradientStops in-place, and drops legacy 0x70/0xA8 dark primary overrides
        string materialsSrc = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "MainPage.Materials.cs"));
        int syncIdx = materialsSrc.IndexOf("SyncGlassControlBrushes(", StringComparison.Ordinal);
        int nextRegionIdx = syncIdx >= 0 ? materialsSrc.IndexOf("BannerBlendCaptionStops", syncIdx, StringComparison.Ordinal) : -1;
        string syncBody = syncIdx >= 0 && nextRegionIdx > syncIdx
            ? materialsSrc[syncIdx..nextRegionIdx]
            : "";
        check(!string.IsNullOrEmpty(syncBody)
            && materialsSrc.Contains("GlassControlTokens.ComputePrimaryCta(", StringComparison.Ordinal)
            && syncBody.Contains("GlassControlTokens.ComputePrimaryCta(", StringComparison.Ordinal)
            && materialsSrc.Contains("GradientStops[0]", StringComparison.Ordinal)
            && materialsSrc.Contains("GradientStops[1]", StringComparison.Ordinal)
            && materialsSrc.Contains("cta.RimTop", StringComparison.Ordinal)
            && materialsSrc.Contains("cta.RimBottom", StringComparison.Ordinal)
            && !materialsSrc.Contains("SetGlassBrushColor(\"GlassPrimaryBorderBrush\"", StringComparison.Ordinal)
            && !syncBody.Contains("0x70", StringComparison.Ordinal)
            && !syncBody.Contains("0xA8", StringComparison.Ordinal),
            "Phase 0: MainPage.Materials.cs SyncGlassControlBrushes delegates to ComputePrimaryCta, mutates GlassPrimaryBorderBrush GradientStops in-place, and drops 0x70/0xA8");
    }

    private static void CheckMetricFormatSubs(Action<bool, string> check)
    {
        var s2455Zh = MetricFormat.Subs(2455, hasCount: true, englishOverride: false);
        check(s2455Zh.HasValue && s2455Zh.Number == "2,455" && s2455Zh.Unit == "订阅"
            && s2455Zh.UnitRunText == " 订阅" && s2455Zh.FullText == "2,455 订阅",
            $"MetricFormat.Subs(2455, ZH) => '{s2455Zh.FullText}'");

        var s2455En = MetricFormat.Subs(2455, hasCount: true, englishOverride: true);
        check(s2455En.HasValue && s2455En.Number == "2,455" && s2455En.Unit == "subs"
            && s2455En.FullText == "2,455 subs",
            $"MetricFormat.Subs(2455, EN) => '{s2455En.FullText}'");

        var s36kZh = MetricFormat.Subs(36_000, hasCount: true, englishOverride: false);
        check(s36kZh.Number == "3.6万" && s36kZh.Unit == "订阅" && s36kZh.FullText == "3.6万 订阅",
            $"MetricFormat.Subs(36,000, ZH) => '{s36kZh.FullText}'");

        var s36kEn = MetricFormat.Subs(36_000, hasCount: true, englishOverride: true);
        check(s36kEn.Number == "36K" && s36kEn.Unit == "subs" && s36kEn.FullText == "36K subs",
            $"MetricFormat.Subs(36,000, EN) => '{s36kEn.FullText}'");

        var s125mEn = MetricFormat.Subs(1_240_000, hasCount: true, englishOverride: true);
        var s1eZh = MetricFormat.Subs(120_000_000, hasCount: true, englishOverride: false);
        check(s125mEn.Number == "1.2M" && s1eZh.Number == "1.2亿",
            $"MetricFormat.Subs large magnitudes => EN '{s125mEn.Number}', ZH '{s1eZh.Number}'");

        // Boundary rounding promotion: 999_950 -> 1M (never "1000K"), 999_950_000 -> 1B (never "1000M"), 99_999_500 -> 1亿 (never "10000万")
        check(MetricFormat.SubsNumber(999_949, hasCount: true, englishOverride: true) == "999.9K"
            && MetricFormat.SubsNumber(999_950, hasCount: true, englishOverride: true) == "1M"
            && MetricFormat.SubsNumber(999_949_999, hasCount: true, englishOverride: true) == "999.9M"
            && MetricFormat.SubsNumber(999_950_000, hasCount: true, englishOverride: true) == "1B"
            && MetricFormat.SubsNumber(99_999_499, hasCount: true, englishOverride: false) == "9999.9万"
            && MetricFormat.SubsNumber(99_999_500, hasCount: true, englishOverride: false) == "1亿",
            "MetricFormat.SubsNumber promotes rounding boundaries (999_950->1M, 999_950_000->1B, 99_999_500->1亿)");

        var knownZero = MetricFormat.Subs(0, hasCount: true, englishOverride: false);
        var unknownNull = MetricFormat.Subs(0, hasCount: null, englishOverride: false);
        var unknownFalse = MetricFormat.Subs(500, hasCount: false, englishOverride: false);
        check(knownZero.HasValue && knownZero.Number == "0" && knownZero.Unit == "订阅"
            && !unknownNull.HasValue && unknownNull.FullText == ""
            && !unknownFalse.HasValue && unknownFalse.FullText == "",
            "MetricFormat.Subs distinguishes known 0 from unknown (no '—' filler)");
    }

    private static void CheckMetricFormatSize(Action<bool, string> check)
    {
        const ulong kb = 1024UL;
        const ulong mb = 1024UL * 1024UL;
        const ulong gb = 1024UL * 1024UL * 1024UL;

        var sz7 = MetricFormat.Size(7UL * mb);
        check(sz7.HasValue && sz7.Number == "7.0" && sz7.Unit == "MB" && sz7.UnitRunText == " MB" && sz7.FullText == "7.0 MB",
            $"MetricFormat.Size(7 MiB) keeps 1 decimal ('{sz7.FullText}')");

        var sz111 = MetricFormat.Size((ulong)Math.Round(111.2 * mb));
        check(sz111.Number == "111.2" && sz111.Unit == "MB" && sz111.FullText == "111.2 MB",
            $"MetricFormat.Size(111.2 MiB) => '{sz111.FullText}'");

        var sz124 = MetricFormat.Size((ulong)Math.Round(1.24 * gb));
        check(sz124.Number == "1.24" && sz124.Unit == "GB" && sz124.FullText == "1.24 GB",
            $"MetricFormat.Size(1.24 GiB) => '{sz124.FullText}'");

        var sz1gb = MetricFormat.Size(gb);
        check(sz1gb.Number == "1.00" && sz1gb.Unit == "GB",
            $"MetricFormat.Size(1 GiB) keeps 2 decimals ('{sz1gb.FullText}')");

        var sz512kb = MetricFormat.Size(512UL * kb);
        var szTiny = MetricFormat.Size(100UL);
        var szEdgeKb = MetricFormat.Size(mb - 10UL);
        var szEdgeMb = MetricFormat.Size(gb - 10_000UL);
        check(sz512kb.FullText == "512 KB"
            && szTiny.FullText == "1 KB"
            && szEdgeKb.FullText == "1.0 MB"
            && szEdgeMb.FullText == "1.00 GB",
            $"MetricFormat.Size KB & boundary promotions => '{sz512kb.FullText}', '{szTiny.FullText}', '{szEdgeKb.FullText}', '{szEdgeMb.FullText}'");

        var szZero = MetricFormat.Size(0UL);
        var szNeg = MetricFormat.Size(-42L);
        check(!szZero.HasValue && szZero.FullText == "" && !szNeg.HasValue,
            "MetricFormat.Size returns Empty for <= 0 bytes (no '—' filler)");
    }

    private static void CheckMetricFormatApprovalAndRating(Action<bool, string> check)
    {
        // Honesty gate: < 10 votes keeps card face empty while preserving +up / -down tooltip
        var unrated = MetricFormat.Approval(0, 0, hasVoteCounts: true, englishOverride: false);
        var missing = MetricFormat.Approval(50, 1, hasVoteCounts: false, englishOverride: false);
        var small9 = MetricFormat.Approval(9, 0, hasVoteCounts: true, englishOverride: false);
        var small4 = MetricFormat.Approval(3, 1, hasVoteCounts: true, englishOverride: true);
        check(!unrated.HasValue && unrated.Tooltip == ""
            && !missing.HasValue && missing.Tooltip == ""
            && !small9.HasValue && small9.FullText == "" && small9.Tooltip == "+9 / -0"
            && !small4.HasValue && small4.Tooltip == "+3 / -1",
            $"MetricFormat.Approval enforces >=10 vote gate while keeping +up/-down tooltip ('{small9.Tooltip}')");

        // >= 10 votes renders Number + Unit + full tooltip
        var exact10 = MetricFormat.Approval(9, 1, hasVoteCounts: true, englishOverride: false);
        var ratedZh = MetricFormat.Approval(940, 60, hasVoteCounts: true, englishOverride: false);
        var ratedEn = MetricFormat.Approval(940, 60, hasVoteCounts: true, englishOverride: true);
        check(exact10.HasValue && exact10.Number == "90%" && exact10.Unit == "好评"
            && ratedZh.Number == "94%" && ratedZh.Unit == "好评" && ratedZh.FullText == "94% 好评"
            && ratedZh.Tooltip.Contains("+940", StringComparison.Ordinal) && ratedZh.Tooltip.Contains("-60", StringComparison.Ordinal)
            && ratedEn.Number == "94%" && ratedEn.Unit == "positive" && ratedEn.FullText == "94% positive",
            $"MetricFormat.Approval >=10 votes => ZH '{ratedZh.FullText}', EN '{ratedEn.FullText}'");

        // Rating inline ink tokens (G/Safe/Unknown hidden; non-G mapped to Mature/Adult)
        var gLocal = MetricFormat.RatingToken(ArchiveRating.Safe, RatingLabelMode.Local4Tier);
        var mildLocal = MetricFormat.RatingToken(ArchiveRating.Mild, RatingLabelMode.Local4Tier);
        var nsfwLocal = MetricFormat.RatingToken(ArchiveRating.Nsfw, RatingLabelMode.Local4Tier);
        var adultWe = MetricFormat.RatingToken(ArchiveRating.Nsfw, RatingLabelMode.WeNative);
        var mildWe = MetricFormat.RatingToken(ArchiveRating.Mild, RatingLabelMode.WeNative);
        var wsG = MetricFormat.WorkshopRatingToken(WallpaperContentRating.Everyone);
        var wsQ = MetricFormat.WorkshopRatingToken(WallpaperContentRating.Questionable);
        var wsM = MetricFormat.WorkshopRatingToken(WallpaperContentRating.Mature);

        check(!gLocal.HasValue && gLocal.Tone == RatingInkTone.None
            && mildLocal.HasValue && mildLocal.Tone == RatingInkTone.Mature
            && nsfwLocal.HasValue && nsfwLocal.Tone == RatingInkTone.Adult
            && mildWe.Label == "PG-13" && mildWe.Tone == RatingInkTone.Mature
            && adultWe.Label == "R-18" && adultWe.Tone == RatingInkTone.Adult
            && !wsG.HasValue
            && wsQ.Label == "PG-13" && wsQ.Tone == RatingInkTone.Mature
            && wsM.Label == "R-18" && wsM.Tone == RatingInkTone.Adult,
            "MetricFormat.RatingToken hides G and maps PG-13/轻度 -> Mature (amber) and R-18/大尺度 -> Adult (crimson)");
    }

    private static void CheckMetricComparisonGroup(Action<bool, string> check)
    {
        const ulong mb = 1024UL * 1024UL;

        // 1. Typical compilation / comparison set (4.3 MB vs 94.2 MB, 2,455 vs 36,000, honesty-gated approval)
        var items = new MetricComparisonItem[]
        {
            new("a", Subscriptions: 2455, FileSizeBytes: (ulong)Math.Round(4.3 * mb), VotesUp: 1, VotesDown: 0, HasVoteCounts: true, VisualScore: 0.80f),
            new("b", Subscriptions: 36_000, FileSizeBytes: (ulong)Math.Round(94.2 * mb), VotesUp: 960, VotesDown: 40, HasVoteCounts: true, VisualScore: 0.94f),
            new("c", Subscriptions: 12_000, FileSizeBytes: (ulong)Math.Round(21.0 * mb), VotesUp: 85, VotesDown: 15, HasVoteCounts: true, VisualScore: 0.72f)
        };

        var group = MetricComparisonGroup.Compute(items, SizeComparisonPolicy.PreferSmaller);
        check(group.IsBestSubscriptions("b") && !group.IsBestSubscriptions("a") && !group.IsBestSubscriptions("c"),
            "MetricComparisonGroup highlights highest subscriptions ('b')");
        check(group.IsBestApproval("b") && !group.IsBestApproval("a") && !group.IsBestApproval("c"),
            "MetricComparisonGroup enforces >=10 vote gate so 1/1 (100%) never beats 960/1000 (96%)");
        check(group.IsBestSize("a") && !group.IsBestSize("b") && group.SizeMode == SizeHighlightMode.PreferSmallerLargeGap,
            "MetricComparisonGroup PreferSmaller highlights smallest file ('a')");
        check(group.IsBestVisual("b") && !group.IsBestVisual("a"),
            "MetricComparisonGroup highlights highest visual similarity ('b')");

        string sizeTipZh = group.GetSizeTooltip("a", (ulong)Math.Round(4.3 * mb), englishOverride: false);
        string sizeTipEn = group.GetSizeTooltip("a", (ulong)Math.Round(4.3 * mb), englishOverride: true);
        string subTipZh = group.GetSubscriptionTooltip("b", 36_000, hasCount: true, englishOverride: false);
        string subTipEn = group.GetSubscriptionTooltip("b", 36_000, hasCount: true, englishOverride: true);
        check(sizeTipZh == "本组最小，节省 89.9 MB"
            && sizeTipEn == "Smallest in group, saves 89.9 MB"
            && subTipZh == "本组订阅最多"
            && subTipEn == "Most subscribed in this group",
            $"MetricComparisonGroup emits exact Opus tooltips ('{sizeTipZh}' / '{sizeTipEn}', '{subTipZh}')");

        // 2. Full-group ties suppress all highlights; partial ties share highlights
        var fullTie = MetricComparisonGroup.Compute(
        [
            new("x", Subscriptions: 5000, FileSizeBytes: 20 * mb, VotesUp: 90, VotesDown: 10, HasVoteCounts: true, VisualScore: 0.85f),
            new("y", Subscriptions: 5000, FileSizeBytes: 20 * mb, VotesUp: 180, VotesDown: 20, HasVoteCounts: true, VisualScore: 0.85f)
        ]);
        check(fullTie.BestSubscriptionKeys.Count == 0
            && fullTie.BestApprovalKeys.Count == 0
            && fullTie.BestSizeKeys.Count == 0
            && fullTie.BestVisualKeys.Count == 0,
            "MetricComparisonGroup suppresses highlights when all comparable items tie");

        var partialTie = MetricComparisonGroup.Compute(
        [
            new("x", Subscriptions: 5000, FileSizeBytes: 10 * mb, VotesUp: 90, VotesDown: 10, HasVoteCounts: true),
            new("y", Subscriptions: 5000, FileSizeBytes: 10 * mb, VotesUp: 180, VotesDown: 20, HasVoteCounts: true),
            new("z", Subscriptions: 1000, FileSizeBytes: 40 * mb, VotesUp: 50, VotesDown: 50, HasVoteCounts: true)
        ]);
        check(partialTie.BestSubscriptionKeys.SetEquals(["x", "y"])
            && partialTie.BestApprovalKeys.SetEquals(["x", "y"])
            && partialTie.BestSizeKeys.SetEquals(["x", "y"]),
            "MetricComparisonGroup shares highlights on exact ties when a distinct lower item exists");

        // 3. Size policies: PreferLarger & AdaptiveSmallGap
        var closeItems = new MetricComparisonItem[]
        {
            new("s1", FileSizeBytes: 100 * mb),
            new("s2", FileSizeBytes: 110 * mb)
        };
        var preferLarger = MetricComparisonGroup.Compute(closeItems, SizeComparisonPolicy.PreferLarger);
        var adaptiveClose = MetricComparisonGroup.Compute(closeItems, SizeComparisonPolicy.AdaptiveSmallGap);
        var adaptiveWide = MetricComparisonGroup.Compute(
            [new("s1", FileSizeBytes: 100 * mb), new("s2", FileSizeBytes: 200 * mb)],
            SizeComparisonPolicy.AdaptiveSmallGap);
        check(preferLarger.IsBestSize("s2")
            && adaptiveClose.IsBestSize("s2") && adaptiveClose.SizeMode == SizeHighlightMode.PreferLargerSmallGap
            && adaptiveWide.IsBestSize("s1") && adaptiveWide.SizeMode == SizeHighlightMode.PreferSmallerLargeGap,
            "MetricComparisonGroup honors PreferLarger and AdaptiveSmallGap size policies");

        // 4. Edge cases: empty & single-item
        check(MetricComparisonGroup.Compute(null) == MetricComparisonGroup.Empty
            && MetricComparisonGroup.Compute([new("only", Subscriptions: 999, FileSizeBytes: 10 * mb)]) == MetricComparisonGroup.Empty,
            "MetricComparisonGroup returns Empty for null/single-item inputs");
    }

    private static void CheckUiTextPhase0Keys(Action<bool, string> check)
    {
        string repoRoot = CheckTestHelpers.RequireRepoRoot();
        string jsonPath = Path.Combine(repoRoot, "WallArchivist", "Assets", "UiText.json");
        byte[] bytes = File.ReadAllBytes(jsonPath);
        bool hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        string text = Encoding.UTF8.GetString(bytes);
        int loneLf = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n' && (i == 0 || text[i - 1] != '\r'))
                loneLf++;
        }
        check(!hasBom && loneLf == 0, "Phase 0: UiText.json stays UTF-8 no-BOM and pure CRLF");

        using var doc = JsonDocument.Parse(text);
        var en = doc.RootElement.GetProperty("English");
        string[] requiredKeys =
        [
            "年龄分级",
            "另有 {0} 个版本",
            "复制名称 + 工坊号",
            "尚未选择",
            "本组订阅最多",
            "本组最小，节省 {0}"
        ];
        foreach (string key in requiredKeys)
        {
            check(en.TryGetProperty(key, out var val) && !string.IsNullOrWhiteSpace(val.GetString()),
                $"Phase 0: UiText.json English contains '{key}' => '{(en.TryGetProperty(key, out var v) ? v.GetString() : "<missing>")}'");
        }
        check(!en.TryGetProperty("评分少", out _) && !en.TryGetProperty("复制壁纸名 + 号", out _),
            "Phase 0: UiText.json omits Opus-cut keys '评分少' and '复制壁纸名 + 号'");
    }

    private static Dictionary<string, string> GetSetterMap(XElement style) =>
        style.Elements(XamlNs + "Setter")
            .ToDictionary(
                s => s.Attribute("Property")?.Value ?? "",
                s => s.Attribute("Value")?.Value ?? "",
                StringComparer.Ordinal);

    private static SecondaryThemeSignature MakeThemeSignature(bool isLight) => new(
        Material: new WindowMaterialSignature(
            IsLight: isLight,
            Finish: WindowFinish.Glass,
            Translucent: true,
            CanvasColor: isLight ? new ArgbColor(255, 245, 247, 251) : new ArgbColor(255, 16, 25, 43),
            Surface: 0,
            Frost: 60,
            Tint: 40,
            LiveGlassAttached: true),
        PrimaryColor: new ArgbColor(255, 0x9D, 0xC8, 0xFF),
        SurfaceColor: new ArgbColor(255, 27, 38, 59),
        SideColor: new ArgbColor(255, 21, 31, 51),
        TextPrimaryColor: isLight ? new ArgbColor(255, 18, 24, 34) : new ArgbColor(255, 240, 245, 255),
        TextSecondaryColor: isLight ? new ArgbColor(242, 42, 54, 72) : new ArgbColor(242, 171, 189, 220),
        BorderColor: new ArgbColor(40, 221, 230, 255),
        SelectionColor: new ArgbColor(54, 0x9D, 0xC8, 0xFF));

    private static double ContrastRatio(ArgbColor fg, ArgbColor bg)
    {
        double l1 = RelativeLuminance(fg);
        double l2 = RelativeLuminance(bg);
        double lighter = Math.Max(l1, l2);
        double darker = Math.Min(l1, l2);
        return (lighter + 0.05) / (darker + 0.05);
    }

    private static double RelativeLuminance(ArgbColor c)
    {
        static double Lin(byte ch)
        {
            double s = ch / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Lin(c.R) + 0.7152 * Lin(c.G) + 0.0722 * Lin(c.B);
    }
}
