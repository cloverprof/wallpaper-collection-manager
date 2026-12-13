using System.Globalization;

namespace WallArchivist.Services;

internal readonly record struct PixelRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool IsEmpty => Width <= 0 || Height <= 0;

    public PixelRect ClampTo(int imageWidth, int imageHeight)
    {
        int x0 = Math.Clamp(X, 0, Math.Max(0, imageWidth));
        int y0 = Math.Clamp(Y, 0, Math.Max(0, imageHeight));
        int x1 = Math.Clamp(X + Width, x0, Math.Max(0, imageWidth));
        int y1 = Math.Clamp(Y + Height, y0, Math.Max(0, imageHeight));
        return new(x0, y0, x1 - x0, y1 - y0);
    }
}

internal sealed record DetectedScreenshotCard(
    int Index,
    int RowIndex,
    int ColumnIndex,
    PixelRect CoverRect,
    PixelRect TitleRect,
    bool IsTruncated,
    bool IsSingleImageFallback);

internal sealed record ScreenshotCardDetectionResult(
    IReadOnlyList<DetectedScreenshotCard> Cards,
    bool IsDarkBackground,
    byte BackgroundR,
    byte BackgroundG,
    byte BackgroundB,
    int EstimatedColumns);

internal static class ScreenshotCardDetector
{
    private readonly record struct RawBox(int X0, int Y0, int X1, int Y1)
    {
        public int Width => X1 - X0;
        public int Height => Y1 - Y0;
        public double Aspect => Height > 0 ? Width / (double)Height : 0;
    }

