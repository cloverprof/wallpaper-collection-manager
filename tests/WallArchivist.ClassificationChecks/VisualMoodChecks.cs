using System.Diagnostics;
using System.Text.Json;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class VisualMoodChecks
{
    internal static void Run(Action<bool, string> check)
    {
        CheckPixelColorBrightnessAndComplexity(check);
        CheckStyleBankIntegrityThresholdsAndPriors(check);
        CheckSearchSyntaxAliasesAndFacets(check);
        CheckLegacyMoodCompatibilityAndFallback(check);
        CheckDualColumnSelectorAndNoMoodUi(check);
        CheckIndexRoundTripAndIncrementalScan(check);
        CheckRealCpuTinyClipStyleSmoke(check);
    }

    private static void CheckPixelColorBrightnessAndComplexity(Action<bool, string> check)
    {
        // 1. Monochrome grayscale gradient -> exact "monochrome" (never chromatic)
        byte[] bw = MakeGrayscaleGradient(224, 224, minVal: 15, maxVal: 210);
        var bwRes = VisualPixelStyleAnalyzer.AnalyzeBgra(bw, 224, 224);
        check(bwRes.IsMonochrome && bwRes.ColorTones.SequenceEqual(["monochrome"]),
            $"Monochrome grayscale gradient detected cleanly as monochrome (got [{string.Join(",", bwRes.ColorTones)}])");

        // 2. Flat low-contrast muddy gray -> "unclassified" (must NOT dump dim fog into monochrome)
        byte[] flatGray = MakeSolid(224, 224, r: 72, g: 74, b: 78);
        var flatGrayRes = VisualPixelStyleAnalyzer.AnalyzeBgra(flatGray, 224, 224);
        check(!flatGrayRes.IsMonochrome && flatGrayRes.ColorTones.SequenceEqual(["unclassified"]),
            $"Flat low-contrast gray stays unclassified (got [{string.Join(",", flatGrayRes.ColorTones)}])");

        // 3. High-key bright ivory/white minimalist frame -> "ivory", "bright", "minimal"
        byte[] ivory = MakeSolid(224, 224, r: 245, g: 243, b: 238);
        var ivoryRes = VisualPixelStyleAnalyzer.AnalyzeBgra(ivory, 224, 224);
        check(ivoryRes.ColorTones.SequenceEqual(["ivory"])
            && ivoryRes.Brightness == "bright"
            && ivoryRes.Complexity == "minimal",
            $"High-key ivory minimal frame classified accurately (tones=[{string.Join(",", ivoryRes.ColorTones)}], bright={ivoryRes.Brightness}, comp={ivoryRes.Complexity})");

        // 4. Dark deep blue -> "blue" + "dark"
        byte[] darkBlue = MakeSolid(224, 224, r: 16, g: 38, b: 108);
        var darkBlueRes = VisualPixelStyleAnalyzer.AnalyzeBgra(darkBlue, 224, 224);
        check(darkBlueRes.ColorTones.SequenceEqual(["blue"]) && darkBlueRes.Brightness == "dark",
            $"Dark blue frame classified as blue + dark (tones=[{string.Join(",", darkBlueRes.ColorTones)}], bright={darkBlueRes.Brightness})");

        // 5. Balanced mid-tone brightness
        byte[] midTone = MakeSolid(112, 112, r: 120, g: 128, b: 142);
        var midRes = VisualPixelStyleAnalyzer.AnalyzeBgra(midTone, 112, 112);
        check(midRes.Brightness == "balanced",
            $"Mid-tone gray-blue frame classifies as balanced brightness (got {midRes.Brightness}, luma={midRes.MeanLuma:F2})");

        // 6. All remaining chromatic hue bins (single clean dominant bucket)
        (string Expected, byte R, byte G, byte B)[] chromaticCases =
        [
            ("cyan", 24, 196, 212),
            ("red", 198, 28, 32),
            ("pink", 242, 146, 194),
            ("orange", 232, 128, 30),
            ("yellow", 238, 216, 46),
            ("green", 46, 178, 86),
            ("purple", 142, 62, 214)
        ];
        foreach (var (expected, r, g, b) in chromaticCases)
        {
            var res = VisualPixelStyleAnalyzer.AnalyzeBgra(MakeSolid(112, 112, r, g, b), 112, 112);
            check(!res.IsMonochrome && res.ColorTones.SequenceEqual([expected]),
                $"Synthetic RGB({r},{g},{b}) maps cleanly to single ColorTone '{expected}' (got [{string.Join(",", res.ColorTones)}])");
        }

        // 7. Dark moody magenta/wine shadow must NOT be classified as pink
        var darkWine = VisualPixelStyleAnalyzer.AnalyzeBgra(MakeSolid(112, 112, 96, 22, 66), 112, 112);
        check(!darkWine.ColorTones.Contains("pink"),
            $"Dark wine shadow does not misclassify as pink (got [{string.Join(",", darkWine.ColorTones)}])");

        // 8. Dark rainy street (85% near-black + 8% dim blue + 7% dim pink) -> "unclassified"
        byte[] blackRain = MakeMultiBand(224, 224,
        [
            (0.85f, 18, 20, 24),
            (0.08f, 44, 62, 102),
            (0.07f, 128, 66, 98)
        ]);
        var blackRainRes = VisualPixelStyleAnalyzer.AnalyzeBgra(blackRain, 224, 224);
        check(blackRainRes.ColorTones.SequenceEqual(["unclassified"]),
            $"Dark rain scene with minor tinted highlights stays unclassified (got [{string.Join(",", blackRainRes.ColorTones)}])");

        // 9. Foggy hazy gray with weak tint -> "unclassified"
        byte[] foggy = MakeMultiBand(224, 224,
        [
            (0.75f, 118, 124, 128),
            (0.15f, 94, 118, 134),
            (0.10f, 110, 116, 120)
        ]);
        var foggyRes = VisualPixelStyleAnalyzer.AnalyzeBgra(foggy, 224, 224);
        check(foggyRes.ColorTones.SequenceEqual(["unclassified"]),
            $"Foggy low-chroma scene stays unclassified (got [{string.Join(",", foggyRes.ColorTones)}])");

        // 10. Rich 50/50 dual-tone cyan + pink -> "multicolor" (no single dominant winner)
        byte[] dual = MakeVerticalSplit(224, 224, (24, 198, 216), (240, 120, 185));
        var dualRes = VisualPixelStyleAnalyzer.AnalyzeBgra(dual, 224, 224);
        check(dualRes.ColorTones.SequenceEqual(["multicolor"]),
            $"Balanced 50/50 cyan/pink split classifies as multicolor (got [{string.Join(",", dualRes.ColorTones)}])");

        // 11. 4-color vivid scene without clear winner -> "multicolor"
        byte[] rainbow = MakeMultiBand(224, 224,
        [
            (0.25f, 28, 110, 232),
            (0.25f, 238, 132, 32),
            (0.25f, 44, 192, 92),
            (0.25f, 238, 108, 180)
        ]);
        var rainbowRes = VisualPixelStyleAnalyzer.AnalyzeBgra(rainbow, 224, 224);
        check(rainbowRes.ColorTones.SequenceEqual(["multicolor"]),
            $"Four-color vivid scene classifies as multicolor (got [{string.Join(",", rainbowRes.ColorTones)}])");

        // 12. Clear dominant blue (68% blue + 12% orange + 20% gray) -> "blue"
        byte[] blueLead = MakeMultiBand(224, 224,
        [
            (0.68f, 28, 102, 224),
            (0.12f, 230, 132, 38),
            (0.20f, 128, 128, 128)
        ]);
        var blueLeadRes = VisualPixelStyleAnalyzer.AnalyzeBgra(blueLead, 224, 224);
        check(blueLeadRes.ColorTones.SequenceEqual(["blue"]),
            $"Clearly dominant blue scene with minor accent classifies as blue (got [{string.Join(",", blueLeadRes.ColorTones)}])");

        // 13. Complexity separation: minimal (solid + soft gradient) vs moderate vs intricate
        byte[] softGrad = MakeGrayscaleGradient(224, 224, 30, 180);
        var softGradRes = VisualPixelStyleAnalyzer.AnalyzeBgra(softGrad, 224, 224);
        byte[] midComp = MakeModerateScene(224, 224);
        var midCompRes = VisualPixelStyleAnalyzer.AnalyzeBgra(midComp, 224, 224);
        byte[] ornate = MakeOrnatePattern(224, 224);
        var ornateRes = VisualPixelStyleAnalyzer.AnalyzeBgra(ornate, 224, 224);
        check(ivoryRes.Complexity == "minimal"
            && softGradRes.Complexity == "minimal"
            && midCompRes.Complexity == "moderate"
            && ornateRes.Complexity == "intricate"
            && ornateRes.ComplexityScore > midCompRes.ComplexityScore
            && midCompRes.ComplexityScore > softGradRes.ComplexityScore,
            $"Complexity separates minimal ({ivoryRes.ComplexityScore:F2}/{softGradRes.ComplexityScore:F2}) < moderate ({midCompRes.ComplexityScore:F2}) < intricate ({ornateRes.ComplexityScore:F2})");

        // 14. Sub-5ms pixel latency sanity check (averaged over 20 runs after warmup)
        _ = VisualPixelStyleAnalyzer.AnalyzeBgra(ornate, 224, 224);
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 20; i++)
            _ = VisualPixelStyleAnalyzer.AnalyzeBgra(ornate, 224, 224);
        sw.Stop();
        double msPerImage = sw.Elapsed.TotalMilliseconds / 20.0;
        check(msPerImage < 5.0, $"Deterministic pixel analyzer stays ultra-fast ({msPerImage:F2} ms/image on 224x224)");
    }

    private static void CheckStyleBankIntegrityThresholdsAndPriors(Action<bool, string> check)
    {
        check(VisualStyleTaxonomy.ColorTones.Length == 12
            && VisualStyleTaxonomy.ColorTones.Any(t => t.Id == VisualStyleTaxonomy.MultiColorId && t.Name == "多彩")
            && VisualStyleTaxonomy.ColorTones.Any(t => t.Id == VisualStyleTaxonomy.UnclassifiedId && t.Name == "未分类")
            && VisualStyleTaxonomy.BrightnessLevels.Length == 3
            && VisualStyleTaxonomy.ComplexityLevels.Length == 3
            && VisualStyleTaxonomy.StyleScales.Length == 15
            && VisualStyleTaxonomy.StyleScales.Any(s => s.Id == VisualStyleTaxonomy.UnclassifiedId && s.Name == "未分类"),
            "VisualStyleTaxonomy defines 12 ColorTone (incl. 多彩 & 未分类), 3 Brightness, 3 Complexity, and 15 StyleScale (14 + 未分类)");

        check(!VisualStyleTaxonomy.IsVisualFacet(FacetKind.Mood),
            "FacetKind.Mood is excluded from VisualStyleTaxonomy.IsVisualFacet");

        // Natural plain Chinese display names (no AI four-character clichés)
        check(VisualStyleTaxonomy.DisplayName(FacetKind.StyleScale, "anime-fresh") == "二次元插画"
            && VisualStyleTaxonomy.DisplayName(FacetKind.StyleScale, "chinese-ink") == "古风"
            && VisualStyleTaxonomy.DisplayName(FacetKind.StyleScale, "minimal-abstract") == "极简"
            && VisualStyleTaxonomy.DisplayName(FacetKind.StyleScale, "dark-gothic") == "暗黑"
            && VisualStyleTaxonomy.DisplayName(FacetKind.StyleScale, "nature-ecology") == "自然风景"
            && VisualStyleTaxonomy.DisplayName(FacetKind.StyleScale, "urban-city") == "城市街景"
            && VisualStyleTaxonomy.DisplayName(FacetKind.StyleScale, "grand-epic") == "大场面",
            "StyleScale uses natural plain Chinese display names while keeping underlying bank IDs intact");

        string bankPath = LocalVisionModels.ResolvePath(LocalVisionModels.VibeBankFile);
        check(File.Exists(bankPath), "Precomputed visual-vibe-bank.json exists in Assets/Models");
        long bankBytes = new FileInfo(bankPath).Length;
        check(bankBytes is > 10_000 and <= 120_000,
            $"visual-vibe-bank.json stays compact ({bankBytes:N0} bytes <= 120 KB)");

        string modelsDir = Path.GetDirectoryName(bankPath)!;
        using var encoder = new LocalVisualClassifier(modelsDir, TimeSpan.FromMilliseconds(150));
        var vibe = new VisualVibeClassifier(encoder, modelsDir);
        var bankStyles = vibe.SupportedStyleIds().ToHashSet(StringComparer.Ordinal);

        check(bankStyles.Count == 14
            && VisualStyleTaxonomy.StyleScales
                .Where(s => s.Id != VisualStyleTaxonomy.UnclassifiedId)
                .All(s => bankStyles.Contains(s.Id)),
            "visual-vibe-bank.json covers all 14 semantic StyleScale prototypes");

        // Pixel-prior calibration check
        var minimalPx = VisualPixelStyleAnalyzer.AnalyzeBgra(MakeSolid(112, 112, 242, 242, 242), 112, 112);
        var ornatePx = VisualPixelStyleAnalyzer.AnalyzeBgra(MakeOrnatePattern(112, 112), 112, 112);
        check(VisualVibeClassifier.ComputeStylePrior("minimal-abstract", minimalPx) > VisualVibeClassifier.ComputeStylePrior("minimal-abstract", ornatePx) + 0.03f,
            "Minimal-abstract style prior boosts minimalist frames and suppresses ornate busy frames");

        // Strict Top-1 confidence + Top-1/Top-2 margin gates (never force uncertain Top-1)
        float[] e0 = MakeBasisVector(VisualVibeClassifier.EmbeddingDim, 0);
        float[] e1 = MakeBasisVector(VisualVibeClassifier.EmbeddingDim, 1);
        float[] e2 = MakeBasisVector(VisualVibeClassifier.EmbeddingDim, 2);
        (string Id, float[] Vector)[] toyBank = [("anime-fresh", e0), ("urban-city", e1), ("nature-ecology", e2)];

        // Case A: weak raw cosine (0.22 < 0.235) even with positive minimal-abstract prior -> empty (unclassified)
        float[] weakQuery = MakeCombinedVector(e0, 0.22f, e1, 0.05f);
        var weakRes = VisualVibeClassifier.SelectConfidentTopStyle(
            weakQuery, [("minimal-abstract", e0), ("urban-city", e1)], 24f, minimalPx,
            VisualVibeClassifier.MinStyleRawCosine, VisualVibeClassifier.MinStyleAdjustedScore,
            VisualVibeClassifier.MinStyleLeadMargin, VisualVibeClassifier.MinStyleProbability);
        check(weakRes.Length == 0,
            "Style classifier returns empty (unclassified) when raw cosine is below strict floor even with positive prior");

        // Case B: strong cosine (0.28) but near-tie Top-1 vs Top-2 (margin 0.008 < 0.018) -> empty (unclassified)
        float[] tieQuery = MakeCombinedVector(e0, 0.28f, e1, 0.272f);
        var tieRes = VisualVibeClassifier.SelectConfidentTopStyle(
            tieQuery, toyBank, 24f, midPx(),
            VisualVibeClassifier.MinStyleRawCosine, VisualVibeClassifier.MinStyleAdjustedScore,
            VisualVibeClassifier.MinStyleLeadMargin, VisualVibeClassifier.MinStyleProbability);
        check(tieRes.Length == 0,
            "Style classifier returns empty (unclassified) when Top-1 vs Top-2 margin is too narrow");

        // Case C: strong cosine (0.31) with clear lead (0.04 >= 0.018) -> single confident winner
        float[] clearQuery = MakeCombinedVector(e0, 0.31f, e1, 0.22f);
        var clearRes = VisualVibeClassifier.SelectConfidentTopStyle(
            clearQuery, toyBank, 24f, midPx(),
            VisualVibeClassifier.MinStyleRawCosine, VisualVibeClassifier.MinStyleAdjustedScore,
            VisualVibeClassifier.MinStyleLeadMargin, VisualVibeClassifier.MinStyleProbability);
        check(clearRes.Length == 1 && clearRes[0].Id == "anime-fresh",
            $"Style classifier returns single confident winner when floor & margin pass (got {clearRes.FirstOrDefault().Id})");

        VisualPixelAnalysis midPx() => VisualPixelStyleAnalyzer.AnalyzeBgra(MakeModerateScene(64, 64), 64, 64);
    }

    private static void CheckSearchSyntaxAliasesAndFacets(Action<bool, string> check)
    {
        var rules = new ClassificationRules(ClassificationRules.CurrentVersion, [], [], null);
        var inputs = new[]
        {
            new ClassificationInput("p1", "1001", "Rainy Blue Window", null, "scene", [], [], "a", "A"),
            new ClassificationInput("p2", "1002", "Ink Mountain", null, "image", [], [], "a", "A"),
            new ClassificationInput("p3", "1003", "Grand Castle", null, "video", [], [], "b", "B"),
            new ClassificationInput("p4", "1004", "Ambiguous Scene", null, "scene", [], [], "b", "B")
        };

        var visualMap = new Dictionary<string, VisualStyleEntry>(StringComparer.OrdinalIgnoreCase)
        {
            ["workshop:1001"] = new()
            {
                ColorTones = ["blue"],
                Brightness = "dark",
                Complexity = "moderate",
                StyleScales = ["urban-city"],
                HasSemantic = true
            },
            ["workshop:1002"] = new()
            {
                ColorTones = ["monochrome"],
                Brightness = "bright",
                Complexity = "minimal",
                StyleScales = ["chinese-ink"],
                HasSemantic = true
            },
            ["workshop:1003"] = new()
            {
                ColorTones = ["multicolor"],
                Brightness = "balanced",
                Complexity = "intricate",
                StyleScales = ["grand-epic"],
                HasSemantic = true
            },
            ["workshop:1004"] = new()
            {
                ColorTones = ["unclassified"],
                Brightness = "dark",
                Complexity = "moderate",
                StyleScales = [],
                HasSemantic = true
            }
        };

        var index = new ClassificationIndex(inputs, rules, visualMap);

        WallpaperSearchContext Ctx(string path, string wid, string title) => new(
            new WallpaperInfo { ProjectJsonPath = path, WorkshopId = wid, Title = title },
            index,
            [],
            TextKey.Normalize,
            false, false, false, 0,
            VisualStyle: visualMap[$"workshop:{wid}"]);

        var c1 = Ctx("p1", "1001", "Rainy Blue Window");
        var c2 = Ctx("p2", "1002", "Ink Mountain");
        var c3 = Ctx("p3", "1003", "Grand Castle");
        var c4 = Ctx("p4", "1004", "Ambiguous Scene");

        check(WallpaperSearchQuery.Parse("色调:黑白").Matches(c2) && !WallpaperSearchQuery.Parse("色调:黑白").Matches(c1),
            "Search syntax '色调:黑白' matches monochrome cleanly");
        check(WallpaperSearchQuery.Parse("色调:多彩").Matches(c3) && !WallpaperSearchQuery.Parse("色调:多彩").Matches(c1),
            "Search syntax '色调:多彩' matches multicolor cleanly");
        check(WallpaperSearchQuery.Parse("色调:未分类").Matches(c4) && !WallpaperSearchQuery.Parse("色调:未分类").Matches(c1),
            "Search syntax '色调:未分类' matches unclassified tone cleanly");
        check(WallpaperSearchQuery.Parse("画风:未分类").Matches(c4) && !WallpaperSearchQuery.Parse("画风:未分类").Matches(c1),
            "Empty StyleScales maps to searchable '画风:未分类'");
        check(WallpaperSearchQuery.Parse("繁简:丰富 场面:大场面").Matches(c3) && !WallpaperSearchQuery.Parse("繁简:丰富 场面:大场面").Matches(c2),
            "Plain Chinese aliases '繁简:丰富 场面:大场面' match intricate grand-epic wallpapers");
        check(WallpaperSearchQuery.Parse("风格:古风").Matches(c2) && !WallpaperSearchQuery.Parse("风格:古风").Matches(c3),
            "Query '风格:古风' matches chinese-ink");
        check(WallpaperSearchQuery.Parse("tone:blue brightness:dark -complexity:minimal").Matches(c1)
            && !WallpaperSearchQuery.Parse("tone:blue brightness:dark -complexity:minimal").Matches(c2),
            "English visual search syntax and negation work seamlessly");

        // Mood syntax is no longer mapped as a dedicated search field
        check(!WallpaperSearchQuery.IsKnownFieldPrefix("mood") && !WallpaperSearchQuery.IsKnownFieldPrefix("氛围"),
            "Deprecated mood/氛围 search field prefixes are removed");

        var toneOptions = index.Options(FacetKind.ColorTone, ["p1", "p2", "p3", "p4"], []);
        check(toneOptions.Count == 4
            && toneOptions.Any(o => o.Key == new FacetKey(FacetKind.ColorTone, "multicolor") && o.Name == "多彩")
            && toneOptions.Any(o => o.Key == new FacetKey(FacetKind.ColorTone, "unclassified") && o.Name == "未分类"),
            "ClassificationIndex surfaces ColorTone folders including 多彩 and 未分类");

        var styleOptions = index.Options(FacetKind.StyleScale, ["p1", "p2", "p3", "p4"], []);
        check(styleOptions.Any(o => o.Key == new FacetKey(FacetKind.StyleScale, "unclassified") && o.Name == "未分类"),
            "ClassificationIndex surfaces 未分类 StyleScale folder for empty StyleScales");

        check(!WallpaperTagOverrides.CanEdit(new FacetKey(FacetKind.ColorTone, "blue"))
            && !WallpaperTagOverrides.CanEdit(new FacetKey(FacetKind.Mood, "melancholic"))
            && !WallpaperTagOverrides.CanEdit(new FacetKey(FacetKind.StyleScale, "grand-epic")),
            "Visual style facets and deprecated Mood stay blocked from manual overrides");
    }

    private static void CheckLegacyMoodCompatibilityAndFallback(Action<bool, string> check)
    {
        var temp = Directory.CreateTempSubdirectory("wallarchivist-legacy-mood-");
        try
        {
            // 1. Legacy v1 visual-style-index.json with "moods" loads without throwing and triggers rescan
            string v1Path = Path.Combine(temp.FullName, VisualStyleIndex.FileName);
            File.WriteAllText(v1Path, """
            {
              "version": 1,
              "entries": {
                "workshop:101": {
                  "colorTones": ["blue"],
                  "brightness": "dark",
                  "complexity": "moderate",
                  "moods": ["melancholic", "dreamy"],
                  "styleScales": ["urban-city"],
                  "previewWriteTicks": 100,
                  "previewLength": 50,
                  "analyzerVersion": 1,
                  "hasSemantic": true
                }
              }
            }
            """);
            var v1Index = new VisualStyleIndex(temp.FullName);
            check(v1Index.Count == 0 && !v1Index.IsUpToDate("workshop:101", 100, 50, requireSemantic: true),
                "Legacy v1 visual-style-index.json containing moods loads without throwing and forces clean v2 rescan");

            // 2. A v2 document carrying an unexpected legacy "moods" property ignores it smoothly
            File.WriteAllText(v1Path, """
            {
              "version": 2,
              "entries": {
                "workshop:102": {
                  "colorTones": ["cyan"],
                  "brightness": "bright",
                  "complexity": "minimal",
                  "moods": ["fresh-breezy"],
                  "styleScales": ["anime-fresh"],
                  "previewWriteTicks": 200,
                  "previewLength": 80,
                  "analyzerVersion": 2,
                  "hasSemantic": true
                }
              }
            }
            """);
            var v2Index = new VisualStyleIndex(temp.FullName);
            check(v2Index.Count == 1 && v2Index.TryGet("workshop:102", out var e102)
                && e102.ColorTones.SequenceEqual(["cyan"]) && e102.StyleScales.SequenceEqual(["anime-fresh"]),
                "v2 visual-style-index.json smoothly ignores extra legacy moods property without throwing");

            // 3. Verify FacetKind enum numeric stability (Mood=12, StyleScale=13)
            check((int)FacetKind.Mood == 12 && (int)FacetKind.StyleScale == 13,
                "FacetKind numeric values remain stable so legacy integer JSON never shifts StyleScale");

            // 4. Legacy SavedGalleryView containing Mood in Folders & Groupings strips Mood safely
            var legacyView = JsonSerializer.Deserialize<SavedGalleryView>("""
            {
              "name": "Old Mood View",
              "folders": [
                { "key": { "kind": 12, "id": "melancholic" }, "name": "忧郁静谧" }
              ],
              "groupings": { "0": 12, "1": 13 },
              "ratingMode": 0,
              "missingCharacterOnly": false,
              "searchText": "",
              "folderSearch": "",
              "classificationOpen": true,
              "showWallpapers": false,
              "sortRules": []
            }
            """, ClassificationRules.JsonOptions)!;
            var normView = SavedGalleryView.Normalize([legacyView]).Single();
            check(normView.Folders.Length == 0
                && !normView.Groupings.ContainsKey(0)
                && normView.Groupings.TryGetValue(1, out var keptStyle) && keptStyle == FacetKind.StyleScale,
                "Legacy SavedGalleryView strips Mood folder/grouping while preserving StyleScale=13");

            // 5. Legacy SmartSetQuery strips Mood cleanly
            var legacySmart = JsonSerializer.Deserialize<SmartSetQuery>("""
            {
              "folders": [
                { "key": { "kind": 0, "id": "waves" }, "name": "鸣潮" },
                { "key": { "kind": 12, "id": "dreamy" }, "name": "梦幻唯美" }
              ],
              "groupings": { "0": 12, "1": 13 },
              "committedTokens": [],
              "folderSearch": "",
              "classificationOpen": true,
              "showWallpapers": false,
              "ageRatings": 15,
              "missingCharacterOnly": false,
              "unclassifiedOnly": false,
              "themeCachedOnly": false,
              "workshopFavoriteFilter": false,
              "workshopFavoriteIds": null,
              "sortRules": null
            }
            """, ClassificationRules.JsonOptions)!;
            var normSmart = SmartSetQuery.Normalize(legacySmart);
            check(normSmart.Folders.Length == 1 && normSmart.Folders[0].Key == new FacetKey(FacetKind.Work, "waves")
                && !normSmart.Groupings.ContainsKey(0)
                && normSmart.Groupings[1] == FacetKind.StyleScale,
                "Legacy SmartSetQuery truncates Mood breadcrumb cleanly and preserves StyleScale=13");

            // 6. Legacy SessionState containing Mood falls back cleanly to Work at depth 0
            string sessionDir = Path.Combine(temp.FullName, "session");
            Directory.CreateDirectory(sessionDir);
            using var sessionStore = new SessionStateStore(sessionDir);
            File.WriteAllText(sessionStore.FilePath, """
            {
              "schemaVersion": 1,
              "classificationFolders": [
                { "key": { "kind": 12, "id": "melancholic" }, "name": "忧郁静谧" }
              ],
              "classificationGroupings": { "0": 12, "1": 13 }
            }
            """);
            var loadedSession = sessionStore.Load();
            check(loadedSession is not null
                && loadedSession.ClassificationFolders.Length == 0
                && !loadedSession.ClassificationGroupings.ContainsKey(0)
                && loadedSession.ClassificationGroupings[1] == FacetKind.StyleScale,
                "Legacy SessionState strips Mood safely without throwing");

            var folderPath = new ClassificationFolderPath();
            folderPath.RestoreGroupings(new Dictionary<int, FacetKind> { [0] = FacetKind.Mood });
            check(folderPath.Grouping == FacetKind.Work && !folderPath.CanGroupBy(FacetKind.Mood) && !folderPath.TrySetGrouping(FacetKind.Mood),
                "ClassificationFolderPath falls back from legacy Mood grouping to Work");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static void CheckDualColumnSelectorAndNoMoodUi(Action<bool, string> check)
    {
        var allActive = ClassificationFolderPath.RegularDimensions
            .Concat(ClassificationFolderPath.VisualDimensions)
            .ToArray();
        var expectedActive = Enum.GetValues<FacetKind>().Where(k => k != FacetKind.Mood).ToArray();
        check(!allActive.Contains(FacetKind.Mood)
            && allActive.Distinct().Count() == allActive.Length
            && allActive.Length == expectedActive.Length
            && expectedActive.All(allActive.Contains),
            "Dual-column dimension catalog partitions all active FacetKinds with zero Mood and zero duplicates");

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "WallArchivist", "Views", "MainPage.xaml")))
            dir = dir.Parent;
        check(dir is not null, "Locate repository root for MainPage.xaml dual-column selector check");
        string mainXaml = File.ReadAllText(Path.Combine(dir!.FullName, "WallArchivist", "Views", "MainPage.xaml"));
        string mainCs = File.ReadAllText(Path.Combine(dir.FullName, "WallArchivist", "Views", "MainPage.xaml.cs"));
        string classCs = File.ReadAllText(Path.Combine(dir.FullName, "WallArchivist", "Views", "MainPage.Classification.cs"));

        check(!mainXaml.Contains("<ComboBox x:Name=\"ClassificationKind\"", StringComparison.Ordinal)
            && mainXaml.Contains("<DropDownButton x:Name=\"ClassificationKind\"", StringComparison.Ordinal)
            && mainXaml.Contains("x:Name=\"ClassificationRegularColumn\"", StringComparison.Ordinal)
            && mainXaml.Contains("x:Name=\"ClassificationVisualColumn\"", StringComparison.Ordinal),
            "MainPage.xaml wires ClassificationKind as a dual-column DropDownButton instead of ComboBox");

        int flyoutStart = mainXaml.IndexOf("x:Name=\"ClassificationKindFlyout\"", StringComparison.Ordinal);
        int flyoutEnd = flyoutStart >= 0 ? mainXaml.IndexOf("</Flyout>", flyoutStart, StringComparison.Ordinal) : -1;
        string flyoutMarkup = flyoutStart >= 0 && flyoutEnd > flyoutStart ? mainXaml[flyoutStart..flyoutEnd] : "";
        check(flyoutMarkup.Length > 0 && !flyoutMarkup.Contains("ScrollViewer", StringComparison.Ordinal),
            "ClassificationKindFlyout contains zero ScrollViewer so it renders without vertical scrollbars");

        check(mainCs.Contains("UiFlyouts.Decorate(ClassificationKindFlyout)", StringComparison.Ordinal),
            "MainPage.xaml.cs decorates ClassificationKindFlyout via UiFlyouts.Decorate");
        check(!classCs.Contains("FacetKind.Mood", StringComparison.Ordinal) && !classCs.Contains("情绪氛围", StringComparison.Ordinal),
            "MainPage.Classification.cs has zero Mood dimension references");
    }

    private static void CheckIndexRoundTripAndIncrementalScan(Action<bool, string> check)
    {
        var temp = Directory.CreateTempSubdirectory("wallarchivist-visual-v2-");
        try
        {
            string img1 = Path.Combine(temp.FullName, "a.bin");
            string img2 = Path.Combine(temp.FullName, "b.bin");
            File.WriteAllBytes(img1, [1, 2, 3, 4]);
            File.WriteAllBytes(img2, [5, 6, 7, 8, 9]);

            var index = new VisualStyleIndex(temp.FullName);
            check(index.Count == 0, "Fresh VisualStyleIndex starts empty");

            string noModelsDir = Path.Combine(temp.FullName, "no-models");
            using var noEncoder = new LocalVisualClassifier(noModelsDir, TimeSpan.FromMilliseconds(100));
            var pixelOnlyClassifier = new VisualVibeClassifier(noEncoder, noModelsDir);

            int decodeCalls = 0;
            Task<(int Width, int Height, byte[] Bgra)?> FakeDecode(string path, CancellationToken _)
            {
                decodeCalls++;
                byte[] frame = path == img1
                    ? MakeSolid(64, 64, 20, 48, 120)
                    : MakeGrayscaleGradient(64, 64, 10, 220);
                return Task.FromResult<(int, int, byte[])?>((64, 64, frame));
            }

            VisualVibeCandidate[] candidates =
            [
                new("workshop:2001", img1),
                new("workshop:2002", img2)
            ];

            var r1 = VisualVibeScanner.ScanAsync(candidates, index, pixelOnlyClassifier, FakeDecode).GetAwaiter().GetResult();
            check(r1.ScannedCount == 2 && r1.SkippedUpToDateCount == 0 && decodeCalls == 2 && File.Exists(index.FilePath),
                "First visual scan indexes both items and persists v2 visual-style-index.json atomically");

            string rawJson = File.ReadAllText(index.FilePath);
            check(rawJson.Contains("\"version\":2", StringComparison.Ordinal)
                && rawJson.Contains("\"analyzerVersion\":2", StringComparison.Ordinal)
                && !rawJson.Contains("moods", StringComparison.OrdinalIgnoreCase),
                "Persisted v2 visual-style-index.json uses version 2 and omits moods completely");

            var reloaded = new VisualStyleIndex(temp.FullName);
            check(reloaded.Count == 2
                && reloaded.TryGet("workshop:2001", out var e1) && e1.ColorTones.SequenceEqual(["blue"]) && e1.Brightness == "dark"
                && reloaded.TryGet("workshop:2002", out var e2) && e2.ColorTones.SequenceEqual(["monochrome"]),
                "VisualStyleIndex v2 JSON round-trip restores exact ColorTone and Brightness entries");

            decodeCalls = 0;
            var r2 = VisualVibeScanner.ScanAsync(candidates, reloaded, pixelOnlyClassifier, FakeDecode).GetAwaiter().GetResult();
            check(r2.ScannedCount == 0 && r2.SkippedUpToDateCount == 2 && decodeCalls == 0,
                "Incremental visual scan skips unchanged wallpapers with zero image decodes");

            File.WriteAllBytes(img1, [1, 2, 3, 4, 5, 6, 7]);
            var r3 = VisualVibeScanner.ScanAsync(candidates, reloaded, pixelOnlyClassifier, FakeDecode).GetAwaiter().GetResult();
            check(r3.ScannedCount == 1 && r3.SkippedUpToDateCount == 1 && decodeCalls == 1,
                "Incremental scan re-analyzes only wallpapers whose preview file changed");

            File.WriteAllText(index.FilePath, "{corrupted");
            var recovered = new VisualStyleIndex(temp.FullName);
            check(recovered.Count == 2, "VisualStyleIndex recovers cleanly from .previous backup when primary file is corrupted");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static void CheckRealCpuTinyClipStyleSmoke(Action<bool, string> check)
    {
        string modelsDir = Path.GetDirectoryName(LocalVisionModels.ResolvePath(LocalVisionModels.VibeBankFile))!;
        using var encoder = new LocalVisualClassifier(modelsDir, TimeSpan.FromMilliseconds(200));
        var vibe = new VisualVibeClassifier(encoder, modelsDir);
        check(!encoder.IsSessionLoaded && vibe.IsSemanticAvailable,
            "VisualVibeClassifier shares lazy unloaded TinyCLIP session before first call");

        byte[] frame = MakeDarkBlueNightScene(224, 224);
        var res = vibe.AnalyzeBgra(frame, 224, 224);
        check(res.UsedSemanticModel
            && res.Pixel.ColorTones.SequenceEqual(["blue"])
            && res.Pixel.Brightness == "dark"
            && res.StyleScales.Length <= 1
            && encoder.IsSessionLoaded,
            $"Real CPU single-pass TinyCLIP style smoke succeeded (style={(res.StyleScales.Length > 0 ? res.StyleScales[0].Id : "unclassified")})");

        encoder.UnloadSession();
        check(!encoder.IsSessionLoaded, "Shared TinyCLIP session unloads cleanly after style smoke test");
    }

    private static float[] MakeBasisVector(int dim, int index)
    {
        var v = new float[dim];
        v[index] = 1f;
        return v;
    }

    private static float[] MakeCombinedVector(float[] a, float ca, float[] b, float cb)
    {
        float[] v = new float[a.Length];
        double remSq = Math.Max(0.0, 1.0 - (ca * ca + cb * cb));
        float rem = (float)Math.Sqrt(remSq);
        for (int i = 0; i < v.Length; i++) v[i] = a[i] * ca + b[i] * cb;
        v[^1] += rem;
        return v;
    }

    private static byte[] MakeSolid(int w, int h, byte r, byte g, byte b)
    {
        byte[] bgra = new byte[w * h * 4];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            bgra[i] = b; bgra[i + 1] = g; bgra[i + 2] = r; bgra[i + 3] = 255;
        }
        return bgra;
    }

    private static byte[] MakeGrayscaleGradient(int w, int h, byte minVal, byte maxVal)
    {
        byte[] bgra = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            byte v = (byte)(minVal + (maxVal - minVal) * y / Math.Max(1, h - 1));
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                bgra[i] = v; bgra[i + 1] = v; bgra[i + 2] = v; bgra[i + 3] = 255;
            }
        }
        return bgra;
    }

    private static byte[] MakeVerticalSplit(int w, int h, (byte R, byte G, byte B) left, (byte R, byte G, byte B) right)
    {
        byte[] bgra = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                var c = x < w / 2 ? left : right;
                int i = (y * w + x) * 4;
                bgra[i] = c.B; bgra[i + 1] = c.G; bgra[i + 2] = c.R; bgra[i + 3] = 255;
            }
        }
        return bgra;
    }

    private static byte[] MakeMultiBand(int w, int h, (float Fraction, byte R, byte G, byte B)[] bands)
    {
        byte[] bgra = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            float t = (y + 0.5f) / h;
            float acc = 0f;
            var c = bands[^1];
            for (int b = 0; b < bands.Length; b++)
            {
                acc += bands[b].Fraction;
                if (t <= acc)
                {
                    c = bands[b];
                    break;
                }
            }
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                bgra[i] = c.B; bgra[i + 1] = c.G; bgra[i + 2] = c.R; bgra[i + 3] = 255;
            }
        }
        return bgra;
    }

    private static byte[] MakeModerateScene(int w, int h)
    {
        // Structured sky/horizon/blocks scene that lands cleanly in moderate complexity (0.40..0.68).
        byte[] bgra = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                byte r, g, b;
                if (y < h / 2)
                {
                    r = (byte)(60 + y * 90 / h);
                    g = (byte)(120 + y * 70 / h);
                    b = (byte)(210 - y * 30 / h);
                }
                else
                {
                    int block = ((x / 16) + (y / 16)) & 1;
                    r = block == 0 ? (byte)54 : (byte)92;
                    g = block == 0 ? (byte)86 : (byte)132;
                    b = block == 0 ? (byte)64 : (byte)96;
                }
                if (x > w / 3 && x < w * 2 / 3 && y > h / 4 && y < h * 3 / 4 && ((x - w / 2) * (x - w / 2) + (y - h / 2) * (y - h / 2)) < (w / 7) * (w / 7))
                {
                    r = 240; g = 210; b = 120;
                }
                bgra[i] = b; bgra[i + 1] = g; bgra[i + 2] = r; bgra[i + 3] = 255;
            }
        }
        return bgra;
    }

    private static byte[] MakeOrnatePattern(int w, int h)
    {
        byte[] bgra = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                int hash = unchecked((x * 73856093) ^ (y * 19349663) ^ ((x + y) * 83492791));
                bgra[i] = (byte)(hash & 0xFF);
                bgra[i + 1] = (byte)((hash >> 8) & 0xFF);
                bgra[i + 2] = (byte)((hash >> 16) & 0xFF);
                bgra[i + 3] = 255;
            }
        }
        return bgra;
    }

    private static byte[] MakeDarkBlueNightScene(int w, int h)
    {
        byte[] bgra = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            float t = (float)y / h;
            byte r = (byte)(10 + t * 22);
            byte g = (byte)(24 + t * 44);
            byte b = (byte)(68 + t * 82);
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                bool star = y < h / 2 && ((x * 37 + y * 91) % 211 == 0);
                bgra[i] = star ? (byte)245 : b;
                bgra[i + 1] = star ? (byte)240 : g;
                bgra[i + 2] = star ? (byte)220 : r;
                bgra[i + 3] = 255;
            }
        }
        return bgra;
    }
}
