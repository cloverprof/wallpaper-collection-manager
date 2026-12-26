using System.Numerics;

namespace WallArchivist.Services;

internal sealed class WallpaperVisualSignature
{
    internal const int GridSize = 9;
    internal const int LumaSize = 16;
    internal const int HighResSize = 32;
    internal const int ChromaSize = 8;
    internal const int PatchSize = 10;

    public ulong Across { get; }
    public ulong Down { get; }
    public double RawAspect { get; }
    public double ContentAspect { get; }
    public int Red { get; }
    public int Green { get; }
    public int Blue { get; }
    public float MeanCb { get; }
    public float MeanCr { get; }
    public byte[] Luma32 { get; }
    public float[] NormLuma16 { get; }
    public float[] NormPatch10 { get; }
    public sbyte[] Cb16 { get; }
    public sbyte[] Cr16 { get; }
    public float[] Cb8 { get; }
    public float[] Cr8 { get; }
    public float LumaStdDev { get; }
    internal float[] CoarseInnerUnit28 { get; }
    internal bool HasValidCoarseInner { get; }
    internal float[]? ZoomCoarseVectors { get; }
    internal uint ZoomCoarseValidMask { get; }

    public WallpaperVisualSignature(
        ulong across, ulong down, double rawAspect, double contentAspect,
        int red, int green, int blue, float meanCb, float meanCr,
        byte[] luma32, float[] normLuma16, float[] normPatch10,
        sbyte[] cb16, sbyte[] cr16, float[] cb8, float[] cr8, float lumaStdDev)
    {
        Across = across;
        Down = down;
        RawAspect = rawAspect;
        ContentAspect = contentAspect;
        Red = red;
        Green = green;
        Blue = blue;
        MeanCb = meanCb;
        MeanCr = meanCr;
        Luma32 = luma32;
        NormLuma16 = normLuma16;
        NormPatch10 = normPatch10;
        Cb16 = cb16;
        Cr16 = cr16;
        Cb8 = cb8;
        Cr8 = cr8;
        LumaStdDev = lumaStdDev;

        CoarseInnerUnit28 = SimilarWallpaperMatcher.BuildCoarseInnerUnit28(normPatch10, out bool hasValidInner);
        HasValidCoarseInner = hasValidInner;
        uint mask = 0;
        if (lumaStdDev >= 12f)
            ZoomCoarseVectors = SimilarWallpaperMatcher.BuildZoomCoarseVectors(luma32, out mask);
        ZoomCoarseValidMask = mask;
    }
}

internal enum SimilarMatchKind
{
    None = 0,
    FullFrame = 1,
    CroppedOrFramed = 2
}

internal static class SimilarWallpaperMatcher
{
    internal const int SampleSize = 32;

    // Legacy baseline signature (9x9 dHash + global RGB) preserved for offline A/B benchmarking.
    internal sealed record LegacySignature(ulong Across, ulong Down, double Aspect, int Red, int Green, int Blue);

    internal static LegacySignature? CreateLegacySignature(byte[] bgraPixels, int width, int height, double aspect)
    {
        if (width <= 0 || height <= 0 || bgraPixels.Length != width * height * 4) return null;
        const int g = 9;
        const int samples = g * g;
        Span<int> luminance = stackalloc int[samples];
        int red = 0, green = 0, blue = 0, visible = 0;
        int darkest = 255, lightest = 0;
        for (int y = 0; y < g; y++)
        {
            for (int x = 0; x < g; x++)
            {
                SampleBilinearBgra(bgraPixels, width, height, (x + 0.5f) / g, (y + 0.5f) / g,
                    out float rF, out float gF, out float bF, out float aF);
                int alpha = (int)MathF.Round(aF);
                int r = (int)MathF.Round(rF * alpha / 255f);
                int gr = (int)MathF.Round(gF * alpha / 255f);
                int b = (int)MathF.Round(bF * alpha / 255f);
                int light = (r * 3 + gr * 6 + b) / 10;
                int idx = y * g + x;
                luminance[idx] = light;
                darkest = Math.Min(darkest, light);
                lightest = Math.Max(lightest, light);
                red += r;
                green += gr;
                blue += b;
                if (alpha > 32) visible++;
            }
        }
        if (lightest - darkest < 17 || visible < samples / 4) return null;

        ulong across = 0, down = 0;
        for (int y = 0; y < g - 1; y++)
            for (int x = 0; x < g - 1; x++)
            {
                int index = y * g + x;
                int light = luminance[index];
                across = (across << 1) | (light > luminance[index + 1] ? 1UL : 0UL);
                down = (down << 1) | (light > luminance[index + g] ? 1UL : 0UL);
            }
        return new(across, down, aspect, red / samples, green / samples, blue / samples);
    }

