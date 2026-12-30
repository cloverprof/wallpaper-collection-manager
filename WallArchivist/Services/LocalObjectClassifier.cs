using System.Buffers;

namespace WallArchivist.Services;

internal enum VisualCropPoolingMode
{
    Center = 0,
    Mean5 = 1,
    Max5 = 2
}

internal readonly record struct ObjectLabelCalibration(
    string Id,
    VisualCropPoolingMode Pooling,
    float MinCosine,
    bool AutoAcceptEnabled,
    string? RequiredNegativeAnchor = null,
    float NegativeAnchorMargin = 0.0f,
    float GeneralAnchorMargin = 0.0f);

internal readonly record struct VisualObjectMatch(
    string ObjectId,
    float PooledCosine,
    float NegativeAnchorMargin,
    VisualCropPoolingMode Pooling,
    bool BlockedByNegativeAnchor,
    bool AutoAcceptSuppressed);

internal sealed record LocalObjectClassificationResult(
    VisualObjectMatch[] Accepted,
    VisualObjectMatch[] AllScored,
    bool UsedFiveCrop);

/// <summary>
/// Offline iconic <see cref="Classification.FacetKind.ObjectElement"/> classifier that reuses
/// <see cref="LocalVisualClassifier"/>'s single TinyCLIP-ViT-8M session (0 MB extra ONNX/DLL, 0 MB extra RAM)
/// paired with the 29 KB FP16 <c>visual-object-bank.json</c>, 5-crop per-label pooling, and calibrated
/// anti-trap negative anchors (<c>_anchor_ui_clock_overlay</c> for clock, auto-accept disabled on <c>animal-cat</c>).
/// </summary>
internal sealed class LocalObjectClassifier
{
    internal static readonly LocalObjectClassifier Shared = new(LocalVisualClassifier.Shared);

    internal const int EmbeddingDim = ClipEmbeddingBank.Dimension;
    internal const int FiveCropCount = 5;
    internal const int MaxObjectsPerWallpaper = 5;
    internal const string UiClockTrapAnchorId = "_anchor_ui_clock_overlay";
    internal const string KemonomimiTrapAnchorId = "_anchor_kemonomimi_portrait";
    internal const string PlainPortraitAnchorId = "_anchor_plain_portrait";
    internal const string AbstractAnchorId = "_anchor_abstract";

    /// <summary>
    /// Per-label pooling mode, cosine threshold, and anti-trap calibration derived from the H4
    /// TinyCLIP-ViT-8M offline benchmark (<c>OFFLINE_BENCH_BLUEPRINT.md</c> §2.2–2.3).
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, ObjectLabelCalibration> DefaultCalibration =
        new Dictionary<string, ObjectLabelCalibration>(StringComparer.Ordinal)
        {
            // Max5 pooling (spatial/peripheral objects & large environmental elements)
            ["sky"] = new("sky", VisualCropPoolingMode.Max5, MinCosine: 0.365f, AutoAcceptEnabled: true),
            ["water"] = new("water", VisualCropPoolingMode.Max5, MinCosine: 0.365f, AutoAcceptEnabled: true),
            ["plant"] = new("plant", VisualCropPoolingMode.Max5, MinCosine: 0.370f, AutoAcceptEnabled: true),
            ["vehicle-car"] = new("vehicle-car", VisualCropPoolingMode.Max5, MinCosine: 0.360f, AutoAcceptEnabled: true),
            ["train-ship"] = new("train-ship", VisualCropPoolingMode.Max5, MinCosine: 0.370f, AutoAcceptEnabled: true),
            ["building"] = new("building", VisualCropPoolingMode.Max5, MinCosine: 0.365f, AutoAcceptEnabled: true),
            ["umbrella"] = new("umbrella", VisualCropPoolingMode.Max5, MinCosine: 0.370f, AutoAcceptEnabled: true),

            // Mean5 / Center pooling (subject-centered props & glowing ambience)
            ["lantern-neon"] = new("lantern-neon", VisualCropPoolingMode.Mean5, MinCosine: 0.345f, AutoAcceptEnabled: true),
            ["furniture-desk"] = new("furniture-desk", VisualCropPoolingMode.Mean5, MinCosine: 0.345f, AutoAcceptEnabled: true),
            ["wings-halo"] = new("wings-halo", VisualCropPoolingMode.Mean5, MinCosine: 0.355f, AutoAcceptEnabled: true),
            ["instrument"] = new("instrument", VisualCropPoolingMode.Mean5, MinCosine: 0.350f, AutoAcceptEnabled: true),
            ["mecha-weapon"] = new("mecha-weapon", VisualCropPoolingMode.Center, MinCosine: 0.350f, AutoAcceptEnabled: true),

            // Anti-trap calibrated clock: mandatory _anchor_ui_clock_overlay gate (margin >= 0.0) on center crop
            ["clock"] = new("clock", VisualCropPoolingMode.Center, MinCosine: 0.330f, AutoAcceptEnabled: true,
                RequiredNegativeAnchor: UiClockTrapAnchorId, NegativeAnchorMargin: 0.0f),

            // Auto-accept strictly DISABLED on animal-cat in TinyCLIP-8M mode (avoids kemonomimi ear false positives)
            ["animal-cat"] = new("animal-cat", VisualCropPoolingMode.Center, MinCosine: 0.360f, AutoAcceptEnabled: false,
                RequiredNegativeAnchor: KemonomimiTrapAnchorId, NegativeAnchorMargin: 0.02f)
        };

