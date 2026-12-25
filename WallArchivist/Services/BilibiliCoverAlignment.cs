using System.Buffers;

namespace WallArchivist.Services;

/// <summary>
/// Stage B + C alignment engine: bidirectional partial-overlap uniform-scale + translation search
/// (coarse 12x12 -> medium 24x24 -> fine 40x40), static corner-badge masks mapped back to each
/// image's own coordinates, and spatially unbiased Huber outlier suppression capped at 12% weight.
/// Zero heap allocations per sliding window (uses stackalloc + one rented ArrayPool workspace per Compare).
/// </summary>
internal static class BilibiliCoverAlignment
{
    internal const int CoarseGrid = 12;
    internal const int MediumGrid = 24;
    internal const int FineGrid = 40;
    internal const int MaxCoarseCandidates = 4096;
    internal const int MaxMediumCandidates = 256;
    internal const int MaxFineCandidates = 64;
    internal const int DiverseSeedCount = 6;
    internal const float MinMaxCoverage = 0.62f;
    internal const float MinMinCoverage = 0.20f;
    // Allow 0.50x–0.75x zoomed 1:1 close-up crops (cA ~ 0.14–0.32) ONLY when one image is cleanly contained
    // inside the other (max(cA, cB) >= 0.88), avoiding edge-sliding explosion in coarse search!
    internal const float MinContainedCoverage = 0.13f;
    internal const float ContainedHighCoverageThreshold = 0.88f;
    internal const float MaxOutlierWeightFraction = 0.12f;
    internal const float HuberDelta = 1.5f;
    internal const float Epsilon = 1e-4f;

    private static readonly float[] CoarseScaleFactors =
        [0.58f, 0.68f, 0.78f, 0.88f, 1.00f, 1.12f, 1.28f, 1.48f];

    internal readonly record struct OverlapTransform(
        float Scale, float Tx, float Ty, float SourceCoverage, float CandidateCoverage,
        CoverRegionRect SourceContentRegion, CoverRegionRect CandidateContentRegion);

    internal readonly record struct WindowEvaluation(
        OverlapTransform Transform,
        float RawLumaCorr, float RobustLumaCorr, float CombinedLumaCorr, float GradientCorr,
        float ChromaDist, float SpatialSupport, int ValidBlockCount, int ValidQuadrantCount,
        float StdA, float StdB, float GradRmsA, float GradRmsB, float RankScore);

    private readonly record struct CoarseCandidate(OverlapTransform Transform, float Score);