    public static ScreenshotCardDetectionResult Detect(byte[] bgraPixels, int width, int height)
    {
        if (width < 32 || height < 32 || bgraPixels.Length < width * height * 4)
            return new([], false, 255, 255, 255, 0);

        EstimateBackgroundColor(bgraPixels, width, height, out byte bgR, out byte bgG, out byte bgB);
        float bgLuma = 0.299f * bgR + 0.587f * bgG + 0.114f * bgB;
        bool isDark = bgLuma < 128f;

        // Downscale to a consistent working grid (stride 1 or 2) so morphological sizes are scale-invariant
        int step = width > 1400 ? 2 : 1;
        int gw = width / step;
        int gh = height / step;
        if (gw < 24 || gh < 24)
        {
            step = 1;
            gw = width;
            gh = height;
        }

        // 1. Build foreground/textured mask on the working grid
        var mask = BuildForegroundMask(bgraPixels, width, height, gw, gh, step, bgR, bgG, bgB);

        // 2. Small closing bridges tiny 1-2px dark spots inside a cover without bridging card gutters,
        //    then rectangular opening erases text lines, badges, nav buttons, pills & icons.
        //    Scale openH from gh (not gw!) so wide/compact screenshots (e.g. 1024x512) never over-erode covers.
        int closeR = 1;
        int openW = Math.Clamp((int)Math.Round(gw * 0.024), 12, 28);
        int openH = Math.Clamp((int)Math.Round(gh * 0.026), 9, 20);
        if (gh < 260) openH = Math.Min(openH, Math.Max(7, gh / 8));
        if (gw < 320) openW = Math.Min(openW, Math.Max(10, gw / 8));

        var closed = MorphCloseRect(mask, gw, gh, closeR, closeR);
        var opened = MorphOpenRect(closed, gw, gh, openW, openH);

        // 3. Connected components on opened mask -> candidate media rectangles
        var rawBoxes = ExtractComponentBoxes(opened, gw, gh, step, width, height);

        // 4. Filter plausible cover shapes (allow wide multi-card merged strips to pass into SplitOversizedMergedBoxes first!)
        int minCoverW = Math.Max(64, Math.Min(120, width / 12));
        int minCoverH = Math.Max(36, Math.Min(72, height / 14));
        var preSplit = new List<RawBox>();
        foreach (var box in rawBoxes)
        {
            bool touchesBottom = box.Y1 >= height - 14;
            int effectiveMinH = touchesBottom ? Math.Max(24, minCoverH / 2) : minCoverH;
            if (box.Width < minCoverW || box.Height < effectiveMinH) continue;
            // Reject full-width navigation bars or giant containers covering almost the whole screenshot unless single-card
            if (box.Width > width * 0.94 && box.Height < height * 0.14) continue;
            if (box.Aspect < 0.65) continue;
            var refined = RefineBoxEdges(box, bgraPixels, width, height, bgR, bgG, bgB);
            if (refined.Width >= minCoverW && refined.Height >= effectiveMinH && refined.Aspect >= 0.65)
                preSplit.Add(refined);
        }

        // 5. Split any merged multi-card horizontal strips (common on compressed/narrow-gutter screenshots)
        var splitBoxes = SplitOversizedMergedBoxes(preSplit, bgraPixels, width, height, bgR, bgG, bgB);
        var candidates = new List<RawBox>();
        foreach (var box in splitBoxes)
        {
            bool touchesBottom = box.Y1 >= height - 14;
            int effectiveMinH = touchesBottom ? Math.Max(24, minCoverH / 2) : minCoverH;
            double maxAspect = touchesBottom ? 6.0 : 2.9;
            if (box.Width >= minCoverW && box.Height >= effectiveMinH && box.Aspect >= 0.65 && box.Aspect <= maxAspect)
                candidates.Add(box);
        }
        candidates = FilterConsistentCardSet(candidates, width, height);

        if (candidates.Count == 0
            || (candidates.Count == 1 && !HasUniformPageMargins(bgraPixels, width, height, bgR, bgG, bgB)
                && candidates[0].Width >= width * 0.55 && candidates[0].Height >= height * 0.65))
        {
            // Fallback: check if the entire image is a single cropped cover (with or without title underneath)
            var single = TryDetectSingleCardFallback(bgraPixels, width, height, bgR, bgG, bgB);
            if (single is not null)
                return new([single], isDark, bgR, bgG, bgB, 1);
            if (candidates.Count == 0)
                return new([], isDark, bgR, bgG, bgB, 0);
        }

        // 6. Group into rows in natural reading order (top-to-bottom, left-to-right)
        int medH = Median(candidates.Select(c => c.Height).ToArray());
        int medW = Median(candidates.Select(c => c.Width).ToArray());
        var rows = GroupIntoRows(candidates, medH);

        // Align boxes within each row and column if a dark vignette caused slight edge erosion
        AlignGridGeometry(rows, medW, medH, width, height);

        // 7. Compute title regions strictly beneath each card cover
        var cards = new List<DetectedScreenshotCard>();
        int globalIndex = 0;
        int maxCols = 0;
        for (int r = 0; r < rows.Count; r++)
        {
            var row = rows[r];
            row.Sort((a, b) => a.X0.CompareTo(b.X0));
            maxCols = Math.Max(maxCols, row.Count);

            int nextRowTop = r + 1 < rows.Count
                ? rows[r + 1].Min(b => b.Y0)
                : height;

            for (int c = 0; c < row.Count; c++)
            {
                var box = row[c];
                var coverRect = new PixelRect(box.X0, box.Y0, box.Width, box.Height).ClampTo(width, height);

                int availableBelow = Math.Max(0, nextRowTop - coverRect.Bottom);
                bool bottomEdgeTruncated = coverRect.Bottom >= height - 10
                    || (candidates.Count >= 2 && coverRect.Height < medH * 0.72 && coverRect.Bottom >= height - 24)
                    || (r == rows.Count - 1 && availableBelow < Math.Max(22, (int)(medH * 0.14)));

                // Horizontal bounds clamped midway to neighbors so adjacent card titles never bleed in
                int leftPad = 6;
                int rightPad = 6;
                int titleX0 = Math.Max(0, coverRect.X - leftPad);
                int titleX1 = Math.Min(width, coverRect.Right + rightPad);
                if (c > 0)
                {
                    int prevRight = row[c - 1].X1;
                    int mid = (prevRight + coverRect.X) / 2;
                    titleX0 = Math.Max(titleX0, mid);
                }
                if (c + 1 < row.Count)
                {
                    int nextLeft = row[c + 1].X0;
                    int mid = (coverRect.Right + nextLeft) / 2;
                    titleX1 = Math.Min(titleX1, mid);
                }

                // Vertical title strip: start right below cover, stop before next row (or cap at 0.56 * cover height)
                int titleY0 = Math.Min(height, coverRect.Bottom + 2);
                int maxTitleH = Math.Clamp((int)Math.Round(Math.Max(coverRect.Height, medH) * 0.56), 54, 150);
                int titleY1 = Math.Min(height, Math.Min(nextRowTop - 4, titleY0 + maxTitleH));
                var titleRect = titleY1 > titleY0 + 12
                    ? new PixelRect(titleX0, titleY0, Math.Max(0, titleX1 - titleX0), titleY1 - titleY0).ClampTo(width, height)
                    : new PixelRect(0, 0, 0, 0);

                bool isSingleCoverOnly = candidates.Count == 1 && coverRect.Width >= width * 0.82 && titleRect.IsEmpty;
                cards.Add(new DetectedScreenshotCard(
                    globalIndex++,
                    r,
                    c,
                    coverRect,
                    titleRect,
                    bottomEdgeTruncated && !isSingleCoverOnly,
                    IsSingleImageFallback: isSingleCoverOnly));
            }
        }

        return new(cards, isDark, bgR, bgG, bgB, maxCols);
    }

    /// <summary>
    /// Crops a BGRA32 sub-rectangle from a source buffer.
    /// </summary>
    public static byte[] CropBgra(byte[] srcBgra, int srcWidth, int srcHeight, PixelRect rect)
    {
        var clamped = rect.ClampTo(srcWidth, srcHeight);
        if (clamped.IsEmpty) return [];
        var dst = new byte[clamped.Width * clamped.Height * 4];
        int rowBytes = clamped.Width * 4;
        for (int y = 0; y < clamped.Height; y++)
        {
            int srcOffset = ((clamped.Y + y) * srcWidth + clamped.X) * 4;
            Buffer.BlockCopy(srcBgra, srcOffset, dst, y * rowBytes, rowBytes);
        }
        return dst;
    }

