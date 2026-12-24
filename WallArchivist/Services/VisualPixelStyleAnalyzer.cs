using System.Buffers;

namespace WallArchivist.Services;

/// <summary>
/// Deterministic, zero-AI pixel statistics extracted from a decoded BGRA8 frame (&lt; 1.5 ms on 224x224).
/// Produces strict single-bucket ColorTone (8 hues + monochrome + ivory + multicolor + unclassified),
/// tightened Brightness (3), Complexity (3), and compact numeric priors for StyleScale scoring.
/// </summary>
internal readonly record struct VisualPixelAnalysis(
    string[] ColorTones,
    string Brightness,
    string Complexity,
    float MeanLuma,
    float DarkFraction,
    float BrightFraction,
    float MeanSaturation,
    float ChromaticFraction,
    float WarmCoolBalance,
    float BlueCyanRatio,
    float NeonRatio,
    float ComplexityScore,
    bool IsMonochrome);

internal static class VisualPixelStyleAnalyzer
{
    private const int ChromaticBinCount = 8;
    // Order matches hue bins: 0=red, 1=pink, 2=orange, 3=yellow, 4=green, 5=cyan, 6=blue, 7=purple
    private static readonly string[] ChromaticBinIds =
    [
        "red", "pink", "orange", "yellow", "green", "cyan", "blue", "purple"
    ];

    internal const float VividSaturationFloor = 0.22f;
    internal const float VividDeltaFloor = 0.11f;
    internal const float VividValueFloor = 0.18f;
    internal const float SingleHueMinChromaticFrac = 0.22f;
    internal const float SingleHueMinCoverage = 0.14f;
    internal const float SingleHueMinShare = 0.55f;
    internal const float SingleHueMinLeadDiff = 0.18f;
    internal const float SingleHueMinLeadRatio = 1.50f;
    internal const float MultiColorMinChromaticFrac = 0.28f;

    internal static VisualPixelAnalysis AnalyzeBgra(ReadOnlySpan<byte> bgra, int width, int height)
    {
        if (width < 4 || height < 4 || bgra.Length < width * height * 4)
        {
            return new VisualPixelAnalysis(
                [VisualStyleTaxonomy.UnclassifiedId], "balanced", "moderate",
                0.5f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0.5f, false);
        }

        // Subsample to <= 112px on the longer side for deterministic sub-millisecond analysis.
        int step = Math.Max(1, Math.Max(width, height) / 112);
        int gw = Math.Max(4, (width + step - 1) / step);
        int gh = Math.Max(4, (height + step - 1) / step);
        int total = gw * gh;

        float[] lumaBuf = ArrayPool<float>.Shared.Rent(total);
        try
        {
            Span<float> lumaGrid = lumaBuf.AsSpan(0, total);
            return AnalyzeGrid(bgra, width, height, step, gw, gh, lumaGrid);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(lumaBuf);
        }
    }

