using System.Buffers.Binary;
using System.IO;
using System.Text.Json;

namespace WallArchivist.Services;

internal readonly record struct VisualVibeScore(string Id, float Cosine, float AdjustedScore, float Probability);

internal sealed record VisualVibeClassification(
    VisualPixelAnalysis Pixel,
    VisualVibeScore[] StyleScales,
    bool UsedSemanticModel);

/// <summary>
/// Zero-extra-model-MB visual StyleScale (14) classifier that reuses
/// <see cref="LocalVisualClassifier"/>'s single TinyCLIP-ViT-8M session paired with
/// the ~38 KB precomputed FP16 bank (<c>visual-vibe-bank.json</c>, reading only <c>styles</c>)
/// and deterministic pixel-statistic priors from <see cref="VisualPixelStyleAnalyzer"/>.
/// Applies strict confidence + Top-1/Top-2 margin gates and never forces an uncertain match.
/// </summary>
internal sealed class VisualVibeClassifier
{
    internal static readonly VisualVibeClassifier Shared = new(LocalVisualClassifier.Shared);

    internal const int EmbeddingDim = 512;
    internal const float MinStyleRawCosine = 0.235f;
    internal const float MinStyleAdjustedScore = 0.245f;
    internal const float MinStyleLeadMargin = 0.018f;
    internal const float MinStyleProbability = 0.17f;

    private sealed record StyleEmbeddingBank(
        float StyleTemperature,
        (string Id, float[] Vector)[] Styles);

    private readonly LocalVisualClassifier _encoder;
    private readonly string _bankPath;
    private readonly object _bankGate = new();
    private StyleEmbeddingBank? _bank;

    internal VisualVibeClassifier(LocalVisualClassifier encoder, string? modelsDirectory = null)
    {
        _encoder = encoder;
        _bankPath = LocalVisionModels.ResolvePath(LocalVisionModels.VibeBankFile, modelsDirectory);
    }

    internal bool IsSemanticAvailable => _encoder.HasEncoderModel && File.Exists(_bankPath);

    internal IReadOnlyList<string> SupportedStyleIds()
    {
        var bank = EnsureBankLoaded();
        if (bank is null) return [];
        var ids = new string[bank.Styles.Length];
        for (int i = 0; i < bank.Styles.Length; i++) ids[i] = bank.Styles[i].Id;
        return ids;
    }

    /// <summary>
    /// Runs deterministic pixel analysis + TinyCLIP style scoring in a SINGLE pass
    /// over an already-decoded BGRA8 frame (224x224 fast path).
    /// Falls back cleanly to pixel-only results if the ONNX model or bank is missing.
    /// </summary>
    internal VisualVibeClassification AnalyzeBgra(ReadOnlySpan<byte> bgra, int width, int height)
    {
        var pixel = VisualPixelStyleAnalyzer.AnalyzeBgra(bgra, width, height);
        if (width < 16 || height < 16 || bgra.Length < width * height * 4)
            return new VisualVibeClassification(pixel, [], UsedSemanticModel: false);

        var bank = EnsureBankLoaded();
        if (bank is null || !_encoder.HasEncoderModel)
            return new VisualVibeClassification(pixel, [], UsedSemanticModel: false);

        Span<float> embedding = stackalloc float[EmbeddingDim];
        if (!_encoder.TryComputeImageEmbedding(bgra, width, height, embedding))
            return new VisualVibeClassification(pixel, [], UsedSemanticModel: false);

        return ScoreEmbedding(embedding, pixel, bank);
    }

    internal VisualVibeClassification ScoreEmbedding(
        ReadOnlySpan<float> normalizedImageEmbedding,
        in VisualPixelAnalysis pixel)
    {
        var bank = EnsureBankLoaded();
        if (bank is null || normalizedImageEmbedding.Length != EmbeddingDim)
            return new VisualVibeClassification(pixel, [], UsedSemanticModel: false);
        return ScoreEmbedding(normalizedImageEmbedding, pixel, bank);
    }