    internal static WindowEvaluation FindBestAlignment(
        CoverFeatureProfile source, CoverFeatureProfile candidate,
        out int coarseEvaluated, out int mediumEvaluated, out int fineEvaluated)
    {
        coarseEvaluated = 0; mediumEvaluated = 0; fineEvaluated = 0;
        float maxSideA = MathF.Max(source.ContentAspect, 1f);
        float wA = source.ContentAspect / maxSideA, hA = 1f / maxSideA;
        float maxSideB = MathF.Max(candidate.ContentAspect, 1f);
        float wB = candidate.ContentAspect / maxSideB, hB = 1f / maxSideB;
        float shortA = MathF.Min(wA, hA);
        float sFit = MathF.Min(wA / wB, hA / hB);
        float sFill = MathF.Max(wA / wB, hA / hB);

        const int maxCells = FineGrid * FineGrid;
        // Slots 0..10: 11 plane buffers; slot 11 prefix: 1D separable X-coord scratch (zero per-window stackalloc!).
        float[] floatPool = ArrayPool<float>.Shared.Rent(maxCells * 11 + FineGrid * 6);
        float[] histPool = ArrayPool<float>.Shared.Rent(64);
        int[] intPool = ArrayPool<int>.Shared.Rent(FineGrid * 8);
        try
        {
            Span<float> scratch = floatPool.AsSpan(0, maxCells * 11 + FineGrid * 6);
            Span<float> hist = histPool.AsSpan(0, 64);
            Span<int> idxScratch = intPool.AsSpan(0, FineGrid * 8);
            Span<float> scales = stackalloc float[18];
            int scaleCount = BuildScaleSchedule(sFit, sFill, scales);
            float baseStep = 0.08f * shortA;
            int planned = EstimateCoarseCount(scales[..scaleCount], wA, hA, wB, hB, baseStep);
            float coarseStep = baseStep * (planned > MaxCoarseCandidates ? MathF.Sqrt(planned / (float)MaxCoarseCandidates) : 1f);

            Span<CoarseCandidate> seeds = stackalloc CoarseCandidate[DiverseSeedCount];
            int seedCount = 0;
            bool hasFallback = false;
            OverlapTransform fallbackTransform = default;
            float fallbackScore = float.NegativeInfinity;
            Span<float> xs = stackalloc float[48];
            Span<float> ys = stackalloc float[48];

            for (int si = 0; si < scaleCount && coarseEvaluated < MaxCoarseCandidates; si++)
            {
                float s = scales[si], bw = s * wB, bh = s * hB;
                if (!TryGetTranslationBounds(wA, hA, bw, bh, out float minTx, out float maxTx, out float minTy, out float maxTy))
                    continue;
                float stepForScale = (bw * bh < MinMinCoverage * wA * hA) ? coarseStep * 1.45f : coarseStep;
                int nx = BuildAxisPositions(minTx, maxTx, wA, bw, stepForScale, xs);
                int ny = BuildAxisPositions(minTy, maxTy, hA, bh, stepForScale, ys);
                for (int iy = 0; iy < ny && coarseEvaluated < MaxCoarseCandidates; iy++)
                {
                    float ty = ys[iy];
                    for (int ix = 0; ix < nx && coarseEvaluated < MaxCoarseCandidates; ix++)
                    {
                        if (!TryBuildOverlapTransform(wA, hA, wB, hB, s, xs[ix], ty, out var tr)) continue;
                        coarseEvaluated++;
                        float score = EvaluateCoarse12(source, candidate, tr, scratch, hist, idxScratch);
                        if (!hasFallback || score > fallbackScore)
                        { hasFallback = true; fallbackScore = score; fallbackTransform = tr; }
                        if (score > -0.5f)
                            InsertDiverseSeed(seeds, ref seedCount, new CoarseCandidate(tr, score), shortA);
                    }
                }
            }

            // Explicit multi-scale local sub-crop anchor injection (0.55x / 0.75x at center & off-center anchors)
            // when aspect ratios differ (e.g. 16:9 Bilibili cover vs 1:1 Workshop zoomed crop) and coarse hasn't already locked >= 0.75.
            if ((seedCount == 0 || seeds[0].Score < 0.75f)
                && MathF.Abs(source.ContentAspect - candidate.ContentAspect) >= 0.15f)
            {
                ReadOnlySpan<float> anchorScales = [0.55f, 0.75f];
                ReadOnlySpan<float> anchorFracsX = [0.28f, 0.50f, 0.72f];
                ReadOnlySpan<float> anchorFracsY = [0.42f, 0.55f];
                for (int asi = 0; asi < anchorScales.Length && coarseEvaluated < MaxCoarseCandidates; asi++)
                {
                    float s = sFit * anchorScales[asi];
                    float bw = s * wB, bh = s * hB;
                    for (int ay = 0; ay < anchorFracsY.Length && coarseEvaluated < MaxCoarseCandidates; ay++)
                    {
                        float ty = Math.Clamp(hA * anchorFracsY[ay] - bh * 0.5f, 0f, MathF.Max(0f, hA - bh));
                        for (int ax = 0; ax < anchorFracsX.Length && coarseEvaluated < MaxCoarseCandidates; ax++)
                        {
                            float tx = Math.Clamp(wA * anchorFracsX[ax] - bw * 0.5f, 0f, MathF.Max(0f, wA - bw));
                            if (!TryBuildOverlapTransform(wA, hA, wB, hB, s, tx, ty, out var tr)) continue;
                            coarseEvaluated++;
                            float score = EvaluateCoarse12(source, candidate, tr, scratch, hist, idxScratch);
                            if (!hasFallback || score > fallbackScore)
                            { hasFallback = true; fallbackScore = score; fallbackTransform = tr; }
                            if (score > -0.5f)
                                InsertDiverseSeed(seeds, ref seedCount, new CoarseCandidate(tr, score), shortA);
                        }
                    }
                }
            }

            if (!hasFallback) return default;
            if (seedCount == 0) { seeds[0] = new CoarseCandidate(fallbackTransform, fallbackScore); seedCount = 1; }

            // Medium 24x24 search around top 6 diverse seeds (±6% scale, 3% translation step, cap 256).
            // Always refine top 2 seeds; refine seeds 3..6 only when plausible (within 0.18 of top seed).
            Span<CoarseCandidate> mediumBest = stackalloc CoarseCandidate[4];
            int mediumBestCount = 0;
            ReadOnlySpan<float> medScaleDeltas = [0.94f, 1.00f, 1.06f];
            float medStep = 0.03f * shortA;
            float medScoreFloor = seeds[0].Score - 0.25f;

            for (int i = 0; i < seedCount && mediumEvaluated < MaxMediumCandidates; i++)
            {
                if (i >= 2 && seeds[i].Score < medScoreFloor) break;
                var seed = seeds[i].Transform;
                for (int sd = 0; sd < medScaleDeltas.Length && mediumEvaluated < MaxMediumCandidates; sd++)
                {
                    float s = seed.Scale * medScaleDeltas[sd];
                    float baseTx = seed.Tx + (seed.Scale * wB - s * wB) * 0.5f;
                    float baseTy = seed.Ty + (seed.Scale * hB - s * hB) * 0.5f;
                    for (int dy = -1; dy <= 1 && mediumEvaluated < MaxMediumCandidates; dy++)
                        for (int dx = -1; dx <= 1 && mediumEvaluated < MaxMediumCandidates; dx++)
                        {
                            if (!TryBuildOverlapTransform(wA, hA, wB, hB, s, baseTx + dx * medStep, baseTy + dy * medStep, out var tr)) continue;
                            mediumEvaluated++;
                            var eval = EvaluateWindow(source, candidate, tr, MediumGrid, true, computeSpatial: false, computeChroma: false, scratch, hist, idxScratch);
                            InsertDiverseSeed(mediumBest, ref mediumBestCount, new CoarseCandidate(tr, eval.RankScore), shortA * 0.75f);
                        }
                }
            }

            if (mediumBestCount > 0 && mediumEvaluated + 8 <= MaxMediumCandidates)
            {
                var topSeed = mediumBest[0].Transform;
                float wideStep = 0.06f * shortA;
                ReadOnlySpan<int> dxs = [-1, 1, 0, 0, -1, 1, -1, 1];
                ReadOnlySpan<int> dys = [0, 0, -1, 1, -1, -1, 1, 1];
                for (int k = 0; k < 8 && mediumEvaluated < MaxMediumCandidates; k++)
                {
                    if (!TryBuildOverlapTransform(wA, hA, wB, hB, topSeed.Scale, topSeed.Tx + dxs[k] * wideStep, topSeed.Ty + dys[k] * wideStep, out var tr)) continue;
                    mediumEvaluated++;
                    var eval = EvaluateWindow(source, candidate, tr, MediumGrid, true, computeSpatial: false, computeChroma: false, scratch, hist, idxScratch);
                    InsertDiverseSeed(mediumBest, ref mediumBestCount, new CoarseCandidate(tr, eval.RankScore), shortA * 0.75f);
                }
            }

            if (mediumBestCount == 0) { mediumBest[0] = new CoarseCandidate(fallbackTransform, fallbackScore); mediumBestCount = 1; }

            // Fine 40x40 search (cap 64): optimize L+G+C via separable shift then scale sweep around top winner.
            ReadOnlySpan<float> fineScaleDeltas = [0.98f, 1.00f, 1.02f];
            float fineStep = 0.01f * shortA;
            Span<CoarseCandidate> fineTop = stackalloc CoarseCandidate[4];
            int fineTopCount = 0;
            WindowEvaluation bestFast = EvaluateWindow(source, candidate, mediumBest[0].Transform, FineGrid, false, computeSpatial: false, computeChroma: true, scratch, hist, idxScratch);
            InsertDiverseSeed(fineTop, ref fineTopCount, new CoarseCandidate(bestFast.Transform, bestFast.RankScore), shortA * 0.50f);
            fineEvaluated++;

            int fineSeedLimit = (mediumBestCount >= 2 && mediumBest[1].Score >= mediumBest[0].Score - 0.20f) ? 2 : 1;
            for (int i = 0; i < fineSeedLimit && fineEvaluated < MaxFineCandidates; i++)
            {
                var seed = mediumBest[i].Transform;
                // Step 1: 3x3 translation grid at seed scale.
                OverlapTransform bestShiftTr = seed;
                float bestShiftScore = float.NegativeInfinity;
                for (int dy = -1; dy <= 1 && fineEvaluated < MaxFineCandidates; dy++)
                    for (int dx = -1; dx <= 1 && fineEvaluated < MaxFineCandidates; dx++)
                    {
                        if (i == 0 && dx == 0 && dy == 0) { bestShiftScore = bestFast.RankScore; continue; }
                        if (!TryBuildOverlapTransform(wA, hA, wB, hB, seed.Scale, seed.Tx + dx * fineStep, seed.Ty + dy * fineStep, out var tr)) continue;
                        fineEvaluated++;
                        var eval = EvaluateWindow(source, candidate, tr, FineGrid, false, computeSpatial: false, computeChroma: true, scratch, hist, idxScratch);
                        if (eval.RankScore > bestShiftScore) { bestShiftScore = eval.RankScore; bestShiftTr = tr; }
                        if (eval.RankScore > bestFast.RankScore) bestFast = eval;
                        InsertDiverseSeed(fineTop, ref fineTopCount, new CoarseCandidate(tr, eval.RankScore), shortA * 0.50f);
                    }

                // Step 2: ±2% scale sweep anchored on the best translation.
                for (int sd = 0; sd < fineScaleDeltas.Length && fineEvaluated < MaxFineCandidates; sd++)
                {
                    if (fineScaleDeltas[sd] == 1.00f) continue;
                    float s = bestShiftTr.Scale * fineScaleDeltas[sd];
                    float baseTx = bestShiftTr.Tx + (bestShiftTr.Scale * wB - s * wB) * 0.5f;
                    float baseTy = bestShiftTr.Ty + (bestShiftTr.Scale * hB - s * hB) * 0.5f;
                    if (!TryBuildOverlapTransform(wA, hA, wB, hB, s, baseTx, baseTy, out var tr)) continue;
                    fineEvaluated++;
                    var eval = EvaluateWindow(source, candidate, tr, FineGrid, false, computeSpatial: false, computeChroma: true, scratch, hist, idxScratch);
                    if (eval.RankScore > bestFast.RankScore) bestFast = eval;
                    InsertDiverseSeed(fineTop, ref fineTopCount, new CoarseCandidate(tr, eval.RankScore), shortA * 0.50f);
                }
            }

            float polishStep = 0.005f * shortA;
            ReadOnlySpan<int> pDx = [-1, 1, 0, 0];
            ReadOnlySpan<int> pDy = [0, 0, -1, 1];
            var bestTr = bestFast.Transform;
            for (int k = 0; k < 4 && fineEvaluated + fineTopCount < MaxFineCandidates; k++)
            {
                if (!TryBuildOverlapTransform(wA, hA, wB, hB, bestTr.Scale, bestTr.Tx + pDx[k] * polishStep, bestTr.Ty + pDy[k] * polishStep, out var tr)) continue;
                fineEvaluated++;
                var eval = EvaluateWindow(source, candidate, tr, FineGrid, false, computeSpatial: false, computeChroma: true, scratch, hist, idxScratch);
                if (eval.RankScore > bestFast.RankScore) bestFast = eval;
                InsertDiverseSeed(fineTop, ref fineTopCount, new CoarseCandidate(tr, eval.RankScore), shortA * 0.50f);
            }

            // Final exact Stage D evaluation (including 4x4 spatial support) on the top 4 distinct fine candidates.
            // Prefer alignments that pass overlap texture thresholds so a smooth pocket never beats a real match!
            WindowEvaluation bestFinal = default;
            float bestFinalEffective = float.NegativeInfinity;
            bool hasFinal = false;
            for (int i = 0; i < fineTopCount; i++)
            {
                var eval = EvaluateWindow(source, candidate, fineTop[i].Transform, FineGrid, false, computeSpatial: true, computeChroma: true, scratch, hist, idxScratch);
                bool lowTex = eval.StdA < 6f || eval.StdB < 6f
                    || eval.GradRmsA < BilibiliCoverFeatures.LowTextureGradRmsThreshold
                    || eval.GradRmsB < BilibiliCoverFeatures.LowTextureGradRmsThreshold
                    || eval.ValidBlockCount < 2;
                float effective = lowTex ? MathF.Min(eval.RankScore, BilibiliCoverMatcher.InsufficientTextureScoreCap) - 0.5f : eval.RankScore;
                if (!hasFinal || effective > bestFinalEffective) { hasFinal = true; bestFinal = eval; bestFinalEffective = effective; }
            }
            return hasFinal ? bestFinal : bestFast;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(intPool);
            ArrayPool<float>.Shared.Return(histPool);
            ArrayPool<float>.Shared.Return(floatPool);
        }
    }