    private static VisualPixelAnalysis AnalyzeGrid(
        ReadOnlySpan<byte> bgra,
        int width,
        int height,
        int step,
        int gw,
        int gh,
        Span<float> lumaGrid)
    {
        int total = gw * gh;
        Span<int> colorHist = stackalloc int[64]; // 4x4x4 RGB quantized color histogram
        Span<float> hueWeights = stackalloc float[ChromaticBinCount];
        Span<int> huePixelCounts = stackalloc int[ChromaticBinCount];
        colorHist.Clear();
        hueWeights.Clear();
        huePixelCounts.Clear();

        double lumaSum = 0;
        double lumaSqSum = 0;
        double satSum = 0;
        double chromaSum = 0;
        float minLuma = 1f, maxLuma = 0f;
        int darkCount = 0;
        int brightCount = 0;
        int chromaticCount = 0;
        int lowSatCount = 0;
        int brightAchromaticCount = 0;
        int neonCount = 0;

        const float inv255 = 1f / 255f;

        for (int gy = 0; gy < gh; gy++)
        {
            int sy = Math.Min(height - 1, gy * step);
            int rowBase = sy * width;
            int gRow = gy * gw;

            for (int gx = 0; gx < gw; gx++)
            {
                int sx = Math.Min(width - 1, gx * step);
                int idx = (rowBase + sx) * 4;
                byte bb = bgra[idx];
                byte gg = bgra[idx + 1];
                byte rr = bgra[idx + 2];

                float r = rr * inv255;
                float g = gg * inv255;
                float b = bb * inv255;

                float y = 0.2126f * r + 0.7152f * g + 0.0722f * b;
                lumaGrid[gRow + gx] = y;
                lumaSum += y;
                lumaSqSum += y * y;
                if (y < minLuma) minLuma = y;
                if (y > maxLuma) maxLuma = y;
                if (y < 0.22f) darkCount++;
                else if (y > 0.76f) brightCount++;

                // 4x4x4 quantized RGB bin for color entropy
                int histIdx = ((rr >> 6) << 4) | ((gg >> 6) << 2) | (bb >> 6);
                colorHist[histIdx]++;

                float maxC = MathF.Max(r, MathF.Max(g, b));
                float minC = MathF.Min(r, MathF.Min(g, b));
                float delta = maxC - minC;
                float sat = maxC > 1e-5f ? delta / maxC : 0f;
                satSum += sat;
                chromaSum += delta;

                if (sat < 0.14f && delta < 0.07f)
                {
                    lowSatCount++;
                    if (y >= 0.82f && sat < 0.12f)
                        brightAchromaticCount++;
                }

                // Stricter chromatic pixel gate keeps dark shadows and gray fog from polluting hue bins.
                if (sat >= VividSaturationFloor && delta >= VividDeltaFloor && maxC >= VividValueFloor)
                {
                    chromaticCount++;

                    float hue;
                    if (delta <= 1e-5f) hue = 0f;
                    else if (maxC == r) hue = 60f * (((g - b) / delta) % 6f);
                    else if (maxC == g) hue = 60f * (((b - r) / delta) + 2f);
                    else hue = 60f * (((r - g) / delta) + 4f);
                    if (hue < 0f) hue += 360f;

                    int bin = MapHueToBin(hue, sat, maxC);
                    huePixelCounts[bin]++;
                    // Use gentle saturation weighting so vivid blues never drown out equal-area pastel pinks/warm tones.
                    float weight = (0.55f + 0.45f * sat) * (0.45f + 0.55f * maxC);
                    hueWeights[bin] += weight;

                    if (sat >= 0.62f && maxC >= 0.45f && (bin is 1 or 5 or 6 or 7))
                        neonCount++;
                }
            }
        }

        float invTotal = 1f / total;
        float meanLuma = (float)(lumaSum * invTotal);
        float lumaVar = MathF.Max(0f, (float)(lumaSqSum * invTotal) - meanLuma * meanLuma);
        float lumaStd = MathF.Sqrt(lumaVar);
        float meanSat = (float)(satSum * invTotal);
        float meanChroma = (float)(chromaSum * invTotal);
        float darkFrac = darkCount * invTotal;
        float brightFrac = brightCount * invTotal;
        float chromaticFrac = chromaticCount * invTotal;
        float lowSatFrac = lowSatCount * invTotal;
        float brightAchromaticFrac = brightAchromaticCount * invTotal;
        float neonRatio = neonCount * invTotal;
        float lumaRange = maxLuma - minLuma;

        // 1. Brightness (3 balanced categories: 暗色 / 中性 / 明亮)
        string brightness;
        if (meanLuma < 0.30f || (meanLuma < 0.35f && darkFrac >= 0.60f))
            brightness = "dark";
        else if (meanLuma >= 0.66f || (meanLuma >= 0.60f && brightFrac >= 0.52f))
            brightness = "bright";
        else
            brightness = "balanced";

        // 2. Strict ColorTone (single bucket: 8 hues, monochrome, ivory, multicolor, or unclassified)
        bool isHighKeyIvory = brightAchromaticFrac >= 0.72f
            && meanLuma >= 0.80f
            && darkFrac < 0.05f
            && chromaticFrac < 0.06f
            && meanChroma < 0.045f;
        bool isMonochrome = !isHighKeyIvory
            && lowSatFrac >= 0.90f
            && chromaticFrac < 0.025f
            && meanChroma < 0.035f
            && (lumaRange >= 0.20f || lumaStd >= 0.08f);

        float totalHueWeight = 0f;
        for (int i = 0; i < ChromaticBinCount; i++) totalHueWeight += hueWeights[i];

        float warmWeight = hueWeights[0] + hueWeights[1] * 0.75f + hueWeights[2] + hueWeights[3];
        float coolWeight = hueWeights[4] * 0.4f + hueWeights[5] + hueWeights[6] + hueWeights[7] * 0.65f;
        float warmCoolBalance = totalHueWeight > 1e-4f
            ? (warmWeight - coolWeight) / (warmWeight + coolWeight + 1e-4f)
            : 0f;
        float blueCyanRatio = totalHueWeight > 1e-4f
            ? (hueWeights[5] + hueWeights[6]) / totalHueWeight
            : 0f;

        string[] colorTones = ResolveColorTones(
            isMonochrome, isHighKeyIvory, chromaticFrac, chromaticCount, total, hueWeights, huePixelCounts, totalHueWeight);

        // 3. Complexity (3 balanced categories: 简洁 / 适中 / 丰富)
        float complexityScore = ComputeComplexityScore(lumaGrid, gw, gh, colorHist, total);
        string complexity = complexityScore < 0.28f
            ? "minimal"
            : complexityScore >= 0.62f
                ? "intricate"
                : "moderate";

        return new VisualPixelAnalysis(
            colorTones,
            brightness,
            complexity,
            meanLuma,
            darkFrac,
            brightFrac,
            meanSat,
            chromaticFrac,
            warmCoolBalance,
            blueCyanRatio,
            neonRatio,
            complexityScore,
            isMonochrome);
    }