    internal static bool IsLegacySimilar(LegacySignature left, LegacySignature right) =>
        Math.Max(left.Aspect, right.Aspect) <= Math.Min(left.Aspect, right.Aspect) * 1.25
        && Math.Abs(left.Red - right.Red) + Math.Abs(left.Green - right.Green) + Math.Abs(left.Blue - right.Blue) <= 72
        && BitOperations.PopCount(left.Across ^ right.Across) + BitOperations.PopCount(left.Down ^ right.Down) <= 13;

    internal static WallpaperVisualSignature? CreateSignature(byte[] bgraPixels, int width, int height, double aspect)
    {
        if (width < 9 || height < 9 || aspect <= 0 || !double.IsFinite(aspect)
            || bgraPixels.Length != width * height * 4)
            return null;

        int totalPixels = width * height;
        Span<float> fullLuma = totalPixels <= 2048 ? stackalloc float[totalPixels] : new float[totalPixels];
        int visible = 0;
        float darkest = 255f, lightest = 0f;
        for (int i = 0; i < totalPixels; i++)
        {
            int o = i * 4;
            float a = bgraPixels[o + 3] / 255f;
            float b = bgraPixels[o] * a;
            float g = bgraPixels[o + 1] * a;
            float r = bgraPixels[o + 2] * a;
            float y = 0.299f * r + 0.587f * g + 0.114f * b;
            fullLuma[i] = y;
            if (y < darkest) darkest = y;
            if (y > lightest) lightest = y;
            if (bgraPixels[o + 3] > 32) visible++;
        }
        if (lightest - darkest < 17f || visible < totalPixels / 4) return null;

        // Auto-trim true solid black/white letterbox or pillarbox bars (up to 25% per side)
        DetectContentBox(fullLuma, width, height, out float ux0, out float uy0, out float ux1, out float uy1);
        float boxW = Math.Max(0.25f, ux1 - ux0);
        float boxH = Math.Max(0.25f, uy1 - uy0);
        double contentAspect = aspect * (boxW / boxH);

        // 1. Sample 32x32 byte luma grid inside active content box (compact 1 KB, sharp crop resampling)
        const int n32 = WallpaperVisualSignature.HighResSize;
        var luma32 = new byte[n32 * n32];
        for (int y = 0; y < n32; y++)
        {
            float v = uy0 + (y + 0.5f) / n32 * boxH;
            for (int x = 0; x < n32; x++)
            {
                float u = ux0 + (x + 0.5f) / n32 * boxW;
                SampleBilinearBgra(bgraPixels, width, height, u, v, out float r, out float g, out float b, out float a);
                float af = a / 255f;
                float luma = (0.299f * r + 0.587f * g + 0.114f * b) * af;
                luma32[y * n32 + x] = (byte)Math.Clamp((int)MathF.Round(luma), 0, 255);
            }
        }

        // 2. Sample 16x16 luma + Cb/Cr inside active content box
        const int n16 = WallpaperVisualSignature.LumaSize;
        var luma16 = new float[n16 * n16];
        var cb16 = new sbyte[n16 * n16];
        var cr16 = new sbyte[n16 * n16];
        double sumR = 0, sumG = 0, sumB = 0;
        for (int y = 0; y < n16; y++)
        {
            float v = uy0 + (y + 0.5f) / n16 * boxH;
            for (int x = 0; x < n16; x++)
            {
                float u = ux0 + (x + 0.5f) / n16 * boxW;
                SampleBilinearBgra(bgraPixels, width, height, u, v, out float r, out float g, out float b, out float a);
                float af = a / 255f;
                r *= af; g *= af; b *= af;
                int idx = y * n16 + x;
                luma16[idx] = 0.299f * r + 0.587f * g + 0.114f * b;
                float cb = -0.168736f * r - 0.331264f * g + 0.5f * b;
                float cr = 0.5f * r - 0.418688f * g - 0.081312f * b;
                cb16[idx] = (sbyte)Math.Clamp((int)MathF.Round(cb), -127, 127);
                cr16[idx] = (sbyte)Math.Clamp((int)MathF.Round(cr), -127, 127);
                sumR += r; sumG += g; sumB += b;
            }
        }
        var normLuma16 = ZNormalize(luma16, out float std16);
        if (std16 < 6f) return null;

        // 3. 10x10 Z-normalized luminance patch for sub-window crop matching
        const int n10 = WallpaperVisualSignature.PatchSize;
        var luma10 = new float[n10 * n10];
        for (int y = 0; y < n10; y++)
            for (int x = 0; x < n10; x++)
                luma10[y * n10 + x] = SampleBilinearByte(luma32, n32, n32, (x + 0.5f) / n10, (y + 0.5f) / n10);
        var normPatch10 = ZNormalize(luma10, out _);

        // 4. 8x8 spatial chroma layout for fast full-frame + crop chroma check
        const int n8 = WallpaperVisualSignature.ChromaSize;
        var cb8 = new float[n8 * n8];
        var cr8 = new float[n8 * n8];
        float sumCb = 0f, sumCr = 0f;
        for (int y = 0; y < n8; y++)
        {
            float v = (y + 0.5f) / n8;
            for (int x = 0; x < n8; x++)
            {
                float u = (x + 0.5f) / n8;
                float cb = SampleBilinearSByte(cb16, n16, n16, u, v);
                float cr = SampleBilinearSByte(cr16, n16, n16, u, v);
                int idx = y * n8 + x;
                cb8[idx] = cb;
                cr8[idx] = cr;
                sumCb += cb;
                sumCr += cr;
            }
        }

        // 5. 9x9 dHash inside active content box
        const int g9 = WallpaperVisualSignature.GridSize;
        Span<float> luma9 = stackalloc float[g9 * g9];
        for (int y = 0; y < g9; y++)
            for (int x = 0; x < g9; x++)
                luma9[y * g9 + x] = SampleBilinearByte(luma32, n32, n32, (x + 0.5f) / g9, (y + 0.5f) / g9);
        ulong across = 0, down = 0;
        for (int y = 0; y < g9 - 1; y++)
            for (int x = 0; x < g9 - 1; x++)
            {
                int idx = y * g9 + x;
                float l = luma9[idx];
                across = (across << 1) | (l > luma9[idx + 1] ? 1UL : 0UL);
                down = (down << 1) | (l > luma9[idx + g9] ? 1UL : 0UL);
            }

        int count16 = n16 * n16;
        return new WallpaperVisualSignature(
            across, down, aspect, contentAspect,
            (int)Math.Round(sumR / count16),
            (int)Math.Round(sumG / count16),
            (int)Math.Round(sumB / count16),
            sumCb / (n8 * n8),
            sumCr / (n8 * n8),
            luma32, normLuma16, normPatch10, cb16, cr16, cb8, cr8, std16);
    }