    private static int BuildScaleSchedule(float sFit, float sFill, Span<float> dst)
    {
        int count = 0;
        foreach (float f in CoarseScaleFactors) AddUniqueScale(dst, ref count, sFit * f);
        if (sFill > sFit * 1.15f)
        {
            AddUniqueScale(dst, ref count, sFill * 0.94f);
            AddUniqueScale(dst, ref count, sFill);
            AddUniqueScale(dst, ref count, sFill * 1.06f);
        }
        if (sFill > sFit * 1.45f)
        {
            AddUniqueScale(dst, ref count, sFill * 0.85f);
            AddUniqueScale(dst, ref count, sFill * 1.18f);
        }
        return count;
    }

    private static void AddUniqueScale(Span<float> dst, ref int count, float s)
    {
        if (s <= 0.05f || count >= dst.Length) return;
        for (int i = 0; i < count; i++)
            if (MathF.Abs(dst[i] - s) / MathF.Max(dst[i], s) < 0.025f) return;
        dst[count++] = s;
    }

    private static int EstimateCoarseCount(ReadOnlySpan<float> scales, float wA, float hA, float wB, float hB, float step)
    {
        int total = 0;
        foreach (float s in scales)
        {
            if (!TryGetTranslationBounds(wA, hA, s * wB, s * hB, out float minTx, out float maxTx, out float minTy, out float maxTy)) continue;
            total += Math.Min(48, (int)MathF.Ceiling((maxTx - minTx) / step) + 4)
                * Math.Min(48, (int)MathF.Ceiling((maxTy - minTy) / step) + 4);
        }
        return total;
    }

    private static bool TryGetTranslationBounds(float wA, float hA, float bw, float bh,
        out float minTx, out float maxTx, out float minTy, out float maxTy)
    {
        minTx = maxTx = minTy = maxTy = 0f;
        float maxOh = MathF.Min(hA, bh), maxOw = MathF.Min(wA, bw);
        if (maxOh <= 1e-4f || maxOw <= 1e-4f) return false;
        float areaA = wA * hA, areaB = bw * bh;
        // Small zoomed sub-crop fully contained inside source: search cleanly within [0, wA - bw] x [0, hA - bh]!
        if (bw <= wA + 1e-4f && bh <= hA + 1e-4f && areaB < MinMinCoverage * areaA && areaB >= MinContainedCoverage * areaA)
        {
            minTx = 0f; maxTx = MathF.Max(0f, wA - bw);
            minTy = 0f; maxTy = MathF.Max(0f, hA - bh);
            return true;
        }
        float minW = MathF.Max(MinMinCoverage * areaA / maxOh, MinMinCoverage * areaB / maxOh);
        float minH = MathF.Max(MinMinCoverage * areaA / maxOw, MinMinCoverage * areaB / maxOw);
        if (minW > maxOw + 1e-4f || minH > maxOh + 1e-4f) return false;
        minTx = minW - bw; maxTx = wA - minW; minTy = minH - bh; maxTy = hA - minH;
        return minTx <= maxTx + 1e-4f && minTy <= maxTy + 1e-4f;
    }

    private static int BuildAxisPositions(float minPos, float maxPos, float lenA, float lenB, float step, Span<float> dst)
    {
        int count = 0;
        AddAxisValue(dst, ref count, 0f, minPos, maxPos, 0.005f);
        AddAxisValue(dst, ref count, (lenA - lenB) * 0.5f, minPos, maxPos, 0.005f);
        AddAxisValue(dst, ref count, lenA - lenB, minPos, maxPos, 0.005f);
        if (maxPos > minPos + 1e-4f)
        {
            float effStep = MathF.Max(step, (maxPos - minPos) / (dst.Length - count - 1));
            for (float p = minPos; p <= maxPos + 1e-5f && count < dst.Length; p += effStep)
                AddAxisValue(dst, ref count, MathF.Min(p, maxPos), minPos, maxPos, effStep * 0.35f);
        }
        return count;
    }

    private static void AddAxisValue(Span<float> dst, ref int count, float value, float minPos, float maxPos, float minGap)
    {
        if (count >= dst.Length || value < minPos - 1e-4f || value > maxPos + 1e-4f) return;
        float clamped = Math.Clamp(value, minPos, maxPos);
        for (int i = 0; i < count; i++)
            if (MathF.Abs(dst[i] - clamped) < minGap) return;
        dst[count++] = clamped;
    }

    internal static bool TryBuildOverlapTransform(float wA, float hA, float wB, float hB,
        float scale, float tx, float ty, out OverlapTransform transform)
    {
        transform = default;
        float bw = scale * wB, bh = scale * hB;
        float ox0 = MathF.Max(0f, tx), oy0 = MathF.Max(0f, ty);
        float ox1 = MathF.Min(wA, tx + bw), oy1 = MathF.Min(hA, ty + bh);
        float ow = ox1 - ox0, oh = oy1 - oy0;
        if (ow <= 1e-4f || oh <= 1e-4f) return false;
        float ovArea = ow * oh;
        float cA = ovArea / (wA * hA), cB = ovArea / (bw * bh);
        float maxCov = MathF.Max(cA, cB);
        float minCovRequired = maxCov >= ContainedHighCoverageThreshold ? MinContainedCoverage : MinMinCoverage;
        if (maxCov < MinMaxCoverage || MathF.Min(cA, cB) < minCovRequired) return false;
        transform = new OverlapTransform(scale, tx, ty, cA, cB,
            new CoverRegionRect(ox0 / wA, oy0 / hA, ow / wA, oh / hA).Clamp01(),
            new CoverRegionRect((ox0 - tx) / bw, (oy0 - ty) / bh, ow / bw, oh / bh).Clamp01());
        return true;
    }

