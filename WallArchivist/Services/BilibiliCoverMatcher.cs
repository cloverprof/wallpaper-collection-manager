namespace WallArchivist.Services;

/// <summary>
/// Classic Bilibili cover similarity matcher V2 (Stage D scoring + anti-false-positive guards).
/// Pure .NET, no TinyCLIP dependency in V2, no artificial 94% ceiling, and strictly visual-only scores.
/// </summary>
internal static class BilibiliCoverMatcher
{
    internal const int MatcherVersion = 2;
    // Incremented for V2.1: multi-scale sub-crop alignment (0.55x/0.75x/1.0x), elevated gradient/spatial
    // structure weights, watermark corner down-weighting, and optional boundary 35%–72% TinyCLIP semantic refinement.
    internal const int CalibrationRevision = 2;

    // Strictly sums to 1.00: elevated Gradient + Spatial structure weights suppress pure color/luma false positives.
    internal const float WeightLuma = 0.38f;
    internal const float WeightGradient = 0.42f;
    internal const float WeightSpatial = 0.15f;
    internal const float WeightChroma = 0.05f;

    internal const float MinRawLumaForHighConfidence = 0.35f;
    // Unified with BilibiliCandidatePolicy.DefaultHighConfidenceMinVisualPercent (55%).
    internal const float MinScoreForHighConfidence = BilibiliCandidatePolicy.DefaultHighConfidenceMinVisualPercent / 100f;
    internal const float LowGradientCapThreshold = 0.16f;
    internal const float LowSpatialSupportThreshold = 0.35f;
    internal const float SpatialPenaltyMax = 0.12f;
    internal const float SpatialPenaltyLow = 0.18f;
    internal const float SpatialPenaltyHigh = 0.42f;
    internal const float GradientPenaltyMax = 0.16f;
    internal const float GradientPenaltyLow = 0.06f;
    internal const float GradientPenaltyHigh = 0.22f;
    internal const float InsufficientTextureScoreCap = 0.30f;
    internal const int MinHighConfidenceValidBlocks = 6;
    internal const int MinHighConfidenceQuadrants = 3;

