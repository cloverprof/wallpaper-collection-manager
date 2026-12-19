using System.Buffers.Binary;
using System.IO;
using System.Text.Json;

namespace WallArchivist.Services;

internal readonly record struct VisualVibeScore(string Id, float Cosine, float AdjustedScore, float Probability);

internal sealed record VisualVibeClassification(
    VisualPixelAnalysis Pixel,
    VisualVibeScore[] Moods,
    VisualVibeScore[] StyleScales,
    bool UsedSemanticModel);

/// <summary>
/// Zero-extra-model-MB visual Mood (12) + StyleScale (14) classifier that reuses
/// <see cref="LocalVisualClassifier"/>'s single TinyCLIP-ViT-8M session paired with
/// the ~38 KB precomputed FP16 bank (<c>visual-vibe-bank.json</c>) and deterministic
/// pixel-statistic priors from <see cref="VisualPixelStyleAnalyzer"/>.
/// </summary>
internal sealed class VisualVibeClassifier
{
    internal static readonly VisualVibeClassifier Shared = new(LocalVisualClassifier.Shared);

    internal const int EmbeddingDim = 512;

    private sealed record VibeEmbeddingBank(
        float MoodTemperature,
        float StyleTemperature,
        (string Id, float[] Vector)[] Moods,
        (string Id, float[] Vector)[] Styles);

    private readonly LocalVisualClassifier _encoder;
    private readonly string _bankPath;
    private readonly object _bankGate = new();
    private VibeEmbeddingBank? _bank;

    internal VisualVibeClassifier(LocalVisualClassifier encoder, string? modelsDirectory = null)
    {
        _encoder = encoder;
        _bankPath = LocalVisionModels.ResolvePath(LocalVisionModels.VibeBankFile, modelsDirectory);
    }

    internal bool IsSemanticAvailable => _encoder.HasEncoderModel && File.Exists(_bankPath);

    internal IReadOnlyList<string> SupportedMoodIds()
    {
        var bank = EnsureBankLoaded();
        if (bank is null) return [];
        var ids = new string[bank.Moods.Length];
        for (int i = 0; i < bank.Moods.Length; i++) ids[i] = bank.Moods[i].Id;
        return ids;
    }

    internal IReadOnlyList<string> SupportedStyleIds()
    {
        var bank = EnsureBankLoaded();
        if (bank is null) return [];
        var ids = new string[bank.Styles.Length];
        for (int i = 0; i < bank.Styles.Length; i++) ids[i] = bank.Styles[i].Id;
        return ids;
    }

    /// <summary>
    /// Runs deterministic pixel analysis + TinyCLIP mood/style scoring in a SINGLE pass
    /// over an already-decoded BGRA8 frame (224x224 fast path).
    /// Falls back cleanly to pixel-only results if the ONNX model or bank is missing.
    /// </summary>
    internal VisualVibeClassification AnalyzeBgra(ReadOnlySpan<byte> bgra, int width, int height)
    {
        var pixel = VisualPixelStyleAnalyzer.AnalyzeBgra(bgra, width, height);
        if (width < 16 || height < 16 || bgra.Length < width * height * 4)
            return new VisualVibeClassification(pixel, [], [], UsedSemanticModel: false);

        var bank = EnsureBankLoaded();
        if (bank is null || !_encoder.HasEncoderModel)
            return new VisualVibeClassification(pixel, [], [], UsedSemanticModel: false);

        Span<float> embedding = stackalloc float[EmbeddingDim];
        if (!_encoder.TryComputeImageEmbedding(bgra, width, height, embedding))
            return new VisualVibeClassification(pixel, [], [], UsedSemanticModel: false);

        return ScoreEmbedding(embedding, pixel, bank);
    }

    internal VisualVibeClassification ScoreEmbedding(
        ReadOnlySpan<float> normalizedImageEmbedding,
        in VisualPixelAnalysis pixel)
    {
        var bank = EnsureBankLoaded();
        if (bank is null || normalizedImageEmbedding.Length != EmbeddingDim)
            return new VisualVibeClassification(pixel, [], [], UsedSemanticModel: false);
        return ScoreEmbedding(normalizedImageEmbedding, pixel, bank);
    }