    /// <summary>
    /// Crops, optionally separates out a dimmer bottom metadata/UP-author row, upscales, and
    /// normalizes contrast (inverting dark mode to black-on-white) for crisp local Windows OCR.
    /// </summary>
    public static byte[] PrepareTitleStripForOcr(
        byte[] srcBgra,
        int srcWidth,
        int srcHeight,
        PixelRect titleRect,
        bool isDarkBackground,
        int scale,
        out int outWidth,
        out int outHeight,
        out int effectiveTitleHeight)
    {
        var clamped = titleRect.ClampTo(srcWidth, srcHeight);
        if (clamped.IsEmpty)
        {
            outWidth = 0;
            outHeight = 0;
            effectiveTitleHeight = 0;
            return [];
        }

        // Trim bottom metadata (UP author + date + trash icon) using horizontal bright-text row bands.
        int trimmedH = TrimMetadataFooterRows(srcBgra, srcWidth, clamped, isDarkBackground);
        effectiveTitleHeight = trimmedH;
        var effectiveRect = new PixelRect(clamped.X, clamped.Y, clamped.Width, trimmedH);

        int safeScale = Math.Clamp(scale, 1, 4);
        int pad = 10;
        int innerW = effectiveRect.Width * safeScale;
        int innerH = effectiveRect.Height * safeScale;
        outWidth = innerW + pad * 2;
        outHeight = innerH + pad * 2;

        // First compute contrast percentiles on the cropped title strip so text becomes crisp black on white
        var lumaSrc = new float[effectiveRect.Width * effectiveRect.Height];
        float minL = 255f, maxL = 0f;
        for (int y = 0; y < effectiveRect.Height; y++)
        {
            int rowStart = ((effectiveRect.Y + y) * srcWidth + effectiveRect.X) * 4;
            for (int x = 0; x < effectiveRect.Width; x++)
            {
                int o = rowStart + x * 4;
                float l = 0.114f * srcBgra[o] + 0.587f * srcBgra[o + 1] + 0.299f * srcBgra[o + 2];
                if (isDarkBackground) l = 255f - l;
                lumaSrc[y * effectiveRect.Width + x] = l;
                if (l < minL) minL = l;
                if (l > maxL) maxL = l;
            }
        }

        // White background fill
        var dst = new byte[outWidth * outHeight * 4];
        Array.Fill(dst, (byte)255);

        float span = Math.Max(32f, maxL - minL);
        int sw = effectiveRect.Width;
        int sh = effectiveRect.Height;
        for (int dy = 0; dy < innerH; dy++)
        {
            float fy = (dy + 0.5f) / safeScale - 0.5f;
            float cy = Math.Clamp(fy, 0f, sh - 1.0001f);
            int y0 = (int)cy;
            int y1 = Math.Min(y0 + 1, sh - 1);
            float ty = cy - y0;

            int dstRow = (dy + pad) * outWidth;
            for (int dx = 0; dx < innerW; dx++)
            {
                float fx = (dx + 0.5f) / safeScale - 0.5f;
                float cx = Math.Clamp(fx, 0f, sw - 1.0001f);
                int x0 = (int)cx;
                int x1 = Math.Min(x0 + 1, sw - 1);
                float tx = cx - x0;

                float top = lumaSrc[y0 * sw + x0] * (1f - tx) + lumaSrc[y0 * sw + x1] * tx;
                float bot = lumaSrc[y1 * sw + x0] * (1f - tx) + lumaSrc[y1 * sw + x1] * tx;
                float val = top * (1f - ty) + bot * ty;

                // Gentle contrast stretch toward white bg (255) and dark ink (0) without harsh binarization
                float stretched = Math.Clamp((val - minL) / span * 255f, 0f, 255f);
                // Mild gamma pull to darken mid-gray anti-aliased strokes slightly
                float normalized = stretched / 255f;
                byte gray = (byte)Math.Clamp((int)MathF.Round(MathF.Pow(normalized, 1.25f) * 255f), 0, 255);

                int o = (dstRow + dx + pad) * 4;
                dst[o] = gray;
                dst[o + 1] = gray;
                dst[o + 2] = gray;
                dst[o + 3] = 255;
            }
        }
        return dst;
    }

