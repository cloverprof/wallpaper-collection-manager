using System.Runtime.InteropServices;

namespace WallArchivist.Services;

/// <summary>Normalized rectangle in [0, 1] image coordinates.</summary>
internal readonly record struct CoverRegionRect(float X, float Y, float Width, float Height)
{
    public static readonly CoverRegionRect Full = new(0f, 0f, 1f, 1f);
    public static readonly CoverRegionRect Empty = new(0f, 0f, 0f, 0f);

    public bool IsEmpty => Width <= 0f || Height <= 0f;
    public float Right => X + Width;
    public float Bottom => Y + Height;
    public float Area => MathF.Max(0f, Width) * MathF.Max(0f, Height);

    public CoverRegionRect Clamp01()
    {
        float x0 = Math.Clamp(X, 0f, 1f);
        float y0 = Math.Clamp(Y, 0f, 1f);
        float x1 = Math.Clamp(X + Width, x0, 1f);
        float y1 = Math.Clamp(Y + Height, y0, 1f);
        return new CoverRegionRect(x0, y0, x1 - x0, y1 - y0);
    }

    public CoverRegionRect MapFromContentToOriginal(CoverRegionRect contentBox) =>
        new CoverRegionRect(
            contentBox.X + X * contentBox.Width,
            contentBox.Y + Y * contentBox.Height,
            Width * contentBox.Width,
            Height * contentBox.Height).Clamp01();

    public NormalizedRect ToNormalizedRect() => new(X, Y, Width, Height);
}

internal enum CoverMatchKind { None, InsufficientTexture, FullOverlap, PartialOverlap, RejectedLowStructure }

/// <summary>
/// Detailed geometric and structural cover comparison result produced by <see cref="BilibiliCoverMatcher"/>.
/// VisualScore reflects artwork similarity only (independent of creator, title, ID, subs, or file size).
/// </summary>
internal readonly record struct CoverMatchEvidence(
    float VisualScore,
    float LumaCorrelation,
    float GradientAgreement,
    float ChromaAgreement,
    float SpatialSupport,
    float SourceCoverage,
    float CandidateCoverage,
    CoverRegionRect SourceRegion,
    CoverRegionRect CandidateRegion,
    CoverMatchKind Kind,
    float? SemanticSimilarity)
{
    public float RawLumaCorrelation { get; init; }
    public float RobustLumaCorrelation { get; init; }
    public int ValidBlockCount { get; init; }
    public int ValidQuadrantCount { get; init; }
    public bool IsHighConfidenceEligible { get; init; }
    public string? GuardReason { get; init; }
    public bool IsAnimatedPreview { get; init; }
}

internal readonly record struct CoverFeatureCacheKey(
    ulong WorkshopId,
    long UpdatedUnix,
    int FeatureVersion = BilibiliCoverFeatures.CurrentFeatureVersion)
{
    public string ToCacheString() => $"ws:{WorkshopId}:{UpdatedUnix}:v{FeatureVersion}";
}

/// <summary>
/// Compact 8-bit multi-scale image feature profile (strictly &lt;= 20 KiB per cover).
/// Stores 96px luma, 48px/24px luma pyramids, half-resolution Cb/Cr chroma, and an optional
/// half-resolution alpha mask only when transparent pixels exist.
/// </summary>
internal sealed class CoverFeatureProfile
{
    public int FeatureVersion { get; init; }
    public int RawWidth { get; init; }
    public int RawHeight { get; init; }
    public CoverRegionRect ContentBox { get; init; }
    public float ContentAspect { get; init; }
    public bool TrimmedLetterbox { get; init; }
    public int W0 { get; init; }
    public int H0 { get; init; }
    public byte[] Luma0 { get; init; } = [];
    public int W1 { get; init; }
    public int H1 { get; init; }
    public byte[] Luma1 { get; init; } = [];
    public int W2 { get; init; }
    public int H2 { get; init; }
    public byte[] Luma2 { get; init; } = [];
    public int CW { get; init; }
    public int CH { get; init; }
    public byte[] Cb { get; init; } = [];
    public byte[] Cr { get; init; } = [];
    public byte[]? AlphaHalf { get; init; }
    public float LumaMean { get; init; }
    public float LumaStd { get; init; }
    public float GradientRms { get; init; }
    public float OpaqueFraction { get; init; }
    public bool IsLowTexture { get; init; }
    public bool IsAnimatedPreview { get; internal set; }

    public int EstimatedByteSize =>
        256 + Luma0.Length + Luma1.Length + Luma2.Length + Cb.Length + Cr.Length + (AlphaHalf?.Length ?? 0);
}

/// <summary>Thread-safe byte- and entry-bounded LRU cache (default 10 MiB / 512 entries).</summary>
internal sealed class BilibiliCoverFeatureCache
{
    public const int DefaultMaxBytes = 10 * 1024 * 1024;
    public const int DefaultMaxEntries = 512;

    private sealed class Entry
    {
        public required string Key { get; init; }
        public required CoverFeatureProfile Profile { get; set; }
        public int ByteSize { get; set; }
    }