    private static VisualVibeClassification ScoreEmbedding(
        ReadOnlySpan<float> imageEmb,
        in VisualPixelAnalysis pixel,
        VibeEmbeddingBank bank)
    {
        var moods = SelectTopMatches(
            imageEmb,
            bank.Moods,
            bank.MoodTemperature,
            pixel,
            isMood: true,
            minPrimaryScore: 0.21f,
            minSecondaryScore: 0.24f,
            maxSecondaryGap: 0.020f,
            minSecondaryProb: 0.14f);

        var styles = SelectTopMatches(
            imageEmb,
            bank.Styles,
            bank.StyleTemperature,
            pixel,
            isMood: false,
            minPrimaryScore: 0.21f,
            minSecondaryScore: 0.24f,
            maxSecondaryGap: 0.022f,
            minSecondaryProb: 0.14f);

        return new VisualVibeClassification(pixel, moods, styles, UsedSemanticModel: true);
    }

    private static VisualVibeScore[] SelectTopMatches(
        ReadOnlySpan<float> imageEmb,
        (string Id, float[] Vector)[] entries,
        float temperature,
        in VisualPixelAnalysis pixel,
        bool isMood,
        float minPrimaryScore,
        float minSecondaryScore,
        float maxSecondaryGap,
        float minSecondaryProb)
    {
        int count = entries.Length;
        if (count == 0) return [];

        Span<float> rawCos = stackalloc float[count];
        Span<float> adjScores = stackalloc float[count];
        float maxLogit = float.NegativeInfinity;

        int best1 = -1, best2 = -1;
        float score1 = float.NegativeInfinity, score2 = float.NegativeInfinity;

        for (int i = 0; i < count; i++)
        {
            float cos = LocalVisualClassifier.Dot(imageEmb, entries[i].Vector);
            float prior = isMood
                ? ComputeMoodPrior(entries[i].Id, pixel)
                : ComputeStylePrior(entries[i].Id, pixel);
            float adj = cos + prior;
            rawCos[i] = cos;
            adjScores[i] = adj;

            float logit = adj * temperature;
            if (logit > maxLogit) maxLogit = logit;

            if (adj > score1)
            {
                best2 = best1; score2 = score1;
                best1 = i; score1 = adj;
            }
            else if (adj > score2)
            {
                best2 = i; score2 = adj;
            }
        }

        if (best1 < 0 || score1 < minPrimaryScore) return [];

        float sumExp = 0f;
        Span<float> exps = stackalloc float[count];
        for (int i = 0; i < count; i++)
        {
            float e = MathF.Exp(adjScores[i] * temperature - maxLogit);
            exps[i] = e;
            sumExp += e;
        }
        float invSum = sumExp > 1e-8f ? 1f / sumExp : 0f;

        var top1 = new VisualVibeScore(entries[best1].Id, rawCos[best1], score1, exps[best1] * invSum);
        if (best2 >= 0)
        {
            float prob2 = exps[best2] * invSum;
            if (score2 >= minSecondaryScore
                && score2 >= score1 - maxSecondaryGap
                && prob2 >= minSecondaryProb)
            {
                return [top1, new VisualVibeScore(entries[best2].Id, rawCos[best2], score2, prob2)];
            }
        }

        return [top1];
    }