    internal static bool IsSimilar(WallpaperVisualSignature left, WallpaperVisualSignature right) =>
        ClassifyMatch(left, right) != SimilarMatchKind.None;

    internal static SimilarMatchKind ClassifyMatch(WallpaperVisualSignature left, WallpaperVisualSignature right)
    {
        double aspectRatio = Math.Max(left.ContentAspect, right.ContentAspect) / Math.Min(left.ContentAspect, right.ContentAspect);
        if (aspectRatio > 1.95) return SimilarMatchKind.None;

        int hamming = BitOperations.PopCount(left.Across ^ right.Across)
            + BitOperations.PopCount(left.Down ^ right.Down);

        // Tier 1: Full-frame comparison (exact reuse, re-encoding, brightness/gamma/contrast/tint)
        if (aspectRatio <= 1.38)
        {
            float ncc16 = ComputeDotMean(left.NormLuma16, right.NormLuma16);
            if (ncc16 >= 0.80f || hamming <= 16)
            {
                float chroma8 = ComputeChromaDistance(left.Cb8, left.Cr8, right.Cb8, right.Cr8);
                if (hamming <= 14 && ncc16 >= 0.84f && chroma8 <= 28f)
                    return SimilarMatchKind.FullFrame;
                if (ncc16 >= 0.89f && hamming <= 30 && chroma8 <= 26f)
                    return SimilarMatchKind.FullFrame;
                if (ncc16 >= 0.94f && hamming <= 22 && chroma8 <= 34f)
                    return SimilarMatchKind.FullFrame;
            }
        }

        // Fast global chroma pre-gate before crop/zoom/pan sub-window search
        if (MathF.Abs(left.MeanCb - right.MeanCb) + MathF.Abs(left.MeanCr - right.MeanCr) > 36f)
            return SimilarMatchKind.None;

        // Tier 2: High-res (32x32 -> 10x10 with 5x5 coarse early-reject) crop / zoom / pan sub-window search
        if (MatchesAsCroppedSubwindow(outer: left, inner: right, aspectRatio)
            || MatchesAsCroppedSubwindow(outer: right, inner: left, aspectRatio))
            return SimilarMatchKind.CroppedOrFramed;

        return SimilarMatchKind.None;
    }