    private readonly object _sync = new();
    private readonly Dictionary<string, LinkedListNode<Entry>> _map = new(StringComparer.Ordinal);
    private readonly LinkedList<Entry> _lru = new();
    private long _totalBytes;

    public int MaxBytes { get; }
    public int MaxEntries { get; }

    public BilibiliCoverFeatureCache(int maxBytes = DefaultMaxBytes, int maxEntries = DefaultMaxEntries)
    {
        MaxBytes = Math.Max(1, maxBytes);
        MaxEntries = Math.Max(1, maxEntries);
    }

    public int Count { get { lock (_sync) return _map.Count; } }
    public long TotalBytes { get { lock (_sync) return _totalBytes; } }

    public bool TryGet(CoverFeatureCacheKey key, out CoverFeatureProfile? profile) =>
        TryGet(key.ToCacheString(), out profile);

    public bool TryGet(string key, out CoverFeatureProfile? profile)
    {
        profile = null;
        if (string.IsNullOrWhiteSpace(key)) return false;
        lock (_sync)
        {
            if (!_map.TryGetValue(key, out var node)) return false;
            if (!ReferenceEquals(_lru.First, node)) { _lru.Remove(node); _lru.AddFirst(node); }
            profile = node.Value.Profile;
            return true;
        }
    }

    public void Set(CoverFeatureCacheKey key, CoverFeatureProfile? profile) =>
        Set(key.ToCacheString(), profile);

    public void Set(string key, CoverFeatureProfile? profile)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        lock (_sync)
        {
            if (profile is null || profile.EstimatedByteSize <= 0 || profile.EstimatedByteSize > MaxBytes)
            {
                RemoveCore(key);
                return;
            }
            int size = profile.EstimatedByteSize;
            if (_map.TryGetValue(key, out var existing))
            {
                _totalBytes = _totalBytes - existing.Value.ByteSize + size;
                existing.Value.Profile = profile;
                existing.Value.ByteSize = size;
                if (!ReferenceEquals(_lru.First, existing)) { _lru.Remove(existing); _lru.AddFirst(existing); }
            }
            else
            {
                _map[key] = _lru.AddFirst(new Entry { Key = key, Profile = profile, ByteSize = size });
                _totalBytes += size;
            }
            while ((_map.Count > MaxEntries || _totalBytes > MaxBytes) && _lru.Last is { } tail)
            {
                _lru.RemoveLast();
                _map.Remove(tail.Value.Key);
                _totalBytes -= tail.Value.ByteSize;
            }
        }
    }

    public void Clear()
    {
        lock (_sync) { _map.Clear(); _lru.Clear(); _totalBytes = 0; }
    }

    private void RemoveCore(string key)
    {
        if (_map.Remove(key, out var existing)) { _totalBytes -= existing.Value.ByteSize; _lru.Remove(existing); }
    }
}

/// <summary>
/// Stage A preprocessing: EXIF orientation &amp; GIF non-blank frame decode via built-in WIC,
/// safe encoding-border trimming (preserving white-background illustrations), transparency
/// masking, and 8-bit 96/48/24px luma + 48px Cb/Cr feature pyramid extraction.
/// </summary>
internal static class BilibiliCoverFeatures
{
    internal const int CurrentFeatureVersion = 2;
    internal const int MaxFeatureDim = 96;
    internal const int MaxBytesPerProfile = 20 * 1024;
    internal const int DecodeMaxDimension = 384;
    internal const int MaxEncodedImageBytes = 64 * 1024 * 1024;
    internal const float LowTextureLumaStdThreshold = 6.0f;
    internal const float LowTextureGradRmsThreshold = 3.0f;

    private const float MaxBorderTrimFraction = 0.25f;
    private const float BlackBarMeanMax = 12f;
    private const float WhiteBarMeanMin = 243f;
    private const float BarStdDevMax = 5f;
    private const byte AlphaOpaqueThreshold = 250;
    private const byte AlphaValidSampleMin = 16;

