using System.Buffers;
using System.Globalization;
using System.Numerics;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using WallArchivist.Classification;

namespace WallArchivist.Services;

internal readonly record struct VisualSceneryMatch(
    string SceneryId,
    float Cosine,
    float Probability);

internal readonly record struct SceneryLabelCalibration(
    string Id,
    VisualCropPoolingMode Pooling,
    float MinCosine);

internal sealed record LocalVisualClassificationResult(
    IReadOnlyList<VisualSceneryMatch> Accepted,
    VisualSceneryMatch? TopCandidate,
    float BestAnchorCosine,
    bool SuppressedByAnchor);

internal sealed record LocalVisualSuggestion(
    string WorkshopId,
    string ProjectJsonPath,
    string DisplayName,
    string[] SceneryIds,
    VisualSceneryMatch[] Matches,
    string EvidenceClue);

internal sealed record LocalVisualMergeDecision(
    string PatchJson,
    int IncludedCount,
    int SkippedManualOverrideCount,
    int SkippedExistingSceneryCount,
    int SkippedUnknownSceneryCount);

internal sealed record LocalVisualConfidenceConfig(
    float MinPrimaryCosine = 0.330f,
    float MinPrimaryProbability = 0.18f,
    float MinSecondaryCosine = 0.340f,
    float MinSecondaryProbability = 0.15f,
    float MaxSecondaryCosineGap = 0.035f,
    float AnchorMargin = 0.0f,
    int MaxTagsPerWallpaper = 2)
{
    internal static readonly LocalVisualConfidenceConfig Default = new();

    /// <summary>
    /// Calibrated 5-crop confidence gate for v2 31-category Scenery bank (higher cosine ceiling for max5 pooling).
    /// </summary>
    internal static readonly LocalVisualConfidenceConfig FiveCropDefault = new(
        MinPrimaryCosine: 0.365f,
        MinPrimaryProbability: 0.14f,
        MinSecondaryCosine: 0.375f,
        MinSecondaryProbability: 0.12f,
        MaxSecondaryCosineGap: 0.035f,
        AnchorMargin: 0.0f,
        MaxTagsPerWallpaper: 2);
}

/// <summary>
/// Compact offline visual coarse classifier backed by TinyCLIP-ViT-8M (MIT, uint8 ONNX)
/// paired with a 34 KB precomputed FP16 scenery text-embedding bank.
/// Zero Python runtime, zero tokenizer at runtime, ArrayPool preprocessing, and automatic idle unload.
/// </summary>
internal sealed class LocalVisualClassifier : IDisposable
{
    internal static readonly LocalVisualClassifier Shared = new();
    internal const string VisionSourceTag = "本地视觉初筛 (TinyCLIP)";

    private const int InputSize = 224;
    private const int EmbeddingDim = ClipEmbeddingBank.Dimension;
    private static readonly float[] ClipMean = [0.48145466f, 0.4578275f, 0.40821073f];
    private static readonly float[] ClipStd = [0.26862954f, 0.26130258f, 0.27577711f];
    private static readonly long[] DummyInputIds = [49406L, 49407L];
    private static readonly long[] DummyAttentionMask = [1L, 1L];
    private static readonly string[] ImageEmbedsOutputNames = ["image_embeds"];

    private readonly LazyOnnxSession _session;
    private readonly ClipEmbeddingBank.Source _bank;

    internal LocalVisualClassifier(string? modelsDirectory = null, TimeSpan? idleTimeout = null)
    {
        _session = new LazyOnnxSession(
            LocalVisionModels.ResolvePath(LocalVisionModels.VisualEncoderModelFile, modelsDirectory),
            idleTimeout);
        _bank = new(LocalVisionModels.ResolvePath(LocalVisionModels.SceneryBankFile, modelsDirectory), scenery: true);
    }

    internal bool IsAvailable => _session.ModelExists && _bank.Exists;
    internal bool HasEncoderModel => _session.ModelExists;
    internal bool IsSessionLoaded => _session.IsLoaded;

    internal void UnloadSession() => _session.UnloadNow();

    public void Dispose() => _session.Dispose();

    internal IReadOnlyList<string> SupportedSceneryIds() => _bank.LabelIds();

