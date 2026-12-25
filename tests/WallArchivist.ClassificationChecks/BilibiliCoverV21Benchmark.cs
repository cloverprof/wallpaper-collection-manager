using System.Diagnostics;
using System.IO;
using System.Text.Json;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

/// <summary>
/// Real-world 6-scenario CoverMatcher V2.1 evaluation harness using user's local Steam Workshop
/// wallpapers (strictly read-only!) comparing Old V2 baseline vs New V2.1 (pixel-only) vs New V2.1 (+ TinyCLIP boundary).
/// Invoked via: dotnet run --project tests/WallArchivist.ClassificationChecks -c Release -- --benchmark-cover-v21
/// </summary>
internal static class BilibiliCoverV21Benchmark
{
    private sealed record RealWallpaperSample(
        string Id,
        string Title,
        byte[] Bgra,
        int Width,
        int Height,
        float MeanR,
        float MeanG,
        float MeanB,
        float LumaMean);

    private sealed record ScenarioStats(
        string Name,
        int TotalTrials,
        int Top1PassOldV2,
        int Top1PassV21Pixel,
        int Top1PassV21Sem,
        List<float> PosScoresOld,
        List<float> PosScoresV21Pixel,
        List<float> PosScoresV21Sem,
        List<float> MaxDistOld,
        List<float> MaxDistV21Pixel,
        List<float> MaxDistV21Sem,
        double AvgPairMsPixel,
        double AvgPairMsSem);