    private static readonly ObjectLabelCalibration FallbackCalibration =
        new("", VisualCropPoolingMode.Mean5, MinCosine: 0.370f, AutoAcceptEnabled: false);

    private readonly LocalVisualClassifier _encoder;
    private readonly ClipEmbeddingBank.Source _bank;

    internal LocalObjectClassifier(LocalVisualClassifier encoder, string? modelsDirectory = null)
    {
        _encoder = encoder;
        _bank = new(LocalVisionModels.ResolvePath(LocalVisionModels.ObjectBankFile, modelsDirectory), scenery: true);
    }

    internal bool IsAvailable => _encoder.HasEncoderModel && _bank.Exists;

    internal IReadOnlyList<string> SupportedObjectIds() => _bank.LabelIds();

    internal static ObjectLabelCalibration GetCalibration(string objectId) =>
        DefaultCalibration.TryGetValue(objectId, out var cal) ? cal : FallbackCalibration with { Id = objectId };

    /// <summary>
    /// Classifies a decoded BGRA8 wallpaper frame using 5-crop (center + 4x62% corners) TinyCLIP embeddings
    /// with per-label pooling and anti-trap negative anchors. Releases pooled transient buffers immediately.
    /// </summary>
    internal LocalObjectClassificationResult ClassifyBgraFiveCrop(
        ReadOnlySpan<byte> bgra,
        int width,
        int height,
        int maxObjects = MaxObjectsPerWallpaper)
    {
        if (width < 16 || height < 16 || bgra.Length < width * height * 4)
            return new([], [], UsedFiveCrop: false);

        var bank = _bank.Get();
        if (bank is null || !_encoder.HasEncoderModel)
            return new([], [], UsedFiveCrop: false);

        float[] embBuf = ArrayPool<float>.Shared.Rent(FiveCropCount * EmbeddingDim);
        try
        {
            if (!_encoder.TryComputeFiveCropEmbeddings(bgra, width, height, embBuf.AsSpan(0, FiveCropCount * EmbeddingDim)))
                return new([], [], UsedFiveCrop: false);

            return ScoreFiveCropEmbeddings(embBuf.AsSpan(0, FiveCropCount * EmbeddingDim), bank, maxObjects);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(embBuf);
        }
    }

    internal LocalObjectClassificationResult ScoreFiveCropEmbeddings(
        ReadOnlySpan<float> flatFiveCropEmbeddings,
        int maxObjects = MaxObjectsPerWallpaper)
    {
        var bank = _bank.Get();
        if (bank is null || flatFiveCropEmbeddings.Length < FiveCropCount * EmbeddingDim)
            return new([], [], UsedFiveCrop: false);
        return ScoreFiveCropEmbeddings(flatFiveCropEmbeddings, bank, maxObjects);
    }