    /// <summary>
    /// Classifies a decoded BGRA8 image into up to 2 high-confidence WallArchivist scenery tags.
    /// Returns an empty accepted list when confidence is below threshold, suppressed by non-scenery
    /// portrait/abstract anchors, or when models are unavailable.
    /// </summary>
    internal LocalVisualClassificationResult ClassifyBgra(
        ReadOnlySpan<byte> bgra,
        int width,
        int height,
        LocalVisualConfidenceConfig? config = null)
    {
        if (width < 16 || height < 16 || bgra.Length < width * height * 4)
            return new([], null, 0f, false);

        var bank = _bank.Get();
        if (bank is null || !_session.ModelExists)
            return new([], null, 0f, false);

        Span<float> embedding = stackalloc float[EmbeddingDim];
        if (!TryComputeImageEmbedding(bgra, width, height, embedding))
            return new([], null, 0f, false);

        return ScoreEmbedding(embedding, bank, config ?? LocalVisualConfidenceConfig.Default);
    }

    /// <summary>
    /// Classifies a decoded BGRA8 image using 5-crop (center + 4x62% corners) with per-label pooling
    /// (max5 for spatial scenery categories; center/mean5 for holistic atmospheric scenes like night/clouds/city-skyline).
    /// </summary>
    internal LocalVisualClassificationResult ClassifyBgraFiveCrop(
        ReadOnlySpan<byte> bgra,
        int width,
        int height,
        LocalVisualConfidenceConfig? config = null)
    {
        if (width < 16 || height < 16 || bgra.Length < width * height * 4)
            return new([], null, 0f, false);

        var bank = _bank.Get();
        if (bank is null || !_session.ModelExists)
            return new([], null, 0f, false);

        float[] embBuf = ArrayPool<float>.Shared.Rent(5 * EmbeddingDim);
        try
        {
            if (!TryComputeFiveCropEmbeddings(bgra, width, height, embBuf.AsSpan(0, 5 * EmbeddingDim)))
                return new([], null, 0f, false);

            return ScoreFiveCropEmbeddings(embBuf.AsSpan(0, 5 * EmbeddingDim), bank, config ?? LocalVisualConfidenceConfig.FiveCropDefault);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(embBuf);
        }
    }

    /// <summary>
    /// Per-label 5-crop pooling and minimum cosine calibration derived from the 2,333-item gold-corpus
    /// 5-fold CV TinyCLIP-ViT-8M benchmark (<c>UNIFIED_CORPUS_REPORT.md</c> &amp; <c>calibrated_tinyclip_2333.json</c>).
    /// Preserves the 4 CV P&gt;=0.80 auto-accept labels (<c>city-skyline</c>, <c>clouds</c>, <c>flowers</c>, <c>night</c>)
    /// on Max5 while tightening noisy/under-represented labels (<c>pixel</c>, <c>rain</c>, <c>snow</c>, <c>underwater</c>, <c>cafe</c>, etc.).
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, SceneryLabelCalibration> DefaultSceneryCalibration =
        new Dictionary<string, SceneryLabelCalibration>(StringComparer.Ordinal)
        {
            // 4 CV P>=0.80 auto-accept high-precision scenery labels (Max5)
            ["city-skyline"] = new("city-skyline", VisualCropPoolingMode.Max5, 0.374f),
            ["clouds"] = new("clouds", VisualCropPoolingMode.Max5, 0.382f),
            ["flowers"] = new("flowers", VisualCropPoolingMode.Max5, 0.385f),
            ["night"] = new("night", VisualCropPoolingMode.Max5, 0.388f),

            // High-precision Max5 spatial scenery labels
            ["rooftop"] = new("rooftop", VisualCropPoolingMode.Max5, 0.385f),
            ["mountains"] = new("mountains", VisualCropPoolingMode.Max5, 0.380f),
            ["lake"] = new("lake", VisualCropPoolingMode.Max5, 0.375f),
            ["coast"] = new("coast", VisualCropPoolingMode.Max5, 0.390f),
            ["fire"] = new("fire", VisualCropPoolingMode.Max5, 0.400f),
            ["campus-classroom"] = new("campus-classroom", VisualCropPoolingMode.Max5, 0.365f),

            // Holistic / atmospheric Mean5 scenery labels
            ["cyberpunk"] = new("cyberpunk", VisualCropPoolingMode.Mean5, 0.392f),
            ["space"] = new("space", VisualCropPoolingMode.Mean5, 0.386f),
            ["sunset"] = new("sunset", VisualCropPoolingMode.Mean5, 0.365f),
            ["forest"] = new("forest", VisualCropPoolingMode.Mean5, 0.365f),
            ["indoor"] = new("indoor", VisualCropPoolingMode.Mean5, 0.365f),
            ["architecture"] = new("architecture", VisualCropPoolingMode.Mean5, 0.365f),
            ["station-train"] = new("station-train", VisualCropPoolingMode.Mean5, 0.380f),

            // Center-focused scenery labels
            ["natural-landscape"] = new("natural-landscape", VisualCropPoolingMode.Center, 0.365f),
            ["cherry-blossom"] = new("cherry-blossom", VisualCropPoolingMode.Center, 0.380f),
            ["shrine-temple"] = new("shrine-temple", VisualCropPoolingMode.Center, 0.380f),

            // Tightened noisy / low-precision / rare (<5 pos) labels to eliminate high-FP drift
            ["pixel"] = new("pixel", VisualCropPoolingMode.Mean5, 0.430f),
            ["racetrack"] = new("racetrack", VisualCropPoolingMode.Max5, 0.430f),
            ["convenience-store"] = new("convenience-store", VisualCropPoolingMode.Max5, 0.420f),
            ["cafe"] = new("cafe", VisualCropPoolingMode.Max5, 0.440f),
            ["underwater"] = new("underwater", VisualCropPoolingMode.Mean5, 0.415f),
            ["rain"] = new("rain", VisualCropPoolingMode.Mean5, 0.400f),
            ["snow"] = new("snow", VisualCropPoolingMode.Center, 0.390f),
            ["bedroom-room"] = new("bedroom-room", VisualCropPoolingMode.Center, 0.400f),
            ["city"] = new("city", VisualCropPoolingMode.Center, 0.405f),
            ["desert-ruins"] = new("desert-ruins", VisualCropPoolingMode.Center, 0.400f),
            ["street-alley"] = new("street-alley", VisualCropPoolingMode.Mean5, 0.410f)
        };