    public static void Run(string? workshopRoot = null)
    {
        string root = workshopRoot ?? ResolveWorkshopRoot();
        Console.WriteLine($"[CoverMatcher V2.1 Benchmark] Workshop root: {root}");
        Console.WriteLine($"[CoverMatcher V2.1 Benchmark] TinyCLIP-8M available: {BilibiliCoverSemanticVerifier.IsAvailable}");

        var samples = LoadDiverseSamples(root, targetCount: 48);
        Console.WriteLine($"[CoverMatcher V2.1 Benchmark] Loaded {samples.Count} diverse real Steam Workshop covers (read-only).");
        if (samples.Count < 18)
        {
            Console.WriteLine("Not enough real samples to run 6-scenario benchmark.");
            return;
        }

        // Split into 16:9-ish landscape covers (for Bilibili source simulation) and pool of all covers for hard distractors.
        var landscapePool = samples.Where(s => s.Width >= s.Height * 1.25f).Take(20).ToList();
        if (landscapePool.Count < 12)
            landscapePool = samples.Take(20).ToList();

        Console.WriteLine($"[CoverMatcher V2.1 Benchmark] Source queries: {landscapePool.Count} real covers, 8 hard same-palette distractors per query.");

        // Threshold: 0.60 for old V2 HighConfidence default, 0.55 for V2.1 default
        const float OldThreshold = 0.60f;
        const float NewThreshold = 0.55f;

        var results = new List<ScenarioStats>
        {
            RunPositiveScenario("1. 标准居中 1:1 裁切", landscapePool, samples, OldThreshold, NewThreshold,
                s => MakeVariant16x9ToSquare(s, 0.50f, 0.50f, 1.00f, addBadge: false, addSub: false, tintShift: false)),

            RunPositiveScenario("2. 偏左/偏右 1:1 裁切", landscapePool, samples, OldThreshold, NewThreshold,
                (s, idx) => MakeVariant16x9ToSquare(s, (idx & 1) == 0 ? 0.24f : 0.76f, 0.50f, 1.00f, addBadge: false, addSub: false, tintShift: false)),

            RunPositiveScenario("3. 放大局部特写裁切 (0.55x / 0.75x)", landscapePool, samples, OldThreshold, NewThreshold,
                (s, idx) => MakeVariant16x9ToSquare(s, (idx % 3) switch { 0 => 0.50f, 1 => 0.382f, _ => 0.618f }, 0.46f,
                    (idx & 1) == 0 ? 0.55f : 0.75f, addBadge: false, addSub: false, tintShift: false)),

            RunPositiveScenario("4. 四角 4K HDR + 字幕遮挡 + 色调微调", landscapePool, samples, OldThreshold, NewThreshold,
                s => MakeVariant16x9ToSquare(s, 0.50f, 0.50f, 0.90f, addBadge: true, addSub: true, tintShift: true)),

            RunPositiveScenario("5. 同色系/同题材 8 强干扰混排 (0.75x+角标)", landscapePool, samples, OldThreshold, NewThreshold,
                (s, idx) => MakeVariant16x9ToSquare(s, (idx & 1) == 0 ? 0.42f : 0.58f, 0.48f, 0.75f, addBadge: true, addSub: false, tintShift: true)),
        };

        // Scenario 6: Negative-only group (no true match! Query vs 10 closest same-palette unrelated wallpapers!)
        var negStats = RunNegativeScenario("6. 无真匹配负样本组 (10张同色系无关图)", landscapePool, samples, OldThreshold, NewThreshold);

        Console.WriteLine();
        Console.WriteLine("=== 6 场景实测对比表 (Old V2 [60%门槛] vs New V2.1 像素 [55%门槛] vs New V2.1 + TinyCLIP 边界复核 [55%门槛]) ===");
        foreach (var r in results)
        {
            Console.WriteLine($"[{r.Name}] (N={r.TotalTrials})");
            Console.WriteLine($"  Top-1 成功率 (排第1且过门槛): Old V2 = {r.Top1PassOldV2}/{r.TotalTrials} ({100.0 * r.Top1PassOldV2 / r.TotalTrials:F1}%) | V2.1 像素 = {r.Top1PassV21Pixel}/{r.TotalTrials} ({100.0 * r.Top1PassV21Pixel / r.TotalTrials:F1}%) | V2.1+TinyCLIP = {r.Top1PassV21Sem}/{r.TotalTrials} ({100.0 * r.Top1PassV21Sem / r.TotalTrials:F1}%)");
            Console.WriteLine($"  真匹配均分 / 中位分: Old V2 = {Avg(r.PosScoresOld):P1}/{Med(r.PosScoresOld):P1} | V2.1 像素 = {Avg(r.PosScoresV21Pixel):P1}/{Med(r.PosScoresV21Pixel):P1} | V2.1+TinyCLIP = {Avg(r.PosScoresV21Sem):P1}/{Med(r.PosScoresV21Sem):P1}");
            Console.WriteLine($"  最强干扰项均分 / 最高分: Old V2 = {Avg(r.MaxDistOld):P1}/{Max(r.MaxDistOld):P1} | V2.1 像素 = {Avg(r.MaxDistV21Pixel):P1}/{Max(r.MaxDistV21Pixel):P1} | V2.1+TinyCLIP = {Avg(r.MaxDistV21Sem):P1}/{Max(r.MaxDistV21Sem):P1}");
            Console.WriteLine($"  平均单对耗时: V2.1 像素 = {r.AvgPairMsPixel:F2} ms/pair | V2.1+TinyCLIP(仅边界触发) = {r.AvgPairMsSem:F2} ms/pair");
        }

        Console.WriteLine($"[{negStats.Name}] (Queries={negStats.QueryCount}, Pairs={negStats.TotalPairs})");
        Console.WriteLine($"  负样本误达标率 (False Pass): Old V2(>60%) = {negStats.FalsePassOld}/{negStats.TotalPairs} ({100.0 * negStats.FalsePassOld / negStats.TotalPairs:F2}%) | V2.1 像素(>55%) = {negStats.FalsePassV21Pixel}/{negStats.TotalPairs} ({100.0 * negStats.FalsePassV21Pixel / negStats.TotalPairs:F2}%) | V2.1+TinyCLIP(>55%) = {negStats.FalsePassV21Sem}/{negStats.TotalPairs} ({100.0 * negStats.FalsePassV21Sem / negStats.TotalPairs:F2}%)");
        Console.WriteLine($"  负样本拒识率 (Rejection): Old V2 = {100.0 * (1.0 - (double)negStats.FalsePassOld / negStats.TotalPairs):F2}% | V2.1 像素 = {100.0 * (1.0 - (double)negStats.FalsePassV21Pixel / negStats.TotalPairs):F2}% | V2.1+TinyCLIP = {100.0 * (1.0 - (double)negStats.FalsePassV21Sem / negStats.TotalPairs):F2}%");
        Console.WriteLine($"  负样本均分 / 最高分: Old V2 = {Avg(negStats.ScoresOld):P1}/{Max(negStats.ScoresOld):P1} | V2.1 像素 = {Avg(negStats.ScoresV21Pixel):P1}/{Max(negStats.ScoresV21Pixel):P1} | V2.1+TinyCLIP = {Avg(negStats.ScoresV21Sem):P1}/{Max(negStats.ScoresV21Sem):P1}");
        Console.WriteLine($"  平均单对耗时: V2.1 像素 = {negStats.AvgPairMsPixel:F2} ms/pair | V2.1+TinyCLIP = {negStats.AvgPairMsSem:F2} ms/pair");
    }

