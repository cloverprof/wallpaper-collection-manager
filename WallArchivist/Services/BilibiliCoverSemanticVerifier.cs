namespace WallArchivist.Services;

/// <summary>
/// Optional pure-CPU TinyCLIP-ViT-8M semantic verifier triggered ONLY for boundary pixel scores (35%–72%).
/// Reuses the existing bundled 23.2 MB ONNX model via LocalVisualClassifier.Shared (automatic idle unload,
/// 0 resting RAM, bounded 128-entry LRU embedding cache = ~256 KiB).
/// </summary>
internal static class BilibiliCoverSemanticVerifier
{
    public const float BoundaryMinScore = 0.35f;
    public const float BoundaryMaxScore = 0.72f;
    private const int EmbeddingDim = 512;
    private const int MaxCachedEmbeddings = 128;

    private static readonly object CacheSync = new();
    private static readonly Dictionary<string, LinkedListNode<(string Key, float[] Vec)>> EmbMap = new(StringComparer.Ordinal);
    private static readonly LinkedList<(string Key, float[] Vec)> EmbLru = new();

    internal static bool IsAvailable => LocalVisualClassifier.Shared.HasEncoderModel;
    internal static bool Enabled { get; set; } = true;

    internal static bool ShouldVerify(CoverMatchEvidence pixelEvidence) =>
        Enabled
        && IsAvailable
        && pixelEvidence.Kind != CoverMatchKind.InsufficientTexture
        && pixelEvidence.VisualScore >= BoundaryMinScore
        && pixelEvidence.VisualScore <= BoundaryMaxScore;

    /// <summary>
    /// Refines a boundary pixel evidence score using TinyCLIP cosine similarity on BOTH
    /// the geometrically aligned overlapping region and full-frame artwork.
    /// - True match (crop/recolor/badge): cosine typically 0.78–0.97 -> lifts score into 0.75–0.92.
    /// - Unrelated artwork (e.g. anime portrait vs pure starry sky): cosine typically 0.35–0.65 -> suppresses below 0.35.
    /// </summary>
    internal static CoverMatchEvidence RefineWithSemantic(
        CoverMatchEvidence pixelEvidence,
        byte[]? sourceBytes,
        byte[]? candidateBytes,
        string? sourceCacheKey = null,
        string? candidateCacheKey = null)
    {
        if (!ShouldVerify(pixelEvidence) || sourceBytes is not { Length: > 0 } || candidateBytes is not { Length: > 0 })
            return pixelEvidence;

        if (!TryComputeSemanticCosine(
                sourceBytes, candidateBytes,
                pixelEvidence.SourceRegion, pixelEvidence.CandidateRegion,
                sourceCacheKey, candidateCacheKey,
                out float alignedCos, out float fullCos))
        {
            return pixelEvidence;
        }

        return FuseSemanticScore(pixelEvidence, alignedCos, fullCos);
    }

    internal static CoverMatchEvidence RefineWithSemanticBgra(
        CoverMatchEvidence pixelEvidence,
        ReadOnlySpan<byte> srcBgra, int srcW, int srcH,
        ReadOnlySpan<byte> candBgra, int candW, int candH)
    {
        if (!ShouldVerify(pixelEvidence))
            return pixelEvidence;

        Span<float> srcAligned = stackalloc float[EmbeddingDim];
        Span<float> candAligned = stackalloc float[EmbeddingDim];
        Span<float> srcFull = stackalloc float[EmbeddingDim];
        Span<float> candFull = stackalloc float[EmbeddingDim];

        var sReg = ExpandRegionSlightly(pixelEvidence.SourceRegion);
        var cReg = ExpandRegionSlightly(pixelEvidence.CandidateRegion);
        bool hasAligned = !sReg.IsEmpty && !cReg.IsEmpty
            && LocalVisualClassifier.Shared.TryComputeRegionEmbedding(srcBgra, srcW, srcH, sReg, srcAligned)
            && LocalVisualClassifier.Shared.TryComputeRegionEmbedding(candBgra, candW, candH, cReg, candAligned);
        bool hasFull = LocalVisualClassifier.Shared.TryComputeImageEmbedding(srcBgra, srcW, srcH, srcFull)
            && LocalVisualClassifier.Shared.TryComputeImageEmbedding(candBgra, candW, candH, candFull);

        if (!hasAligned && !hasFull)
            return pixelEvidence;

        float alignedCos = hasAligned ? Math.Clamp(LocalVisualClassifier.Dot(srcAligned, candAligned), -1f, 1f) : -1f;
        float fullCos = hasFull ? Math.Clamp(LocalVisualClassifier.Dot(srcFull, candFull), -1f, 1f) : -1f;
        return FuseSemanticScore(pixelEvidence, alignedCos, fullCos);
    }