    internal static CoverFeatureProfile? Extract(ReadOnlySpan<byte> bgra, int width, int height)
    {
        if (width < 12 || height < 12 || (long)width * height * 4 <= 0 || bgra.Length < (long)width * height * 4)
            return null;

        var contentBox = DetectEncodingBorders(bgra, width, height, out bool trimmed);
        int cropX0 = Math.Clamp((int)MathF.Floor(contentBox.X * width), 0, width - 2);
        int cropY0 = Math.Clamp((int)MathF.Floor(contentBox.Y * height), 0, height - 2);
        int cropX1 = Math.Clamp((int)MathF.Ceiling(contentBox.Right * width), cropX0 + 2, width);
        int cropY1 = Math.Clamp((int)MathF.Ceiling(contentBox.Bottom * height), cropY0 + 2, height);
        int cropW = cropX1 - cropX0, cropH = cropY1 - cropY0;

        float contentAspect = cropW / (float)cropH;
        int w0 = cropW >= cropH ? Math.Min(MaxFeatureDim, cropW) : Math.Max(8, (int)MathF.Round(Math.Min(MaxFeatureDim, cropH) * contentAspect));
        int h0 = cropW >= cropH ? Math.Max(8, (int)MathF.Round(Math.Min(MaxFeatureDim, cropW) / contentAspect)) : Math.Min(MaxFeatureDim, cropH);
        w0 = Math.Clamp(w0, 8, MaxFeatureDim); h0 = Math.Clamp(h0, 8, MaxFeatureDim);
        int cw = Math.Max(4, (w0 + 1) / 2), ch = Math.Max(4, (h0 + 1) / 2);
        int w2 = Math.Max(2, (cw + 1) / 2), h2 = Math.Max(2, (ch + 1) / 2);

        var luma0 = new byte[w0 * h0];
        var cb = new byte[cw * ch];
        var cr = new byte[cw * ch];
        bool hasTransparency = false;
        double lumaSum = 0, lumaSq = 0, alphaTotal = 0;

        for (int y = 0; y < h0; y++)
            for (int x = 0; x < w0; x++)
            {
                bool hitAlpha = SampleAreaCell(bgra, width, cropX0, cropY0, cropX1, cropY1, cropW, cropH, x, y, w0, h0, out float r, out float g, out float b, out float cellA);
                hasTransparency |= hitAlpha;
                int idx = y * w0 + x;
                if (cellA > 1e-4f)
                {
                    float l = 0.299f * r + 0.587f * g + 0.114f * b;
                    luma0[idx] = (byte)Math.Clamp((int)MathF.Round(l), 0, 255);
                    lumaSum += l * cellA; lumaSq += l * l * cellA; alphaTotal += cellA;
                }
            }

        byte[]? alphaHalf = hasTransparency ? new byte[cw * ch] : null;
        for (int y = 0; y < ch; y++)
            for (int x = 0; x < cw; x++)
            {
                SampleAreaCell(bgra, width, cropX0, cropY0, cropX1, cropY1, cropW, cropH, x, y, cw, ch, out float r, out float g, out float b, out float cellA);
                int idx = y * cw + x;
                if (cellA > 1e-4f)
                {
                    cb[idx] = (byte)Math.Clamp((int)MathF.Round(-0.168736f * r - 0.331264f * g + 0.5f * b + 128f), 0, 255);
                    cr[idx] = (byte)Math.Clamp((int)MathF.Round(0.5f * r - 0.418688f * g - 0.081312f * b + 128f), 0, 255);
                    if (alphaHalf is not null) alphaHalf[idx] = (byte)Math.Clamp((int)MathF.Round(cellA * 255f), 0, 255);
                }
                else { cb[idx] = 128; cr[idx] = 128; }
            }

        var luma1 = Downsample2x(luma0, w0, h0, cw, ch, alphaHalf, cw, ch);
        var luma2 = Downsample2x(luma1, cw, ch, w2, h2, alphaHalf, cw, ch);
        float opaqueFraction = (float)(alphaTotal / (w0 * h0));
        float lumaMean = alphaTotal > 1e-3 ? (float)(lumaSum / alphaTotal) : 0f;
        float lumaStd = alphaTotal > 1e-3 ? (float)Math.Sqrt(Math.Max(0, lumaSq / alphaTotal - lumaMean * lumaMean)) : 0f;
        float gradRms = ComputeLumaGradientRms(luma1, cw, ch, alphaHalf, cw, ch);

        return new CoverFeatureProfile
        {
            FeatureVersion = CurrentFeatureVersion, RawWidth = width, RawHeight = height,
            ContentBox = contentBox, ContentAspect = contentAspect, TrimmedLetterbox = trimmed,
            W0 = w0, H0 = h0, Luma0 = luma0, W1 = cw, H1 = ch, Luma1 = luma1,
            W2 = w2, H2 = h2, Luma2 = luma2, CW = cw, CH = ch, Cb = cb, Cr = cr,
            AlphaHalf = alphaHalf, LumaMean = lumaMean, LumaStd = lumaStd,
            GradientRms = gradRms, OpaqueFraction = opaqueFraction,
            IsLowTexture = opaqueFraction < 0.20f || lumaStd < LowTextureLumaStdThreshold || gradRms < LowTextureGradRmsThreshold
        };
    }