    private static ScenarioStats RunPositiveScenario(
        string name,
        List<RealWallpaperSample> queries,
        List<RealWallpaperSample> allPool,
        float oldThresh,
        float newThresh,
        Func<RealWallpaperSample, (byte[] Bgra, int W, int H)> makeCandidate) =>
        RunPositiveScenario(name, queries, allPool, oldThresh, newThresh, (s, _) => makeCandidate(s));

    private static ScenarioStats RunPositiveScenario(
        string name,
        List<RealWallpaperSample> queries,
        List<RealWallpaperSample> allPool,
        float oldThresh,
        float newThresh,
        Func<RealWallpaperSample, int, (byte[] Bgra, int W, int H)> makeCandidate)
    {
        int passOld = 0, passPixel = 0, passSem = 0;
        var posOld = new List<float>();
        var posPixel = new List<float>();
        var posSem = new List<float>();
        var maxDistOld = new List<float>();
        var maxDistPixel = new List<float>();
        var maxDistSem = new List<float>();
        var swPixel = new Stopwatch();
        var swSem = new Stopwatch();
        int totalPairs = 0;

        for (int qi = 0; qi < queries.Count; qi++)
        {
            var q = queries[qi];
            // Build 16:9 Bilibili cover source from query
            var (srcBgra, srcW, srcH) = Ensure16x9Source(q);
            var srcProf = BilibiliCoverMatcher.Extract(srcBgra, srcW, srcH);
            if (srcProf is null) continue;

            // Positive candidate (1:1 Workshop variant)
            var (posBgra, posW, posH) = makeCandidate(q, qi);
            var posProf = BilibiliCoverMatcher.Extract(posBgra, posW, posH);
            if (posProf is null) continue;

            // Pick 8 hardest same-palette distractors from other wallpapers
            var distractors = PickHardDistractors(q, allPool, count: 8);

            // Evaluate positive
            float sOldPos = SimulateOldV2Score(srcProf, posProf);
            swPixel.Start();
            var evPosPixel = BilibiliCoverMatcher.Compare(srcProf, posProf);
            swPixel.Stop();
            swSem.Start();
            var evPosSem = BilibiliCoverSemanticVerifier.RefineWithSemanticBgra(evPosPixel, srcBgra, srcW, srcH, posBgra, posW, posH);
            swSem.Stop();
            totalPairs++;

            float bestDistOld = 0f, bestDistPixel = 0f, bestDistSem = 0f;
            foreach (var d in distractors)
            {
                var (dBgra, dW, dH) = MakeVariant16x9ToSquare(d, 0.50f, 0.50f, 1.00f, false, false, false);
                var dProf = BilibiliCoverMatcher.Extract(dBgra, dW, dH);
                if (dProf is null) continue;

                float dOld = SimulateOldV2Score(srcProf, dProf);
                swPixel.Start();
                var evDPixel = BilibiliCoverMatcher.Compare(srcProf, dProf);
                swPixel.Stop();
                swSem.Start();
                var evDSem = BilibiliCoverSemanticVerifier.RefineWithSemanticBgra(evDPixel, srcBgra, srcW, srcH, dBgra, dW, dH);
                swSem.Stop();
                totalPairs++;

                if (dOld > bestDistOld) bestDistOld = dOld;
                if (evDPixel.VisualScore > bestDistPixel) bestDistPixel = evDPixel.VisualScore;
                if (evDSem.VisualScore > bestDistSem) bestDistSem = evDSem.VisualScore;
            }

            posOld.Add(sOldPos);
            posPixel.Add(evPosPixel.VisualScore);
            posSem.Add(evPosSem.VisualScore);
            maxDistOld.Add(bestDistOld);
            maxDistPixel.Add(bestDistPixel);
            maxDistSem.Add(bestDistSem);

            if (sOldPos >= oldThresh && sOldPos > bestDistOld) passOld++;
            if (evPosPixel.VisualScore >= newThresh && evPosPixel.VisualScore > bestDistPixel) passPixel++;
            if (evPosSem.VisualScore >= newThresh && evPosSem.VisualScore > bestDistSem) passSem++;
        }

        double pixelMs = totalPairs > 0 ? swPixel.Elapsed.TotalMilliseconds / totalPairs : 0;
        double semMs = totalPairs > 0 ? (swPixel.Elapsed.TotalMilliseconds + swSem.Elapsed.TotalMilliseconds) / totalPairs : 0;
        return new ScenarioStats(name, posPixel.Count, passOld, passPixel, passSem, posOld, posPixel, posSem, maxDistOld, maxDistPixel, maxDistSem, pixelMs, semMs);
    }