    private const int CoarseVectorStride = 28;
    private static readonly (float Rx, float Ry, float Size)[] ZoomWindows = BuildZoomWindowTable();

    private static (float Rx, float Ry, float Size)[] BuildZoomWindowTable()
    {
        float[] scales = [0.84f, 0.78f, 0.70f];
        float[] offsets = [0.5f, 0.0f, 1.0f];
        var list = new (float Rx, float Ry, float Size)[scales.Length * offsets.Length * offsets.Length];
        int k = 0;
        foreach (float s in scales)
        {
            float slack = 1f - s;
            foreach (float fy in offsets)
                foreach (float fx in offsets)
                    list[k++] = (fx * slack, fy * slack, s);
        }
        return list;
    }

    internal static float[] BuildCoarseInnerUnit28(float[] normPatch10, out bool valid)
    {
        const int n10 = WallpaperVisualSignature.PatchSize;
        var vec = new float[CoarseVectorStride];
        float sum = 0f, sq = 0f;
        int k = 0;
        for (int y = 0; y < n10; y += 2)
        {
            for (int x = 0; x < n10; x += 2)
            {
                float iv = normPatch10[y * n10 + x];
                vec[k++] = iv;
                sum += iv;
                sq += iv * iv;
            }
        }
        float iVar = sq - (sum * sum) * 0.04f;
        if (iVar <= 1e-4f)
        {
            valid = false;
            return vec;
        }
        float mean = sum * 0.04f;
        float invNorm = 1f / MathF.Sqrt(iVar);
        for (int i = 0; i < 25; i++)
            vec[i] = (vec[i] - mean) * invNorm;
        valid = true;
        return vec;
    }

    internal static float[] BuildZoomCoarseVectors(byte[] luma32, out uint validMask)
    {
        const int n10 = WallpaperVisualSignature.PatchSize;
        const int n32 = WallpaperVisualSignature.HighResSize;
        var vectors = new float[ZoomWindows.Length * CoarseVectorStride];
        uint mask = 0;
        Span<float> tmp = stackalloc float[25];

        for (int w = 0; w < ZoomWindows.Length; w++)
        {
            var (rx, ry, size) = ZoomWindows[w];
            float sum = 0f, sq = 0f;
            int k = 0;
            for (int y = 0; y < n10; y += 2)
            {
                float v = ry + (y + 0.5f) / n10 * size;
                for (int x = 0; x < n10; x += 2)
                {
                    float u = rx + (x + 0.5f) / n10 * size;
                    float val = SampleBilinearByte(luma32, n32, n32, u, v);
                    tmp[k++] = val;
                    sum += val;
                    sq += val * val;
                }
            }
            float cVar = sq - (sum * sum) * 0.04f;
            if (cVar < 2000f) continue;

            mask |= 1u << w;
            float mean = sum * 0.04f;
            float invNorm = 1f / MathF.Sqrt(cVar);
            int dstBase = w * CoarseVectorStride;
            for (int i = 0; i < 25; i++)
                vectors[dstBase + i] = (tmp[i] - mean) * invNorm;
        }

        validMask = mask;
        return vectors;
    }