    private static void InsertDiverseSeed(Span<CoarseCandidate> seeds, ref int count, CoarseCandidate cand, float minCenterSep)
    {
        float cx = cand.Transform.SourceContentRegion.X + cand.Transform.SourceContentRegion.Width * 0.5f;
        float cy = cand.Transform.SourceContentRegion.Y + cand.Transform.SourceContentRegion.Height * 0.5f;
        float sepSq = MathF.Max(0.10f, minCenterSep * 0.18f); sepSq *= sepSq;
        for (int i = 0; i < count; i++)
        {
            var e = seeds[i].Transform;
            float dx = cx - (e.SourceContentRegion.X + e.SourceContentRegion.Width * 0.5f);
            float dy = cy - (e.SourceContentRegion.Y + e.SourceContentRegion.Height * 0.5f);
            float relScale = MathF.Abs(cand.Transform.Scale - e.Scale) / MathF.Max(cand.Transform.Scale, e.Scale);
            if (dx * dx + dy * dy < sepSq && relScale < 0.10f)
            {
                if (cand.Score > seeds[i].Score) { seeds[i] = cand; SortSeedsDesc(seeds[..count]); }
                return;
            }
        }
        if (count < seeds.Length) { seeds[count++] = cand; SortSeedsDesc(seeds[..count]); }
        else if (cand.Score > seeds[count - 1].Score) { seeds[count - 1] = cand; SortSeedsDesc(seeds[..count]); }
    }

    private static void SortSeedsDesc(Span<CoarseCandidate> seeds)
    {
        for (int i = 1; i < seeds.Length; i++)
        {
            var key = seeds[i]; int j = i - 1;
            while (j >= 0 && seeds[j].Score < key.Score) { seeds[j + 1] = seeds[j]; j--; }
            seeds[j + 1] = key;
        }
    }

    private static float EvaluateCoarse12(
        CoverFeatureProfile src, CoverFeatureProfile cand, OverlapTransform tr,
        Span<float> scratch, Span<float> hist, Span<int> idxScratch)
    {
        const int g = CoarseGrid, n = g * g;
        Span<float> a = scratch[..n], b = scratch.Slice(n, n);
        Span<float> wStatic = scratch.Slice(n * 2, n), wFinal = scratch.Slice(n * 3, n), res = scratch.Slice(n * 4, n);
        Span<float> coordScratch = scratch.Slice(FineGrid * FineGrid * 11, FineGrid * 6);
        // For truly zoomed sub-crops where Luma2 (24px) would be < 8px wide/tall, sample Luma1 (48px) so
        // 0.55x close-up details remain sharp in the 12x12 coarse pass without slowing normal windows!
        bool srcNeedsLuma1 = tr.SourceContentRegion.Width * src.W2 < 8.5f || tr.SourceContentRegion.Height * src.H2 < 7.5f;
        bool candNeedsLuma1 = tr.CandidateContentRegion.Width * cand.W2 < 8.5f || tr.CandidateContentRegion.Height * cand.H2 < 7.5f;
        SampleAlignedGridLumaAndMask(
            srcNeedsLuma1 ? src.Luma1 : src.Luma2, srcNeedsLuma1 ? src.W1 : src.W2, srcNeedsLuma1 ? src.H1 : src.H2,
            src.AlphaHalf, src.CW, src.CH, tr.SourceContentRegion,
            candNeedsLuma1 ? cand.Luma1 : cand.Luma2, candNeedsLuma1 ? cand.W1 : cand.W2, candNeedsLuma1 ? cand.H1 : cand.H2,
            cand.AlphaHalf, cand.CW, cand.CH, tr.CandidateContentRegion,
            g, a, b, wStatic, coordScratch, idxScratch);
        ComputeWeightedStats(a, b, wStatic, out float wSum, out float meanA, out float meanB, out float stdA, out float stdB, out float rawNcc);
        if (wSum < 1f || stdA < 5.5f || stdB < 5.5f) return -1f;
        if (rawNcc < 0.15f) return rawNcc - 1f;

        bool isTinySubCrop = MathF.Min(tr.SourceCoverage, tr.CandidateCoverage) < MinMinCoverage;
        if (rawNcc >= 0.85f)
        {
            float fastGrad = ComputeSimpleGradientCorr(a, b, wStatic, g);
            if (isTinySubCrop && fastGrad < 0.30f) return -1f;
            return 0.55f * Clamp01((rawNcc - 0.20f) / 0.75f) + 0.45f * Clamp01((fastGrad - 0.05f) / 0.70f);
        }

        ApplyHuberOutlierSuppression(a, b, wStatic, meanA, meanB, stdA, stdB, wFinal, res, hist);
        ComputeWeightedStats(a, b, wFinal, out _, out _, out _, out _, out _, out float robustNcc);
        float grad = ComputeSimpleGradientCorr(a, b, wFinal, g);
        if (isTinySubCrop && grad < 0.30f) return -1f;
        float rho = 0.25f * rawNcc + 0.75f * robustNcc;
        return 0.55f * Clamp01((rho - 0.20f) / 0.75f) + 0.45f * Clamp01((grad - 0.05f) / 0.70f);
    }

    internal static WindowEvaluation EvaluateWindow(
        CoverFeatureProfile src, CoverFeatureProfile cand, OverlapTransform tr,
        int grid, bool useLuma48, bool computeSpatial, bool computeChroma,
        Span<float> scratch, Span<float> hist, Span<int> idxScratch)
    {
        int n = grid * grid;
        Span<float> a = scratch[..n], b = scratch.Slice(n, n);
        Span<float> wStatic = scratch.Slice(n * 2, n), wFinal = scratch.Slice(n * 3, n), res = scratch.Slice(n * 4, n);
        Span<float> smoothA = scratch.Slice(n * 5, n), smoothB = scratch.Slice(n * 6, n);
        Span<float> gxA = scratch.Slice(n * 7, n), gyA = scratch.Slice(n * 8, n);
        Span<float> gxB = scratch.Slice(n * 9, n), gyB = scratch.Slice(n * 10, n);

        Span<float> coordScratch = scratch.Slice(FineGrid * FineGrid * 11, FineGrid * 6);
        SampleAlignedGridLumaAndMask(
            useLuma48 ? src.Luma1 : src.Luma0, useLuma48 ? src.W1 : src.W0, useLuma48 ? src.H1 : src.H0, src.AlphaHalf, src.CW, src.CH, tr.SourceContentRegion,
            useLuma48 ? cand.Luma1 : cand.Luma0, useLuma48 ? cand.W1 : cand.W0, useLuma48 ? cand.H1 : cand.H0, cand.AlphaHalf, cand.CW, cand.CH, tr.CandidateContentRegion,
            grid, a, b, wStatic, coordScratch, idxScratch);

        ComputeWeightedStats(a, b, wStatic, out float wSum, out float meanA, out float meanB, out float stdA, out float stdB, out float rawNcc);
        if (wSum < 2f) return default;
        if (!computeSpatial && rawNcc < 0.06f)
            return new WindowEvaluation(tr, rawNcc, rawNcc, rawNcc, 0f, 100f, 0f, 0, 0, stdA, stdB, 0f, 0f, rawNcc - 1f);

        ApplyHuberOutlierSuppression(a, b, wStatic, meanA, meanB, stdA, stdB, wFinal, res, hist);
        ComputeWeightedStats(a, b, wFinal, out _, out _, out _, out _, out _, out float robustNcc);

        ApplyLowPass3x3(a, smoothA, grid);
        ApplyLowPass3x3(b, smoothB, grid);
        float gradCorr = ComputeSobelGradientCorr(smoothA, smoothB, wFinal, grid, gxA, gyA, gxB, gyB, computeSpatial, out float gradRmsA, out float gradRmsB);

        // Compute 4x4 spatial support BEFORE chroma reuses scratch slots n*5..n*8 (gxA/gyA live in n*7..n*8).
        float spatialSupport = 0f;
        int validBlocks = 0, validQuadrants = 0;
        if (computeSpatial)
            spatialSupport = ComputeSpatialSupport4x4(a, b, gxA, gyA, gxB, gyB, wStatic, wFinal, grid, out validBlocks, out validQuadrants);

        float chromaDist = computeChroma
            ? ComputeCenteredChromaDist(src, cand, tr, wFinal, grid, scratch.Slice(n * 5, n), scratch.Slice(n * 6, n), scratch.Slice(n * 7, n), scratch.Slice(n * 8, n), coordScratch, idxScratch)
            : 24f;
        float rho = 0.25f * rawNcc + 0.75f * robustNcc;
        float l = Clamp01((rho - 0.25f) / 0.70f), g = Clamp01((gradCorr - 0.05f) / 0.70f), c = MathF.Exp(-chromaDist / 36f);
        float rankScore = computeSpatial
            ? BilibiliCoverMatcher.WeightLuma * l + BilibiliCoverMatcher.WeightGradient * g + BilibiliCoverMatcher.WeightSpatial * spatialSupport + BilibiliCoverMatcher.WeightChroma * c
            : (computeChroma ? (0.55f * l + 0.37f * g + 0.08f * c) : (0.60f * l + 0.40f * g));
        rankScore *= 0.90f + 0.10f * Clamp01((MathF.Max(tr.SourceCoverage, tr.CandidateCoverage) - MinMaxCoverage) / 0.28f);
        if (stdA < 5f || stdB < 5f) rankScore = -1f;
        return new WindowEvaluation(tr, rawNcc, robustNcc, rho, gradCorr, chromaDist, spatialSupport, validBlocks, validQuadrants, stdA, stdB, gradRmsA, gradRmsB, rankScore);
    }