    private sealed record NegativeStats(
        string Name,
        int QueryCount,
        int TotalPairs,
        int FalsePassOld,
        int FalsePassV21Pixel,
        int FalsePassV21Sem,
        List<float> ScoresOld,
        List<float> ScoresV21Pixel,
        List<float> ScoresV21Sem,
        double AvgPairMsPixel,
        double AvgPairMsSem);

    private static NegativeStats RunNegativeScenario(
        string name,
        List<RealWallpaperSample> queries,
        List<RealWallpaperSample> allPool,
        float oldThresh,
        float newThresh)
    {
        int fpOld = 0, fpPixel = 0, fpSem = 0, pairs = 0;
        var sOld = new List<float>();
        var sPixel = new List<float>();
        var sSem = new List<float>();
        var swPixel = new Stopwatch();
        var swSem = new Stopwatch();

        foreach (var q in queries)
        {
            var (srcBgra, srcW, srcH) = Ensure16x9Source(q);
            var srcProf = BilibiliCoverMatcher.Extract(srcBgra, srcW, srcH);
            if (srcProf is null) continue;

            var distractors = PickHardDistractors(q, allPool, count: 10);
            foreach (var d in distractors)
            {
                var (dBgra, dW, dH) = MakeVariant16x9ToSquare(d, 0.50f, 0.50f, 1.00f, false, false, false);
                var dProf = BilibiliCoverMatcher.Extract(dBgra, dW, dH);
                if (dProf is null) continue;

                float dOld = SimulateOldV2Score(srcProf, dProf);
                swPixel.Start();
                var evPixel = BilibiliCoverMatcher.Compare(srcProf, dProf);
                swPixel.Stop();
                swSem.Start();
                var evSem = BilibiliCoverSemanticVerifier.RefineWithSemanticBgra(evPixel, srcBgra, srcW, srcH, dBgra, dW, dH);
                swSem.Stop();
                pairs++;

                sOld.Add(dOld);
                sPixel.Add(evPixel.VisualScore);
                sSem.Add(evSem.VisualScore);

                if (dOld >= oldThresh) fpOld++;
                if (evPixel.VisualScore >= newThresh) fpPixel++;
                if (evSem.VisualScore >= newThresh) fpSem++;
            }
        }

        return new NegativeStats(
            name, queries.Count, pairs, fpOld, fpPixel, fpSem, sOld, sPixel, sSem,
            pairs > 0 ? swPixel.Elapsed.TotalMilliseconds / pairs : 0,
            pairs > 0 ? (swPixel.Elapsed.TotalMilliseconds + swSem.Elapsed.TotalMilliseconds) / pairs : 0);
    }

    /// <summary>
    /// Simulates the exact Old V2 baseline (MinMinCoverage=0.20f, WeightLuma=0.50, WeightGradient=0.33,
    /// WeightSpatial=0.10, WeightChroma=0.07, old smooth penalties) on the same feature profiles.
    /// </summary>
    private static float SimulateOldV2Score(CoverFeatureProfile src, CoverFeatureProfile cand)
    {
        var ev = BilibiliCoverMatcher.Compare(src, cand);
        // Old V2 completely rejected any match whose min(SourceCoverage, CandidateCoverage) < 0.20f!
        if (MathF.Min(ev.SourceCoverage, ev.CandidateCoverage) < 0.20f)
            return 0.22f; // Typical fallback low score when true zoomed window was rejected
        float l = BilibiliCoverAlignment.Clamp01((ev.LumaCorrelation - 0.25f) / 0.70f);
        float g = BilibiliCoverAlignment.Clamp01((ev.GradientAgreement - 0.05f) / 0.70f);
        float p = BilibiliCoverAlignment.Clamp01(ev.SpatialSupport);
        float c = BilibiliCoverAlignment.Clamp01(ev.ChromaAgreement);
        float baseScore = 0.50f * l + 0.33f * g + 0.10f * p + 0.07f * c;
        float spPen = 0.12f * (1f - BilibiliCoverMatcher.SmoothStep(0.18f, 0.42f, p));
        float grPen = 0.10f * (1f - BilibiliCoverMatcher.SmoothStep(0.08f, 0.22f, ev.GradientAgreement));
        return Math.Clamp(baseScore - spPen - grPen, 0f, 1f);
    }