    internal static CoverMatchEvidence FuseSemanticScore(
        CoverMatchEvidence pixelEvidence,
        float alignedCosine,
        float fullCosine)
    {
        float bestCos = MathF.Max(alignedCosine, fullCosine);
        if (bestCos < -0.5f)
            return pixelEvidence;

        // Weighted semantic confidence: aligned overlap region carries primary weight (0.75) when available.
        float effectiveCos = alignedCosine > -0.5f && fullCosine > -0.5f
            ? MathF.Max(alignedCosine, 0.75f * alignedCosine + 0.25f * fullCosine)
            : bestCos;

        float p = pixelEvidence.VisualScore;
        float grad = pixelEvidence.GradientAgreement;
        float support = pixelEvidence.SpatialSupport;
        float fused = p;
        string? guardReason = pixelEvidence.GuardReason;
        bool highConf = pixelEvidence.IsHighConfidenceEligible;

        // Rule 1: Boost ONLY when TinyCLIP unmistakably confirms same artwork (>= 0.91) AND pixel edges/structure
        // show genuine alignment (grad >= 0.25, support >= 0.30) so unrelated same-theme pairs NEVER false-boost!
        if (effectiveCos >= 0.91f && grad >= 0.25f && support >= 0.30f)
        {
            float semBoost = BilibiliCoverMatcher.SmoothStep(0.91f, 0.97f, effectiveCos);
            float structConf = BilibiliCoverMatcher.SmoothStep(0.25f, 0.48f, grad);
            float target = 0.75f + 0.17f * semBoost; // 0.75 -> 0.92
            fused = MathF.Max(p, p + (target - p) * (0.55f + 0.45f * structConf));
            if (fused >= BilibiliCoverMatcher.MinScoreForHighConfidence)
            {
                highConf = true;
                guardReason = null;
            }
        }
        // Rule 2: Suppress false positives (e.g. anime character vs pure starry sky) when semantic similarity
        // is low (<= 0.78) AND structural edge agreement is weak (grad < 0.36).
        else if (effectiveCos <= 0.78f && grad < 0.36f)
        {
            float suppressFactor = BilibiliCoverMatcher.SmoothStep(0.45f, 0.78f, effectiveCos);
            float cap = 0.16f + 0.14f * suppressFactor; // 0.16 -> 0.30
            fused = MathF.Min(p, cap);
            highConf = false;
            guardReason = "semantic-mismatch";
        }
        // Rule 3: Strong semantic mismatch (<= 0.65) even at moderate gradient still caps below 55% threshold.
        else if (effectiveCos <= 0.65f && grad < 0.48f)
        {
            fused = MathF.Min(p, 0.34f);
            highConf = false;
            guardReason = "semantic-mismatch";
        }

        return pixelEvidence with
        {
            VisualScore = Math.Clamp(fused, 0f, 1f),
            SemanticSimilarity = effectiveCos,
            IsHighConfidenceEligible = highConf,
            GuardReason = guardReason
        };
    }