    private static VisualVibeClassification ScoreEmbedding(
        ReadOnlySpan<float> imageEmb,
        in VisualPixelAnalysis pixel,
        StyleEmbeddingBank bank)
    {
        var styles = SelectConfidentTopStyle(
            imageEmb,
            bank.Styles,
            bank.StyleTemperature,
            pixel,
            MinStyleRawCosine,
            MinStyleAdjustedScore,
            MinStyleLeadMargin,
            MinStyleProbability);

        return new VisualVibeClassification(pixel, styles, UsedSemanticModel: true);
    }

    internal static VisualVibeScore[] SelectConfidentTopStyle(
        ReadOnlySpan<float> imageEmb,
        (string Id, float[] Vector)[] entries,
        float temperature,
        in VisualPixelAnalysis pixel,
        float minRawCosine,
        float minAdjustedScore,
        float minLeadMargin,
        float minProbability)
    {
        int count = entries.Length;
        if (count == 0) return [];

        Span<float> rawCos = stackalloc float[count];
        Span<float> adjScores = stackalloc float[count];
        float maxLogit = float.NegativeInfinity;

        int best1 = -1;
        float score1 = float.NegativeInfinity, score2 = float.NegativeInfinity;

        for (int i = 0; i < count; i++)
        {
            float cos = LocalVisualClassifier.Dot(imageEmb, entries[i].Vector);
            float adj = cos + ComputeStylePrior(entries[i].Id, pixel);
            rawCos[i] = cos;
            adjScores[i] = adj;

            float logit = adj * temperature;
            if (logit > maxLogit) maxLogit = logit;

            if (adj > score1)
            {
                score2 = score1;
                best1 = i;
                score1 = adj;
            }
            else if (adj > score2)
            {
                score2 = adj;
            }
        }

        if (best1 < 0) return [];
        if (rawCos[best1] < minRawCosine || score1 < minAdjustedScore) return [];
        if (count >= 2 && (score1 - score2) < minLeadMargin) return [];

        float sumExp = 0f;
        Span<float> exps = stackalloc float[count];
        for (int i = 0; i < count; i++)
        {
            float e = MathF.Exp(adjScores[i] * temperature - maxLogit);
            exps[i] = e;
            sumExp += e;
        }
        float invSum = sumExp > 1e-8f ? 1f / sumExp : 0f;
        float prob1 = exps[best1] * invSum;
        if (prob1 < minProbability) return [];

        return [new VisualVibeScore(entries[best1].Id, rawCos[best1], score1, prob1)];
    }

    internal static float ComputeStylePrior(string styleId, in VisualPixelAnalysis p) => styleId switch
    {
        "minimal-abstract" =>
            p.Complexity == "minimal" ? 0.020f : p.Complexity == "intricate" ? -0.024f : -0.004f,

        "ornate-painterly" =>
            (p.Complexity == "intricate" ? 0.014f : p.Complexity == "minimal" ? -0.022f : 0f)
            + (p.IsMonochrome ? -0.010f : 0f),

        "dark-gothic" =>
            p.Brightness == "dark" ? 0.014f : p.Brightness == "bright" ? -0.024f : 0f,

        "chinese-ink" =>
            p.IsMonochrome ? 0.012f : 0f,

        _ => 0f
    };

    private StyleEmbeddingBank? EnsureBankLoaded()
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

                float styleTemp = root.TryGetProperty("styleTemperature", out var st) ? st.GetSingle() : 24f;
                // Legacy "moods" and "moodTemperature" fields inside visual-vibe-bank.json are ignored cleanly.
                var styles = ReadBankGroup(root.GetProperty("styles"));
                if (styles.Length == 0) return null;

                _bank = new StyleEmbeddingBank(styleTemp, styles);
                return _bank;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException)
            {
                System.Diagnostics.Debug.WriteLine($"Visual style bank load failed ({_bankPath}): {ex.Message}");
                return null;
            }
        }
    }

    private static (string Id, float[] Vector)[] ReadBankGroup(JsonElement groupEl)
    {
        var list = new List<(string Id, float[] Vector)>();
        byte[] rawBuf = new byte[EmbeddingDim * 2];

        foreach (var prop in groupEl.EnumerateObject())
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
            list.Add((prop.Name, vec));
        }

        return list.ToArray();
    }
}