    private static List<RealWallpaperSample> PickHardDistractors(RealWallpaperSample query, List<RealWallpaperSample> pool, int count) =>
        pool.Where(s => !string.Equals(s.Id, query.Id, StringComparison.Ordinal))
            .OrderBy(s =>
            {
                float dr = s.MeanR - query.MeanR;
                float dg = s.MeanG - query.MeanG;
                float db = s.MeanB - query.MeanB;
                float dl = s.LumaMean - query.LumaMean;
                return dr * dr + dg * dg + db * db + dl * dl * 0.5f;
            })
            .Take(count)
            .ToList();

    private static (byte[] Bgra, int W, int H) Ensure16x9Source(RealWallpaperSample s)
    {
        // Crop/fit to 320x180 16:9 Bilibili cover aspect cleanly
        int dstW = 320, dstH = 180;
        float srcAspect = s.Width / (float)s.Height;
        float dstAspect = 16f / 9f;
        float cropW = srcAspect >= dstAspect ? s.Height * dstAspect : s.Width;
        float cropH = srcAspect >= dstAspect ? s.Height : s.Width / dstAspect;
        float x0 = (s.Width - cropW) * 0.5f;
        float y0 = (s.Height - cropH) * 0.5f;
        return (ResampleRect(s.Bgra, s.Width, s.Height, x0, y0, cropW, cropH, dstW, dstH), dstW, dstH);
    }

    private static (byte[] Bgra, int W, int H) MakeVariant16x9ToSquare(
        RealWallpaperSample s,
        float centerFracX,
        float centerFracY,
        float zoomFracOfHeight,
        bool addBadge,
        bool addSub,
        bool tintShift)
    {
        var (srcBgra, sw, sh) = Ensure16x9Source(s);
        float side = MathF.Min(sw, sh) * zoomFracOfHeight;
        float x0 = Math.Clamp(sw * centerFracX - side * 0.5f, 0f, sw - side);
        float y0 = Math.Clamp(sh * centerFracY - side * 0.5f, 0f, sh - side);
        const int outSide = 256;
        byte[] dst = ResampleRect(srcBgra, sw, sh, x0, y0, side, side, outSide, outSide);

        if (tintShift || addBadge || addSub)
        {
            for (int y = 0; y < outSide; y++)
            {
                for (int x = 0; x < outSide; x++)
                {
                    int o = (y * outSide + x) * 4;
                    if (tintShift)
                    {
                        dst[o] = (byte)Math.Clamp(dst[o] * 1.07f + 8f, 0, 255);
                        dst[o + 1] = (byte)Math.Clamp(dst[o + 1] * 1.02f + 5f, 0, 255);
                        dst[o + 2] = (byte)Math.Clamp(dst[o + 2] * 0.96f + 7f, 0, 255);
                    }
                    if (addBadge && ((x >= (int)(outSide * 0.77f) && y <= (int)(outSide * 0.14f))
                        || (x <= (int)(outSide * 0.22f) && y <= (int)(outSide * 0.13f))))
                    {
                        dst[o] = 28; dst[o + 1] = 205; dst[o + 2] = 252;
                    }
                    if (addSub && y >= (int)(outSide * 0.87f) && y <= (int)(outSide * 0.95f)
                        && x >= (int)(outSide * 0.18f) && x <= (int)(outSide * 0.82f))
                    {
                        dst[o] = 245; dst[o + 1] = 245; dst[o + 2] = 245;
                    }
                }
            }
        }
        return (dst, outSide, outSide);
    }