    private static bool MatchesAsCroppedSubwindow(WallpaperVisualSignature outer, WallpaperVisualSignature inner, double aspectRatio)
    {
        if (inner.LumaStdDev < 12f || outer.LumaStdDev < 12f || !inner.HasValidCoarseInner) return false;

        Span<float> patchLuma = stackalloc float[WallpaperVisualSignature.PatchSize * WallpaperVisualSignature.PatchSize];
        Span<float> patchNorm = stackalloc float[WallpaperVisualSignature.PatchSize * WallpaperVisualSignature.PatchSize];

        // 1. Aspect-ratio crop windows (e.g. 4:3 cropped from 16:9, or 21:9 cropped from 16:9)
        if (aspectRatio > 1.08)
        {
            if (outer.ContentAspect > inner.ContentAspect)
            {
                float rw = (float)Math.Clamp(inner.ContentAspect / outer.ContentAspect, 0.48, 0.96);
                ReadOnlySpan<float> scales = [1.0f, 0.88f];
                ReadOnlySpan<float> xs = [0.5f, 0.0f, 1.0f, 0.25f, 0.75f];
                foreach (float scale in scales)
                {
                    float w = rw * scale;
                    float h = scale;
                    float maxX = 1f - w;
                    float maxY = 1f - h;
                    foreach (float fx in xs)
                    {
                        if (EvaluatePatch(outer, inner, fx * maxX, 0.5f * maxY, w, h, patchLuma, patchNorm))
                            return true;
                    }
                }
            }
            else
            {
                float rh = (float)Math.Clamp(outer.ContentAspect / inner.ContentAspect, 0.48, 0.96);
                ReadOnlySpan<float> scales = [1.0f, 0.88f];
                ReadOnlySpan<float> ys = [0.5f, 0.0f, 1.0f, 0.25f, 0.75f];
                foreach (float scale in scales)
                {
                    float w = scale;
                    float h = rh * scale;
                    float maxX = 1f - w;
                    float maxY = 1f - h;
                    foreach (float fy in ys)
                    {
                        if (EvaluatePatch(outer, inner, 0.5f * maxX, fy * maxY, w, h, patchLuma, patchNorm))
                            return true;
                    }
                }
            }
        }

        // 2. Same-aspect zoom / pan crops (84%, 78%, 70% across 3x3 offsets) using precomputed SIMD coarse vectors
        if (aspectRatio <= 1.25 && outer.ZoomCoarseVectors is { } coarseVectors && outer.ZoomCoarseValidMask != 0)
        {
            uint validMask = outer.ZoomCoarseValidMask;
            ReadOnlySpan<float> innerUnit = inner.CoarseInnerUnit28;
            for (int w = 0; w < ZoomWindows.Length; w++)
            {
                if (((validMask >> w) & 1u) == 0) continue;
                float coarseNcc = Dot28(coarseVectors.AsSpan(w * CoarseVectorStride, CoarseVectorStride), innerUnit);
                if (coarseNcc < 0.72f) continue;

                var win = ZoomWindows[w];
                if (VerifyPatchFull(outer, inner, win.Rx, win.Ry, win.Size, win.Size, patchLuma, patchNorm))
                    return true;
            }
        }

        return false;
    }