    private static int MapHueToBin(float hue, float sat, float val)
    {
        // Pink vs Red / Purple separation: dark magenta shadows never masquerade as sakura pink.
        if (hue >= 305f && hue < 348f)
        {
            if (val < 0.45f) return hue < 328f ? 7 : 0;
            return 1; // pink
        }
        if (hue >= 348f || hue < 15f)
        {
            if (val >= 0.70f && sat < 0.56f) return 1; // pastel pink
            return 0; // red
        }
        if (hue < 42f) return 2;  // orange
        if (hue < 68f) return 3;  // yellow
        if (hue < 162f) return 4; // green
        if (hue < 204f) return 5; // cyan
        if (hue < 258f) return 6; // blue
        return 7;                 // purple [258..305)
    }

    private static string[] ResolveColorTones(
        bool isMonochrome,
        bool isHighKeyIvory,
        float chromaticFrac,
        int chromaticCount,
        int totalPixels,
        ReadOnlySpan<float> hueWeights,
        ReadOnlySpan<int> huePixelCounts,
        float totalHueWeight)
    {
        if (isMonochrome) return ["monochrome"];
        if (isHighKeyIvory) return ["ivory"];

        if (totalHueWeight <= 1e-4f || chromaticCount <= 0 || chromaticFrac < SingleHueMinChromaticFrac)
            return [VisualStyleTaxonomy.UnclassifiedId];

        int top1 = -1, top2 = -1;
        float w1 = 0f, w2 = 0f;
        int significantHueBins = 0;
        float invTotal = 1f / Math.Max(1, totalPixels);
        float invChromaCount = 1f / chromaticCount;

        for (int i = 0; i < ChromaticBinCount; i++)
        {
            float w = hueWeights[i];
            float weightShare = w / totalHueWeight;
            float areaShare = huePixelCounts[i] * invChromaCount;
            float coverage = huePixelCounts[i] * invTotal;
            if ((weightShare >= 0.15f || areaShare >= 0.15f) && coverage >= 0.06f)
                significantHueBins++;

            if (w > w1)
            {
                top2 = top1; w2 = w1;
                top1 = i; w1 = w;
            }
            else if (w > w2)
            {
                top2 = i; w2 = w;
            }
        }

        if (top1 < 0)
            return [VisualStyleTaxonomy.UnclassifiedId];

        float weightShare1 = w1 / totalHueWeight;
        float weightShare2 = top2 >= 0 ? w2 / totalHueWeight : 0f;
        float areaShare1 = huePixelCounts[top1] * invChromaCount;
        float areaShare2 = top2 >= 0 ? huePixelCounts[top2] * invChromaCount : 0f;
        float top1Coverage = huePixelCounts[top1] * invTotal;
        bool hasClearWeightLead = (weightShare1 - weightShare2) >= SingleHueMinLeadDiff
            && (w2 <= 1e-6f || w1 >= w2 * SingleHueMinLeadRatio);
        bool hasClearAreaLead = (areaShare1 - areaShare2) >= SingleHueMinLeadDiff;

        if (weightShare1 >= SingleHueMinShare
            && areaShare1 >= SingleHueMinShare
            && top1Coverage >= SingleHueMinCoverage
            && hasClearWeightLead
            && hasClearAreaLead)
            return [ChromaticBinIds[top1]];

        // Richly colored scene with multiple distinct hues and no clear single winner -> 多彩.
        if (chromaticFrac >= MultiColorMinChromaticFrac && significantHueBins >= 2)
            return [VisualStyleTaxonomy.MultiColorId];

        // Ambiguous / dim / foggy / low-contrast scene without a dominant hue -> 未分类.
        return [VisualStyleTaxonomy.UnclassifiedId];
    }