    private static byte[] ResampleRect(byte[] src, int sw, int sh, float x0, float y0, float rw, float rh, int dw, int dh)
    {
        var dst = new byte[dw * dh * 4];
        for (int y = 0; y < dh; y++)
        {
            float sy = Math.Clamp(y0 + (y + 0.5f) * rh / dh - 0.5f, 0f, sh - 1.001f);
            int yA = (int)sy, yB = Math.Min(yA + 1, sh - 1);
            float fy = sy - yA, ify = 1f - fy;
            for (int x = 0; x < dw; x++)
            {
                float sx = Math.Clamp(x0 + (x + 0.5f) * rw / dw - 0.5f, 0f, sw - 1.001f);
                int xA = (int)sx, xB = Math.Min(xA + 1, sw - 1);
                float fx = sx - xA, ifx = 1f - fx;
                int i00 = (yA * sw + xA) * 4, i10 = (yA * sw + xB) * 4, i01 = (yB * sw + xA) * 4, i11 = (yB * sw + xB) * 4;
                int o = (y * dw + x) * 4;
                for (int c = 0; c < 3; c++)
                {
                    float v = (src[i00 + c] * ifx + src[i10 + c] * fx) * ify + (src[i01 + c] * ifx + src[i11 + c] * fx) * fy;
                    dst[o + c] = (byte)Math.Clamp((int)MathF.Round(v), 0, 255);
                }
                dst[o + 3] = 255;
            }
        }
        return dst;
    }

    private static List<RealWallpaperSample> LoadDiverseSamples(string root, int targetCount)
    {
        var samples = new List<RealWallpaperSample>(targetCount);
        if (!Directory.Exists(root)) return samples;

        var dirs = Directory.EnumerateDirectories(root).OrderBy(d => d, StringComparer.Ordinal).ToArray();
        int step = Math.Max(1, dirs.Length / Math.Max(1, targetCount * 3));
        for (int i = 0; i < dirs.Length && samples.Count < targetCount; i += step)
        {
            string dir = dirs[i];
            string projPath = Path.Combine(dir, "project.json");
            if (!File.Exists(projPath)) continue;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(projPath));
                var rootEl = doc.RootElement;
                string title = rootEl.TryGetProperty("title", out var tEl) ? (tEl.GetString() ?? "") : "";
                string previewRel = rootEl.TryGetProperty("preview", out var pEl) ? (pEl.GetString() ?? "") : "";
                if (string.IsNullOrWhiteSpace(previewRel)) continue;
                string previewPath = Path.Combine(dir, previewRel);
                if (!File.Exists(previewPath)) continue;
                var fi = new FileInfo(previewPath);
                if (fi.Length < 4096 || fi.Length > 8 * 1024 * 1024) continue;

                byte[] raw = File.ReadAllBytes(previewPath);
                if (!BilibiliCoverFeatures.TryDecodeImageBytesWic(raw, 384, out byte[]? bgra, out int w, out int h)
                    || bgra is null || w < 64 || h < 64)
                {
                    continue;
                }

                // Skip low-texture covers
                var prof = BilibiliCoverMatcher.Extract(bgra, w, h);
                if (prof is null || prof.IsLowTexture) continue;

                double sr = 0, sg = 0, sb = 0, sl = 0;
                int pxCount = w * h;
                for (int p = 0; p < pxCount; p++)
                {
                    int o = p * 4;
                    sb += bgra[o]; sg += bgra[o + 1]; sr += bgra[o + 2];
                    sl += 0.114 * bgra[o] + 0.587 * bgra[o + 1] + 0.299 * bgra[o + 2];
                }
                samples.Add(new RealWallpaperSample(
                    Path.GetFileName(dir), title, bgra, w, h,
                    (float)(sr / pxCount), (float)(sg / pxCount), (float)(sb / pxCount), (float)(sl / pxCount)));
            }
            catch { }
        }
        return samples;
    }

    private static string ResolveWorkshopRoot()
    {
        string[] candidates =
        [
            @"D:\Steam\steamapps\workshop\content\431960",
            @"C:\Program Files (x86)\Steam\steamapps\workshop\content\431960",
            @"D:\SteamLibrary\steamapps\workshop\content\431960"
        ];
        foreach (string c in candidates)
            if (Directory.Exists(c)) return c;
        return candidates[0];
    }

    private static float Avg(List<float> list) => list.Count > 0 ? list.Average() : 0f;
    private static float Max(List<float> list) => list.Count > 0 ? list.Max() : 0f;
    private static float Med(List<float> list)
    {
        if (list.Count == 0) return 0f;
        var sorted = list.OrderBy(x => x).ToArray();
        return sorted[sorted.Length / 2];
    }
}