    private static int TrimMetadataFooterRows(byte[] bgra, int srcWidth, PixelRect rect, bool isDark)
    {
        if (rect.Height < 42) return rect.Height;

        // Measure per-row peak text contrast and active pixel count across the left 85% (ignoring right-aligned trash icons)
        int checkW = Math.Max(16, (int)(rect.Width * 0.88));
        var rowPeak = new float[rect.Height];
        var rowActive = new int[rect.Height];
        float bgRef = isDark ? 26f : 242f;

        // Estimate local strip background luma from the median of top/bottom border pixels
        var samples = new List<float>(rect.Width);
        for (int x = 0; x < rect.Width; x += 3)
        {
            int o = (rect.Y * srcWidth + rect.X + x) * 4;
            samples.Add(0.114f * bgra[o] + 0.587f * bgra[o + 1] + 0.299f * bgra[o + 2]);
        }
        if (samples.Count > 0)
        {
            samples.Sort();
            bgRef = samples[samples.Count / 2];
        }

        for (int y = 0; y < rect.Height; y++)
        {
            int rowStart = ((rect.Y + y) * srcWidth + rect.X) * 4;
            float peak = 0f;
            int active = 0;
            for (int x = 0; x < checkW; x++)
            {
                int o = rowStart + x * 4;
                float l = 0.114f * bgra[o] + 0.587f * bgra[o + 1] + 0.299f * bgra[o + 2];
                float diff = isDark ? (l - bgRef) : (bgRef - l);
                if (diff > peak) peak = diff;
                if (diff > 34f) active++;
            }
            rowPeak[y] = peak;
            rowActive[y] = active;
        }

        // Segment into horizontal text bands (allow narrow 1-2 char wrapped lines like "纸" or "分享")
        var bands = new List<(int Start, int End, float PeakContrast)>();
        int yCur = 0;
        while (yCur < rect.Height)
        {
            while (yCur < rect.Height && rowActive[yCur] < 2) yCur++;
            if (yCur >= rect.Height) break;
            int start = yCur;
            float maxP = 0f;
            while (yCur < rect.Height && rowActive[yCur] >= 1)
            {
                if (rowPeak[yCur] > maxP) maxP = rowPeak[yCur];
                yCur++;
            }
            int end = yCur;
            if (end - start >= 6)
                bands.Add((start, end, maxP));
        }

        if (bands.Count < 2) return rect.Height;

        float titleContrast = bands[0].PeakContrast;
        int firstBandH = bands[0].End - bands[0].Start;

        // Keep up to 2 title bands; cut off any band that is significantly dimmer (UP author metadata)
        // OR separated by a larger gap than normal 2-line title spacing.
        int keepEnd = bands[0].End;
        for (int i = 1; i < bands.Count; i++)
        {
            int gap = bands[i].Start - bands[i - 1].End;
            bool muchDimmer = bands[i].PeakContrast < titleContrast * 0.62f;
            bool largeGap = gap > Math.Max(14, (int)(firstBandH * 0.95));
            if (i >= 2 || muchDimmer || largeGap)
            {
                keepEnd = Math.Min(rect.Height, bands[i - 1].End + Math.Min(6, Math.Max(2, gap / 2)));
                return Math.Clamp(keepEnd, 20, rect.Height);
            }
            keepEnd = bands[i].End;
        }

        return Math.Clamp(keepEnd + 6, 20, rect.Height);
    }

    private static void EstimateBackgroundColor(byte[] bgra, int width, int height, out byte bgR, out byte bgG, out byte bgB)
    {
        // 3D quantized histogram (16 bins per channel -> 4096 bins) sampled across image + borders
        var hist = new int[4096];
        var sumR = new long[4096];
        var sumG = new long[4096];
        var sumB = new long[4096];

        int stepX = Math.Max(1, width / 180);
        int stepY = Math.Max(1, height / 140);
        for (int y = 0; y < height; y += stepY)
        {
            int row = y * width;
            for (int x = 0; x < width; x += stepX)
            {
                int o = (row + x) * 4;
                byte b = bgra[o], g = bgra[o + 1], r = bgra[o + 2];
                // Weight border pixels slightly higher since margins always show page background
                int weight = (x < width / 12 || x > width * 11 / 12 || y < height / 12 || y > height * 11 / 12) ? 3 : 1;
                int bin = ((r >> 4) << 8) | ((g >> 4) << 4) | (b >> 4);
                hist[bin] += weight;
                sumR[bin] += (long)r * weight;
                sumG[bin] += (long)g * weight;
                sumB[bin] += (long)b * weight;
            }
        }

        int bestBin = 0;
        for (int i = 1; i < hist.Length; i++)
        {
            if (hist[i] > hist[bestBin]) bestBin = i;
        }

        if (hist[bestBin] == 0)
        {
            bgR = bgG = bgB = 255;
            return;
        }
        bgR = (byte)(sumR[bestBin] / hist[bestBin]);
        bgG = (byte)(sumG[bestBin] / hist[bestBin]);
        bgB = (byte)(sumB[bestBin] / hist[bestBin]);
    }