    private static void SampleAlignedGridLumaAndMask(
        byte[] sLuma, int sW, int sH, byte[]? sAlpha, int sAW, int sAH, CoverRegionRect sRect,
        byte[] cLuma, int cW, int cH, byte[]? cAlpha, int cAW, int cAH, CoverRegionRect cRect,
        int grid, Span<float> dstA, Span<float> dstB, Span<float> dstW, Span<float> coordScratch, Span<int> idxScratch)
    {
        Span<float> txa = coordScratch[..grid], txb = coordScratch.Slice(FineGrid, grid);
        Span<float> wAx = coordScratch.Slice(FineGrid * 2, grid), wBx = coordScratch.Slice(FineGrid * 3, grid);
        Span<float> wABx = coordScratch.Slice(FineGrid * 4, grid);
        Span<int> sx0 = idxScratch[..grid], sx1 = idxScratch.Slice(FineGrid, grid);
        Span<int> cx0 = idxScratch.Slice(FineGrid * 2, grid), cx1 = idxScratch.Slice(FineGrid * 3, grid);
        Span<int> aCx = idxScratch.Slice(FineGrid * 4, grid), bCx = idxScratch.Slice(FineGrid * 5, grid);
        bool hasAlpha = sAlpha is not null || cAlpha is not null;
        Span<int> sAx = idxScratch.Slice(FineGrid * 6, grid), cAx = idxScratch.Slice(FineGrid * 7, grid);

        float sStepU = sRect.Width / grid, cStepU = cRect.Width / grid;
        float sMaxX = sW - 1.0001f, cMaxX = cW - 1.0001f;
        for (int x = 0; x < grid; x++)
        {
            float t = x + 0.5f;
            float ua = sRect.X + t * sStepU, ub = cRect.X + t * cStepU;
            float wax = (ua <= 0.03f || ua >= 0.97f) ? 0.65f : 1f;
            float wbx = (ub <= 0.03f || ub >= 0.97f) ? 0.65f : 1f;
            wAx[x] = wax;
            wBx[x] = wbx;
            wABx[x] = wax * wbx;
            // Suppress top-left/top-right watermark zones ("4K HDR" / "60FPS" / UP badges) while keeping
            // full-frame edge energy intact for Huber outlier suppression.
            aCx[x] = (ua <= 0.20f || ua >= 0.80f) ? 1 : 0;
            bCx[x] = (ub <= 0.18f || ub >= 0.82f) ? 1 : 0;
            float fxa = Math.Clamp(ua * sW - 0.5f, 0f, sMaxX);
            int ix0 = (int)fxa; sx0[x] = ix0; sx1[x] = Math.Min(ix0 + 1, sW - 1); txa[x] = fxa - ix0;
            float fxb = Math.Clamp(ub * cW - 0.5f, 0f, cMaxX);
            int jx0 = (int)fxb; cx0[x] = jx0; cx1[x] = Math.Min(jx0 + 1, cW - 1); txb[x] = fxb - jx0;
            if (hasAlpha) { sAx[x] = Math.Clamp((int)(ua * sAW), 0, sAW - 1); cAx[x] = Math.Clamp((int)(ub * cAW), 0, cAW - 1); }
        }

        float sStepV = sRect.Height / grid, cStepV = cRect.Height / grid;
        float sMaxY = sH - 1.0001f, cMaxY = cH - 1.0001f;
        for (int y = 0; y < grid; y++)
        {
            float t = y + 0.5f;
            float va = sRect.Y + t * sStepV, vb = cRect.Y + t * cStepV;
            float wAy = (va <= 0.03f || va >= 0.97f) ? 0.65f : 1f;
            float wBy = (vb <= 0.03f || vb >= 0.97f) ? 0.65f : 1f;
            bool aTopCorner = va <= 0.16f, aBotCorner = va >= 0.86f;
            bool bTopCorner = vb <= 0.16f, bBotCorner = vb >= 0.86f;
            float aCornerW = aTopCorner ? 0.15f : (aBotCorner ? 0.20f : 0f);
            float bCornerW = bTopCorner ? 0.15f : (bBotCorner ? 0.20f : 0f);
            float fya = Math.Clamp(va * sH - 0.5f, 0f, sMaxY);
            int sya0 = (int)fya, sya1 = Math.Min(sya0 + 1, sH - 1);
            float tya = fya - sya0, itya = 1f - tya;
            float fyb = Math.Clamp(vb * cH - 0.5f, 0f, cMaxY);
            int cyb0 = (int)fyb, cyb1 = Math.Min(cyb0 + 1, cH - 1);
            float tyb = fyb - cyb0, ityb = 1f - tyb;
            int rowOff = y * grid;
            ReadOnlySpan<byte> s0 = sLuma.AsSpan(sya0 * sW, sW);
            ReadOnlySpan<byte> s1 = sLuma.AsSpan(sya1 * sW, sW);
            ReadOnlySpan<byte> c0 = cLuma.AsSpan(cyb0 * cW, cW);
            ReadOnlySpan<byte> c1 = cLuma.AsSpan(cyb1 * cW, cW);

            if (!hasAlpha)
            {
                if (aCornerW == 0f && bCornerW == 0f)
                {
                    if (wAy == 1f && wBy == 1f)
                    {
                        for (int x = 0; x < grid; x++)
                        {
                            float ta = txa[x], tb = txb[x];
                            int xa0 = sx0[x], xa1 = sx1[x], xb0 = cx0[x], xb1 = cx1[x];
                            float a00 = s0[xa0], a10 = s1[xa0];
                            float b00 = c0[xb0], b10 = c1[xb0];
                            int idx = rowOff + x;
                            dstA[idx] = (a00 + (s0[xa1] - a00) * ta) * itya + (a10 + (s1[xa1] - a10) * ta) * tya;
                            dstB[idx] = (b00 + (c0[xb1] - b00) * tb) * ityb + (b10 + (c1[xb1] - b10) * tb) * tyb;
                            dstW[idx] = wABx[x];
                        }
                    }
                    else
                    {
                        for (int x = 0; x < grid; x++)
                        {
                            float ta = txa[x], tb = txb[x];
                            int xa0 = sx0[x], xa1 = sx1[x], xb0 = cx0[x], xb1 = cx1[x];
                            float a00 = s0[xa0], a10 = s1[xa0];
                            float b00 = c0[xb0], b10 = c1[xb0];
                            int idx = rowOff + x;
                            dstA[idx] = (a00 + (s0[xa1] - a00) * ta) * itya + (a10 + (s1[xa1] - a10) * ta) * tya;
                            dstB[idx] = (b00 + (c0[xb1] - b00) * tb) * ityb + (b10 + (c1[xb1] - b10) * tb) * tyb;
                            dstW[idx] = MathF.Min(wAx[x], wAy) * MathF.Min(wBx[x], wBy);
                        }
                    }
                }
                else
                {
                    for (int x = 0; x < grid; x++)
                    {
                        float wa = (aCornerW > 0f && aCx[x] != 0) ? aCornerW : MathF.Min(wAx[x], wAy);
                        float wb = (bCornerW > 0f && bCx[x] != 0) ? bCornerW : MathF.Min(wBx[x], wBy);
                        float ta = txa[x], tb = txb[x];
                        int xa0 = sx0[x], xa1 = sx1[x], xb0 = cx0[x], xb1 = cx1[x];
                        float a00 = s0[xa0], a10 = s1[xa0];
                        float b00 = c0[xb0], b10 = c1[xb0];
                        int idx = rowOff + x;
                        dstA[idx] = (a00 + (s0[xa1] - a00) * ta) * itya + (a10 + (s1[xa1] - a10) * ta) * tya;
                        dstB[idx] = (b00 + (c0[xb1] - b00) * tb) * ityb + (b10 + (c1[xb1] - b10) * tb) * tyb;
                        dstW[idx] = wa * wb;
                    }
                }
            }
            else
            {
                int saRow = sAlpha is not null ? Math.Clamp((int)(va * sAH), 0, sAH - 1) * sAW : 0;
                int caRow = cAlpha is not null ? Math.Clamp((int)(vb * cAH), 0, cAH - 1) * cAW : 0;
                for (int x = 0; x < grid; x++)
                {
                    float wa = (aCornerW > 0f && aCx[x] != 0) ? aCornerW : MathF.Min(wAx[x], wAy);
                    float wb = (bCornerW > 0f && bCx[x] != 0) ? bCornerW : MathF.Min(wBx[x], wBy);
                    if (sAlpha is not null) wa *= sAlpha[saRow + sAx[x]] * (1f / 255f);
                    if (cAlpha is not null) wb *= cAlpha[caRow + cAx[x]] * (1f / 255f);
                    float ta = txa[x], tb = txb[x];
                    int xa0 = sx0[x], xa1 = sx1[x], xb0 = cx0[x], xb1 = cx1[x];
                    float a00 = s0[xa0], a10 = s1[xa0];
                    float b00 = c0[xb0], b10 = c1[xb0];
                    int idx = rowOff + x;
                    dstA[idx] = (a00 + (s0[xa1] - a00) * ta) * itya + (a10 + (s1[xa1] - a10) * ta) * tya;
                    dstB[idx] = (b00 + (c0[xb1] - b00) * tb) * ityb + (b10 + (c1[xb1] - b10) * tb) * tyb;
                    dstW[idx] = wa * wb;
                }
            }
        }
    }