    private static bool SampleAreaCell(
        ReadOnlySpan<byte> bgra, int width, int cx0, int cy0, int cx1, int cy1, int cw, int ch,
        int x, int y, int dstW, int dstH, out float r, out float g, out float b, out float cellAlpha)
    {
        int iy0 = Math.Clamp((int)MathF.Floor(cy0 + (y * ch) / (float)dstH), cy0, cy1 - 1);
        int iy1 = Math.Clamp((int)MathF.Ceiling(cy0 + ((y + 1) * ch) / (float)dstH), iy0 + 1, cy1);
        int ix0 = Math.Clamp((int)MathF.Floor(cx0 + (x * cw) / (float)dstW), cx0, cx1 - 1);
        int ix1 = Math.Clamp((int)MathF.Ceiling(cx0 + ((x + 1) * cw) / (float)dstW), ix0 + 1, cx1);
        int stepY = Math.Max(1, (iy1 - iy0) / 4), stepX = Math.Max(1, (ix1 - ix0) / 4);
        float sr = 0f, sg = 0f, sb = 0f, sa = 0f;
        int samples = 0; bool sawAlpha = false;
        for (int sy = iy0; sy < iy1; sy += stepY)
        {
            int row = sy * width;
            for (int sx = ix0; sx < ix1; sx += stepX)
            {
                int o = (row + sx) * 4;
                byte aByte = bgra[o + 3];
                if (aByte < AlphaOpaqueThreshold) sawAlpha = true;
                float af = aByte * (1f / 255f);
                sb += bgra[o] * af; sg += bgra[o + 1] * af; sr += bgra[o + 2] * af; sa += af;
                samples++;
            }
        }
        if (samples > 0 && sa > 1e-4f) { r = sr / sa; g = sg / sa; b = sb / sa; cellAlpha = sa / samples; }
        else { r = g = b = cellAlpha = 0f; }
        return sawAlpha;
    }

    internal static CoverFeatureProfile? ExtractFromImageBytes(byte[] encodedBytes)
    {
        if (encodedBytes is not { Length: > 0 and <= MaxEncodedImageBytes }
            || !TryDecodeImageBytesWic(encodedBytes, DecodeMaxDimension, out byte[]? bgra, out int w, out int h, out bool isAnimated)
            || bgra is null)
        {
            return null;
        }

        var profile = Extract(bgra, w, h);
        if (profile is not null)
            profile.IsAnimatedPreview = isAnimated;
        return profile;
    }

    /// <summary>
    /// Detects contiguous symmetric encoding letterbox/pillarbox borders (up to 25% per edge).
    /// Bright borders require a sharp boundary step so white-background illustrations remain intact.
    /// </summary>
    internal static CoverRegionRect DetectEncodingBorders(ReadOnlySpan<byte> bgra, int width, int height, out bool trimmed)
    {
        trimmed = false;
        int maxTrimY = (int)(height * MaxBorderTrimFraction), maxTrimX = (int)(width * MaxBorderTrimFraction);
        int top = 0, bottom = height - 1, left = 0, right = width - 1;

        bool topWhite = false, botWhite = false;
        while (top < maxTrimY && IsSolidBorderLine(bgra, width, true, top, 0, width - 1, out bool w))
        { if (top == 0) topWhite = w; else if (w != topWhite) break; top++; }
        while (bottom > height - 1 - maxTrimY && IsSolidBorderLine(bgra, width, true, bottom, 0, width - 1, out bool w))
        { if (bottom == height - 1) botWhite = w; else if (w != botWhite) break; bottom--; }

        int botCount = (height - 1) - bottom;
        if (!(top > 0 && botCount > 0 && topWhite == botWhite
            && Math.Abs(top - botCount) <= Math.Max(4, height / 25)
            && HasBorderTransition(bgra, width, true, top - 1, top, 0, width - 1, topWhite)
            && HasBorderTransition(bgra, width, true, bottom + 1, bottom, 0, width - 1, botWhite)))
        { top = 0; bottom = height - 1; }

        bool leftWhite = false, rightWhite = false;
        while (left < maxTrimX && IsSolidBorderLine(bgra, width, false, left, top, bottom, out bool w))
        { if (left == 0) leftWhite = w; else if (w != leftWhite) break; left++; }
        while (right > width - 1 - maxTrimX && IsSolidBorderLine(bgra, width, false, right, top, bottom, out bool w))
        { if (right == width - 1) rightWhite = w; else if (w != rightWhite) break; right--; }

        int rightCount = (width - 1) - right;
        if (!(left > 0 && rightCount > 0 && leftWhite == rightWhite
            && Math.Abs(left - rightCount) <= Math.Max(4, width / 25)
            && HasBorderTransition(bgra, width, false, left - 1, left, top, bottom, leftWhite)
            && HasBorderTransition(bgra, width, false, right + 1, right, top, bottom, rightWhite)))
        { left = 0; right = width - 1; }

        int remW = right - left + 1, remH = bottom - top + 1;
        if (remW < Math.Max(12, width / 2) || remH < Math.Max(12, height / 2)) return CoverRegionRect.Full;
        trimmed = left > 0 || top > 0 || right < width - 1 || bottom < height - 1;
        return trimmed
            ? new CoverRegionRect(left / (float)width, top / (float)height, remW / (float)width, remH / (float)height).Clamp01()
            : CoverRegionRect.Full;
    }

    private static bool IsSolidBorderLine(ReadOnlySpan<byte> bgra, int width, bool isRow, int fixedCoord, int start, int end, out bool isWhite)
    {
        int step = Math.Max(1, (end - start + 1) / 64), count = 0;
        double sum = 0, sumSq = 0;
        for (int p = start; p <= end; p += step)
        {
            int o = (isRow ? fixedCoord * width + p : p * width + fixedCoord) * 4;
            if (bgra[o + 3] < AlphaValidSampleMin) continue;
            float l = 0.114f * bgra[o] + 0.587f * bgra[o + 1] + 0.299f * bgra[o + 2];
            sum += l; sumSq += l * l; count++;
        }
        if (count == 0) { isWhite = false; return false; }
        double mean = sum / count, std = Math.Sqrt(Math.Max(0, sumSq / count - mean * mean));
        isWhite = mean >= WhiteBarMeanMin;
        return std <= BarStdDevMax && (mean <= BlackBarMeanMax || isWhite);
    }