    private static bool EvaluatePatch(
        WallpaperVisualSignature outer, WallpaperVisualSignature inner,
        float rx, float ry, float rw, float rh,
        Span<float> patchLuma, Span<float> patchNorm)
    {
        const int n10 = WallpaperVisualSignature.PatchSize;
        const int n32 = WallpaperVisualSignature.HighResSize;

        // Coarse 5x5 (25-sample) pre-check using precomputed zero-mean unit inner vector
        float cSum = 0f, cSq = 0f, cDot = 0f;
        float[] innerUnit = inner.CoarseInnerUnit28;
        int k = 0;
        for (int y = 0; y < n10; y += 2)
        {
            float v = ry + (y + 0.5f) / n10 * rh;
            for (int x = 0; x < n10; x += 2)
            {
                float u = rx + (x + 0.5f) / n10 * rw;
                float val = SampleBilinearByte(outer.Luma32, n32, n32, u, v);
                cSum += val;
                cSq += val * val;
                cDot += val * innerUnit[k++];
            }
        }
        float cVar = cSq - (cSum * cSum) * 0.04f;
        if (cVar < 2000f) return false;
        float coarseNcc = cDot / MathF.Sqrt(cVar);
        if (coarseNcc < 0.72f) return false;

        return VerifyPatchFull(outer, inner, rx, ry, rw, rh, patchLuma, patchNorm);
    }

    private static bool VerifyPatchFull(
        WallpaperVisualSignature outer, WallpaperVisualSignature inner,
        float rx, float ry, float rw, float rh,
        Span<float> patchLuma, Span<float> patchNorm)
    {
        const int n10 = WallpaperVisualSignature.PatchSize;
        const int n10Sq = n10 * n10;
        const int n32 = WallpaperVisualSignature.HighResSize;
        const int n16 = WallpaperVisualSignature.LumaSize;
        const int n8 = WallpaperVisualSignature.ChromaSize;

        // Full 10x10 verification on candidates passing coarse pre-check
        float mean = 0f;
        for (int y = 0; y < n10; y++)
        {
            float v = ry + (y + 0.5f) / n10 * rh;
            for (int x = 0; x < n10; x++)
            {
                float u = rx + (x + 0.5f) / n10 * rw;
                float val = SampleBilinearByte(outer.Luma32, n32, n32, u, v);
                patchLuma[y * n10 + x] = val;
                mean += val;
            }
        }
        mean /= n10Sq;

        float varSum = 0f;
        for (int i = 0; i < n10Sq; i++)
        {
            float d = patchLuma[i] - mean;
            patchNorm[i] = d;
            varSum += d * d;
        }
        float std = MathF.Sqrt(varSum / n10Sq);
        if (std < 11f) return false;

        float invStd = 1f / std;
        float dot = 0f;
        for (int i = 0; i < n10Sq; i++)
        {
            float zn = patchNorm[i] * invStd;
            patchNorm[i] = zn;
            dot += zn * inner.NormPatch10[i];
        }
        float ncc = dot / n10Sq;
        if (ncc < 0.885f) return false;

        // Gradient sign agreement on 10x10 patch (180 directed neighbor pairs)
        int gradMismatch = 0;
        for (int y = 0; y < n10 - 1; y++)
        {
            for (int x = 0; x < n10 - 1; x++)
            {
                int i = y * n10 + x;
                if ((patchNorm[i] > patchNorm[i + 1]) != (inner.NormPatch10[i] > inner.NormPatch10[i + 1]))
                    gradMismatch++;
                if ((patchNorm[i] > patchNorm[i + n10]) != (inner.NormPatch10[i] > inner.NormPatch10[i + n10]))
                    gradMismatch++;
            }
        }
        // Out of 162 local gradient comparisons: allow up to 34 (~21%) when NCC >= 0.91, or 26 (~16%) when NCC in [0.885, 0.91)
        int maxGrad = ncc >= 0.915f ? 36 : 26;
        if (gradMismatch > maxGrad) return false;

        // Spatial Cb/Cr chroma check on aligned 8x8 sub-window from 16x16 chroma planes
        float chromaSum = 0f;
        for (int y = 0; y < n8; y++)
        {
            float v = ry + (y + 0.5f) / n8 * rh;
            for (int x = 0; x < n8; x++)
            {
                float u = rx + (x + 0.5f) / n8 * rw;
                float cb = SampleBilinearSByte(outer.Cb16, n16, n16, u, v);
                float cr = SampleBilinearSByte(outer.Cr16, n16, n16, u, v);
                int idx = y * n8 + x;
                chromaSum += MathF.Abs(cb - inner.Cb8[idx]) + MathF.Abs(cr - inner.Cr8[idx]);
            }
        }
        float chromaDist = chromaSum / (n8 * n8);
        return chromaDist <= (ncc >= 0.92f ? 26f : 21f);
    }