    private static bool[] BuildForegroundMask(
        byte[] bgra, int width, int height, int gw, int gh, int step, byte bgR, byte bgG, byte bgB)
    {
        var mask = new bool[gw * gh];
        for (int gy = 0; gy < gh; gy++)
        {
            int y = gy * step;
            int yNext = Math.Min(height - 1, y + step);
            int row = y * width;
            int rowNext = yNext * width;
            int gRow = gy * gw;
            for (int gx = 0; gx < gw; gx++)
            {
                int x = gx * step;
                int xNext = Math.Min(width - 1, x + step);
                int o = (row + x) * 4;
                int b = bgra[o], g = bgra[o + 1], r = bgra[o + 2];

                int colorDiff = Math.Max(Math.Abs(r - bgR), Math.Max(Math.Abs(g - bgG), Math.Abs(b - bgB)));
                if (colorDiff >= 15)
                {
                    mask[gRow + gx] = true;
                    continue;
                }

                // Also catch dark/textured pixels inside dark covers that happen to pass near bg color
                int oR = (row + xNext) * 4;
                int oD = (rowNext + x) * 4;
                int grad = Math.Abs(r - bgra[oR + 2]) + Math.Abs(g - bgra[oR + 1]) + Math.Abs(b - bgra[oR])
                         + Math.Abs(r - bgra[oD + 2]) + Math.Abs(g - bgra[oD + 1]) + Math.Abs(b - bgra[oD]);
                if (grad >= 26)
                    mask[gRow + gx] = true;
            }
        }
        return mask;
    }

    private static bool[] MorphCloseRect(bool[] src, int w, int h, int rx, int ry) =>
        ErodeRect(DilateRect(src, w, h, rx, ry), w, h, rx, ry);

    private static bool[] MorphOpenRect(bool[] src, int w, int h, int rx, int ry)
    {
        var eroded = ErodeRect(src, w, h, rx, ry, allowInteriorGap: true);
        var dilated = DilateRect(eroded, w, h, rx, ry);
        // Intersect with pre-opening mask (geodesic reconstruction) so dilation NEVER bridges background gutters between adjacent cards!
        for (int i = 0; i < dilated.Length; i++)
            dilated[i] = dilated[i] && src[i];
        return dilated;
    }