    private static bool HasBorderTransition(ReadOnlySpan<byte> bgra, int width, bool isRow, int barCoord, int innerCoord, int start, int end, bool isWhiteBar)
    {
        int step = Math.Max(1, (end - start + 1) / 64), count = 0, strongEdges = 0;
        double sumAbsDiff = 0, innerSum = 0, innerSq = 0;
        for (int p = start; p <= end; p += step)
        {
            int bo = (isRow ? barCoord * width + p : p * width + barCoord) * 4;
            int io = (isRow ? innerCoord * width + p : p * width + innerCoord) * 4;
            if (bgra[bo + 3] < AlphaValidSampleMin || bgra[io + 3] < AlphaValidSampleMin) continue;
            float bl = 0.114f * bgra[bo] + 0.587f * bgra[bo + 1] + 0.299f * bgra[bo + 2];
            float il = 0.114f * bgra[io] + 0.587f * bgra[io + 1] + 0.299f * bgra[io + 2];
            float diff = MathF.Abs(il - bl);
            sumAbsDiff += diff; innerSum += il; innerSq += il * il;
            if (diff >= (isWhiteBar ? 18f : 12f)) strongEdges++;
            count++;
        }
        if (count == 0) return false;
        double innerMean = innerSum / count, innerStd = Math.Sqrt(Math.Max(0, innerSq / count - innerMean * innerMean));
        return isWhiteBar
            ? (strongEdges / (double)count) >= 0.70 && (sumAbsDiff / count) >= 20.0
            : (strongEdges / (double)count) >= 0.25 || (sumAbsDiff / count) >= 10.0 || innerStd >= 8.0;
    }

    private static byte[] Downsample2x(byte[] src, int sw, int sh, int dw, int dh, byte[]? alphaHalf, int aw, int ah)
    {
        var dst = new byte[dw * dh];
        for (int y = 0; y < dh; y++)
        {
            int sy0 = Math.Min(y * 2, sh - 1), sy1 = Math.Min(sy0 + 1, sh - 1);
            for (int x = 0; x < dw; x++)
            {
                int sx0 = Math.Min(x * 2, sw - 1), sx1 = Math.Min(sx0 + 1, sw - 1);
                if (alphaHalf is null)
                    dst[y * dw + x] = (byte)((src[sy0 * sw + sx0] + src[sy0 * sw + sx1] + src[sy1 * sw + sx0] + src[sy1 * sw + sx1] + 2) >> 2);
                else
                {
                    float wSum = 0f, vSum = 0f;
                    Span<int> ys = [sy0, sy1], xs = [sx0, sx1];
                    for (int iy = 0; iy < 2; iy++)
                    {
                        int ay = Math.Clamp((ys[iy] * ah) / sh, 0, ah - 1);
                        for (int ix = 0; ix < 2; ix++)
                        {
                            float w = alphaHalf[ay * aw + Math.Clamp((xs[ix] * aw) / sw, 0, aw - 1)] * (1f / 255f);
                            vSum += src[ys[iy] * sw + xs[ix]] * w; wSum += w;
                        }
                    }
                    dst[y * dw + x] = wSum > 1e-4f ? (byte)Math.Clamp((int)MathF.Round(vSum / wSum), 0, 255) : (byte)0;
                }
            }
        }
        return dst;
    }

    private static float ComputeLumaGradientRms(byte[] luma, int w, int h, byte[]? alpha, int aw, int ah)
    {
        if (w < 3 || h < 3) return 0f;
        double sumSq = 0, wSum = 0;
        for (int y = 1; y < h - 1; y++)
            for (int x = 1; x < w - 1; x++)
            {
                float wt = alpha is not null ? alpha[Math.Clamp((y * ah) / h, 0, ah - 1) * aw + Math.Clamp((x * aw) / w, 0, aw - 1)] * (1f / 255f) : 1f;
                if (wt < 0.5f) continue;
                float gx = (luma[y * w + x + 1] - luma[y * w + x - 1]) * 0.5f;
                float gy = (luma[(y + 1) * w + x] - luma[(y - 1) * w + x]) * 0.5f;
                sumSq += (gx * gx + gy * gy) * wt; wSum += wt;
            }
        return wSum > 0 ? (float)Math.Sqrt(sumSq / wSum) : 0f;
    }

    // ─── Pure-.NET WIC COM Decoder (zero WinRT, zero AsRandomAccessStream, zero external packages) ───

    internal static bool TryDecodeImageBytesWic(byte[] encodedBytes, int maxDimension, out byte[]? bgraPixels, out int width, out int height) =>
        TryDecodeImageBytesWic(encodedBytes, maxDimension, out bgraPixels, out width, out height, out _);