    private static void DetectContentBox(ReadOnlySpan<float> luma, int width, int height,
        out float ux0, out float uy0, out float ux1, out float uy1)
    {
        int maxTrimY = height / 4;
        int maxTrimX = width / 4;
        int top = 0, bottom = height - 1, left = 0, right = width - 1;

        while (top < maxTrimY && IsSolidRow(luma, width, top)) top++;
        while (bottom > height - 1 - maxTrimY && IsSolidRow(luma, width, bottom)) bottom--;
        while (left < maxTrimX && IsSolidCol(luma, width, height, left)) left++;
        while (right > width - 1 - maxTrimX && IsSolidCol(luma, width, height, right)) right--;

        // Require symmetric-ish bars on opposite sides so real dark sky/ground is never cropped
        if (top == 0 || bottom == height - 1 || Math.Abs(top - (height - 1 - bottom)) > 2)
        {
            top = 0;
            bottom = height - 1;
        }
        if (left == 0 || right == width - 1 || Math.Abs(left - (width - 1 - right)) > 2)
        {
            left = 0;
            right = width - 1;
        }

        ux0 = left / (float)width;
        ux1 = (right + 1) / (float)width;
        uy0 = top / (float)height;
        uy1 = (bottom + 1) / (float)height;
    }

    private static bool IsSolidRow(ReadOnlySpan<float> luma, int width, int y)
    {
        float min = 255f, max = 0f, sum = 0f;
        int rowStart = y * width;
        for (int x = 0; x < width; x++)
        {
            float v = luma[rowStart + x];
            if (v < min) min = v;
            if (v > max) max = v;
            sum += v;
        }
        float mean = sum / width;
        return (max - min) <= 5f && (mean <= 8f || mean >= 248f);
    }

    private static bool IsSolidCol(ReadOnlySpan<float> luma, int width, int height, int x)
    {
        float min = 255f, max = 0f, sum = 0f;
        for (int y = 0; y < height; y++)
        {
            float v = luma[y * width + x];
            if (v < min) min = v;
            if (v > max) max = v;
            sum += v;
        }
        float mean = sum / height;
        return (max - min) <= 5f && (mean <= 8f || mean >= 248f);
    }

    private static float[] ZNormalize(float[] values, out float stdDev)
    {
        int n = values.Length;
        float mean = 0f;
        for (int i = 0; i < n; i++) mean += values[i];
        mean /= n;
        var norm = new float[n];
        float varSum = 0f;
        for (int i = 0; i < n; i++)
        {
            float d = values[i] - mean;
            norm[i] = d;
            varSum += d * d;
        }
        stdDev = MathF.Sqrt(varSum / n);
        if (stdDev > 1e-4f)
        {
            float inv = 1f / stdDev;
            for (int i = 0; i < n; i++) norm[i] *= inv;
        }
        return norm;
    }

    private static float Dot28(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        int i = 0;
        float sum = 0f;
        if (Vector.IsHardwareAccelerated)
        {
            int stride = Vector<float>.Count;
            var acc = Vector<float>.Zero;
            for (; i <= CoarseVectorStride - stride; i += stride)
                acc += new Vector<float>(a.Slice(i, stride)) * new Vector<float>(b.Slice(i, stride));
            sum = Vector.Dot(acc, Vector<float>.One);
        }
        for (; i < 25; i++)
            sum += a[i] * b[i];
        return sum;
    }