    private static readonly SceneryLabelCalibration FallbackSceneryCalibration =
        new("", VisualCropPoolingMode.Max5, 0.365f);

    internal static SceneryLabelCalibration GetSceneryCalibration(string sceneryId) =>
        DefaultSceneryCalibration.TryGetValue(sceneryId, out var cal) ? cal : FallbackSceneryCalibration with { Id = sceneryId };

    internal static VisualCropPoolingMode SceneryPoolingMode(string sceneryId) =>
        GetSceneryCalibration(sceneryId).Pooling;

    internal static LocalVisualClassificationResult ScoreFiveCropAgainstVectors(
        ReadOnlySpan<float> flatFiveCropEmbeddings,
        IReadOnlyList<(string Id, float[] Vector)> sceneryVectors,
        IReadOnlyList<(string Id, float[] Vector)> anchorVectors,
        float temperature = 22f,
        LocalVisualConfidenceConfig? config = null)
    {
        var bank = new ClipEmbeddingBank(
            temperature,
            sceneryVectors is (string, float[])[] sArr ? sArr : sceneryVectors.ToArray(),
            anchorVectors is (string, float[])[] aArr ? aArr : anchorVectors.ToArray());
        return ScoreFiveCropEmbeddings(flatFiveCropEmbeddings, bank, config ?? LocalVisualConfidenceConfig.FiveCropDefault);
    }

    private static LocalVisualClassificationResult ScoreFiveCropEmbeddings(
        ReadOnlySpan<float> flatFiveEmbeddings,
        ClipEmbeddingBank bank,
        LocalVisualConfidenceConfig cfg)
    {
        int sceneryCount = bank.Labels.Length;
        int anchorCount = bank.Anchors.Length;
        if (sceneryCount == 0 || flatFiveEmbeddings.Length < 5 * EmbeddingDim)
            return new([], null, 0f, false);

        Span<float> sceneryCos = stackalloc float[sceneryCount];
        Span<float> anchorCos = anchorCount > 0 ? stackalloc float[anchorCount] : default;
        Span<float> cropScores = stackalloc float[5];

        float maxLogit = float.NegativeInfinity;
        for (int i = 0; i < sceneryCount; i++)
        {
            var vec = bank.Labels[i].Vector;
            for (int c = 0; c < 5; c++)
                cropScores[c] = Dot(flatFiveEmbeddings.Slice(c * EmbeddingDim, EmbeddingDim), vec);
            float pooled = LocalObjectClassifier.PoolCrops(cropScores, SceneryPoolingMode(bank.Labels[i].Id));
            sceneryCos[i] = pooled;
            float logit = pooled * bank.Temperature;
            if (logit > maxLogit) maxLogit = logit;
        }

        float bestAnchor = float.NegativeInfinity;
        for (int i = 0; i < anchorCount; i++)
        {
            var vec = bank.Anchors[i].Vector;
            for (int c = 0; c < 5; c++)
                cropScores[c] = Dot(flatFiveEmbeddings.Slice(c * EmbeddingDim, EmbeddingDim), vec);
            // Pool suppression anchors with Max5 so a portrait or abstract crop can suppress spurious max5 scenery peaks.
            float pooled = LocalObjectClassifier.PoolCrops(cropScores, VisualCropPoolingMode.Max5);
            anchorCos[i] = pooled;
            if (pooled > bestAnchor) bestAnchor = pooled;
            float logit = pooled * bank.Temperature;
            if (logit > maxLogit) maxLogit = logit;
        }
        if (anchorCount == 0) bestAnchor = -1f;

        return SelectSceneryCandidates(sceneryCos, anchorCos, bank, bestAnchor, maxLogit, cfg, applyPerLabelCalibration: true);
    }