    internal LocalObjectClassificationResult ScoreSingleEmbedding(
        ReadOnlySpan<float> normalizedImageEmbedding,
        int maxObjects = MaxObjectsPerWallpaper)
    {
        var bank = _bank.Get();
        if (bank is null || normalizedImageEmbedding.Length != EmbeddingDim)
            return new([], [], UsedFiveCrop: false);
        return ScoreSingleEmbedding(normalizedImageEmbedding, bank, maxObjects);
    }

    internal static LocalObjectClassificationResult ScoreAgainstVectors(
        ReadOnlySpan<float> flatEmbeddings,
        int cropCount,
        IReadOnlyList<(string Id, float[] Vector)> objectVectors,
        IReadOnlyList<(string Id, float[] Vector)> anchorVectors,
        float temperature = 22f,
        int maxObjects = MaxObjectsPerWallpaper)
    {
        var bank = new ClipEmbeddingBank(
            temperature,
            objectVectors is (string, float[])[] oArr ? oArr : objectVectors.ToArray(),
            anchorVectors is (string, float[])[] aArr ? aArr : anchorVectors.ToArray());

        if (cropCount == FiveCropCount && flatEmbeddings.Length >= FiveCropCount * EmbeddingDim)
            return ScoreFiveCropEmbeddings(flatEmbeddings, bank, maxObjects);
        if (cropCount == 1 && flatEmbeddings.Length >= EmbeddingDim)
            return ScoreSingleEmbedding(flatEmbeddings[..EmbeddingDim], bank, maxObjects);
        return new([], [], UsedFiveCrop: false);
    }

    private static LocalObjectClassificationResult ScoreSingleEmbedding(
        ReadOnlySpan<float> emb,
        ClipEmbeddingBank bank,
        int maxObjects)
    {
        float[] replicated = ArrayPool<float>.Shared.Rent(FiveCropCount * EmbeddingDim);
        try
        {
            for (int c = 0; c < FiveCropCount; c++)
                emb.CopyTo(replicated.AsSpan(c * EmbeddingDim, EmbeddingDim));
            var res = ScoreFiveCropEmbeddings(replicated.AsSpan(0, FiveCropCount * EmbeddingDim), bank, maxObjects);
            return res with { UsedFiveCrop = false };
        }
        finally
        {
            ArrayPool<float>.Shared.Return(replicated);
        }
    }