    private static float ComputeComplexityScore(
        ReadOnlySpan<float> luma,
        int gw,
        int gh,
        ReadOnlySpan<int> colorHist,
        int total)
    {
        // A. Sobel gradient magnitude density + mean gradient
        int innerCount = 0;
        int edgePixels = 0;
        double gradSum = 0;
        for (int y = 1; y < gh - 1; y++)
        {
            int rPrev = (y - 1) * gw;
            int rCurr = y * gw;
            int rNext = (y + 1) * gw;
            for (int x = 1; x < gw - 1; x++)
            {
                float tl = luma[rPrev + x - 1], tc = luma[rPrev + x], tr = luma[rPrev + x + 1];
                float ml = luma[rCurr + x - 1], mr = luma[rCurr + x + 1];
                float bl = luma[rNext + x - 1], bc = luma[rNext + x], br = luma[rNext + x + 1];

                float gx = -tl + tr - 2f * ml + 2f * mr - bl + br;
                float gy = -tl - 2f * tc - tr + bl + 2f * bc + br;
                float mag = MathF.Sqrt(gx * gx + gy * gy) * 0.25f; // normalized roughly [0..1.4]
                gradSum += mag;
                if (mag > 0.105f) edgePixels++;
                innerCount++;
            }
        }
        float edgeFrac = innerCount > 0 ? (float)edgePixels / innerCount : 0f;
        float meanGrad = innerCount > 0 ? (float)(gradSum / innerCount) : 0f;
        float edgeNorm = Math.Clamp(edgeFrac * 1.45f + meanGrad * 1.35f, 0f, 1f);

        // B. Quantized 64-bin RGB Shannon entropy normalized to [0..1]
        double entropy = 0;
        double invTotal = 1.0 / Math.Max(1, total);
        for (int i = 0; i < colorHist.Length; i++)
        {
            int c = colorHist[i];
            if (c <= 0) continue;
            double p = c * invTotal;
            entropy -= p * Math.Log2(p);
        }
        float entropyNorm = Math.Clamp((float)(entropy / 6.0), 0f, 1f); // log2(64) = 6

        // C. 7x7 spatial tile local variance (distinguishes clean negative space from busy full-frame detail)
        const int tiles = 7;
        int tileW = Math.Max(1, gw / tiles);
        int tileH = Math.Max(1, gh / tiles);
        int busyTiles = 0;
        int tileTotal = 0;
        double stdSum = 0;
        for (int ty = 0; ty < tiles; ty++)
        {
            int y0 = ty * tileH;
            int y1 = ty == tiles - 1 ? gh : Math.Min(gh, y0 + tileH);
            if (y0 >= y1) continue;
            for (int tx = 0; tx < tiles; tx++)
            {
                int x0 = tx * tileW;
                int x1 = tx == tiles - 1 ? gw : Math.Min(gw, x0 + tileW);
                if (x0 >= x1) continue;

                double s = 0, s2 = 0;
                int n = 0;
                for (int y = y0; y < y1; y++)
                {
                    int row = y * gw;
                    for (int x = x0; x < x1; x++)
                    {
                        float v = luma[row + x];
                        s += v;
                        s2 += v * v;
                        n++;
                    }
                }
                if (n <= 1) continue;
                double mean = s / n;
                double var = Math.Max(0.0, s2 / n - mean * mean);
                double std = Math.Sqrt(var);
                stdSum += std;
                if (std > 0.085) busyTiles++;
                tileTotal++;
            }
        }
        float busyTileFrac = tileTotal > 0 ? (float)busyTiles / tileTotal : 0f;
        float meanTileStd = tileTotal > 0 ? (float)(stdSum / tileTotal) : 0f;
        float spatialNorm = Math.Clamp(busyTileFrac * 0.65f + Math.Clamp(meanTileStd / 0.18f, 0f, 1f) * 0.35f, 0f, 1f);

        return Math.Clamp(0.42f * edgeNorm + 0.30f * entropyNorm + 0.28f * spatialNorm, 0f, 1f);
    }
}