    private static void ApplyHuberOutlierSuppression(
        ReadOnlySpan<float> a, ReadOnlySpan<float> b, ReadOnlySpan<float> wStatic,
        float meanA, float meanB, float stdA, float stdB,
        Span<float> wFinal, Span<float> residuals, Span<float> hist)
    {
        int n = a.Length;
        float invA = 1f / MathF.Max(stdA, 8f), invB = 1f / MathF.Max(stdB, 8f);
        hist.Clear();
        const float maxHistRes = 6.0f;
        float binScale = hist.Length / maxHistRes, totalW = 0f;
        for (int i = 0; i < n; i++)
        {
            float ws = wStatic[i];
            if (ws <= 1e-5f) { residuals[i] = 0f; wFinal[i] = 0f; continue; }
            float r = MathF.Abs((a[i] - meanA) * invA - (b[i] - meanB) * invB);
            residuals[i] = r;
            hist[Math.Clamp((int)(r * binScale), 0, hist.Length - 1)] += ws;
            totalW += ws;
        }

        float outlierBudget = totalW * MaxOutlierWeightFraction;
        if (outlierBudget <= 1e-5f) { wStatic.CopyTo(wFinal); return; }

        float acc = 0f;
        int cutBin = hist.Length - 1;
        for (int bin = hist.Length - 1; bin >= 0; bin--)
        {
            acc += hist[bin];
            if (acc >= outlierBudget) { cutBin = bin; break; }
        }
        float rCut = MathF.Max(HuberDelta, (cutBin + 0.5f) / binScale);

        // Spatially unbiased two-pass Huber scaling: strictly <= 12% static weight suppressed without top-row bias.
        float totalDesiredDrop = 0f;
        for (int i = 0; i < n; i++)
        {
            float ws = wStatic[i], r = residuals[i];
            if (ws > 1e-5f && r > rCut)
                totalDesiredDrop += ws * (1f - MathF.Min(1f, HuberDelta / (r + Epsilon)));
        }
        float dropScale = totalDesiredDrop > outlierBudget ? outlierBudget / totalDesiredDrop : 1f;
        for (int i = 0; i < n; i++)
        {
            float ws = wStatic[i], r = residuals[i];
            if (ws <= 1e-5f) { wFinal[i] = 0f; continue; }
            wFinal[i] = r > rCut
                ? ws * (1f - dropScale * (1f - MathF.Min(1f, HuberDelta / (r + Epsilon))))
                : ws;
        }
    }

    // Fused single-pass weighted stats centered around 128 for exact float precision and half the memory traffic.
    private static void ComputeWeightedStats(
        ReadOnlySpan<float> a, ReadOnlySpan<float> b, ReadOnlySpan<float> w,
        out float wSum, out float meanA, out float meanB, out float stdA, out float stdB, out float ncc)
    {
        wSum = 0f;
        float sumA = 0f, sumB = 0f, sumAA = 0f, sumBB = 0f, sumAB = 0f;
        for (int i = 0; i < a.Length; i++)
        {
            float wi = w[i]; if (wi <= 1e-6f) continue;
            float sa = a[i] - 128f, sb = b[i] - 128f;
            float wa = wi * sa, wb = wi * sb;
            wSum += wi; sumA += wa; sumB += wb;
            sumAA += wa * sa; sumBB += wb * sb; sumAB += wa * sb;
        }
        if (wSum <= 1e-5f) { meanA = meanB = stdA = stdB = ncc = 0f; return; }
        float invW = 1f / wSum;
        float mAs = sumA * invW, mBs = sumB * invW;
        meanA = mAs + 128f; meanB = mBs + 128f;
        float varA = MathF.Max(0f, sumAA - sumA * mAs);
        float varB = MathF.Max(0f, sumBB - sumB * mBs);
        float cov = sumAB - sumA * mBs;
        stdA = MathF.Sqrt(varA * invW); stdB = MathF.Sqrt(varB * invW);
        float denom = MathF.Sqrt(varA * varB);
        ncc = denom > 1e-4f ? Math.Clamp(cov / denom, -1f, 1f) : 0f;
    }