    private static float ComputeDotMean(float[] a, float[] b)
    {
        int len = a.Length;
        int i = 0;
        float sum = 0f;
        if (Vector.IsHardwareAccelerated)
        {
            int stride = Vector<float>.Count;
            var acc = Vector<float>.Zero;
            for (; i <= len - stride; i += stride)
                acc += new Vector<float>(a, i) * new Vector<float>(b, i);
            sum = Vector.Dot(acc, Vector<float>.One);
        }
        for (; i < len; i++) sum += a[i] * b[i];
        return sum / len;
    }

    private static float ComputeChromaDistance(float[] cbA, float[] crA, float[] cbB, float[] crB)
    {
        float sum = 0f;
        for (int i = 0; i < cbA.Length; i++)
            sum += MathF.Abs(cbA[i] - cbB[i]) + MathF.Abs(crA[i] - crB[i]);
        return sum / cbA.Length;
    }

    private static float SampleBilinearByte(byte[] plane, int w, int h, float u, float v)
    {
        float fx = Math.Clamp(u * w - 0.5f, 0f, w - 1.0001f);
        float fy = Math.Clamp(v * h - 0.5f, 0f, h - 1.0001f);
        int x0 = (int)fx, y0 = (int)fy;
        int x1 = Math.Min(x0 + 1, w - 1), y1 = Math.Min(y0 + 1, h - 1);
        float tx = fx - x0, ty = fy - y0;
        float top = plane[y0 * w + x0] * (1f - tx) + plane[y0 * w + x1] * tx;
        float bot = plane[y1 * w + x0] * (1f - tx) + plane[y1 * w + x1] * tx;
        return top * (1f - ty) + bot * ty;
    }

    private static float SampleBilinearSByte(sbyte[] plane, int w, int h, float u, float v)
    {
        float fx = Math.Clamp(u * w - 0.5f, 0f, w - 1.0001f);
        float fy = Math.Clamp(v * h - 0.5f, 0f, h - 1.0001f);
        int x0 = (int)fx, y0 = (int)fy;
        int x1 = Math.Min(x0 + 1, w - 1), y1 = Math.Min(y0 + 1, h - 1);
        float tx = fx - x0, ty = fy - y0;
        float top = plane[y0 * w + x0] * (1f - tx) + plane[y0 * w + x1] * tx;
        float bot = plane[y1 * w + x0] * (1f - tx) + plane[y1 * w + x1] * tx;
        return top * (1f - ty) + bot * ty;
    }

    private static void SampleBilinearBgra(byte[] bgra, int w, int h, float u, float v,
        out float r, out float g, out float b, out float a)
    {
        float fx = Math.Clamp(u * w - 0.5f, 0f, w - 1.0001f);
        float fy = Math.Clamp(v * h - 0.5f, 0f, h - 1.0001f);
        int x0 = (int)fx, y0 = (int)fy;
        int x1 = Math.Min(x0 + 1, w - 1), y1 = Math.Min(y0 + 1, h - 1);
        float tx = fx - x0, ty = fy - y0;
        float w00 = (1f - tx) * (1f - ty);
        float w10 = tx * (1f - ty);
        float w01 = (1f - tx) * ty;
        float w11 = tx * ty;
        int i00 = (y0 * w + x0) * 4;
        int i10 = (y0 * w + x1) * 4;
        int i01 = (y1 * w + x0) * 4;
        int i11 = (y1 * w + x1) * 4;
        b = bgra[i00] * w00 + bgra[i10] * w10 + bgra[i01] * w01 + bgra[i11] * w11;
        g = bgra[i00 + 1] * w00 + bgra[i10 + 1] * w10 + bgra[i01 + 1] * w01 + bgra[i11 + 1] * w11;
        r = bgra[i00 + 2] * w00 + bgra[i10 + 2] * w10 + bgra[i01 + 2] * w01 + bgra[i11 + 2] * w11;
        a = bgra[i00 + 3] * w00 + bgra[i10 + 3] * w10 + bgra[i01 + 3] * w01 + bgra[i11 + 3] * w11;
    }
}