    /// <summary>
    /// Computes 5 normalized 512-dim TinyCLIP image embeddings in-place into <paramref name="flatFiveEmbeddings"/>:
    /// [0]=center square crop, [1..4]=four 62% short-side corner crops (TL, TR, BL, BR).
    /// Uses ArrayPool transient tensors with zero retained allocations.
    /// </summary>
    internal bool TryComputeFiveCropEmbeddings(
        ReadOnlySpan<byte> bgra,
        int width,
        int height,
        Span<float> flatFiveEmbeddings)
    {
        if (width < 16 || height < 16 || bgra.Length < width * height * 4 || flatFiveEmbeddings.Length < 5 * EmbeddingDim)
            return false;

        int side = Math.Min(width, height);
        float cx = (width - side) * 0.5f / width;
        float cy = (height - side) * 0.5f / height;
        float cw = (float)side / width;
        float ch = (float)side / height;

        float qPx = MathF.Min(side, MathF.Max(32f, MathF.Round(side * 0.62f)));
        float qw = qPx / width;
        float qh = qPx / height;

        ReadOnlySpan<CoverRegionRect> regions =
        [
            new(cx, cy, cw, ch),
            new(0f, 0f, qw, qh),
            new(1f - qw, 0f, qw, qh),
            new(0f, 1f - qh, qw, qh),
            new(1f - qw, 1f - qh, qw, qh)
        ];

        for (int i = 0; i < 5; i++)
        {
            if (!TryComputeRegionEmbedding(bgra, width, height, regions[i], flatFiveEmbeddings.Slice(i * EmbeddingDim, EmbeddingDim)))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Pure deterministic scoring helper (used both at runtime and in unit tests).
    /// </summary>
    internal LocalVisualClassificationResult ScoreEmbedding(
        ReadOnlySpan<float> normalizedImageEmbedding,
        LocalVisualConfidenceConfig? config = null)
    {
        var bank = _bank.Get();
        if (bank is null || normalizedImageEmbedding.Length != EmbeddingDim)
            return new([], null, 0f, false);
        return ScoreEmbedding(normalizedImageEmbedding, bank, config ?? LocalVisualConfidenceConfig.Default);
    }

    internal static LocalVisualClassificationResult ScoreAgainstVectors(
        ReadOnlySpan<float> normalizedImageEmbedding,
        IReadOnlyList<(string Id, float[] Vector)> sceneryVectors,
        IReadOnlyList<(string Id, float[] Vector)> anchorVectors,
        float temperature = 22f,
        LocalVisualConfidenceConfig? config = null)
    {
        var bank = new ClipEmbeddingBank(
            temperature,
            sceneryVectors is (string, float[])[] sArr ? sArr : sceneryVectors.ToArray(),
            anchorVectors is (string, float[])[] aArr ? aArr : anchorVectors.ToArray());
        return ScoreEmbedding(normalizedImageEmbedding, bank, config ?? LocalVisualConfidenceConfig.Default);
    }

    private static LocalVisualClassificationResult ScoreEmbedding(
        ReadOnlySpan<float> imageEmb,
        ClipEmbeddingBank bank,
        LocalVisualConfidenceConfig cfg)
    {
        int sceneryCount = bank.Labels.Length;
        int anchorCount = bank.Anchors.Length;
        if (sceneryCount == 0 || imageEmb.Length != EmbeddingDim)
            return new([], null, 0f, false);

        Span<float> sceneryCos = stackalloc float[sceneryCount];
        Span<float> anchorCos = anchorCount > 0 ? stackalloc float[anchorCount] : default;

        float maxLogit = float.NegativeInfinity;
        for (int i = 0; i < sceneryCount; i++)
        {
            float c = Dot(imageEmb, bank.Labels[i].Vector);
            sceneryCos[i] = c;
            float logit = c * bank.Temperature;
            if (logit > maxLogit) maxLogit = logit;
        }

        float bestAnchor = float.NegativeInfinity;
        for (int i = 0; i < anchorCount; i++)
        {
            float c = Dot(imageEmb, bank.Anchors[i].Vector);
            anchorCos[i] = c;
            if (c > bestAnchor) bestAnchor = c;
            float logit = c * bank.Temperature;
            if (logit > maxLogit) maxLogit = logit;
        }
        if (anchorCount == 0) bestAnchor = -1f;

        return SelectSceneryCandidates(sceneryCos, anchorCos, bank, bestAnchor, maxLogit, cfg, applyPerLabelCalibration: false);
    }

    private static LocalVisualClassificationResult SelectSceneryCandidates(
        ReadOnlySpan<float> sceneryCos,
        ReadOnlySpan<float> anchorCos,
        ClipEmbeddingBank bank,
        float bestAnchor,
        float maxLogit,
        LocalVisualConfidenceConfig cfg,
        bool applyPerLabelCalibration)
    {
        int sceneryCount = sceneryCos.Length;
        int anchorCount = anchorCos.Length;

        float sumExp = 0f;
        Span<float> sceneryExp = stackalloc float[sceneryCount];
        for (int i = 0; i < sceneryCount; i++)
        {
            float e = MathF.Exp(sceneryCos[i] * bank.Temperature - maxLogit);
            sceneryExp[i] = e;
            sumExp += e;
        }
        for (int i = 0; i < anchorCount; i++)
            sumExp += MathF.Exp(anchorCos[i] * bank.Temperature - maxLogit);

        float invSum = sumExp > 1e-8f ? 1f / sumExp : 0f;

        // Track top-2 scenery candidates without sorting/allocating the full list.
        int best1 = -1, best2 = -1;
        float cos1 = float.NegativeInfinity, cos2 = float.NegativeInfinity;
        for (int i = 0; i < sceneryCount; i++)
        {
            float c = sceneryCos[i];
            if (c > cos1)
            {
                best2 = best1;
                cos2 = cos1;
                best1 = i;
                cos1 = c;
            }
            else if (c > cos2)
            {
                best2 = i;
                cos2 = c;
            }
        }

        if (best1 < 0)
            return new([], null, bestAnchor, false);

        var top1 = new VisualSceneryMatch(bank.Labels[best1].Id, cos1, sceneryExp[best1] * invSum);
        bool suppressed = anchorCount > 0 && top1.Cosine <= bestAnchor + cfg.AnchorMargin;
        float minPrimaryCosine = applyPerLabelCalibration
            ? MathF.Max(cfg.MinPrimaryCosine, GetSceneryCalibration(top1.SceneryId).MinCosine)
            : cfg.MinPrimaryCosine;

        if (suppressed || top1.Cosine < minPrimaryCosine || top1.Probability < cfg.MinPrimaryProbability)
            return new([], top1, bestAnchor, suppressed);

        var accepted = new List<VisualSceneryMatch>(Math.Clamp(cfg.MaxTagsPerWallpaper, 1, 3)) { top1 };

        if (cfg.MaxTagsPerWallpaper >= 2 && best2 >= 0)
        {
            var top2 = new VisualSceneryMatch(bank.Labels[best2].Id, cos2, sceneryExp[best2] * invSum);
            bool beatsAnchor = anchorCount == 0 || top2.Cosine > bestAnchor + cfg.AnchorMargin;
            float minSecondaryCosine = applyPerLabelCalibration
                ? MathF.Max(cfg.MinSecondaryCosine, GetSceneryCalibration(top2.SceneryId).MinCosine)
                : cfg.MinSecondaryCosine;
            if (beatsAnchor
                && top2.Cosine >= minSecondaryCosine
                && top2.Probability >= cfg.MinSecondaryProbability
                && top2.Cosine >= top1.Cosine - cfg.MaxSecondaryCosineGap)
            {
                accepted.Add(top2);
            }
        }

        return new(accepted, top1, bestAnchor, false);
    }

    /// <summary>
    /// Builds a strictly non-destructive <see cref="ClassificationRules"/> JSON patch for visual scenery suggestions:
    /// - NEVER modifies wallpapers with manual scenery overrides or manually removed target scenery.
    /// - NEVER overwrites existing scenery tags from titles, dictionaries, community, or personal rules.
    /// - NEVER alters existing WorkIds, Characters, CustomTags, or existing Vision evidence.
    /// </summary>
    internal static LocalVisualMergeDecision BuildNonDestructivePatch(
        IReadOnlyList<LocalVisualSuggestion> suggestions,
        ClassificationRules activeEffectiveRules,
        ClassificationRules personalRules,
        ClassificationIndex? index,
        IReadOnlyDictionary<string, WallpaperTagOverrides>? manualOverrides)
    {
        var validScenery = new HashSet<string>(
            (activeEffectiveRules.Scenery ?? []).Select(s => s.Id),
            StringComparer.Ordinal);

        var patchItems = new Dictionary<string, ItemLabels>(StringComparer.Ordinal);
        int skippedManual = 0, skippedExisting = 0, skippedUnknown = 0;

        foreach (var s in suggestions)
        {
            if (string.IsNullOrWhiteSpace(s.WorkshopId)
                || !ulong.TryParse(s.WorkshopId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong wid)
                || wid == 0)
                continue;

            string canonicalWid = wid.ToString(CultureInfo.InvariantCulture);
            if (patchItems.ContainsKey(canonicalWid)) continue;

            // 1. Respect manual user tag overrides (never fight manual additions or removals).
            string identityKey = $"workshop:{canonicalWid}";
            if (manualOverrides is not null && manualOverrides.TryGetValue(identityKey, out var manual))
            {
                bool hasManualSceneryAdded = manual.Added.Any(t => t.Key.Kind == FacetKind.Scenery);
                bool hasManualSceneryRemoved = s.SceneryIds.Any(id => manual.Removed.Contains(new FacetKey(FacetKind.Scenery, id)));
                if (hasManualSceneryAdded || hasManualSceneryRemoved)
                {
                    skippedManual++;
                    continue;
                }
            }

            // 2. Never overwrite existing scenery from title rules, community rules, or personal rules.
            if (index is not null && !string.IsNullOrWhiteSpace(s.ProjectJsonPath)
                && index.GetTags(s.ProjectJsonPath).Any(t => t.Key.Kind == FacetKind.Scenery))
            {
                skippedExisting++;
                continue;
            }

            ItemLabels? existingPersonal = null;
            personalRules.Items?.TryGetValue(canonicalWid, out existingPersonal);
            if (existingPersonal?.SceneryIds is { Length: > 0 })
            {
                skippedExisting++;
                continue;
            }

            ItemLabels? existingEffective = null;
            activeEffectiveRules.Items?.TryGetValue(canonicalWid, out existingEffective);
            if (existingEffective?.SceneryIds is { Length: > 0 })
            {
                skippedExisting++;
                continue;
            }

            // 3. Keep only valid scenery IDs present in the active rules catalog.
            var filteredIds = s.SceneryIds
                .Where(id => !string.IsNullOrWhiteSpace(id) && validScenery.Contains(id))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (filteredIds.Length == 0)
            {
                skippedUnknown++;
                continue;
            }

            // 4. Preserve all existing personal labels & vision evidence; fill only missing SceneryIds (+ Vision if empty).
            string clue = s.EvidenceClue.Length > 200 ? s.EvidenceClue[..200] : s.EvidenceClue;
            var mergedItem = existingPersonal is not null
                ? existingPersonal with
                {
                    SceneryIds = filteredIds,
                    Vision = existingPersonal.Vision ?? new VisualEvidence(VisionSourceTag, clue)
                }
                : new ItemLabels(
                    WorkIds: null,
                    Characters: null,
                    SceneryIds: filteredIds,
                    CustomTags: null,
                    Vision: new VisualEvidence(VisionSourceTag, clue));

            patchItems[canonicalWid] = mergedItem;
        }

        var patch = new ClassificationRules(
            ClassificationRules.CurrentVersion,
            Works: null,
            Scenery: null,
            Items: patchItems);

        return new LocalVisualMergeDecision(
            patch.ToJson(),
            patchItems.Count,
            skippedManual,
            skippedExisting,
            skippedUnknown);
    }

    internal static string FormatEvidenceClue(
        IReadOnlyList<VisualSceneryMatch> matches,
        IReadOnlyDictionary<string, string>? sceneryNames = null)
    {
        if (matches.Count == 0) return "";
        return string.Join(" · ", matches.Select(m =>
        {
            string label = sceneryNames is not null && sceneryNames.TryGetValue(m.SceneryId, out var name) ? name : m.SceneryId;
            return $"{label} {(int)MathF.Round(m.Probability * 100f)}% ({m.Cosine.ToString("F2", CultureInfo.InvariantCulture)})";
        }));
    }

    internal bool TryComputeImageEmbedding(ReadOnlySpan<byte> bgra, int width, int height, Span<float> destination) =>
        TryComputeRegionEmbedding(bgra, width, height, region: null, destination);

    internal bool TryComputeRegionEmbedding(
        ReadOnlySpan<byte> bgra,
        int width,
        int height,
        CoverRegionRect? region,
        Span<float> destination)
    {
        if (width < 8 || height < 8 || bgra.Length < width * height * 4 || destination.Length < EmbeddingDim)
            return false;

        int tensorLen = 3 * InputSize * InputSize;
        float[] buffer = ArrayPool<float>.Shared.Rent(tensorLen);
        float[] embBuf = ArrayPool<float>.Shared.Rent(EmbeddingDim);
        try
        {
            if (region is { IsEmpty: false } r)
                FillClipRegionTensor(bgra, width, height, r, buffer);
            else
                FillClipCenterCropTensor(bgra, width, height, buffer);
            var pixelTensor = new DenseTensor<float>(buffer.AsMemory(0, tensorLen), [1, 3, InputSize, InputSize]);
            NamedOnnxValue[] inputs =
            [
                NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(DummyInputIds, [1, DummyInputIds.Length])),
                NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(DummyAttentionMask, [1, DummyAttentionMask.Length])),
                NamedOnnxValue.CreateFromTensor("pixel_values", pixelTensor)
            ];

            if (!_session.TryExecute(session =>
            {
                using var outputs = session.Run(inputs, ImageEmbedsOutputNames);
                var raw = outputs.First().AsTensor<float>();
                if (raw.Length < EmbeddingDim) return false;
                if (raw is DenseTensor<float> dense)
                {
                    dense.Buffer.Span[..EmbeddingDim].CopyTo(embBuf);
                    return true;
                }
                int idx = 0;
                foreach (float v in raw)
                {
                    if (idx >= EmbeddingDim) break;
                    embBuf[idx++] = v;
                }
                return idx == EmbeddingDim;
            }, out bool extracted) || !extracted)
            {
                return false;
            }

            float sumSq = 0f;
            for (int i = 0; i < EmbeddingDim; i++) sumSq += embBuf[i] * embBuf[i];
            float invNorm = sumSq > 1e-12f ? 1f / MathF.Sqrt(sumSq) : 0f;
            for (int i = 0; i < EmbeddingDim; i++) destination[i] = embBuf[i] * invNorm;
            return invNorm > 0f;
        }
        catch (Exception ex) when (ex is OnnxRuntimeException or InvalidOperationException)
        {
            System.Diagnostics.Debug.WriteLine($"Local visual encoder skipped: {ex.Message}");
            return false;
        }
        finally
        {
            ArrayPool<float>.Shared.Return(embBuf);
            ArrayPool<float>.Shared.Return(buffer);
        }
    }

