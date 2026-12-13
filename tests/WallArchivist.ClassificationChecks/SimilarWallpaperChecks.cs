using System.Diagnostics;
using System.Text.Json;
using WallArchivist.Services;

internal static class SimilarWallpaperChecks
{
    private sealed record EvalImage(string Id, double Aspect, string BgraBase64);
    private sealed record EvalPair(string Category, string A, string B, bool ExpectedSimilar);
    private sealed record EvalDataset(EvalImage[] Images, EvalPair[] Pairs);

    public static void Run(Action<bool, string> check)
    {
        // Build rich synthetic 64x36 (16:9) structured anime-like scene with distinct color blocks + edges
        const int W = 64, H = 36;
        byte[] sceneA = RenderSyntheticScene(W, H, seed: 1);
        byte[] sceneB = RenderSyntheticScene(W, H, seed: 2); // Same palette family, completely different composition

        var sigA = Sign(sceneA, W, H, 16.0 / 9.0);
        var sigB = Sign(sceneB, W, H, 16.0 / 9.0);
        check(sigA is not null && sigB is not null, "Synthetic structured scenes produce valid visual signatures");

        // 1. Exact reuse
        check(SimilarWallpaperMatcher.IsSimilar(sigA!, sigA!), "Identical scene matches");

        // 2. Brightness (+40) & contrast shift (legacy global RGB <= 72 fails at +40*3=120!)
        byte[] brightA = AdjustBrightnessContrast(sceneA, W, H, add: 42f, scale: 1.08f);
        var sigBright = Sign(brightA, W, H, 16.0 / 9.0);
        check(sigBright is not null && SimilarWallpaperMatcher.IsSimilar(sigA!, sigBright),
            "Brightness/contrast shift (+42 luma) still matches");

        // 3. 80% center zoom crop
        byte[] zoomA = CropBgra(sceneA, W, H, 0.10f, 0.10f, 0.80f, 0.80f, out int zW, out int zH);
        var sigZoom = Sign(zoomA, zW, zH, zW / (double)zH);
        check(sigZoom is not null && SimilarWallpaperMatcher.IsSimilar(sigA!, sigZoom),
            "80% center zoom crop matches original");

        // 4. 85% shifted pan crop (top-left)
        byte[] panA = CropBgra(sceneA, W, H, 0.0f, 0.0f, 0.85f, 0.85f, out int pW, out int pH);
        var sigPan = Sign(panA, pW, pH, pW / (double)pH);
        check(sigPan is not null && SimilarWallpaperMatcher.IsSimilar(sigA!, sigPan),
            "85% pan crop matches original");

        // 5. 4:3 aspect crop from 16:9 (1.333x aspect diff > legacy 1.25 limit!)
        byte[] crop43 = CropBgra(sceneA, W, H, 0.125f, 0.0f, 0.75f, 1.0f, out int c43W, out int c43H);
        var sig43 = Sign(crop43, c43W, c43H, c43W / (double)c43H);
        check(sig43 is not null && SimilarWallpaperMatcher.IsSimilar(sigA!, sig43),
            "4:3 center crop from 16:9 matches original");

        // 6. Letterboxed 16:9 (black bars top & bottom) matches unletterboxed 21:9 content
        byte[] letterboxed = AddLetterbox(sceneA, W, H, barRows: 6);
        var sigLetterbox = Sign(letterboxed, W, H + 12, W / (double)(H + 12));
        check(sigLetterbox is not null && SimilarWallpaperMatcher.IsSimilar(sigA!, sigLetterbox),
            "Letterboxed frame with black bars matches clean full-bleed original");

        // 7. Hard negative: same palette different composition must NOT match
        check(!SimilarWallpaperMatcher.IsSimilar(sigA!, sigB!),
            "Different composition with similar palette is rejected (no false positive)");

        // 8. Hard negative: horizontally mirrored / palette-swapped character must NOT match
        byte[] swappedA = SwapRedBlue(sceneA, W, H);
        var sigSwapped = Sign(swappedA, W, H, 16.0 / 9.0);
        check(sigSwapped is not null && !SimilarWallpaperMatcher.IsSimilar(sigA!, sigSwapped),
            "Same silhouette with drastically different character colors is rejected");

        // 9. Solid uniform frame rejected
        byte[] blank = new byte[SimilarWallpaperMatcher.SampleSize * SimilarWallpaperMatcher.SampleSize * 4];
        for (int i = 0; i < blank.Length; i += 4) { blank[i] = 20; blank[i + 1] = 20; blank[i + 2] = 20; blank[i + 3] = 255; }
        check(SimilarWallpaperMatcher.CreateSignature(blank, SimilarWallpaperMatcher.SampleSize, SimilarWallpaperMatcher.SampleSize, 16.0 / 9.0) is null,
            "Flat low-contrast frame returns null signature");

        Console.WriteLine("Similar wallpaper matcher checks passed (9 suites).");
    }