    private static float ComputeSimpleGradientCorr(ReadOnlySpan<float> a, ReadOnlySpan<float> b, ReadOnlySpan<float> w, int g)
    {
        float dot = 0f, magA = 0f, magB = 0f;
        for (int y = 1; y < g - 1; y++)
        {
            int row = y * g;
            for (int x = 1; x < g - 1; x++)
            {
                int i = row + x; float wi = w[i]; if (wi <= 1e-5f) continue;
                float gxa = a[i + 1] - a[i - 1], gya = a[i + g] - a[i - g];
                float gxb = b[i + 1] - b[i - 1], gyb = b[i + g] - b[i - g];
                dot += wi * (gxa * gxb + gya * gyb);
                magA += wi * (gxa * gxa + gya * gya);
                magB += wi * (gxb * gxb + gyb * gyb);
            }
        }
        float denom = MathF.Sqrt(magA * magB) + Epsilon;
        return denom > Epsilon ? Math.Clamp(dot / denom, -1f, 1f) : 0f;
    }

    private static void ApplyLowPass3x3(ReadOnlySpan<float> src, Span<float> dst, int g)
    {
        const float inv16 = 1f / 16f;
        int gm1 = g - 1;
        for (int y = 0; y < g; y++)
        {
            int ym = (y > 0 ? y - 1 : 0) * g, yc = y * g, yp = (y < gm1 ? y + 1 : gm1) * g;
            // Left border x = 0
            dst[yc] = (3f * src[ym] + src[ym + 1]
                + 6f * src[yc] + 2f * src[yc + 1]
                + 3f * src[yp] + src[yp + 1]) * inv16;
            // Interior x = 1..g-2 (zero boundary branches)
            for (int x = 1; x < gm1; x++)
            {
                dst[yc + x] = (src[ym + x - 1] + 2f * src[ym + x] + src[ym + x + 1]
                    + 2f * src[yc + x - 1] + 4f * src[yc + x] + 2f * src[yc + x + 1]
                    + src[yp + x - 1] + 2f * src[yp + x] + src[yp + x + 1]) * inv16;
            }
            // Right border x = g - 1
            dst[yc + gm1] = (src[ym + gm1 - 1] + 3f * src[ym + gm1]
                + 2f * src[yc + gm1 - 1] + 6f * src[yc + gm1]
                + src[yp + gm1 - 1] + 3f * src[yp + gm1]) * inv16;
        }
    }

    private static float ComputeSobelGradientCorr(
        ReadOnlySpan<float> a, ReadOnlySpan<float> b, ReadOnlySpan<float> w, int g,
        Span<float> gxA, Span<float> gyA, Span<float> gxB, Span<float> gyB,
        bool storeGradients,
        out float rmsA, out float rmsB)
    {
        if (storeGradients)
        {
            int n = g * g;
            gxA[..n].Clear(); gyA[..n].Clear(); gxB[..n].Clear(); gyB[..n].Clear();
        }
        float dot = 0f, magA = 0f, magB = 0f, wSum = 0f;
        int gm1 = g - 1;
        if (storeGradients)
        {
            for (int y = 1; y < gm1; y++)
            {
                int ym = (y - 1) * g, yc = y * g, yp = (y + 1) * g;
                for (int x = 1; x < gm1; x++)
                {
                    int i = yc + x;
                    float gxa = -a[ym + x - 1] + a[ym + x + 1] - 2f * a[yc + x - 1] + 2f * a[yc + x + 1] - a[yp + x - 1] + a[yp + x + 1];
                    float gya = -a[ym + x - 1] - 2f * a[ym + x] - a[ym + x + 1] + a[yp + x - 1] + 2f * a[yp + x] + a[yp + x + 1];
                    float gxb = -b[ym + x - 1] + b[ym + x + 1] - 2f * b[yc + x - 1] + 2f * b[yc + x + 1] - b[yp + x - 1] + b[yp + x + 1];
                    float gyb = -b[ym + x - 1] - 2f * b[ym + x] - b[ym + x + 1] + b[yp + x - 1] + 2f * b[yp + x] + b[yp + x + 1];
                    gxA[i] = gxa; gyA[i] = gya; gxB[i] = gxb; gyB[i] = gyb;
                    float wi = w[i]; if (wi <= 1e-5f) continue;
                    dot += wi * (gxa * gxb + gya * gyb);
                    magA += wi * (gxa * gxa + gya * gya);
                    magB += wi * (gxb * gxb + gyb * gyb);
                    wSum += wi;
                }
            }
        }
        else
        {
            for (int y = 1; y < gm1; y++)
            {
                int ym = (y - 1) * g, yc = y * g, yp = (y + 1) * g;
                for (int x = 1; x < gm1; x++)
                {
                    float wi = w[yc + x]; if (wi <= 1e-5f) continue;
                    float gxa = -a[ym + x - 1] + a[ym + x + 1] - 2f * a[yc + x - 1] + 2f * a[yc + x + 1] - a[yp + x - 1] + a[yp + x + 1];
                    float gya = -a[ym + x - 1] - 2f * a[ym + x] - a[ym + x + 1] + a[yp + x - 1] + 2f * a[yp + x] + a[yp + x + 1];
                    float gxb = -b[ym + x - 1] + b[ym + x + 1] - 2f * b[yc + x - 1] + 2f * b[yc + x + 1] - b[yp + x - 1] + b[yp + x + 1];
                    float gyb = -b[ym + x - 1] - 2f * b[ym + x] - b[ym + x + 1] + b[yp + x - 1] + 2f * b[yp + x] + b[yp + x + 1];
                    dot += wi * (gxa * gxb + gya * gyb);
                    magA += wi * (gxa * gxa + gya * gya);
                    magB += wi * (gxb * gxb + gyb * gyb);
                    wSum += wi;
                }
            }
        }
        rmsA = wSum > 1e-5f ? MathF.Sqrt(magA / wSum) * 0.125f : 0f;
        rmsB = wSum > 1e-5f ? MathF.Sqrt(magB / wSum) * 0.125f : 0f;
        float denom = MathF.Sqrt(magA * magB) + Epsilon;
        return denom > Epsilon ? Math.Clamp(dot / denom, -1f, 1f) : 0f;
    }