    private static void FillClipRegionTensor(
        ReadOnlySpan<byte> bgra,
        int width,
        int height,
        CoverRegionRect region,
        float[] dst)
    {
        var r = region.Clamp01();
        float rx = r.X * width;
        float ry = r.Y * height;
        float rw = MathF.Max(4f, r.Width * width);
        float rh = MathF.Max(4f, r.Height * height);

        int plane = InputSize * InputSize;
        const float inv255 = 1f / 255f;
        float meanR = ClipMean[0], meanG = ClipMean[1], meanB = ClipMean[2];
        float invStdR = 1f / ClipStd[0], invStdG = 1f / ClipStd[1], invStdB = 1f / ClipStd[2];

        for (int y = 0; y < InputSize; y++)
        {
            float sy = ry + (y + 0.5f) * rh / InputSize - 0.5f;
            int y0 = Math.Clamp((int)MathF.Floor(sy), 0, height - 1);
            int y1 = Math.Clamp(y0 + 1, 0, height - 1);
            float fy = Math.Clamp(sy - y0, 0f, 1f);
            float oneMinusFy = 1f - fy;
            int row0 = y0 * width;
            int row1 = y1 * width;
            int dstRow = y * InputSize;

            for (int x = 0; x < InputSize; x++)
            {
                float sx = rx + (x + 0.5f) * rw / InputSize - 0.5f;
                int x0 = Math.Clamp((int)MathF.Floor(sx), 0, width - 1);
                int x1 = Math.Clamp(x0 + 1, 0, width - 1);
                float fx = Math.Clamp(sx - x0, 0f, 1f);
                float oneMinusFx = 1f - fx;

                int i00 = (row0 + x0) * 4;
                int i10 = (row0 + x1) * 4;
                int i01 = (row1 + x0) * 4;
                int i11 = (row1 + x1) * 4;

                float w00 = oneMinusFx * oneMinusFy;
                float w10 = fx * oneMinusFy;
                float w01 = oneMinusFx * fy;
                float w11 = fx * fy;

                float b = (bgra[i00] * w00 + bgra[i10] * w10 + bgra[i01] * w01 + bgra[i11] * w11) * inv255;
                float g = (bgra[i00 + 1] * w00 + bgra[i10 + 1] * w10 + bgra[i01 + 1] * w01 + bgra[i11 + 1] * w11) * inv255;
                float rCh = (bgra[i00 + 2] * w00 + bgra[i10 + 2] * w10 + bgra[i01 + 2] * w01 + bgra[i11 + 2] * w11) * inv255;

                int p = dstRow + x;
                dst[p] = (rCh - meanR) * invStdR;
                dst[plane + p] = (g - meanG) * invStdG;
                dst[plane * 2 + p] = (b - meanB) * invStdB;
            }
        }
    }