    private static bool[] DilateRect(bool[] src, int w, int h, int rx, int ry)
    {
        var tmp = new bool[w * h];
        var dst = new bool[w * h];
        // Horizontal pass via prefix sum
        var pref = new int[w + 1];
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            pref[0] = 0;
            for (int x = 0; x < w; x++) pref[x + 1] = pref[x] + (src[row + x] ? 1 : 0);
            for (int x = 0; x < w; x++)
            {
                int l = Math.Max(0, x - rx);
                int r = Math.Min(w - 1, x + rx);
                tmp[row + x] = pref[r + 1] - pref[l] > 0;
            }
        }
        // Vertical pass
        var vPref = new int[h + 1];
        for (int x = 0; x < w; x++)
        {
            vPref[0] = 0;
            for (int y = 0; y < h; y++) vPref[y + 1] = vPref[y] + (tmp[y * w + x] ? 1 : 0);
            for (int y = 0; y < h; y++)
            {
                int t = Math.Max(0, y - ry);
                int b = Math.Min(h - 1, y + ry);
                dst[y * w + x] = vPref[b + 1] - vPref[t] > 0;
            }
        }
        return dst;
    }

    private static bool[] ErodeRect(bool[] src, int w, int h, int rx, int ry, bool allowInteriorGap = false)
    {
        var tmp = new bool[w * h];
        var dst = new bool[w * h];
        // Horizontal pass
        var pref = new int[w + 1];
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            pref[0] = 0;
            for (int x = 0; x < w; x++) pref[x + 1] = pref[x] + (src[row + x] ? 1 : 0);
            for (int x = 0; x < w; x++)
            {
                if (!src[row + x]) continue;
                int l = Math.Max(0, x - rx);
                int r = Math.Min(w - 1, x + rx);
                int expected = r - l + 1;
                int required = allowInteriorGap && expected > 8 ? (int)Math.Ceiling(expected * 0.90) : expected;
                tmp[row + x] = pref[r + 1] - pref[l] >= required;
            }
        }
        // Vertical pass
        var vPref = new int[h + 1];
        for (int x = 0; x < w; x++)
        {
            vPref[0] = 0;
            for (int y = 0; y < h; y++) vPref[y + 1] = vPref[y] + (tmp[y * w + x] ? 1 : 0);
            for (int y = 0; y < h; y++)
            {
                if (!tmp[y * w + x]) continue;
                int t = Math.Max(0, y - ry);
                int b = Math.Min(h - 1, y + ry);
                int expected = b - t + 1;
                int required = allowInteriorGap && expected > 8 ? (int)Math.Ceiling(expected * 0.90) : expected;
                dst[y * w + x] = vPref[b + 1] - vPref[t] >= required;
            }
        }
        return dst;
    }

    private static List<RawBox> ExtractComponentBoxes(bool[] mask, int gw, int gh, int step, int fullW, int fullH)
    {
        var visited = new bool[gw * gh];
        var queue = new Queue<int>();
        var boxes = new List<RawBox>();

        for (int y = 0; y < gh; y++)
        {
            for (int x = 0; x < gw; x++)
            {
                int start = y * gw + x;
                if (!mask[start] || visited[start]) continue;

                visited[start] = true;
                queue.Enqueue(start);
                int minX = x, maxX = x, minY = y, maxY = y;
                int area = 0;

                while (queue.Count > 0)
                {
                    int cur = queue.Dequeue();
                    int cx = cur % gw;
                    int cy = cur / gw;
                    area++;
                    if (cx < minX) minX = cx;
                    if (cx > maxX) maxX = cx;
                    if (cy < minY) minY = cy;
                    if (cy > maxY) maxY = cy;

                    if (cx > 0 && mask[cur - 1] && !visited[cur - 1]) { visited[cur - 1] = true; queue.Enqueue(cur - 1); }
                    if (cx + 1 < gw && mask[cur + 1] && !visited[cur + 1]) { visited[cur + 1] = true; queue.Enqueue(cur + 1); }
                    if (cy > 0 && mask[cur - gw] && !visited[cur - gw]) { visited[cur - gw] = true; queue.Enqueue(cur - gw); }
                    if (cy + 1 < gh && mask[cur + gw] && !visited[cur + gw]) { visited[cur + gw] = true; queue.Enqueue(cur + gw); }
                }

                int bw = maxX - minX + 1;
                int bh = maxY - minY + 1;
                double fill = area / (double)Math.Max(1, bw * bh);
                // Covers are solid rectangles (even with rounded corners, fill ratio >= 0.55)
                if (fill < 0.50) continue;

                int fx0 = Math.Clamp(minX * step, 0, fullW);
                int fy0 = Math.Clamp(minY * step, 0, fullH);
                int fx1 = Math.Clamp((maxX + 1) * step, fx0, fullW);
                int fy1 = Math.Clamp((maxY + 1) * step, fy0, fullH);
                boxes.Add(new(fx0, fy0, fx1, fy1));
            }
        }
        return boxes;
    }

    private static RawBox RefineBoxEdges(RawBox box, byte[] bgra, int width, int height, byte bgR, byte bgG, byte bgB)
    {
        bool IsFg(int x, int y)
        {
            int o = (y * width + x) * 4;
            int diff = Math.Max(Math.Abs(bgra[o + 2] - bgR), Math.Max(Math.Abs(bgra[o + 1] - bgG), Math.Abs(bgra[o] - bgB)));
            return diff >= 14;
        }

        double RowFill(int y, int x0, int x1)
        {
            int hit = 0, total = 0;
            for (int x = x0; x < x1; x += 2) { total++; if (IsFg(x, y)) hit++; }
            return total > 0 ? hit / (double)total : 0;
        }

        double ColFill(int x, int y0, int y1)
        {
            int hit = 0, total = 0;
            for (int y = y0; y < y1; y += 2) { total++; if (IsFg(x, y)) hit++; }
            return total > 0 ? hit / (double)total : 0;
        }

        int x0 = box.X0, y0 = box.Y0, x1 = box.X1, y1 = box.Y1;
        int insetX = Math.Max(4, box.Width / 10);
        int insetY = Math.Max(4, box.Height / 10);

        // Expand slightly if rounded-corner opening trimmed a few pixels, stopping cleanly at background gap
        int maxExpand = 14;
        for (int k = 0; k < maxExpand && y0 > 0; k++)
        {
            if (RowFill(y0 - 1, x0 + insetX, x1 - insetX) >= 0.45) y0--; else break;
        }
        for (int k = 0; k < maxExpand && y1 < height; k++)
        {
            if (RowFill(y1, x0 + insetX, x1 - insetX) >= 0.45) y1++; else break;
        }
        for (int k = 0; k < maxExpand && x0 > 0; k++)
        {
            if (ColFill(x0 - 1, y0 + insetY, y1 - insetY) >= 0.45) x0--; else break;
        }
        for (int k = 0; k < maxExpand && x1 < width; k++)
        {
            if (ColFill(x1, y0 + insetY, y1 - insetY) >= 0.45) x1++; else break;
        }

        // Trim any low-fill halo rows/columns at the boundary
        while (y0 + 16 < y1 && RowFill(y0, x0 + insetX, x1 - insetX) < 0.30) y0++;
        while (y1 - 16 > y0 && RowFill(y1 - 1, x0 + insetX, x1 - insetX) < 0.30) y1--;
        while (x0 + 16 < x1 && ColFill(x0, y0 + insetY, y1 - insetY) < 0.30) x0++;
        while (x1 - 16 > x0 && ColFill(x1 - 1, y0 + insetY, y1 - insetY) < 0.30) x1--;

        return new(x0, y0, x1, y1);
    }

    private static List<RawBox> SplitOversizedMergedBoxes(
        List<RawBox> boxes, byte[] bgra, int width, int height, byte bgR, byte bgG, byte bgB)
    {
        if (boxes.Count == 0) return boxes;
        var queue = new Queue<RawBox>(boxes);
        var result = new List<RawBox>();
        int guard = 0;

        while (queue.Count > 0 && guard++ < 64)
        {
            var b = queue.Dequeue();
            bool touchesBottom = b.Y1 >= height - 14;
            // Only attempt horizontal split if the box is wider than a single plausible card (aspect > 2.4, or > 4.2 when bottom-clipped)
            if (b.Aspect < (touchesBottom ? 3.8 : 2.35) || b.Width < 140)
            {
                result.Add(b);
                continue;
            }

            // Look for strongest vertical background valley inside the interior [20%..80%] of the strip
            int bestX = -1;
            double minFill = 1.0;
            int searchStart = b.X0 + Math.Max(48, b.Width / 6);
            int searchEnd = b.X1 - Math.Max(48, b.Width / 6);
            for (int x = searchStart; x <= searchEnd; x++)
            {
                int hit = 0, total = 0;
                for (int y = b.Y0 + 4; y < b.Y1 - 4; y++)
                {
                    int o = (y * width + x) * 4;
                    int diff = Math.Max(Math.Abs(bgra[o + 2] - bgR), Math.Max(Math.Abs(bgra[o + 1] - bgG), Math.Abs(bgra[o] - bgB)));
                    total++;
                    if (diff >= 18) hit++;
                }
                double fill = total > 0 ? hit / (double)total : 1.0;
                if (fill < minFill) { minFill = fill; bestX = x; }
            }

            if (bestX > 0 && minFill < 0.30)
            {
                var left = RefineBoxEdges(new(b.X0, b.Y0, bestX, b.Y1), bgra, width, height, bgR, bgG, bgB);
                var right = RefineBoxEdges(new(bestX + 1, b.Y0, b.X1, b.Y1), bgra, width, height, bgR, bgG, bgB);
                if (left.Width >= 48) queue.Enqueue(left);
                if (right.Width >= 48) queue.Enqueue(right);
            }
            else
            {
                result.Add(b);
            }
        }
        return result;
    }

    private static List<RawBox> FilterConsistentCardSet(List<RawBox> candidates, int imageWidth, int imageHeight)
    {
        if (candidates.Count <= 1) return candidates;

        // Find the largest size-consistent cluster (web card grids have uniform cover widths!)
        var bestCluster = new List<RawBox>();
        foreach (var seed in candidates)
        {
            var cluster = candidates.Where(c =>
            {
                double wRatio = Math.Max(c.Width, seed.Width) / (double)Math.Max(1, Math.Min(c.Width, seed.Width));
                if (wRatio > 1.24) return false;
                double hRatio = Math.Max(c.Height, seed.Height) / (double)Math.Max(1, Math.Min(c.Height, seed.Height));
                // Allow shorter height ONLY if the card touches the bottom edge of the screenshot (truncated row!)
                bool bottomCropped = c.Y1 >= imageHeight - 16 && c.Height >= seed.Height * 0.35;
                return hRatio <= 1.28 || bottomCropped;
            }).ToList();

            if (cluster.Count > bestCluster.Count
                || (cluster.Count == bestCluster.Count && cluster.Sum(x => (long)x.Width * x.Height) > bestCluster.Sum(x => (long)x.Width * x.Height)))
            {
                bestCluster = cluster;
            }
        }

        // If a strong multi-card grid exists (>=2 uniform cards), discard unrelated UI chrome widgets
        if (bestCluster.Count >= 2)
            return bestCluster;

        // Otherwise keep the single most prominent wallpaper-like card
        return [candidates.OrderByDescending(c => (long)c.Width * c.Height).First()];
    }

    private static List<List<RawBox>> GroupIntoRows(List<RawBox> boxes, int medH)
    {
        var sorted = boxes.OrderBy(b => b.Y0).ToList();
        var rows = new List<List<RawBox>>();
        foreach (var box in sorted)
        {
            var targetRow = rows.FirstOrDefault(r =>
            {
                int rowTop = r[0].Y0;
                return Math.Abs(box.Y0 - rowTop) <= Math.Max(20, medH * 0.45);
            });
            if (targetRow is null)
                rows.Add([box]);
            else
                targetRow.Add(box);
        }
        return rows;
    }

    private static void AlignGridGeometry(List<List<RawBox>> rows, int medW, int medH, int imageWidth, int imageHeight)
    {
        // Collect column consensus X0/X1 across all rows to recover dark left/right edges inside covers
        var colAnchors = new List<(int X0, int X1, int Count)>();
        foreach (var row in rows)
        {
            foreach (var b in row)
            {
                if (b.Width < medW * 0.94) continue;
                int found = colAnchors.FindIndex(a => Math.Abs(a.X0 - b.X0) <= Math.Max(16, medW * 0.12));
                if (found < 0)
                    colAnchors.Add((b.X0, b.X1, 1));
                else
                {
                    var cur = colAnchors[found];
                    colAnchors[found] = ((cur.X0 * cur.Count + b.X0) / (cur.Count + 1),
                        (cur.X1 * cur.Count + b.X1) / (cur.Count + 1), cur.Count + 1);
                }
            }
        }

        // Recover slight dark-vignette erosion on individual covers (top/bottom within row, left/right within column)
        foreach (var row in rows)
        {
            int rowY0 = row.Count >= 2 ? Median(row.Select(b => b.Y0).ToArray()) : row[0].Y0;
            int rowY1 = row.Count >= 2 ? Median(row.Select(b => b.Y1).ToArray()) : row[0].Y1;
            bool snapY = row.Count >= 2 && (rowY1 - rowY0) >= medH * 0.72;

            for (int i = 0; i < row.Count; i++)
            {
                var b = row[i];
                int y0 = snapY && b.Y0 > rowY0 && b.Y0 - rowY0 <= medH * 0.30 ? rowY0 : b.Y0;
                int y1 = snapY && b.Y1 < rowY1 && rowY1 - b.Y1 <= medH * 0.30 ? rowY1 : b.Y1;
                int x0 = b.X0;
                int x1 = b.X1;

                if (b.Width < medW * 0.96 && colAnchors.Count > 0)
                {
                    // Snap to matching column anchor whose span contains or closely overlaps this box
                    var anchor = colAnchors
                        .Where(a => a.X0 <= b.X0 + 14 && a.X1 >= b.X1 - 14 && (b.X0 - a.X0) <= medW * 0.25 && (a.X1 - b.X1) <= medW * 0.25)
                        .OrderByDescending(a => a.Count)
                        .FirstOrDefault();
                    if (anchor.Count > 0)
                    {
                        x0 = anchor.X0;
                        x1 = anchor.X1;
                    }
                }
                row[i] = new(Math.Clamp(x0, 0, imageWidth), Math.Clamp(y0, 0, imageHeight),
                    Math.Clamp(x1, 0, imageWidth), Math.Clamp(y1, 0, imageHeight));
            }
        }
    }

    private static DetectedScreenshotCard? TryDetectSingleCardFallback(
        byte[] bgra, int width, int height, byte bgR, byte bgG, byte bgB)
    {
        // Check if the screenshot has meaningful visual variance (not a blank solid rectangle)
        int minL = 255, maxL = 0;
        int step = Math.Max(1, Math.Min(width, height) / 48);
        for (int y = 0; y < height; y += step)
        {
            for (int x = 0; x < width; x += step)
            {
                int o = (y * width + x) * 4;
                int l = (bgra[o + 2] * 3 + bgra[o + 1] * 6 + bgra[o]) / 10;
                if (l < minL) minL = l;
                if (l > maxL) maxL = l;
            }
        }
        if (maxL - minL < 18) return null;

        // If there is a clear horizontal background band near the bottom (cover + title below), split them;
        // otherwise treat the full image as a cover-only card.
        var coverRect = new PixelRect(0, 0, width, height);
        var titleRect = new PixelRect(0, 0, 0, 0);
        double aspect = width / (double)height;
        if (aspect is >= 0.75 and <= 1.55 && height >= 160)
        {
            int minSplitY = (int)(height * 0.50);
            int maxSplitY = (int)(height * 0.85);
            for (int y = minSplitY; y < maxSplitY; y++)
            {
                int bgHits = 0, total = 0;
                for (int x = 4; x < width - 4; x += 2)
                {
                    int o = (y * width + x) * 4;
                    int diff = Math.Max(Math.Abs(bgra[o + 2] - bgR), Math.Max(Math.Abs(bgra[o + 1] - bgG), Math.Abs(bgra[o] - bgB)));
                    total++;
                    if (diff < 14) bgHits++;
                }
                if (total > 0 && bgHits / (double)total >= 0.90)
                {
                    coverRect = new PixelRect(0, 0, width, y);
                    titleRect = new PixelRect(0, y + 2, width, Math.Max(0, height - y - 2));
                    break;
                }
            }
        }

        return new DetectedScreenshotCard(0, 0, 0, coverRect, titleRect, IsTruncated: false, IsSingleImageFallback: true);
    }

    private static bool HasUniformPageMargins(byte[] bgra, int width, int height, byte bgR, byte bgG, byte bgB)
    {
        bool IsBg(int x, int y)
        {
            int o = (y * width + x) * 4;
            return Math.Max(Math.Abs(bgra[o + 2] - bgR), Math.Max(Math.Abs(bgra[o + 1] - bgG), Math.Abs(bgra[o] - bgB))) < 14;
        }

        int topHits = 0, botHits = 0, leftHits = 0, rightHits = 0;
        int xSamples = 0, ySamples = 0;
        int stepX = Math.Max(1, width / 64);
        int stepY = Math.Max(1, height / 64);
        for (int x = 0; x < width; x += stepX)
        {
            xSamples++;
            if (IsBg(x, 2)) topHits++;
            if (IsBg(x, height - 3)) botHits++;
        }
        for (int y = 0; y < height; y += stepY)
        {
            ySamples++;
            if (IsBg(2, y)) leftHits++;
            if (IsBg(width - 3, y)) rightHits++;
        }
        int uniformEdges = 0;
        if (xSamples > 0 && topHits / (double)xSamples >= 0.70) uniformEdges++;
        if (xSamples > 0 && botHits / (double)xSamples >= 0.70) uniformEdges++;
        if (ySamples > 0 && leftHits / (double)ySamples >= 0.70) uniformEdges++;
        if (ySamples > 0 && rightHits / (double)ySamples >= 0.70) uniformEdges++;
        return uniformEdges >= 2;
    }

    private static int Median(int[] values)
    {
        if (values.Length == 0) return 0;
        Array.Sort(values);
        return values[values.Length / 2];
    }
}