    internal static bool TryDecodeImageBytesWic(byte[] encodedBytes, int maxDimension, out byte[]? bgraPixels, out int width, out int height, out bool isAnimated)
    {
        bgraPixels = null; width = 0; height = 0; isAnimated = false;
        if (encodedBytes is not { Length: > 0 and <= MaxEncodedImageBytes }) return false;
        object? factoryObj = null; IWICStream? wicStream = null; IWICBitmapDecoder? decoder = null; GCHandle pin = default;
        try
        {
            if (Type.GetTypeFromCLSID(WicNative.ClsidWicImagingFactory) is not { } factoryType) return false;
            factoryObj = Activator.CreateInstance(factoryType);
            if (factoryObj is not IWICImagingFactory factory) return false;
            if (factory.CreateStream(out wicStream) != 0 || wicStream is null) return false;
            pin = GCHandle.Alloc(encodedBytes, GCHandleType.Pinned);
            if (wicStream.InitializeFromMemory(pin.AddrOfPinnedObject(), (uint)encodedBytes.Length) != 0) return false;
            if (factory.CreateDecoderFromStream(wicStream, IntPtr.Zero, 1, out decoder) != 0 || decoder is null) return false;
            if (decoder.GetFrameCount(out uint frameCount) != 0 || frameCount == 0) return false;
            isAnimated = frameCount > 1;

            uint[] frames = frameCount > 1 ? [0, 1, frameCount / 8, frameCount / 4, frameCount / 2, frameCount - 1] : [0];
            uint containerW = 0, containerH = 0, prev = uint.MaxValue;
            byte[]? first = null; int firstW = 0, firstH = 0;
            foreach (uint fi in frames)
            {
                if (fi == prev || fi >= frameCount) continue;
                prev = fi;
                if (!TryDecodeWicFrame(factory, decoder, fi, maxDimension, ref containerW, ref containerH, out byte[]? fb, out int fw, out int fh) || fb is null) continue;
                if (first is null) { first = fb; firstW = fw; firstH = fh; }
                if (frameCount == 1 || HasMeaningfulFrameContent(fb, fw, fh)) { bgraPixels = fb; width = fw; height = fh; return true; }
            }
            if (first is not null) { bgraPixels = first; width = firstW; height = firstH; return true; }
            return false;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or ArgumentException or NotSupportedException) { return false; }
        finally { ReleaseCom(decoder); ReleaseCom(wicStream); ReleaseCom(factoryObj); if (pin.IsAllocated) pin.Free(); }
    }

    private static bool TryDecodeWicFrame(
        IWICImagingFactory factory, IWICBitmapDecoder decoder, uint frameIndex, int maxDimension,
        ref uint containerW, ref uint containerH, out byte[]? bgra, out int outW, out int outH)
    {
        bgra = null; outW = 0; outH = 0;
        IWICBitmapFrameDecode? frame = null; IWICFormatConverter? converter = null;
        IWICBitmapScaler? scaler = null; IWICBitmapFlipRotator? rotator = null; IWICMetadataQueryReader? metadata = null;
        try
        {
            if (decoder.GetFrame(frameIndex, out frame) != 0 || frame is null) return false;
            if (frame.GetSize(out uint fw, out uint fh) != 0 || fw == 0 || fh == 0) return false;
            if (frameIndex == 0) { containerW = fw; containerH = fh; }
            else if (containerW > 0 && (fw != containerW || fh != containerH)) return false;

            uint orientation = frame.GetMetadataQueryReader(out metadata) == 0 && metadata is not null ? ReadExifOrientation(metadata) : 1u;
            uint targetW = fw, targetH = fh, maxDim = (uint)Math.Clamp(maxDimension, 32, 4096);
            IWICBitmapSource current = frame;
            if (fw > maxDim || fh > maxDim)
            {
                double scale = maxDim / (double)Math.Max(fw, fh);
                targetW = Math.Max(1u, (uint)Math.Round(fw * scale)); targetH = Math.Max(1u, (uint)Math.Round(fh * scale));
                if (factory.CreateBitmapScaler(out scaler) == 0 && scaler is not null && scaler.Initialize(current, targetW, targetH, 3) == 0)
                    current = scaler;
            }
            uint opt = orientation switch { 2 => 8u, 3 => 2u, 4 => 16u, 5 => 9u, 6 => 1u, 7 => 11u, 8 => 3u, _ => 0u };
            if (opt != 0 && factory.CreateBitmapFlipRotator(out rotator) == 0 && rotator is not null && rotator.Initialize(current, opt) == 0)
            {
                current = rotator;
                if (current.GetSize(out uint rw, out uint rh) == 0 && rw > 0 && rh > 0) { targetW = rw; targetH = rh; }
            }
            if (factory.CreateFormatConverter(out converter) != 0 || converter is null) return false;
            Guid dstFmt = WicNative.GuidWicPixelFormat32bppBgra;
            if (converter.Initialize(current, in dstFmt, 0, IntPtr.Zero, 0.0, 0) != 0) return false;
            if (converter.GetSize(out uint cw, out uint ch) == 0 && cw > 0 && ch > 0) { targetW = cw; targetH = ch; }
            if (targetW > 4096 || targetH > 4096) return false;

            uint stride = targetW * 4, bufSize = stride * targetH;
            var pixels = new byte[bufSize];
            var pxPin = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            try { if (converter.CopyPixels(IntPtr.Zero, stride, bufSize, pxPin.AddrOfPinnedObject()) != 0) return false; }
            finally { pxPin.Free(); }
            bgra = pixels; outW = (int)targetW; outH = (int)targetH; return true;
        }
        finally { ReleaseCom(metadata); ReleaseCom(converter); ReleaseCom(rotator); ReleaseCom(scaler); ReleaseCom(frame); }
    }