    private static void FillClipCenterCropTensor(ReadOnlySpan<byte> bgra, int width, int height, float[] dst)
    {
        int plane = InputSize * InputSize;
        const float inv255 = 1f / 255f;
        float meanR = ClipMean[0], meanG = ClipMean[1], meanB = ClipMean[2];
        float invStdR = 1f / ClipStd[0], invStdG = 1f / ClipStd[1], invStdB = 1f / ClipStd[2];

        // Fast 1:1 path when caller already center-cropped & scaled to 224x224 via WIC.
        if (width == InputSize && height == InputSize)
        {
            for (int p = 0; p < plane; p++)
            {
                int i = p * 4;
                dst[p] = (bgra[i + 2] * inv255 - meanR) * invStdR;
                dst[plane + p] = (bgra[i + 1] * inv255 - meanG) * invStdG;
                dst[plane * 2 + p] = (bgra[i] * inv255 - meanB) * invStdB;
            }
            return;
        }

        int side = Math.Min(width, height);
        int ox = (width - side) / 2;
        int oy = (height - side) / 2;

        for (int y = 0; y < InputSize; y++)
        {
            float sy = oy + (y + 0.5f) * side / InputSize - 0.5f;
            int y0 = Math.Clamp((int)MathF.Floor(sy), 0, height - 1);
            int y1 = Math.Clamp(y0 + 1, 0, height - 1);
            float fy = Math.Clamp(sy - y0, 0f, 1f);
            float oneMinusFy = 1f - fy;
            int row0 = y0 * width;
            int row1 = y1 * width;
            int dstRow = y * InputSize;

            for (int x = 0; x < InputSize; x++)
            {
                float sx = ox + (x + 0.5f) * side / InputSize - 0.5f;
                int x0 = Math.Clamp((int)MathF.Floor(sx), 0, width - 1);
                int x1 = Math.Clamp(x0 + 1, 0, width - 1);
                float fx = Math.Clamp(sx - x0, 0f, 1f);
                float oneMinusFx = 1f - fx;

                int i00 = (row0 + x0) * 4;
                int i10 = (row0 + x1) * 4;
                int i01 = (row1 + x0) * 4;
                int i11 = (row1 + x1) * 4;

                float w00 = oneMinusFx * oneMinusFy;
                float w10 = fx * oneMinusFy;
                float w01 = oneMinusFx * fy;
                float w11 = fx * fy;

                float b = (bgra[i00] * w00 + bgra[i10] * w10 + bgra[i01] * w01 + bgra[i11] * w11) * inv255;
                float g = (bgra[i00 + 1] * w00 + bgra[i10 + 1] * w10 + bgra[i01 + 1] * w01 + bgra[i11 + 1] * w11) * inv255;
                float r = (bgra[i00 + 2] * w00 + bgra[i10 + 2] * w10 + bgra[i01 + 2] * w01 + bgra[i11 + 2] * w11) * inv255;

                int p = dstRow + x;
                dst[p] = (r - meanR) * invStdR;
                dst[plane + p] = (g - meanG) * invStdG;
                dst[plane * 2 + p] = (b - meanB) * invStdB;
            }
        }
    }

    internal static float Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        int len = Math.Min(a.Length, b.Length);
        int i = 0;
        float sum = 0f;
        int simdWidth = Vector<float>.Count;
        if (Vector.IsHardwareAccelerated && len >= simdWidth)
        {
            var acc = Vector<float>.Zero;
            int limit = len - simdWidth;
            for (; i <= limit; i += simdWidth)
                acc += new Vector<float>(a.Slice(i, simdWidth)) * new Vector<float>(b.Slice(i, simdWidth));
            sum = Vector.Sum(acc);
        }
        for (; i < len; i++)
            sum += a[i] * b[i];
        return sum;
    }
}