    private static float ComputeCenteredChromaDist(
        CoverFeatureProfile src, CoverFeatureProfile cand, OverlapTransform tr,
        ReadOnlySpan<float> wFinal, int grid,
        Span<float> cbA, Span<float> crA, Span<float> cbB, Span<float> crB,
        Span<float> coordScratch, Span<int> idxScratch)
    {
        float wSum = 0f, sumCbA = 0f, sumCrA = 0f, sumCbB = 0f, sumCrB = 0f;
        int n = grid * grid;
        var sRect = tr.SourceContentRegion; var cRect = tr.CandidateContentRegion;
        int sW = src.CW, sH = src.CH, cW = cand.CW, cH = cand.CH;
        Span<float> txa = coordScratch[..grid], txb = coordScratch.Slice(FineGrid, grid);
        Span<int> sx0 = idxScratch[..grid], sx1 = idxScratch.Slice(FineGrid, grid);
        Span<int> cx0 = idxScratch.Slice(FineGrid * 2, grid), cx1 = idxScratch.Slice(FineGrid * 3, grid);
        float sStepU = sRect.Width / grid, cStepU = cRect.Width / grid;
        float sMaxX = sW - 1.0001f, cMaxX = cW - 1.0001f;
        for (int x = 0; x < grid; x++)
        {
            float t = x + 0.5f;
            float fxa = Math.Clamp((sRect.X + t * sStepU) * sW - 0.5f, 0f, sMaxX);
            int ix0 = (int)fxa; sx0[x] = ix0; sx1[x] = Math.Min(ix0 + 1, sW - 1); txa[x] = fxa - ix0;
            float fxb = Math.Clamp((cRect.X + t * cStepU) * cW - 0.5f, 0f, cMaxX);
            int jx0 = (int)fxb; cx0[x] = jx0; cx1[x] = Math.Min(jx0 + 1, cW - 1); txb[x] = fxb - jx0;
        }
        float sStepV = sRect.Height / grid, cStepV = cRect.Height / grid;
        float sMaxY = sH - 1.0001f, cMaxY = cH - 1.0001f;
        byte[] sCb = src.Cb, sCr = src.Cr, cCb = cand.Cb, cCr = cand.Cr;
        for (int y = 0; y < grid; y++)
        {
            float t = y + 0.5f;
            float fya = Math.Clamp((sRect.Y + t * sStepV) * sH - 0.5f, 0f, sMaxY);
            int sya0 = (int)fya, sya1 = Math.Min(sya0 + 1, sH - 1);
            float tya = fya - sya0, itya = 1f - tya;
            float fyb = Math.Clamp((cRect.Y + t * cStepV) * cH - 0.5f, 0f, cMaxY);
            int cyb0 = (int)fyb, cyb1 = Math.Min(cyb0 + 1, cH - 1);
            float tyb = fyb - cyb0, ityb = 1f - tyb;
            ReadOnlySpan<byte> scb0 = sCb.AsSpan(sya0 * sW, sW), scb1 = sCb.AsSpan(sya1 * sW, sW);
            ReadOnlySpan<byte> scr0 = sCr.AsSpan(sya0 * sW, sW), scr1 = sCr.AsSpan(sya1 * sW, sW);
            ReadOnlySpan<byte> ccb0 = cCb.AsSpan(cyb0 * cW, cW), ccb1 = cCb.AsSpan(cyb1 * cW, cW);
            ReadOnlySpan<byte> ccr0 = cCr.AsSpan(cyb0 * cW, cW), ccr1 = cCr.AsSpan(cyb1 * cW, cW);
            int rowOff = y * grid;
            for (int x = 0; x < grid; x++)
            {
                int i = rowOff + x; float wi = wFinal[i];
                if (wi <= 1e-5f) { cbA[i] = crA[i] = cbB[i] = crB[i] = 0f; continue; }
                int xa0 = sx0[x], xa1 = sx1[x], xb0 = cx0[x], xb1 = cx1[x];
                float ta = txa[x], tb = txb[x];
                float v0, v1;
                v0 = scb0[xa0]; v1 = scb1[xa0];
                float sca = (v0 + (scb0[xa1] - v0) * ta) * itya + (v1 + (scb1[xa1] - v1) * ta) * tya;
                v0 = scr0[xa0]; v1 = scr1[xa0];
                float sra = (v0 + (scr0[xa1] - v0) * ta) * itya + (v1 + (scr1[xa1] - v1) * ta) * tya;
                v0 = ccb0[xb0]; v1 = ccb1[xb0];
                float scb = (v0 + (ccb0[xb1] - v0) * tb) * ityb + (v1 + (ccb1[xb1] - v1) * tb) * tyb;
                v0 = ccr0[xb0]; v1 = ccr1[xb0];
                float srb = (v0 + (ccr0[xb1] - v0) * tb) * ityb + (v1 + (ccr1[xb1] - v1) * tb) * tyb;
                cbA[i] = sca; crA[i] = sra; cbB[i] = scb; crB[i] = srb;
                wSum += wi; sumCbA += wi * sca; sumCrA += wi * sra; sumCbB += wi * scb; sumCrB += wi * srb;
            }
        }
        if (wSum <= 1e-5f) return 100f;
        float mCbA = sumCbA / wSum, mCrA = sumCrA / wSum, mCbB = sumCbB / wSum, mCrB = sumCrB / wSum, dist = 0f;
        for (int i = 0; i < n; i++)
        {
            float wi = wFinal[i]; if (wi <= 1e-5f) continue;
            dist += wi * (MathF.Abs((cbA[i] - mCbA) - (cbB[i] - mCbB)) + MathF.Abs((crA[i] - mCrA) - (crB[i] - mCrB)));
        }
        return dist / wSum;
    }

    private static float ComputeSpatialSupport4x4(
        ReadOnlySpan<float> a, ReadOnlySpan<float> b,
        ReadOnlySpan<float> gxA, ReadOnlySpan<float> gyA, ReadOnlySpan<float> gxB, ReadOnlySpan<float> gyB,
        ReadOnlySpan<float> wStatic, ReadOnlySpan<float> wFinal, int grid,
        out int validBlockCount, out int validQuadrantCount)
    {
        const int blocks = 4;
        int step = grid / blocks, quadMask = 0;
        float totalValidWeight = 0f, passedWeight = 0f;
        validBlockCount = 0;
        for (int by = 0; by < blocks; by++)
        {
            int y0 = by * step, y1 = (by == blocks - 1) ? grid : y0 + step;
            for (int bx = 0; bx < blocks; bx++)
            {
                int x0 = bx * step, x1 = (bx == blocks - 1) ? grid : x0 + step;
                float bw = 0f, sumA = 0f, sumB = 0f;
                for (int y = y0; y < y1; y++)
                    for (int x = x0; x < x1; x++)
                    {
                        float wi = wFinal[y * grid + x]; if (wi <= 1e-5f) continue;
                        bw += wi; sumA += wi * a[y * grid + x]; sumB += wi * b[y * grid + x];
                    }
                if (bw < 6f) continue;
                float mA = sumA / bw, mB = sumB / bw;
                float varA = 0f, varB = 0f, cov = 0f, gDot = 0f, gMagA = 0f, gMagB = 0f;
                for (int y = y0; y < y1; y++)
                    for (int x = x0; x < x1; x++)
                    {
                        int i = y * grid + x; float wi = wFinal[i]; if (wi <= 1e-5f) continue;
                        float da = a[i] - mA, db = b[i] - mB;
                        varA += wi * da * da; varB += wi * db * db; cov += wi * da * db;
                        gDot += wi * (gxA[i] * gxB[i] + gyA[i] * gyB[i]);
                        gMagA += wi * (gxA[i] * gxA[i] + gyA[i] * gyA[i]);
                        gMagB += wi * (gxB[i] * gxB[i] + gyB[i] * gyB[i]);
                    }
                if (MathF.Sqrt(MathF.Max(0f, varA / bw)) < 6f || MathF.Sqrt(MathF.Max(0f, varB / bw)) < 6f || gMagA < 1e-2f || gMagB < 1e-2f)
                    continue;
                float localZncc = MathF.Sqrt(varA * varB) > 1e-4f ? cov / MathF.Sqrt(varA * varB) : 0f;
                float localGrad = MathF.Sqrt(gMagA * gMagB) > 1e-4f ? gDot / MathF.Sqrt(gMagA * gMagB) : 0f;
                float bsw = 0f;
                for (int y = y0; y < y1; y++)
                    for (int x = x0; x < x1; x++) bsw += wStatic[y * grid + x];
                validBlockCount++;
                quadMask |= 1 << ((by >= 2 ? 2 : 0) | (bx >= 2 ? 1 : 0));
                totalValidWeight += bsw;
                if (localZncc >= 0.55f && localGrad >= 0.20f) passedWeight += bsw;
            }
        }
        validQuadrantCount = int.PopCount(quadMask);
        return totalValidWeight > 1e-5f ? passedWeight / totalValidWeight : 0f;
    }

    internal static float Clamp01(float v) => Math.Clamp(v, 0f, 1f);
}