    private static uint ReadExifOrientation(IWICMetadataQueryReader metadata) =>
        (TryReadUInt16Metadata(metadata, "System.Photo.Orientation", out ushort o) && o is >= 1 and <= 8) ? o
        : (TryReadUInt16Metadata(metadata, "/app1/ifd/{ushort=274}", out ushort j) && j is >= 1 and <= 8) ? j : 1u;

    private static bool TryReadUInt16Metadata(IWICMetadataQueryReader metadata, string query, out ushort value)
    {
        value = 1; var pv = default(PropVariant);
        try { if (metadata.GetMetadataByName(query, ref pv) != 0 || (pv.vt != 18 && pv.vt != 2)) return false; value = pv.uiVal; return true; }
        catch (COMException) { return false; }
        finally { _ = WicNative.PropVariantClear(ref pv); }
    }

    private static bool HasMeaningfulFrameContent(byte[] bgra, int w, int h)
    {
        int step = Math.Max(1, (w * h) / 512), valid = 0, total = 0; double sum = 0, sumSq = 0;
        for (int i = 0; i < w * h; i += step)
        {
            int o = i * 4; total++;
            if (bgra[o + 3] < AlphaValidSampleMin) continue;
            float l = 0.114f * bgra[o] + 0.587f * bgra[o + 1] + 0.299f * bgra[o + 2];
            sum += l; sumSq += l * l; valid++;
        }
        if (total == 0 || valid * 5 < total) return false;
        double mean = sum / valid;
        return Math.Sqrt(Math.Max(0, sumSq / valid - mean * mean)) >= 4.0;
    }

    private static void ReleaseCom(object? obj) { if (obj is not null && Marshal.IsComObject(obj)) Marshal.ReleaseComObject(obj); }

    private static class WicNative
    {
        public static readonly Guid ClsidWicImagingFactory = new("cacaf262-9370-4615-a13b-9f5539da4c0a");
        public static readonly Guid GuidWicPixelFormat32bppBgra = new("6fddc324-4e03-4bfe-b185-3d77768dc90f");
        [DllImport("ole32.dll")] public static extern int PropVariantClear(ref PropVariant pvar);
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant { [FieldOffset(0)] public ushort vt; [FieldOffset(8)] public ushort uiVal; }