    internal static float SmoothStep(float a, float b, float x)
    {
        if (b <= a) return x >= b ? 1f : 0f;
        float t = Math.Clamp((x - a) / (b - a), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    internal static CoverFeatureProfile? Extract(ReadOnlySpan<byte> bgra, int width, int height) =>
        BilibiliCoverFeatures.Extract(bgra, width, height);

    internal static CoverFeatureProfile? ExtractFromImageBytes(byte[] encodedBytes) =>
        BilibiliCoverFeatures.ExtractFromImageBytes(encodedBytes);

    internal static CoverMatchEvidence CompareImageBytes(byte[] sourceBytes, byte[] candidateBytes, bool allowSemanticRefinement = false)
    {
        var src = ExtractFromImageBytes(sourceBytes);
        var cand = ExtractFromImageBytes(candidateBytes);
        var pixel = Compare(src, cand);
        return allowSemanticRefinement
            ? BilibiliCoverSemanticVerifier.RefineWithSemantic(pixel, sourceBytes, candidateBytes)
            : pixel;
    }

    internal static CoverMatchEvidence CompareCached(
        string sourceKey,
        byte[] sourceBytes,
        string candidateKey,
        byte[] candidateBytes,
        BilibiliCoverFeatureCache cache)
    {
        if (!cache.TryGet(sourceKey, out var src) || src is null)
        {
            src = ExtractFromImageBytes(sourceBytes);
            if (src is not null) cache.Set(sourceKey, src);
        }

        if (!cache.TryGet(candidateKey, out var cand) || cand is null)
        {
            cand = ExtractFromImageBytes(candidateBytes);
            if (cand is not null) cache.Set(candidateKey, cand);
        }

        return Compare(src, cand);
    }

    internal static CoverMatchEvidence Compare(CoverFeatureProfile? source, CoverFeatureProfile? candidate)
    {
        if (source is null || candidate is null)
        {
            return new CoverMatchEvidence(
                VisualScore: 0f,
                LumaCorrelation: 0f,
                GradientAgreement: 0f,
                ChromaAgreement: 0f,
                SpatialSupport: 0f,
                SourceCoverage: 0f,
                CandidateCoverage: 0f,
                SourceRegion: CoverRegionRect.Empty,
                CandidateRegion: CoverRegionRect.Empty,
                Kind: CoverMatchKind.None,
                SemanticSimilarity: null)
            {
                IsHighConfidenceEligible = false,
                GuardReason = "missing-profile"
            };
        }

        if (source.IsLowTexture || candidate.IsLowTexture)
        {
            return new CoverMatchEvidence(
                VisualScore: 0f,
                LumaCorrelation: 0f,
                GradientAgreement: 0f,
                ChromaAgreement: 0f,
                SpatialSupport: 0f,
                SourceCoverage: 0f,
                CandidateCoverage: 0f,
                SourceRegion: CoverRegionRect.Empty,
                CandidateRegion: CoverRegionRect.Empty,
                Kind: CoverMatchKind.InsufficientTexture,
                SemanticSimilarity: null)
            {
                IsHighConfidenceEligible = false,
                GuardReason = "low-texture-source"
            };
        }

        var best = BilibiliCoverAlignment.FindBestAlignment(
            source, candidate, out _, out _, out _);
        return ScoreAlignment(source, candidate, best);
    }

    internal static CoverMatchEvidence ScoreAlignment(
        CoverFeatureProfile source,
        CoverFeatureProfile candidate,
        BilibiliCoverAlignment.WindowEvaluation best)
    {
        if (best.Transform.SourceCoverage <= 0f || best.Transform.CandidateCoverage <= 0f)
        {
            return new CoverMatchEvidence(
                VisualScore: 0f,
                LumaCorrelation: 0f,
                GradientAgreement: 0f,
                ChromaAgreement: 0f,
                SpatialSupport: 0f,
                SourceCoverage: 0f,
                CandidateCoverage: 0f,
                SourceRegion: CoverRegionRect.Empty,
                CandidateRegion: CoverRegionRect.Empty,
                Kind: CoverMatchKind.InsufficientTexture,
                SemanticSimilarity: null)
            {
                IsHighConfidenceEligible = false,
                GuardReason = "no-valid-overlap"
            };
        }

        float cA = best.Transform.SourceCoverage;
        float cB = best.Transform.CandidateCoverage;
        CoverRegionRect srcOrigRegion = best.Transform.SourceContentRegion.MapFromContentToOriginal(source.ContentBox);
        CoverRegionRect candOrigRegion = best.Transform.CandidateContentRegion.MapFromContentToOriginal(candidate.ContentBox);

        float rho = 0.25f * best.RawLumaCorr + 0.75f * best.RobustLumaCorr;
        float l = BilibiliCoverAlignment.Clamp01((rho - 0.25f) / 0.70f);
        float g = BilibiliCoverAlignment.Clamp01((best.GradientCorr - 0.05f) / 0.70f);
        float p = BilibiliCoverAlignment.Clamp01(best.SpatialSupport);
        float c = BilibiliCoverAlignment.Clamp01(MathF.Exp(-best.ChromaDist / 36f));

        float baseScore = WeightLuma * l + WeightGradient * g + WeightSpatial * p + WeightChroma * c;
        float coverageFactor = 0.90f + 0.10f * BilibiliCoverAlignment.Clamp01(
            (MathF.Max(cA, cB) - BilibiliCoverAlignment.MinMaxCoverage) / 0.28f);
        bool overlapLowTexture = best.StdA < 6f
            || best.StdB < 6f
            || best.GradRmsA < BilibiliCoverFeatures.LowTextureGradRmsThreshold
            || best.GradRmsB < BilibiliCoverFeatures.LowTextureGradRmsThreshold
            || best.ValidBlockCount < 2;

        bool sufficientTextureForGradGuard = best.StdA >= 8f
            && best.StdB >= 8f
            && best.GradRmsA >= 4f
            && best.GradRmsB >= 4f;

        // V3 smooth penalties replace the old 0.55 / 0.59 hard score cliffs while keeping
        // IsHighConfidenceEligible safety gating strict for low-evidence matches.
        float spatialPenalty = SpatialPenaltyMax * (1f - SmoothStep(SpatialPenaltyLow, SpatialPenaltyHigh, p));
        float gradientPenalty = sufficientTextureForGradGuard
            ? GradientPenaltyMax * (1f - SmoothStep(GradientPenaltyLow, GradientPenaltyHigh, best.GradientCorr))
            : 0f;
        float visualScore = Math.Clamp(baseScore * coverageFactor - spatialPenalty - gradientPenalty, 0f, 1f);
        // Anti-false-positive structural guard: when edge/gradient agreement is near-random AND spatial
        // block support is weak (e.g. anime portrait vs pure starry sky), suppress pure color/luma inflation.
        if (sufficientTextureForGradGuard && best.GradientCorr < 0.14f && p < 0.22f)
            visualScore = MathF.Min(visualScore, 0.34f);

        CoverMatchKind kind;
        bool highConfEligible = true;
        string? guardReason = null;

        if (overlapLowTexture)
        {
            visualScore = MathF.Min(visualScore, InsufficientTextureScoreCap);
            kind = CoverMatchKind.InsufficientTexture;
            highConfEligible = false;
            guardReason = "insufficient-overlap-texture";
        }
        else
        {
            kind = (cA >= 0.85f && cB >= 0.85f)
                ? CoverMatchKind.FullOverlap
                : CoverMatchKind.PartialOverlap;

            if (best.GradientCorr < LowGradientCapThreshold && sufficientTextureForGradGuard)
            {
                kind = CoverMatchKind.RejectedLowStructure;
                highConfEligible = false;
                guardReason = "low-gradient";
            }

            if (p < LowSpatialSupportThreshold)
            {
                kind = CoverMatchKind.RejectedLowStructure;
                highConfEligible = false;
                guardReason ??= "low-spatial-support";
            }

            if (best.RawLumaCorr < MinRawLumaForHighConfidence)
            {
                highConfEligible = false;
                guardReason ??= "low-raw-luma";
            }

            if (best.ValidBlockCount < MinHighConfidenceValidBlocks
                || best.ValidQuadrantCount < MinHighConfidenceQuadrants)
            {
                highConfEligible = false;
                guardReason ??= "insufficient-quadrant-spread";
            }

            if (visualScore < MinScoreForHighConfidence)
            {
                highConfEligible = false;
                guardReason ??= "low-visual-score";
            }
        }

        return new CoverMatchEvidence(
            VisualScore: Math.Clamp(visualScore, 0f, 1f),
            LumaCorrelation: rho,
            GradientAgreement: best.GradientCorr,
            ChromaAgreement: c,
            SpatialSupport: p,
            SourceCoverage: cA,
            CandidateCoverage: cB,
            SourceRegion: srcOrigRegion,
            CandidateRegion: candOrigRegion,
            Kind: kind,
            SemanticSimilarity: null)
        {
            RawLumaCorrelation = best.RawLumaCorr,
            RobustLumaCorrelation = best.RobustLumaCorr,
            ValidBlockCount = best.ValidBlockCount,
            ValidQuadrantCount = best.ValidQuadrantCount,
            IsHighConfidenceEligible = highConfEligible,
            GuardReason = guardReason,
            IsAnimatedPreview = candidate.IsAnimatedPreview
        };
    }
}