    public static void EvalOfflineDataset(string jsonPath)
    {
        var dataset = JsonSerializer.Deserialize<EvalDataset>(
            File.ReadAllText(jsonPath),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("Invalid eval dataset");

        var legacySigs = new Dictionary<string, SimilarWallpaperMatcher.LegacySignature?>(StringComparer.Ordinal);
        var tunedSigs = new Dictionary<string, WallpaperVisualSignature?>(StringComparer.Ordinal);

        foreach (var img in dataset.Images)
        {
            byte[] bgra = Convert.FromBase64String(img.BgraBase64);
            int s = SimilarWallpaperMatcher.SampleSize;
            legacySigs[img.Id] = SimilarWallpaperMatcher.CreateLegacySignature(bgra, s, s, img.Aspect);
            tunedSigs[img.Id] = SimilarWallpaperMatcher.CreateSignature(bgra, s, s, img.Aspect);
        }

        var swLegacy = Stopwatch.StartNew();
        var legacyStats = Evaluate(dataset.Pairs, (a, b) =>
            legacySigs.TryGetValue(a, out var sa) && sa is not null
            && legacySigs.TryGetValue(b, out var sb) && sb is not null
            && SimilarWallpaperMatcher.IsLegacySimilar(sa, sb));
        swLegacy.Stop();

        var swTuned = Stopwatch.StartNew();
        var tunedStats = Evaluate(dataset.Pairs, (a, b) =>
            tunedSigs.TryGetValue(a, out var sa) && sa is not null
            && tunedSigs.TryGetValue(b, out var sb) && sb is not null
            && SimilarWallpaperMatcher.IsSimilar(sa, sb));
        swTuned.Stop();

        var summary = new
        {
            Images = dataset.Images.Length,
            Pairs = dataset.Pairs.Length,
            LegacyMs = Math.Round(swLegacy.Elapsed.TotalMilliseconds, 2),
            TunedMs = Math.Round(swTuned.Elapsed.TotalMilliseconds, 2),
            Legacy = legacyStats,
            Tuned = tunedStats
        };
        Console.WriteLine(JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static object Evaluate(EvalPair[] pairs, Func<string, string, bool> predict)
    {
        int tp = 0, fn = 0, fp = 0, tn = 0;
        var byCat = new Dictionary<string, int[]>(StringComparer.Ordinal); // [tp, fn, fp, tn]
        var fpExamples = new List<string>();
        foreach (var p in pairs)
        {
            bool pred = predict(p.A, p.B);
            if (!byCat.TryGetValue(p.Category, out var c)) byCat[p.Category] = c = new int[4];
            if (p.ExpectedSimilar)
            {
                if (pred) { tp++; c[0]++; } else { fn++; c[1]++; }
            }
            else
            {
                if (pred)
                {
                    fp++; c[2]++;
                    if (fpExamples.Count < 8) fpExamples.Add($"{p.Category}:{p.A}<->{p.B}");
                }
                else { tn++; c[3]++; }
            }
        }
        double recall = (tp + fn) > 0 ? tp / (double)(tp + fn) : 0;
        double fpr = (fp + tn) > 0 ? fp / (double)(fp + tn) : 0;
        double precision = (tp + fp) > 0 ? tp / (double)(tp + fp) : 1.0;
        double f1 = (precision + recall) > 0 ? 2 * precision * recall / (precision + recall) : 0;
        var cats = byCat.OrderBy(k => k.Key).ToDictionary(
            k => k.Key,
            k => new
            {
                TP = k.Value[0],
                FN = k.Value[1],
                FP = k.Value[2],
                TN = k.Value[3],
                RatePct = (k.Value[0] + k.Value[1]) > 0
                    ? Math.Round(k.Value[0] * 100.0 / (k.Value[0] + k.Value[1]), 1)
                    : Math.Round(k.Value[2] * 100.0 / Math.Max(1, k.Value[2] + k.Value[3]), 2)
            });
        return new
        {
            TP = tp, FN = fn, FP = fp, TN = tn,
            RecallPct = Math.Round(recall * 100.0, 2),
            FprPct = Math.Round(fpr * 100.0, 2),
            PrecisionPct = Math.Round(precision * 100.0, 2),
            F1Pct = Math.Round(f1 * 100.0, 2),
            Categories = cats,
            FpExamples = fpExamples
        };
    }

    private static WallpaperVisualSignature? Sign(byte[] src, int w, int h, double aspect)
    {
        byte[] scaled = ResizeBilinear(src, w, h, SimilarWallpaperMatcher.SampleSize, SimilarWallpaperMatcher.SampleSize);
        return SimilarWallpaperMatcher.CreateSignature(scaled, SimilarWallpaperMatcher.SampleSize, SimilarWallpaperMatcher.SampleSize, aspect);
    }

    private static byte[] RenderSyntheticScene(int w, int h, int seed)
    {
        var buf = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            float ny = y / (float)(h - 1);
            for (int x = 0; x < w; x++)
            {
                float nx = x / (float)(w - 1);
                float r, g, b;
                if (seed == 1)
                {
                    // Sky gradient + bright left moon + diagonal dark silhouette + warm bottom-right accent
                    r = 40 + 70 * ny;
                    g = 55 + 50 * ny;
                    b = 110 + 75 * (1f - ny);
                    float dx = nx - 0.30f, dy = ny - 0.32f;
                    if (dx * dx + dy * dy < 0.045f) { r = 235; g = 210; b = 155; }
                    if (nx > 0.45f && ny > 0.25f && nx < 0.76f) { r = 180; g = 45; b = 75; }
                    if (ny > 0.72f && nx < 0.55f) { r = 25; g = 35; b = 50; }
                    if (ny > 0.55f && nx > 0.68f) { r = 215; g = 140; b = 60; }
                }
                else
                {
                    // Same general palette colors rearranged into a different composition/character layout
                    r = 45 + 65 * (1f - nx);
                    g = 50 + 55 * nx;
                    b = 105 + 70 * ny;
                    float dx = nx - 0.72f, dy = ny - 0.68f;
                    if (dx * dx + dy * dy < 0.05f) { r = 235; g = 210; b = 155; }
                    if (nx > 0.14f && nx < 0.42f && ny > 0.18f && ny < 0.85f) { r = 180; g = 45; b = 75; }
                    if (ny < 0.30f && nx > 0.50f) { r = 25; g = 35; b = 50; }
                    if (ny < 0.45f && nx < 0.22f) { r = 215; g = 140; b = 60; }
                }
                int i = (y * w + x) * 4;
                buf[i] = (byte)Math.Clamp((int)b, 0, 255);
                buf[i + 1] = (byte)Math.Clamp((int)g, 0, 255);
                buf[i + 2] = (byte)Math.Clamp((int)r, 0, 255);
                buf[i + 3] = 255;
            }
        }
        return buf;
    }

    private static byte[] AdjustBrightnessContrast(byte[] src, int w, int h, float add, float scale)
    {
        var dst = new byte[src.Length];
        for (int i = 0; i < w * h * 4; i += 4)
        {
            for (int c = 0; c < 3; c++)
                dst[i + c] = (byte)Math.Clamp((int)MathF.Round((src[i + c] - 128f) * scale + 128f + add), 0, 255);
            dst[i + 3] = src[i + 3];
        }
        return dst;
    }

    private static byte[] SwapRedBlue(byte[] src, int w, int h)
    {
        var dst = new byte[src.Length];
        for (int i = 0; i < w * h * 4; i += 4)
        {
            dst[i] = src[i + 2];
            dst[i + 1] = src[i + 1];
            dst[i + 2] = src[i];
            dst[i + 3] = src[i + 3];
        }
        return dst;
    }

    private static byte[] CropBgra(byte[] src, int w, int h, float rx, float ry, float rw, float rh, out int cw, out int ch)
    {
        int x0 = (int)MathF.Round(rx * w);
        int y0 = (int)MathF.Round(ry * h);
        cw = Math.Max(4, (int)MathF.Round(rw * w));
        ch = Math.Max(4, (int)MathF.Round(rh * h));
        var dst = new byte[cw * ch * 4];
        for (int y = 0; y < ch; y++)
            for (int x = 0; x < cw; x++)
            {
                int sx = Math.Min(x0 + x, w - 1);
                int sy = Math.Min(y0 + y, h - 1);
                Buffer.BlockCopy(src, (sy * w + sx) * 4, dst, (y * cw + x) * 4, 4);
            }
        return dst;
    }

    private static byte[] AddLetterbox(byte[] src, int w, int h, int barRows)
    {
        int totalH = h + 2 * barRows;
        var dst = new byte[w * totalH * 4];
        for (int i = 3; i < dst.Length; i += 4) dst[i] = 255;
        Buffer.BlockCopy(src, 0, dst, barRows * w * 4, src.Length);
        return dst;
    }

    private static byte[] ResizeBilinear(byte[] src, int sw, int sh, int dw, int dh)
    {
        var dst = new byte[dw * dh * 4];
        for (int y = 0; y < dh; y++)
        {
            float fy = Math.Clamp((y + 0.5f) / dh * sh - 0.5f, 0f, sh - 1.0001f);
            int y0 = (int)fy, y1 = Math.Min(y0 + 1, sh - 1);
            float ty = fy - y0;
            for (int x = 0; x < dw; x++)
            {
                float fx = Math.Clamp((x + 0.5f) / dw * sw - 0.5f, 0f, sw - 1.0001f);
                int x0 = (int)fx, x1 = Math.Min(x0 + 1, sw - 1);
                float tx = fx - x0;
                int di = (y * dw + x) * 4;
                for (int c = 0; c < 4; c++)
                {
                    float top = src[(y0 * sw + x0) * 4 + c] * (1f - tx) + src[(y0 * sw + x1) * 4 + c] * tx;
                    float bot = src[(y1 * sw + x0) * 4 + c] * (1f - tx) + src[(y1 * sw + x1) * 4 + c] * tx;
                    dst[di + c] = (byte)Math.Clamp((int)MathF.Round(top * (1f - ty) + bot * ty), 0, 255);
                }
            }
        }
        return dst;
    }
}
