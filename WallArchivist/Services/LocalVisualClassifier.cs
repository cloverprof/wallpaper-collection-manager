using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using WallArchivist.Classification;

namespace WallArchivist.Services;

internal readonly record struct VisualSceneryMatch(
    string SceneryId,
    float Cosine,
    float Probability);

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
    private const int EmbeddingDim = 512;
    private static readonly float[] ClipMean = [0.48145466f, 0.4578275f, 0.40821073f];
    private static readonly float[] ClipStd = [0.26862954f, 0.26130258f, 0.27577711f];
    private static readonly long[] DummyInputIds = [49406L, 49407L];
    private static readonly long[] DummyAttentionMask = [1L, 1L];
    private static readonly string[] ImageEmbedsOutputNames = ["image_embeds"];

    private sealed record SceneryEmbeddingBank(
        float Temperature,
        (string Id, float[] Vector)[] Scenery,
        (string Id, float[] Vector)[] Anchors);

    private readonly LazyOnnxSession _session;
    private readonly string _bankPath;
    private readonly object _bankGate = new();
    private SceneryEmbeddingBank? _bank;

    internal LocalVisualClassifier(string? modelsDirectory = null, TimeSpan? idleTimeout = null)
    {
        _session = new LazyOnnxSession(
            LocalVisionModels.ResolvePath(LocalVisionModels.VisualEncoderModelFile, modelsDirectory),
            idleTimeout);
        _bankPath = LocalVisionModels.ResolvePath(LocalVisionModels.SceneryBankFile, modelsDirectory);
    }

    internal bool IsAvailable => _session.ModelExists && File.Exists(_bankPath);
    internal bool HasEncoderModel => _session.ModelExists;
    internal bool IsSessionLoaded => _session.IsLoaded;

    internal void UnloadSession() => _session.UnloadNow();

    public void Dispose() => _session.Dispose();

    internal IReadOnlyList<string> SupportedSceneryIds()
    {
        var bank = EnsureBankLoaded();
        if (bank is null) return [];
        var ids = new string[bank.Scenery.Length];
        for (int i = 0; i < bank.Scenery.Length; i++)
            ids[i] = bank.Scenery[i].Id;
        return ids;
    }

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

        var bank = EnsureBankLoaded();
        if (bank is null || !_session.ModelExists)
            return new([], null, 0f, false);

        Span<float> embedding = stackalloc float[EmbeddingDim];
        if (!TryComputeImageEmbedding(bgra, width, height, embedding))
            return new([], null, 0f, false);

        return ScoreEmbedding(embedding, bank, config ?? LocalVisualConfidenceConfig.Default);
    }

    /// <summary>
    /// Pure deterministic scoring helper (used both at runtime and in unit tests).
    /// </summary>
    internal LocalVisualClassificationResult ScoreEmbedding(
        ReadOnlySpan<float> normalizedImageEmbedding,
        LocalVisualConfidenceConfig? config = null)
    {
        var bank = EnsureBankLoaded();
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
        var bank = new SceneryEmbeddingBank(
            temperature,
            sceneryVectors is (string, float[])[] sArr ? sArr : sceneryVectors.ToArray(),
            anchorVectors is (string, float[])[] aArr ? aArr : anchorVectors.ToArray());
        return ScoreEmbedding(normalizedImageEmbedding, bank, config ?? LocalVisualConfidenceConfig.Default);
    }

    private static LocalVisualClassificationResult ScoreEmbedding(
        ReadOnlySpan<float> imageEmb,
        SceneryEmbeddingBank bank,
        LocalVisualConfidenceConfig cfg)
    {
        int sceneryCount = bank.Scenery.Length;
        int anchorCount = bank.Anchors.Length;
        if (sceneryCount == 0 || imageEmb.Length != EmbeddingDim)
            return new([], null, 0f, false);

        Span<float> sceneryCos = stackalloc float[sceneryCount];
        Span<float> anchorCos = anchorCount > 0 ? stackalloc float[anchorCount] : default;

        float maxLogit = float.NegativeInfinity;
        for (int i = 0; i < sceneryCount; i++)
        {
            float c = Dot(imageEmb, bank.Scenery[i].Vector);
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

        var top1 = new VisualSceneryMatch(bank.Scenery[best1].Id, cos1, sceneryExp[best1] * invSum);
        bool suppressed = anchorCount > 0 && top1.Cosine <= bestAnchor + cfg.AnchorMargin;

        if (suppressed || top1.Cosine < cfg.MinPrimaryCosine || top1.Probability < cfg.MinPrimaryProbability)
            return new([], top1, bestAnchor, suppressed);

        var accepted = new List<VisualSceneryMatch>(Math.Clamp(cfg.MaxTagsPerWallpaper, 1, 3)) { top1 };

        if (cfg.MaxTagsPerWallpaper >= 2 && best2 >= 0)
        {
            var top2 = new VisualSceneryMatch(bank.Scenery[best2].Id, cos2, sceneryExp[best2] * invSum);
            bool beatsAnchor = anchorCount == 0 || top2.Cosine > bestAnchor + cfg.AnchorMargin;
            if (beatsAnchor
                && top2.Cosine >= cfg.MinSecondaryCosine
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

    private SceneryEmbeddingBank? EnsureBankLoaded()
    {
        if (_bank is { } cached) return cached;
        lock (_bankGate)
        {
            if (_bank is { } existing) return existing;
            if (!File.Exists(_bankPath)) return null;
            try
            {
                using var stream = File.OpenRead(_bankPath);
                if (stream.Length == 0 || stream.Length > 2 * 1024 * 1024) return null;
                using var doc = JsonDocument.Parse(stream);
                var root = doc.RootElement;
                if (root.TryGetProperty("dim", out var dimEl) && dimEl.GetInt32() != EmbeddingDim)
                    return null;
                float temp = root.TryGetProperty("temperature", out var tEl) ? tEl.GetSingle() : 22f;
                var embeddingsEl = root.GetProperty("embeddings");

                var scenery = new List<(string Id, float[] Vector)>();
                var anchors = new List<(string Id, float[] Vector)>();
                byte[] rawBuf = new byte[EmbeddingDim * 2];

                foreach (var prop in embeddingsEl.EnumerateObject())
                {
                    string? b64 = prop.Value.GetString();
                    if (string.IsNullOrWhiteSpace(b64)) continue;
                    if (!Convert.TryFromBase64String(b64, rawBuf, out int written) || written != EmbeddingDim * 2)
                        continue;

                    float[] vec = new float[EmbeddingDim];
                    float sumSq = 0f;
                    for (int i = 0; i < EmbeddingDim; i++)
                    {
                        float v = (float)BinaryPrimitives.ReadHalfLittleEndian(rawBuf.AsSpan(i * 2, 2));
                        vec[i] = v;
                        sumSq += v * v;
                    }
                    if (sumSq <= 1e-8f) continue;
                    float invNorm = 1f / MathF.Sqrt(sumSq);
                    for (int i = 0; i < EmbeddingDim; i++) vec[i] *= invNorm;

                    if (prop.Name.StartsWith("_", StringComparison.Ordinal))
                        anchors.Add((prop.Name, vec));
                    else
                        scenery.Add((prop.Name, vec));
                }

                if (scenery.Count == 0) return null;
                _bank = new SceneryEmbeddingBank(temp, scenery.ToArray(), anchors.ToArray());
                return _bank;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException)
            {
                System.Diagnostics.Debug.WriteLine($"Visual scenery bank load failed ({_bankPath}): {ex.Message}");
                return null;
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