    private static LocalObjectClassificationResult ScoreFiveCropEmbeddings(
        ReadOnlySpan<float> flatFiveEmbeddings,
        ClipEmbeddingBank bank,
        int maxObjects)
    {
        int labelCount = bank.Labels.Length;
        int anchorCount = bank.Anchors.Length;
        if (labelCount == 0 || flatFiveEmbeddings.Length < FiveCropCount * EmbeddingDim)
            return new([], [], UsedFiveCrop: false);

        // Precompute anchor cosines across the 5 crops [anchorIdx * 5 + cropIdx]
        Span<float> anchorCrops = anchorCount > 0 ? stackalloc float[anchorCount * FiveCropCount] : default;
        int plainPortraitIdx = -1;
        int abstractIdx = -1;
        for (int a = 0; a < anchorCount; a++)
        {
            string aid = bank.Anchors[a].Id;
            if (string.Equals(aid, PlainPortraitAnchorId, StringComparison.Ordinal)) plainPortraitIdx = a;
            else if (string.Equals(aid, AbstractAnchorId, StringComparison.Ordinal)) abstractIdx = a;

            var aVec = bank.Anchors[a].Vector;
            for (int c = 0; c < FiveCropCount; c++)
                anchorCrops[a * FiveCropCount + c] = LocalVisualClassifier.Dot(
                    flatFiveEmbeddings.Slice(c * EmbeddingDim, EmbeddingDim), aVec);
        }

        var scored = new VisualObjectMatch[labelCount];
        var accepted = new List<VisualObjectMatch>(Math.Clamp(maxObjects, 1, 14));
        Span<float> labelCrops = stackalloc float[FiveCropCount];

        for (int i = 0; i < labelCount; i++)
        {
            string id = bank.Labels[i].Id;
            var vec = bank.Labels[i].Vector;
            var cal = GetCalibration(id);

            for (int c = 0; c < FiveCropCount; c++)
                labelCrops[c] = LocalVisualClassifier.Dot(flatFiveEmbeddings.Slice(c * EmbeddingDim, EmbeddingDim), vec);

            float pooled = PoolCrops(labelCrops, cal.Pooling);

            // Specific anti-trap negative anchor gate (e.g. _anchor_ui_clock_overlay for clock)
            bool blockedByNegAnchor = false;
            float negMargin = float.PositiveInfinity;
            if (!string.IsNullOrEmpty(cal.RequiredNegativeAnchor))
            {
                int negIdx = FindAnchorIndex(bank.Anchors, cal.RequiredNegativeAnchor);
                if (negIdx >= 0)
                {
                    float negScore = PoolCrops(anchorCrops.Slice(negIdx * FiveCropCount, FiveCropCount), cal.Pooling);
                    negMargin = pooled - negScore;
                    if (negMargin < cal.NegativeAnchorMargin)
                        blockedByNegAnchor = true;
                }
            }

            // General non-object portrait/abstract suppression gate
            float generalAnchor = float.NegativeInfinity;
            if (plainPortraitIdx >= 0)
                generalAnchor = MathF.Max(generalAnchor, PoolCrops(anchorCrops.Slice(plainPortraitIdx * FiveCropCount, FiveCropCount), cal.Pooling));
            if (abstractIdx >= 0)
                generalAnchor = MathF.Max(generalAnchor, PoolCrops(anchorCrops.Slice(abstractIdx * FiveCropCount, FiveCropCount), cal.Pooling));

            bool suppressedByGeneral = generalAnchor > float.NegativeInfinity && pooled <= generalAnchor + cal.GeneralAnchorMargin;
            bool autoSuppressed = !cal.AutoAcceptEnabled;

            var match = new VisualObjectMatch(
                id,
                pooled,
                float.IsPositiveInfinity(negMargin) ? 0f : negMargin,
                cal.Pooling,
                BlockedByNegativeAnchor: blockedByNegAnchor || suppressedByGeneral,
                AutoAcceptSuppressed: autoSuppressed);
            scored[i] = match;

            if (!autoSuppressed && !blockedByNegAnchor && !suppressedByGeneral && pooled >= cal.MinCosine)
                accepted.Add(match);
        }

        accepted.Sort(static (a, b) => b.PooledCosine.CompareTo(a.PooledCosine));
        int cap = Math.Clamp(maxObjects, 1, 14);
        if (accepted.Count > cap)
            accepted.RemoveRange(cap, accepted.Count - cap);

        return new LocalObjectClassificationResult(accepted.ToArray(), scored, UsedFiveCrop: true);
    }

    internal static float PoolCrops(ReadOnlySpan<float> fiveCropScores, VisualCropPoolingMode mode)
    {
        if (fiveCropScores.Length == 0) return float.NegativeInfinity;
        switch (mode)
        {
            case VisualCropPoolingMode.Center:
                return fiveCropScores[0];
            case VisualCropPoolingMode.Max5:
            {
                float best = fiveCropScores[0];
                for (int i = 1; i < fiveCropScores.Length; i++)
                    if (fiveCropScores[i] > best) best = fiveCropScores[i];
                return best;
            }
            case VisualCropPoolingMode.Mean5:
            default:
            {
                float sum = 0f;
                for (int i = 0; i < fiveCropScores.Length; i++)
                    sum += fiveCropScores[i];
                return sum / fiveCropScores.Length;
            }
        }
    }

    private static int FindAnchorIndex((string Id, float[] Vector)[] anchors, string anchorId)
    {
        for (int i = 0; i < anchors.Length; i++)
            if (string.Equals(anchors[i].Id, anchorId, StringComparison.Ordinal))
                return i;
        return -1;
    }
}
