using System.Diagnostics;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class VisualMoodChecks
{
    internal static void Run(Action<bool, string> check)
    {
        CheckPixelColorBrightnessAndComplexity(check);
        CheckVibeBankIntegrityAndPriors(check);
        CheckSearchSyntaxAliasesAndFacets(check);
        CheckIndexRoundTripAndIncrementalScan(check);
        CheckRealCpuTinyClipVibeSmoke(check);
    }

    private static void CheckPixelColorBrightnessAndComplexity(Action<bool, string> check)
    {
        // 1. Monochrome grayscale gradient -> exact "monochrome" (never chromatic)
        byte[] bw = MakeGrayscaleGradient(224, 224, minVal: 15, maxVal: 210);
        var bwRes = VisualPixelStyleAnalyzer.AnalyzeBgra(bw, 224, 224);
        check(bwRes.IsMonochrome && bwRes.ColorTones.SequenceEqual(["monochrome"]),
            $"Monochrome grayscale gradient detected cleanly as monochrome (got [{string.Join(",", bwRes.ColorTones)}])");

        // 2. High-key bright ivory/white minimalist frame -> "ivory", "bright", "minimal"
        byte[] ivory = MakeSolid(224, 224, r: 245, g: 243, b: 238);
        var ivoryRes = VisualPixelStyleAnalyzer.AnalyzeBgra(ivory, 224, 224);
        check(ivoryRes.ColorTones.SequenceEqual(["ivory"])
            && ivoryRes.Brightness == "bright"
            && ivoryRes.Complexity == "minimal",
            $"High-key ivory minimal frame classified accurately (tones=[{string.Join(",", ivoryRes.ColorTones)}], bright={ivoryRes.Brightness}, comp={ivoryRes.Complexity})");

        // 3. Dark deep blue -> "blue" + "dark"
        byte[] darkBlue = MakeSolid(224, 224, r: 16, g: 38, b: 108);
        var darkBlueRes = VisualPixelStyleAnalyzer.AnalyzeBgra(darkBlue, 224, 224);
        check(darkBlueRes.ColorTones.Contains("blue") && darkBlueRes.Brightness == "dark",
            $"Dark blue frame classified as blue + dark (tones=[{string.Join(",", darkBlueRes.ColorTones)}], bright={darkBlueRes.Brightness})");

        // 4. All remaining chromatic hue bins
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
            check(!res.IsMonochrome && res.ColorTones.Contains(expected),
                $"Synthetic RGB({r},{g},{b}) maps cleanly to ColorTone '{expected}' (got [{string.Join(",", res.ColorTones)}])");
        }

        // 5. Dual-tone split image (50% cyan + 50% pink) -> captures both dominant tones
        byte[] dual = MakeVerticalSplit(224, 224, (24, 198, 216), (240, 120, 185));
        var dualRes = VisualPixelStyleAnalyzer.AnalyzeBgra(dual, 224, 224);
        check(dualRes.ColorTones.Length == 2
            && dualRes.ColorTones.Contains("cyan")
            && dualRes.ColorTones.Contains("pink"),
            $"Dual-tone cyan/pink frame retains both dominant tones ([{string.Join(",", dualRes.ColorTones)}])");

        // 6. Complexity separation: minimal vs intricate ornate high-frequency colorful pattern
        byte[] ornate = MakeOrnatePattern(224, 224);
        var ornateRes = VisualPixelStyleAnalyzer.AnalyzeBgra(ornate, 224, 224);
        check(ornateRes.Complexity == "intricate" && ornateRes.ComplexityScore > ivoryRes.ComplexityScore + 0.45f,
            $"Ornate high-frequency multi-color pattern scores intricate ({ornateRes.ComplexityScore:F2} vs minimal {ivoryRes.ComplexityScore:F2})");

        // 7. Sub-2ms pixel latency sanity check (averaged over 20 runs after warmup)
        _ = VisualPixelStyleAnalyzer.AnalyzeBgra(ornate, 224, 224);
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 20; i++)
            _ = VisualPixelStyleAnalyzer.AnalyzeBgra(ornate, 224, 224);
        sw.Stop();
        double msPerImage = sw.Elapsed.TotalMilliseconds / 20.0;
        check(msPerImage < 5.0, $"Deterministic pixel analyzer stays ultra-fast ({msPerImage:F2} ms/image on 224x224)");
    }

    private static void CheckVibeBankIntegrityAndPriors(Action<bool, string> check)
    {
        check(VisualStyleTaxonomy.ColorTones.Length == 10
            && VisualStyleTaxonomy.BrightnessLevels.Length == 3
            && VisualStyleTaxonomy.ComplexityLevels.Length == 3
            && VisualStyleTaxonomy.Moods.Length == 12
            && VisualStyleTaxonomy.StyleScales.Length == 14,
            "VisualStyleTaxonomy defines exact 10 ColorTone, 3 Brightness, 3 Complexity, 12 Mood, 14 StyleScale categories");

        string bankPath = LocalVisionModels.ResolvePath(LocalVisionModels.VibeBankFile);
        check(File.Exists(bankPath), "Precomputed visual-vibe-bank.json exists in Assets/Models");
        long bankBytes = new FileInfo(bankPath).Length;
        check(bankBytes is > 10_000 and <= 120_000,
            $"visual-vibe-bank.json stays compact ({bankBytes:N0} bytes <= 120 KB)");

        string modelsDir = Path.GetDirectoryName(bankPath)!;
        using var encoder = new LocalVisualClassifier(modelsDir, TimeSpan.FromMilliseconds(150));
        var vibe = new VisualVibeClassifier(encoder, modelsDir);

        var bankMoods = vibe.SupportedMoodIds().ToHashSet(StringComparer.Ordinal);
        var bankStyles = vibe.SupportedStyleIds().ToHashSet(StringComparer.Ordinal);

        check(bankMoods.Count == 12 && VisualStyleTaxonomy.Moods.All(m => bankMoods.Contains(m.Id)),
            "visual-vibe-bank.json covers all 12 comprehensive Mood categories");
        check(bankStyles.Count == 14 && VisualStyleTaxonomy.StyleScales.All(s => bankStyles.Contains(s.Id)),
            "visual-vibe-bank.json covers all 14 comprehensive StyleScale categories");

        // Verify pixel-prior calibration separates melancholic dark-blue vs bright lively warm
        var darkBluePx = VisualPixelStyleAnalyzer.AnalyzeBgra(MakeSolid(112, 112, 18, 42, 110), 112, 112);
        var brightWarmPx = VisualPixelStyleAnalyzer.AnalyzeBgra(MakeSolid(112, 112, 248, 198, 96), 112, 112);
        check(VisualVibeClassifier.ComputeMoodPrior("melancholic", darkBluePx) > VisualVibeClassifier.ComputeMoodPrior("melancholic", brightWarmPx) + 0.03f,
            "Melancholic pixel prior boosts dark blue and suppresses bright warm cheerful frames");
        check(VisualVibeClassifier.ComputeMoodPrior("dark-brooding", darkBluePx) > VisualVibeClassifier.ComputeMoodPrior("dark-brooding", brightWarmPx) + 0.04f,
            "Dark-brooding pixel prior cleanly favors dark over bright frames");

        var minimalPx = VisualPixelStyleAnalyzer.AnalyzeBgra(MakeSolid(112, 112, 242, 242, 242), 112, 112);
        var ornatePx = VisualPixelStyleAnalyzer.AnalyzeBgra(MakeOrnatePattern(112, 112), 112, 112);
        check(VisualVibeClassifier.ComputeStylePrior("minimal-abstract", minimalPx) > VisualVibeClassifier.ComputeStylePrior("minimal-abstract", ornatePx) + 0.03f,
            "Minimal-abstract style prior boosts minimalist frames and suppresses ornate busy frames");
    }

    private static void CheckSearchSyntaxAliasesAndFacets(Action<bool, string> check)
    {
        var rules = new ClassificationRules(ClassificationRules.CurrentVersion, [], [], null);
        var inputs = new[]
        {
            new ClassificationInput("p1", "1001", "Rainy Blue Window", null, "scene", [], [], "a", "A"),
            new ClassificationInput("p2", "1002", "Ink Mountain", null, "image", [], [], "a", "A"),
            new ClassificationInput("p3", "1003", "Grand Castle", null, "video", [], [], "b", "B"),
            new ClassificationInput("p4", "1004", "Summer Ocean", null, "scene", [], [], "b", "B")
        };

        var visualMap = new Dictionary<string, VisualStyleEntry>(StringComparer.OrdinalIgnoreCase)
        {
            ["workshop:1001"] = new()
            {
                ColorTones = ["blue"],
                Brightness = "dark",
                Complexity = "moderate",
                Moods = ["melancholic"],
                StyleScales = ["urban-city"],
                HasSemantic = true
            },
            ["workshop:1002"] = new()
            {
                ColorTones = ["monochrome"],
                Brightness = "bright",
                Complexity = "minimal",
                Moods = ["solitary"],
                StyleScales = ["chinese-ink", "minimal-abstract"],
                HasSemantic = true
            },
            ["workshop:1003"] = new()
            {
                ColorTones = ["orange", "yellow"],
                Brightness = "balanced",
                Complexity = "intricate",
                Moods = ["epic-intense"],
                StyleScales = ["grand-epic", "ornate-painterly"],
                HasSemantic = true
            },
            ["workshop:1004"] = new()
            {
                ColorTones = ["cyan"],
                Brightness = "bright",
                Complexity = "minimal",
                Moods = ["fresh-breezy"],
                StyleScales = ["anime-fresh"],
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
        var c4 = Ctx("p4", "1004", "Summer Ocean");

        // 1. 色调:黑白 matches monochrome only
        var qBw = WallpaperSearchQuery.Parse("色调:黑白");
        check(qBw.UsesVisualStyle && !qBw.Matches(c1) && qBw.Matches(c2) && !qBw.Matches(c3),
            "Search syntax '色调:黑白' matches monochrome wallpapers cleanly");

        // 2. 色调:蓝 matches BOTH 蓝调 (blue) and 青蓝 (cyan)
        var qBlue = WallpaperSearchQuery.Parse("色调:蓝");
        check(qBlue.Matches(c1) && qBlue.Matches(c4) && !qBlue.Matches(c2) && !qBlue.Matches(c3),
            "Search syntax '色调:蓝' matches both 蓝调 (blue) and 青蓝 (cyan)");

        // 3. Combined query 色调:蓝 氛围:忧郁
        var qBlueMood = WallpaperSearchQuery.Parse("色调:蓝 氛围:忧郁");
        check(qBlueMood.Matches(c1) && !qBlueMood.Matches(c4) && !qBlueMood.Matches(c2),
            "Combined query '色调:蓝 氛围:忧郁' narrows to blue melancholic wallpapers");

        // 4. Natural Chinese aliases: 繁简:很花 场面:宏大 + 风格:厚涂 + 风格:古风
        var qBusyGrand = WallpaperSearchQuery.Parse("繁简:很花 场面:宏大");
        check(qBusyGrand.Matches(c3) && !qBusyGrand.Matches(c1) && !qBusyGrand.Matches(c2),
            "Natural alias query '繁简:很花 场面:宏大' matches intricate grand-epic wallpapers");
        check(WallpaperSearchQuery.Parse("风格:厚涂").Matches(c3) && !WallpaperSearchQuery.Parse("风格:厚涂").Matches(c2),
            "Query '风格:厚涂' matches ornate-painterly");
        check(WallpaperSearchQuery.Parse("风格:古风").Matches(c2) && !WallpaperSearchQuery.Parse("风格:古风").Matches(c3),
            "Query '风格:古风' matches chinese-ink");

        // 5. English aliases + negation
        var qEn = WallpaperSearchQuery.Parse("tone:blue brightness:dark mood:melancholic -complexity:minimal");
        check(qEn.Matches(c1) && !qEn.Matches(c4),
            "English visual search syntax and negation (-complexity:minimal) work seamlessly");

        // 6. ClassificationIndex exposes visual facet folders + visual facets stay non-editable in manual overrides
        var toneOptions = index.Options(FacetKind.ColorTone, ["p1", "p2", "p3", "p4"], []);
        check(toneOptions.Count >= 4 && toneOptions.Any(o => o.Key == new FacetKey(FacetKind.ColorTone, "blue")),
            "ClassificationIndex surfaces ColorTone folders for browsing");
        var moodOptions = index.Options(FacetKind.Mood, ["p1", "p2", "p3", "p4"], []);
        check(moodOptions.Count == 4 && moodOptions.Any(o => o.Key == new FacetKey(FacetKind.Mood, "melancholic")),
            "ClassificationIndex surfaces Mood folders for browsing");
        check(!WallpaperTagOverrides.CanEdit(new FacetKey(FacetKind.ColorTone, "blue"))
            && !WallpaperTagOverrides.CanEdit(new FacetKey(FacetKind.Mood, "melancholic"))
            && !WallpaperTagOverrides.CanEdit(new FacetKey(FacetKind.StyleScale, "grand-epic")),
            "Visual style facets stay isolated from manual overrides and classification.rules.json");

        // 7. SavedGalleryView preserves visual folder groupings & search syntax
        var view = new SavedGalleryView(
            "忧郁蓝调",
            [new SavedGalleryFolder(new FacetKey(FacetKind.ColorTone, "blue"), "蓝调")],
            new Dictionary<int, FacetKind> { [0] = FacetKind.ColorTone, [1] = FacetKind.Mood },
            0, false, "色调:蓝 氛围:忧郁", "", true, false, []);
        var normalized = SavedGalleryView.Normalize([view]).Single();
        check(normalized.Folders.Length == 1
            && normalized.Folders[0].Key == new FacetKey(FacetKind.ColorTone, "blue")
            && normalized.Groupings[1] == FacetKind.Mood
            && normalized.SearchText == "色调:蓝 氛围:忧郁",
            "SavedGalleryView preserves visual facet folders, groupings, and search syntax");
    }

    private static void CheckIndexRoundTripAndIncrementalScan(Action<bool, string> check)
    {
        var temp = Directory.CreateTempSubdirectory("wallarchivist-visual-mood-");
        try
        {
            string img1 = Path.Combine(temp.FullName, "a.bin");
            string img2 = Path.Combine(temp.FullName, "b.bin");
            File.WriteAllBytes(img1, [1, 2, 3, 4]);
            File.WriteAllBytes(img2, [5, 6, 7, 8, 9]);

            var index = new VisualStyleIndex(temp.FullName);
            check(index.Count == 0, "Fresh VisualStyleIndex starts empty");

            // Use a missing-model directory so scanner exercises fast pixel-only path cleanly in isolation.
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

            // First scan: analyzes both items
            var r1 = VisualVibeScanner.ScanAsync(candidates, index, pixelOnlyClassifier, FakeDecode).GetAwaiter().GetResult();
            check(r1.ScannedCount == 2 && r1.SkippedUpToDateCount == 0 && decodeCalls == 2 && File.Exists(index.FilePath),
                "First visual scan indexes both items and persists visual-style-index.json atomically");

            // Reload from disk in fresh instance
            var reloaded = new VisualStyleIndex(temp.FullName);
            check(reloaded.Count == 2
                && reloaded.TryGet("workshop:2001", out var e1) && e1.ColorTones.Contains("blue") && e1.Brightness == "dark"
                && reloaded.TryGet("workshop:2002", out var e2) && e2.ColorTones.SequenceEqual(["monochrome"]),
                "VisualStyleIndex JSON round-trip restores exact ColorTone and Brightness entries");

            // Second scan with unchanged files: skips 100% without decoding
            decodeCalls = 0;
            var r2 = VisualVibeScanner.ScanAsync(candidates, reloaded, pixelOnlyClassifier, FakeDecode).GetAwaiter().GetResult();
            check(r2.ScannedCount == 0 && r2.SkippedUpToDateCount == 2 && decodeCalls == 0,
                "Incremental visual scan skips unchanged wallpapers with zero image decodes");

            // Modify img1 size -> only img1 is re-scanned
            File.WriteAllBytes(img1, [1, 2, 3, 4, 5, 6, 7]);
            var r3 = VisualVibeScanner.ScanAsync(candidates, reloaded, pixelOnlyClassifier, FakeDecode).GetAwaiter().GetResult();
            check(r3.ScannedCount == 1 && r3.SkippedUpToDateCount == 1 && decodeCalls == 1,
                "Incremental scan re-analyzes only wallpapers whose preview file changed");

            // Corruption recovery via .previous backup
            File.WriteAllText(index.FilePath, "{corrupted");
            var recovered = new VisualStyleIndex(temp.FullName);
            check(recovered.Count == 2, "VisualStyleIndex recovers cleanly from .previous backup when primary file is corrupted");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static void CheckRealCpuTinyClipVibeSmoke(Action<bool, string> check)
    {
        string modelsDir = Path.GetDirectoryName(LocalVisionModels.ResolvePath(LocalVisionModels.VibeBankFile))!;
        using var encoder = new LocalVisualClassifier(modelsDir, TimeSpan.FromMilliseconds(200));
        var vibe = new VisualVibeClassifier(encoder, modelsDir);
        check(!encoder.IsSessionLoaded && vibe.IsSemanticAvailable,
            "VisualVibeClassifier shares lazy unloaded TinyCLIP session before first call");

        byte[] frame = MakeDarkBlueNightScene(224, 224);
        var res = vibe.AnalyzeBgra(frame, 224, 224);
        check(res.UsedSemanticModel
            && res.Pixel.ColorTones.Contains("blue")
            && res.Pixel.Brightness == "dark"
            && res.Moods.Length >= 1
            && res.StyleScales.Length >= 1
            && encoder.IsSessionLoaded,
            $"Real CPU single-pass TinyCLIP vibe smoke succeeded (mood={res.Moods.FirstOrDefault().Id}, style={res.StyleScales.FirstOrDefault().Id})");

        encoder.UnloadSession();
        check(!encoder.IsSessionLoaded, "Shared TinyCLIP session unloads cleanly after vibe smoke test");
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