    /// <summary>
    /// Bounded deterministic pixel priors (cosine-equivalent deltas in [-0.032..+0.026])
    /// that keep emotional mood classification aligned with color tone, luminance, and saturation
    /// (e.g. preventing bright cheerful warm anime from getting tagged as melancholic/dark).
    /// </summary>
    internal static float ComputeMoodPrior(string moodId, in VisualPixelAnalysis p) => moodId switch
    {
        "melancholic" =>
            (p.BlueCyanRatio >= 0.42f ? 0.016f : 0f)
            + (p.MeanLuma <= 0.48f ? 0.008f : -0.012f)
            + (p.WarmCoolBalance < -0.15f ? 0.006f : p.WarmCoolBalance > 0.35f && p.MeanLuma > 0.56f ? -0.020f : 0f)
            + (p.MeanSaturation > 0.58f && p.MeanLuma > 0.56f ? -0.012f : 0f),

        "healing" =>
            (p.WarmCoolBalance > 0.08f && p.MeanLuma >= 0.42f ? 0.014f : 0f)
            + (p.MeanLuma < 0.24f ? -0.024f : p.MeanLuma >= 0.50f ? 0.006f : 0f)
            + (p.IsMonochrome ? -0.012f : 0f),

        "dark-brooding" =>
            (p.Brightness == "dark" ? 0.022f : p.Brightness == "bright" ? -0.032f : -0.006f)
            + (p.DarkFraction >= 0.58f ? 0.008f : 0f),

        "dreamy" =>
            (p.MeanLuma is >= 0.30f and <= 0.80f && !p.IsMonochrome ? 0.006f : 0f)
            + (p.IsMonochrome ? -0.014f : 0f),

        "epic-intense" =>
            (p.Complexity == "intricate" ? 0.010f : p.Complexity == "minimal" ? -0.014f : 0f)
            + (p.WarmCoolBalance > 0.15f && p.MeanSaturation >= 0.32f ? 0.008f : 0f),

        "cyber-neon" =>
            (p.NeonRatio >= 0.08f && p.MeanLuma <= 0.54f ? 0.022f : 0f)
            + (p.IsMonochrome || p.Brightness == "bright" ? -0.024f : 0f),

        "fresh-breezy" =>
            (p.Brightness == "bright" ? 0.016f : p.Brightness == "dark" ? -0.028f : 0f)
            + (p.BlueCyanRatio >= 0.35f && p.MeanLuma >= 0.52f ? 0.012f : 0f)
            + (p.IsMonochrome ? -0.018f : 0f),

        "mysterious" =>
            (p.MeanLuma <= 0.52f ? 0.008f : -0.012f),

        "romantic" =>
            (Array.IndexOf(p.ColorTones, "pink") >= 0 || Array.IndexOf(p.ColorTones, "orange") >= 0 ? 0.010f : 0f)
            + (p.IsMonochrome || p.MeanLuma < 0.20f ? -0.016f : 0f),

        "solitary" =>
            (p.Complexity == "minimal" ? 0.010f : p.Complexity == "intricate" ? -0.008f : 0f)
            + (p.MeanSaturation <= 0.45f ? 0.006f : 0f),

        "retro-nostalgic" =>
            (p.WarmCoolBalance > 0.05f && p.MeanSaturation is >= 0.14f and <= 0.52f ? 0.010f : 0f)
            + (p.NeonRatio >= 0.18f ? -0.014f : 0f),

        "lively-playful" =>
            (p.Brightness == "bright" && p.MeanSaturation >= 0.36f ? 0.018f : 0f)
            + (p.Brightness == "dark" ? -0.026f : 0f)
            + (p.IsMonochrome ? -0.024f : 0f),

        _ => 0f
    };

    internal static float ComputeStylePrior(string styleId, in VisualPixelAnalysis p) => styleId switch
    {
        "minimal-abstract" =>
            p.Complexity == "minimal" ? 0.022f : p.Complexity == "intricate" ? -0.024f : -0.004f,

        "ornate-painterly" =>
            (p.Complexity == "intricate" ? 0.014f : p.Complexity == "minimal" ? -0.022f : 0f)
            + (p.IsMonochrome ? -0.010f : 0f),

        "dark-gothic" =>
            p.Brightness == "dark" ? 0.016f : p.Brightness == "bright" ? -0.026f : 0f,

        "chinese-ink" =>
            p.IsMonochrome ? 0.012f : 0f,

        _ => 0f
    };

    private VibeEmbeddingBank? EnsureBankLoaded()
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

                float moodTemp = root.TryGetProperty("moodTemperature", out var mt) ? mt.GetSingle() : 24f;
                float styleTemp = root.TryGetProperty("styleTemperature", out var st) ? st.GetSingle() : 24f;

                var moods = ReadBankGroup(root.GetProperty("moods"));
                var styles = ReadBankGroup(root.GetProperty("styles"));
                if (moods.Length == 0 || styles.Length == 0) return null;

                _bank = new VibeEmbeddingBank(moodTemp, styleTemp, moods, styles);
                return _bank;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException)
            {
                System.Diagnostics.Debug.WriteLine($"Visual vibe bank load failed ({_bankPath}): {ex.Message}");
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