    [ComImport, Guid("ec5ec8a9-c395-4314-9c77-54d7a935ff70"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICImagingFactory
    {
        [PreserveSig] int CreateDecoderFromFilename([MarshalAs(UnmanagedType.LPWStr)] string f, IntPtr v, uint a, uint m, out IntPtr d);
        [PreserveSig] int CreateDecoderFromStream([MarshalAs(UnmanagedType.Interface)] object s, IntPtr v, uint m, out IWICBitmapDecoder d);
        [PreserveSig] int CreateDecoderFromFileHandle(IntPtr h, IntPtr v, uint m, out IntPtr d);
        [PreserveSig] int CreateComponentInfo(in Guid c, out IntPtr i);
        [PreserveSig] int CreateDecoder(in Guid g, IntPtr v, out IntPtr d);
        [PreserveSig] int CreateEncoder(in Guid g, IntPtr v, out IntPtr e);
        [PreserveSig] int CreatePalette(out IntPtr p);
        [PreserveSig] int CreateFormatConverter(out IWICFormatConverter c);
        [PreserveSig] int CreateBitmapScaler(out IWICBitmapScaler s);
        [PreserveSig] int CreateBitmapClipper(out IntPtr c);
        [PreserveSig] int CreateBitmapFlipRotator(out IWICBitmapFlipRotator r);
        [PreserveSig] int CreateStream(out IWICStream s);
    }

    [ComImport, Guid("135ff860-22b7-4ddf-b0f6-218f4f299a43"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICStream
    {
        [PreserveSig] int Read(IntPtr p, uint c, out uint r); [PreserveSig] int Write(IntPtr p, uint c, out uint w);
        [PreserveSig] int Seek(long m, uint o, out ulong p); [PreserveSig] int SetSize(ulong s);
        [PreserveSig] int CopyTo(IntPtr s, ulong c, out ulong r, out ulong w); [PreserveSig] int Commit(uint f);
        [PreserveSig] int Revert(); [PreserveSig] int LockRegion(ulong o, ulong c, uint t);
        [PreserveSig] int UnlockRegion(ulong o, ulong c, uint t); [PreserveSig] int Stat(IntPtr s, uint f);
        [PreserveSig] int Clone(out IntPtr s); [PreserveSig] int InitializeFromIStream(IntPtr s);
        [PreserveSig] int InitializeFromFilename([MarshalAs(UnmanagedType.LPWStr)] string f, uint a);
        [PreserveSig] int InitializeFromMemory(IntPtr pbBuffer, uint cbBufferSize);
    }

    [ComImport, Guid("9edde9e7-8dee-47ea-99df-e6faf2ed44bf"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapDecoder
    {
        [PreserveSig] int QueryCapability(IntPtr s, out uint c); [PreserveSig] int Initialize(IntPtr s, uint o);
        [PreserveSig] int GetContainerFormat(out Guid g); [PreserveSig] int GetDecoderInfo(out IntPtr i);
        [PreserveSig] int CopyPalette(IntPtr p); [PreserveSig] int GetMetadataQueryReader(out IWICMetadataQueryReader r);
        [PreserveSig] int GetPreview(out IntPtr s); [PreserveSig] int GetColorContexts(uint c, IntPtr cc, out uint a);
        [PreserveSig] int GetThumbnail(out IntPtr t); [PreserveSig] int GetFrameCount(out uint count);
        [PreserveSig] int GetFrame(uint index, out IWICBitmapFrameDecode frame);
    }

    [ComImport, Guid("00000120-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapSource
    {
        [PreserveSig] int GetSize(out uint w, out uint h); [PreserveSig] int GetPixelFormat(out Guid f);
        [PreserveSig] int GetResolution(out double dx, out double dy); [PreserveSig] int CopyPalette(IntPtr p);
        [PreserveSig] int CopyPixels(IntPtr prc, uint cbStride, uint cbBufferSize, IntPtr pbBuffer);
    }

    [ComImport, Guid("3b16811b-6a43-4ec9-a813-3d930c13b940"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapFrameDecode : IWICBitmapSource
    {
        [PreserveSig] new int GetSize(out uint w, out uint h); [PreserveSig] new int GetPixelFormat(out Guid f);
        [PreserveSig] new int GetResolution(out double dx, out double dy); [PreserveSig] new int CopyPalette(IntPtr p);
        [PreserveSig] new int CopyPixels(IntPtr prc, uint cbStride, uint cbBufferSize, IntPtr pbBuffer);
        [PreserveSig] int GetMetadataQueryReader(out IWICMetadataQueryReader r);
    }

    [ComImport, Guid("00000301-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICFormatConverter : IWICBitmapSource
    {
        [PreserveSig] new int GetSize(out uint w, out uint h); [PreserveSig] new int GetPixelFormat(out Guid f);
        [PreserveSig] new int GetResolution(out double dx, out double dy); [PreserveSig] new int CopyPalette(IntPtr p);
        [PreserveSig] new int CopyPixels(IntPtr prc, uint cbStride, uint cbBufferSize, IntPtr pbBuffer);
        [PreserveSig] int Initialize([MarshalAs(UnmanagedType.Interface)] IWICBitmapSource s, in Guid dst, uint d, IntPtr p, double a, uint pt);
    }

    [ComImport, Guid("00000302-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapScaler : IWICBitmapSource
    {
        [PreserveSig] new int GetSize(out uint w, out uint h); [PreserveSig] new int GetPixelFormat(out Guid f);
        [PreserveSig] new int GetResolution(out double dx, out double dy); [PreserveSig] new int CopyPalette(IntPtr p);
        [PreserveSig] new int CopyPixels(IntPtr prc, uint cbStride, uint cbBufferSize, IntPtr pbBuffer);
        [PreserveSig] int Initialize([MarshalAs(UnmanagedType.Interface)] IWICBitmapSource s, uint w, uint h, uint m);
    }

    [ComImport, Guid("5009834f-2d6a-41ce-9e1b-17c5aff7a782"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapFlipRotator : IWICBitmapSource
    {
        [PreserveSig] new int GetSize(out uint w, out uint h); [PreserveSig] new int GetPixelFormat(out Guid f);
        [PreserveSig] new int GetResolution(out double dx, out double dy); [PreserveSig] new int CopyPalette(IntPtr p);
        [PreserveSig] new int CopyPixels(IntPtr prc, uint cbStride, uint cbBufferSize, IntPtr pbBuffer);
        [PreserveSig] int Initialize([MarshalAs(UnmanagedType.Interface)] IWICBitmapSource s, uint o);
    }

    [ComImport, Guid("30989668-e1c9-4597-b395-458eedb808df"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICMetadataQueryReader
    {
        [PreserveSig] int GetContainerFormat(out Guid f);
        [PreserveSig] int GetLocation(uint c, [MarshalAs(UnmanagedType.LPWStr)] string n, out uint a);
        [PreserveSig] int GetMetadataByName([MarshalAs(UnmanagedType.LPWStr)] string n, ref PropVariant pv);
    }
}
