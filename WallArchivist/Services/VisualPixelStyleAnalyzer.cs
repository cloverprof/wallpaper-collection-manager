using System.Buffers;

namespace WallArchivist.Services;

/// <summary>
/// Deterministic, zero-AI pixel statistics extracted from a decoded BGRA8 frame (< 1.5 ms on 224x224).
/// Produces exact ColorTone (10 categories), Brightness (3), Complexity (3), and compact numeric
/// priors used to calibrate Mood / StyleScale scoring.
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

    internal static VisualPixelAnalysis AnalyzeBgra(ReadOnlySpan<byte> bgra, int width, int height)
    {
        if (width < 4 || height < 4 || bgra.Length < width * height * 4)
        {
            return new VisualPixelAnalysis(
                ["monochrome"], "balanced", "moderate",
                0.5f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0.4f, true);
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
        colorHist.Clear();
        hueWeights.Clear();

        double lumaSum = 0;
        double satSum = 0;
        double chromaSum = 0;
        float minLuma = 1f, maxLuma = 0f;
        int darkCount = 0;
        int brightCount = 0;
        int chromaticCount = 0;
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
                if (y < minLuma) minLuma = y;
                if (y > maxLuma) maxLuma = y;
                if (y < 0.24f) darkCount++;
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

                if (sat >= 0.14f && delta >= 0.086f)
                {
                    chromaticCount++;

                    float hue;
                    if (delta <= 1e-5f) hue = 0f;
                    else if (maxC == r) hue = 60f * (((g - b) / delta) % 6f);
                    else if (maxC == g) hue = 60f * (((b - r) / delta) + 2f);
                    else hue = 60f * (((r - g) / delta) + 4f);
                    if (hue < 0f) hue += 360f;

                    int bin = MapHueToBin(hue, sat, maxC);
                    // Emphasize vivid chromatic areas while retaining rich dark blues/reds.
                    float weight = MathF.Pow(sat, 1.15f) * (0.28f + 0.72f * maxC);
                    hueWeights[bin] += weight;

                    if (sat >= 0.62f && maxC >= 0.45f && (bin is 1 or 5 or 6 or 7))
                        neonCount++;
                }
                else if (y >= 0.80f && sat < 0.15f)
                {
                    brightAchromaticCount++;
                }
            }
        }

        float invTotal = 1f / total;
        float meanLuma = (float)(lumaSum * invTotal);
        float meanSat = (float)(satSum * invTotal);
        float meanChroma = (float)(chromaSum * invTotal);
        float darkFrac = darkCount * invTotal;
        float brightFrac = brightCount * invTotal;
        float chromaticFrac = chromaticCount * invTotal;
        float brightAchromaticFrac = brightAchromaticCount * invTotal;
        float neonRatio = neonCount * invTotal;
        float lumaRange = maxLuma - minLuma;

        // 1. Brightness (3 categories)
        string brightness;
        if (meanLuma < 0.34f || (meanLuma < 0.41f && darkFrac >= 0.50f))
            brightness = "dark";
        else if (meanLuma >= 0.64f || (meanLuma >= 0.57f && brightFrac >= 0.46f))
            brightness = "bright";
        else
            brightness = "balanced";

        // 2. ColorTone (10 categories, up to 2 dominant except monochrome which is exclusive)
        bool isHighKeyIvory = brightAchromaticFrac >= 0.62f && meanLuma >= 0.76f && darkFrac < 0.08f && chromaticFrac < 0.12f;
        bool isMonochrome = !isHighKeyIvory && chromaticFrac < 0.048f && meanChroma < 0.058f;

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
            isMonochrome, isHighKeyIvory, chromaticFrac, brightAchromaticFrac, meanLuma, darkFrac, hueWeights, totalHueWeight);

        // 3. Complexity (3 categories): Sobel edge density + RGB histogram entropy + 7x7 tile variance
        float complexityScore = ComputeComplexityScore(lumaGrid, gw, gh, colorHist, total);
        string complexity = complexityScore < 0.46f
            ? "minimal"
            : complexityScore >= 0.73f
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
        // Pink vs Red separation: sakura/pastel pink sits near 305..348 or light/low-sat red [348..360, 0..14].
        if (hue >= 305f && hue < 348f) return 1; // pink
        if ((hue >= 348f || hue < 15f))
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
        float brightAchromaticFrac,
        float meanLuma,
        float darkFrac,
        ReadOnlySpan<float> hueWeights,
        float totalHueWeight)
    {
        if (isMonochrome) return ["monochrome"];
        if (isHighKeyIvory) return ["ivory"];

        if (totalHueWeight <= 1e-4f)
            return meanLuma >= 0.74f && darkFrac < 0.10f ? ["ivory"] : ["monochrome"];

        int top1 = -1, top2 = -1;
        float w1 = -1f, w2 = -1f;
        for (int i = 0; i < ChromaticBinCount; i++)
        {
            float w = hueWeights[i];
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

        // High-key white/ivory backdrop with clear chromatic accent -> combine ivory + accent.
        if (brightAchromaticFrac >= 0.44f && meanLuma >= 0.68f && darkFrac < 0.14f)
        {
            if (top1 >= 0 && chromaticFrac >= 0.10f)
                return brightAchromaticFrac >= 0.56f
                    ? ["ivory", ChromaticBinIds[top1]]
                    : [ChromaticBinIds[top1], "ivory"];
            return ["ivory"];
        }

        if (top1 < 0) return ["monochrome"];

        // Include a secondary dominant color when genuinely dual-toned (e.g. cyberpunk pink + cyan).
        if (top2 >= 0
            && w2 / totalHueWeight >= 0.24f
            && w2 >= w1 * 0.46f)
        {
            return [ChromaticBinIds[top1], ChromaticBinIds[top2]];
        }

        return [ChromaticBinIds[top1]];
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