    private static bool TryComputeSemanticCosine(
        byte[] sourceBytes,
        byte[] candidateBytes,
        CoverRegionRect sourceRegion,
        CoverRegionRect candidateRegion,
        string? sourceCacheKey,
        string? candidateCacheKey,
        out float alignedCos,
        out float fullCos)
    {
        alignedCos = -1f;
        fullCos = -1f;

        if (!BilibiliCoverFeatures.TryDecodeImageBytesWic(sourceBytes, 384, out byte[]? srcBgra, out int srcW, out int srcH) || srcBgra is null)
            return false;
        if (!BilibiliCoverFeatures.TryDecodeImageBytesWic(candidateBytes, 384, out byte[]? candBgra, out int candW, out int candH) || candBgra is null)
            return false;

        float[]? srcFullVec = GetOrComputeFullEmbedding(sourceCacheKey, srcBgra, srcW, srcH);
        float[]? candFullVec = GetOrComputeFullEmbedding(candidateCacheKey, candBgra, candW, candH);
        if (srcFullVec is not null && candFullVec is not null)
            fullCos = Math.Clamp(LocalVisualClassifier.Dot(srcFullVec, candFullVec), -1f, 1f);

        var sReg = ExpandRegionSlightly(sourceRegion);
        var cReg = ExpandRegionSlightly(candidateRegion);
        if (!sReg.IsEmpty && !cReg.IsEmpty)
        {
            Span<float> srcAligned = stackalloc float[EmbeddingDim];
            Span<float> candAligned = stackalloc float[EmbeddingDim];
            bool okS = (sReg.Area >= 0.85f && srcFullVec is not null)
                ? CopySpan(srcFullVec, srcAligned)
                : LocalVisualClassifier.Shared.TryComputeRegionEmbedding(srcBgra, srcW, srcH, sReg, srcAligned);
            bool okC = (cReg.Area >= 0.85f && candFullVec is not null)
                ? CopySpan(candFullVec, candAligned)
                : LocalVisualClassifier.Shared.TryComputeRegionEmbedding(candBgra, candW, candH, cReg, candAligned);
            if (okS && okC)
                alignedCos = Math.Clamp(LocalVisualClassifier.Dot(srcAligned, candAligned), -1f, 1f);
        }

        return alignedCos > -0.5f || fullCos > -0.5f;
    }

    private static bool CopySpan(float[] src, Span<float> dst)
    {
        src.AsSpan(0, Math.Min(src.Length, dst.Length)).CopyTo(dst);
        return true;
    }

    private static CoverRegionRect ExpandRegionSlightly(CoverRegionRect r)
    {
        if (r.IsEmpty) return CoverRegionRect.Empty;
        float padX = r.Width * 0.04f;
        float padY = r.Height * 0.04f;
        return new CoverRegionRect(r.X - padX, r.Y - padY, r.Width + padX * 2f, r.Height + padY * 2f).Clamp01();
    }

    private static float[]? GetOrComputeFullEmbedding(string? cacheKey, byte[] bgra, int w, int h)
    {
        if (!string.IsNullOrWhiteSpace(cacheKey))
        {
            lock (CacheSync)
            {
                if (EmbMap.TryGetValue(cacheKey, out var node))
                {
                    if (!ReferenceEquals(EmbLru.First, node))
                    {
                        EmbLru.Remove(node);
                        EmbLru.AddFirst(node);
                    }
                    return node.Value.Vec;
                }
            }
        }

        float[] vec = new float[EmbeddingDim];
        if (!LocalVisualClassifier.Shared.TryComputeImageEmbedding(bgra, w, h, vec))
            return null;

        if (!string.IsNullOrWhiteSpace(cacheKey))
        {
            lock (CacheSync)
            {
                if (EmbMap.TryGetValue(cacheKey, out var existing))
                {
                    EmbLru.Remove(existing);
                    EmbMap.Remove(cacheKey);
                }
                var node = EmbLru.AddFirst((cacheKey, vec));
                EmbMap[cacheKey] = node;
                while (EmbMap.Count > MaxCachedEmbeddings && EmbLru.Last is { } tail)
                {
                    EmbLru.RemoveLast();
                    EmbMap.Remove(tail.Value.Key);
                }
            }
        }
        return vec;
    }

    internal static void ClearCache()
    {
        lock (CacheSync)
        {
            EmbMap.Clear();
            EmbLru.Clear();
        }
    }
}
