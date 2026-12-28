using System.Globalization;

namespace WallArchivist.Services;

internal readonly record struct RgbColor(byte R, byte G, byte B)
{
    internal string ToHex() => $"{R:X2}{G:X2}{B:X2}";
}

internal sealed record ThemePalette(string TintHex, string? AccentHex = null, bool IsNeutral = false);

internal sealed record ThemeFraming(int FocusX, int FocusY, int Zoom, int RailX, int RailY, int RailZoom)
{
    internal static readonly ThemeFraming Default = new(50, 36, 100, 50, 35, 100);

    // Explicit semantic aliases for callers that distinguish Banner vs Left Sidebar framing.
    [System.Text.Json.Serialization.JsonIgnore]
    internal int BannerFocusX => FocusX;
    [System.Text.Json.Serialization.JsonIgnore]
    internal int BannerFocusY => FocusY;
    [System.Text.Json.Serialization.JsonIgnore]
    internal int BannerZoom => Zoom;
    [System.Text.Json.Serialization.JsonIgnore]
    internal int RailFocusX => RailX;
    [System.Text.Json.Serialization.JsonIgnore]
    internal int RailFocusY => RailY;
}

internal sealed record ThemeVisualAnalysis(ThemePalette Palette, ThemeFraming Framing);

/// <summary>
/// Pure, zero-allocation perceptual palette synthesis and saliency-based framing
/// for custom and desktop-followed wallpaper themes.
/// </summary>
internal static class ThemeVisualAnalyzer
{
    private const int HueBuckets = 36;
    private const int GridW = 32;
    private const int GridH = 18;
    internal const double TypicalBannerAspect = 4.8;
    internal const double DefaultFaceBannerAspect = 5.8;
    internal const double WideBannerAspect = 9.2;
    internal const double TypicalRailAspect = 0.24;

    internal static ThemeVisualAnalysis Analyze(
        ReadOnlySpan<byte> bgra,
        int width,
        int height,
        double fullAspect = 16d / 9,
        int monitorCount = 1)
    {
        if (width <= 0 || height <= 0 || bgra.Length < width * height * 4)
            return new(new ThemePalette("728DA2", null, IsNeutral: true), ThemeFraming.Default);

        // Restrict analysis to the primary monitor window on multi-monitor ultrawide overrides.
        int regionLeft = 0;
        int regionRight = width;
        if (monitorCount >= 2 && fullAspect > 2.6)
        {
            double primaryFraction = Math.Clamp(1.0 / monitorCount, 0.25, 0.65);
            regionRight = Math.Max(8, (int)Math.Round(width * primaryFraction));
        }

        var (minX, minY, maxX, maxY) = TrimLetterbox(bgra, width, height, regionLeft, regionRight);
        var palette = AnalyzePalette(bgra, width, minX, minY, maxX, maxY);
        var framing = AnalyzeFraming(bgra, width, height, minX, minY, maxX, maxY, fullAspect);
        return new(palette, framing);
    }

    /// <summary>
    /// Runs perceptual palette synthesis plus face-aware auto-framing (anime + real human faces via
    /// local ONNX detector). Cleanly falls back to the saliency-grid framing whenever no confident
    /// face is found, face detection is disabled, or models are unavailable.
    /// </summary>
    internal static ThemeVisualAnalysis AnalyzeWithFaces(
        ReadOnlySpan<byte> bgra,
        int width,
        int height,
        double fullAspect = 16d / 9,
        int monitorCount = 1,
        LocalFaceDetector? faceDetector = null,
        bool enableFaceDetection = true)
    {
        if (width <= 0 || height <= 0 || bgra.Length < width * height * 4)
            return new(new ThemePalette("728DA2", null, IsNeutral: true), ThemeFraming.Default);

        double regionRightFraction = 1.0;
        int regionRight = width;
        if (monitorCount >= 2 && fullAspect > 2.6)
        {
            regionRightFraction = Math.Clamp(1.0 / monitorCount, 0.25, 0.65);
            regionRight = Math.Max(8, (int)Math.Round(width * regionRightFraction));
        }

        var (minX, minY, maxX, maxY) = TrimLetterbox(bgra, width, height, 0, regionRight);
        var palette = AnalyzePalette(bgra, width, minX, minY, maxX, maxY);
        bool hasLetterbox = (minY > height / 14) || (maxY < height - height / 14);

        if (enableFaceDetection)
        {
            var detector = faceDetector ?? LocalFaceDetector.Shared;
            if (detector.HasAnyModel)
            {
                var faces = detector.DetectFaces(bgra, width, height, regionRightFraction);
                if (faces.Count > 0)
                {
                    var faceSpan = faces is List<DetectedFace> list
                        ? System.Runtime.InteropServices.CollectionsMarshal.AsSpan(list)
                        : faces.ToArray().AsSpan();
                    var faceFraming = ComputeFaceAwareFraming(
                        faceSpan, fullAspect, ThemeFraming.Default, hasLetterbox, regionRightFraction, out bool usedFace);
                    if (usedFace)
                        return new(palette, faceFraming);
                }
            }
        }

        var saliency = AnalyzeFraming(bgra, width, height, minX, minY, maxX, maxY, fullAspect);
        return new(palette, saliency);
    }

    /// <summary>
    /// Converts detected face bounding boxes into mathematically aligned Top Banner and Left Sidebar
    /// framing parameters matching <see cref="Views.SceneBackdrop"/> and <see cref="Views.RailBackdrop"/>.
    /// </summary>
    internal static double CenterToAlignment(double center, double visibleFraction)
    {
        if (visibleFraction >= 0.98)
            return Math.Clamp(center, 0.0, 1.0);
        return Math.Clamp((center - 0.5 * visibleFraction) / (1.0 - visibleFraction), 0.0, 1.0);
    }

    internal static ThemeFraming ComputeFaceAwareFraming(
        ReadOnlySpan<DetectedFace> faces,
        double fullAspect,
        ThemeFraming fallback,
        bool hasLetterbox = false,
        double regionRightFraction = 1.0,
        double? targetBannerAspect = null) =>
        ComputeFaceAwareFraming(faces, fullAspect, fallback, hasLetterbox, regionRightFraction, out _, targetBannerAspect);

    internal static ThemeFraming ComputeFaceAwareFraming(
        ReadOnlySpan<DetectedFace> faces,
        double fullAspect,
        ThemeFraming fallback,
        bool hasLetterbox,
        double regionRightFraction,
        out bool usedFace,
        double? targetBannerAspect = null)
    {
        usedFace = false;
        if (faces.IsEmpty) return fallback;

        double aspect = double.IsFinite(fullAspect) && fullAspect > 0.1 ? fullAspect : 16d / 9;
        double rightBound = Math.Clamp(regionRightFraction, 0.25, 1.0);
        double regionMidX = rightBound * 0.5;

        // 1. Score faces to pick the hero character (confident, prominent area, gently favoring upper-center).
        int bestIdx = -1;
        double bestScore = 0;
        int secondIdx = -1;
        double secondScore = 0;

        for (int i = 0; i < faces.Length; i++)
        {
            var f = faces[i];
            if (f.Confidence < 0.28f || f.Width < 0.025f || f.Height < 0.025f) continue;
            if (f.CenterX > rightBound + 0.04) continue;

            double centerDist = Math.Abs(f.CenterX - regionMidX) / Math.Max(0.2, regionMidX);
            double centerPrior = 0.80 + 0.20 * Math.Clamp(1.0 - centerDist, 0.0, 1.0);
            double upperPrior = f.CenterY <= 0.65f ? 1.0 : 0.78;
            double prominence = Math.Pow(Math.Max(1e-4, f.Area), 0.35);
            double score = f.Confidence * prominence * centerPrior * upperPrior;

            if (score > bestScore)
            {
                secondIdx = bestIdx;
                secondScore = bestScore;
                bestIdx = i;
                bestScore = score;
            }
            else if (score > secondScore)
            {
                secondIdx = i;
                secondScore = score;
            }
        }

        if (bestIdx < 0) return fallback;
        usedFace = true;

        var primary = faces[bestIdx];
        double targetX = primary.CenterX;
        double targetEyeY = primary.ResolvedEyeY;
        double effectiveFaceH = primary.Height;

        // If a duo wallpaper has a second equally prominent face nearby, gently balance the horizontal
        // center and keep the vertical eye line locked safely to the higher of the two faces so neither
        // forehead is cropped in the wide banner.
        if (secondIdx >= 0 && secondScore >= bestScore * 0.72)
        {
            var secondary = faces[secondIdx];
            double dx = Math.Abs(secondary.CenterX - primary.CenterX);
            double dy = Math.Abs(secondary.ResolvedEyeY - primary.ResolvedEyeY);
            if (dx <= 0.42 && dy <= 0.20)
            {
                double w1 = bestScore, w2 = secondScore;
                targetX = (primary.CenterX * w1 + secondary.CenterX * w2) / (w1 + w2);
                // Bias slightly toward the higher eye line so neither top of head is clipped.
                targetEyeY = Math.Min(primary.ResolvedEyeY, secondary.ResolvedEyeY) * 0.60
                    + Math.Max(primary.ResolvedEyeY, secondary.ResolvedEyeY) * 0.40;
                effectiveFaceH = Math.Max(primary.Height, secondary.Height);
            }
        }

        // 2. Top Banner (wide horizontal strip in SceneBackdrop, ~4.8:1 normal -> 6.8:1..9.2:1 maximized):
        //    Visible height fraction f_v = aspect / (bannerAspect * zoomScale).
        //    SceneBackdrop places top at (h - height) * (FocusY / 100), so visible top in normalized
        //    image coords is y_top = (FocusY/100) * (1 - f_v).
        //    Align eye line to the sharp un-faded visual midpoint (~0.47, or 0.49 for large close-up faces)
        //    inside BannerBlend's tightened 0.14..0.62 full-clarity band.
        int bannerZoom = hasLetterbox ? 112 : 100;
        double bannerZoomScale = bannerZoom / 100.0;
        double refBannerAspect = targetBannerAspect is { } explicitAspect && double.IsFinite(explicitAspect) && explicitAspect > 0.5
            ? explicitAspect
            : DefaultFaceBannerAspect;
        double visibleBannerH = Math.Clamp(aspect / (refBannerAspect * bannerZoomScale), 0.14, 0.90);
        double bannerEyeTarget = effectiveFaceH > 0.36 ? 0.49 : 0.47;

        double bannerFocusYNorm = visibleBannerH < 0.98
            ? (targetEyeY - bannerEyeTarget * visibleBannerH) / (1.0 - visibleBannerH)
            : targetEyeY;
        // Also ensure top of face box (with ~18% forehead margin) is not sliced off when possible.
        double safeHeadTop = Math.Max(0.0, primary.Top - primary.Height * 0.18);
        if (visibleBannerH < 0.98)
        {
            double maxFocusYForHead = safeHeadTop / (1.0 - visibleBannerH);
            double minFocusYForChin = Math.Max(0.0, (primary.Bottom + primary.Height * 0.06 - visibleBannerH) / (1.0 - visibleBannerH));
            if (minFocusYForChin <= maxFocusYForHead)
                bannerFocusYNorm = Math.Clamp(bannerFocusYNorm, minFocusYForChin, maxFocusYForHead);
        }

        // When computing a single stored framing (no explicit live aspect), verify that maximizing to a
        // wide banner (~9.2:1) neither decapitates the face nor pushes the eyes past the sharp fade band.
        if (targetBannerAspect is null)
        {
            double visibleWideH = Math.Clamp(aspect / (WideBannerAspect * bannerZoomScale), 0.12, 0.90);
            if (visibleWideH < 0.98)
            {
                double maxFocusYWide = primary.Top / (1.0 - visibleWideH);
                double minFocusYWide = (targetEyeY - 0.60 * visibleWideH) / (1.0 - visibleWideH);
                if (minFocusYWide <= maxFocusYWide)
                    bannerFocusYNorm = Math.Clamp(bannerFocusYNorm, minFocusYWide, maxFocusYWide);
            }
        }

        int focusY = Math.Clamp((int)Math.Round(bannerFocusYNorm * 100.0), 0, 88);
        int focusX = Math.Clamp((int)Math.Round(targetX * 100.0), 8, 92);

        // 3. Left Sidebar (tall vertical full-height rail in RailBackdrop, UniformToFill):
        //    Horizontal visible fraction f_h = railAspect / (aspect * railZoomScale).
        //    Solve x_left + 0.5 * f_h = targetX => RailX = (targetX - 0.5 * f_h) / (1 - f_h).
        //    Vertical: place face in the upper-middle sweet spot (~36% down the rail) where the
        //    gradient mask peaks and cleanly avoids both the top brand mark and bottom settings links.
        // Full-height sidebar rail is ~187-221 x 860 DIP (aspect ~0.24).
        int railZoom = hasLetterbox ? 110 : 100;
        // On wide landscape images with face sitting very low (>0.55) or very high (<0.15), add a
        // gentle zoom so UniformToFill gains vertical slack to position the face in the sweet spot.
        if (aspect >= 1.1 && (targetEyeY > 0.55 || targetEyeY < 0.15))
            railZoom = Math.Max(railZoom, 114);
        double railZoomScale = railZoom / 100.0;

        double visibleRailW = Math.Clamp(TypicalRailAspect / (aspect * railZoomScale), 0.12, 0.96);
        double railXNorm = CenterToAlignment(targetX, visibleRailW);
        int railX = Math.Clamp((int)Math.Round(railXNorm * 100.0), 4, 96);

        double visibleRailH = aspect >= TypicalRailAspect
            ? Math.Clamp(1.0 / railZoomScale, 0.40, 1.0)
            : Math.Clamp(aspect / (TypicalRailAspect * railZoomScale), 0.20, 1.0);
        const double railSweetSpotY = 0.36;
        double railYNorm = visibleRailH < 0.96
            ? (targetEyeY - railSweetSpotY * visibleRailH) / (1.0 - visibleRailH)
            : Math.Clamp(targetEyeY * 0.85, 0.12, 0.52);
        int railY = Math.Clamp((int)Math.Round(railYNorm * 100.0), 8, 72);

        return new ThemeFraming(focusX, focusY, bannerZoom, railX, railY, railZoom);
    }

    internal static ThemePalette AnalyzePaletteOnly(
        ReadOnlySpan<byte> bgra,
        int width,
        int height,
        double fullAspect = 16d / 9,
        int monitorCount = 1)
    {
        if (width <= 0 || height <= 0 || bgra.Length < width * height * 4)
            return new("728DA2", null, IsNeutral: true);

        int regionRight = monitorCount >= 2 && fullAspect > 2.6
            ? Math.Max(8, (int)Math.Round(width * Math.Clamp(1.0 / monitorCount, 0.25, 0.65)))
            : width;
        var (minX, minY, maxX, maxY) = TrimLetterbox(bgra, width, height, 0, regionRight);
        return AnalyzePalette(bgra, width, minX, minY, maxX, maxY);
    }

    /// <summary>
    /// Converts a wallpaper's extracted palette into curated canvas & accent colors
    /// calibrated to match the built-in scene themes (clean atmospheric dark/light canvas,
    /// luminous non-muddy accent).
    /// </summary>
    internal static (RgbColor Canvas, RgbColor Accent) SynthesizeColors(ThemePalette palette, bool day)
    {
        if (palette.IsNeutral)
        {
            return day
                ? (new RgbColor(0xF3, 0xF6, 0xFA), new RgbColor(0x33, 0x4A, 0x63))
                : (new RgbColor(0x13, 0x17, 0x1E), new RgbColor(0xC6, 0xD4, 0xE6));
        }

        var tintRgb = ParseRgb(palette.TintHex);
        var (baseH, baseS, _) = RgbToHsl(tintRgb);

        double accentH = baseH;
        double accentS = baseS;
        if (palette.AccentHex is { } accentHex && AppearanceSettings.Hex(accentHex) is { } validAccent)
        {
            var (ah, aSat, _) = RgbToHsl(ParseRgb(validAccent));
            if (aSat >= 0.14)
            {
                accentH = ah;
                accentS = aSat;
            }
        }

        if (baseS < 0.07 && accentS < 0.12)
        {
            return day
                ? (new RgbColor(0xF3, 0xF6, 0xFA), new RgbColor(0x33, 0x4A, 0x63))
                : (new RgbColor(0x13, 0x17, 0x1E), new RgbColor(0xC6, 0xD4, 0xE6));
        }

        // Warm yellow-orange-olive hues turn muddy when darkened at high saturation; keep them refined.
        bool warmMudZone = baseH is >= 24 and <= 88;
        bool accentGreenYellow = accentH is >= 58 and <= 152;

        RgbColor canvas;
        RgbColor accent;
        if (day)
        {
            double cs = Math.Clamp(0.20 + baseS * 0.28, 0.22, warmMudZone ? 0.34 : 0.44);
            double cl = 0.955;
            canvas = HslToRgb(baseH, cs, cl);

            double aS = Math.Clamp(0.56 + accentS * 0.26, 0.56, accentGreenYellow ? 0.68 : 0.80);
            double aL = accentGreenYellow ? 0.33 : 0.39;
            accent = HslToRgb(accentH, aS, aL);
        }
        else
        {
            double cs = Math.Clamp(0.18 + baseS * 0.28, 0.18, warmMudZone ? 0.25 : 0.40);
            double cl = warmMudZone ? 0.095 : 0.105;
            canvas = HslToRgb(baseH, cs, cl);

            double aS = Math.Clamp(0.64 + accentS * 0.30, 0.64, accentGreenYellow ? 0.76 : 0.92);
            double aL = accentH is >= 210 and <= 275 ? 0.77 : (accentGreenYellow ? 0.72 : 0.75);
            accent = HslToRgb(accentH, aS, aL);
        }

        return (canvas, accent);
    }

    internal static (RgbColor Canvas, RgbColor Accent) SynthesizeFromHex(string tintHex, string? accentHex, bool day)
    {
        var rgb = ParseRgb(tintHex);
        var (_, s, _) = RgbToHsl(rgb);
        bool neutral = s < 0.08 && (accentHex is null || RgbToHsl(ParseRgb(accentHex)).S < 0.12);
        return SynthesizeColors(new ThemePalette(tintHex, accentHex, neutral), day);
    }

    internal static RgbColor ParseRgb(string? hex)
    {
        string? clean = AppearanceSettings.Hex(hex);
        if (clean is null) return new(0x72, 0x8D, 0xA2);
        int value = int.Parse(clean, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        return new((byte)(value >> 16), (byte)(value >> 8), (byte)value);
    }

    internal static string? ParseSchemeColorHex(string? schemeColor)
    {
        if (string.IsNullOrWhiteSpace(schemeColor)) return null;
        string[] parts = schemeColor.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 3) return null;
        if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double r) ||
            !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double g) ||
            !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double b))
            return null;
        if (!double.IsFinite(r) || !double.IsFinite(g) || !double.IsFinite(b)) return null;
        byte ToByte(double v) => (byte)Math.Clamp((int)Math.Round(v * 255d), 0, 255);
        return new RgbColor(ToByte(r), ToByte(g), ToByte(b)).ToHex();
    }

    private static (int MinX, int MinY, int MaxX, int MaxY) TrimLetterbox(
        ReadOnlySpan<byte> bgra, int width, int height, int startX, int endX)
    {
        int spanX = endX - startX;
        if (spanX < 16 || height < 16) return (startX, 0, endX, height);

        int maxTrimY = height / 6;
        int maxTrimX = spanX / 6;

        static bool IsUniformRow(ReadOnlySpan<byte> pixels, int width, int startX, int endX, int y)
        {
            int idx0 = (y * width + startX) * 4;
            int minL = 255, maxL = 0;
            int step = Math.Max(1, (endX - startX) / 24);
            for (int x = startX; x < endX; x += step)
            {
                int i = (y * width + x) * 4;
                int l = (pixels[i + 2] * 54 + pixels[i + 1] * 183 + pixels[i] * 19) >> 8;
                if (l < minL) minL = l;
                if (l > maxL) maxL = l;
                if (maxL - minL > 14) return false;
            }
            int l0 = (pixels[idx0 + 2] * 54 + pixels[idx0 + 1] * 183 + pixels[idx0] * 19) >> 8;
            return l0 < 18 || l0 > 242;
        }

        static bool IsUniformCol(ReadOnlySpan<byte> pixels, int width, int x, int y0, int y1)
        {
            int minL = 255, maxL = 0;
            int step = Math.Max(1, (y1 - y0) / 16);
            for (int y = y0; y < y1; y += step)
            {
                int i = (y * width + x) * 4;
                int l = (pixels[i + 2] * 54 + pixels[i + 1] * 183 + pixels[i] * 19) >> 8;
                if (l < minL) minL = l;
                if (l > maxL) maxL = l;
                if (maxL - minL > 14) return false;
            }
            int idx0 = (y0 * width + x) * 4;
            int l0 = (pixels[idx0 + 2] * 54 + pixels[idx0 + 1] * 183 + pixels[idx0] * 19) >> 8;
            return l0 < 18 || l0 > 242;
        }

        int minY = 0;
        while (minY < maxTrimY && IsUniformRow(bgra, width, startX, endX, minY)) minY++;
        int maxY = height;
        while (maxY > height - maxTrimY && IsUniformRow(bgra, width, startX, endX, maxY - 1)) maxY--;

        int minX = startX;
        while (minX < startX + maxTrimX && IsUniformCol(bgra, width, minX, minY, maxY)) minX++;
        int maxX = endX;
        while (maxX > endX - maxTrimX && IsUniformCol(bgra, width, maxX - 1, minY, maxY)) maxX--;

        if (maxX - minX < 8 || maxY - minY < 8) return (startX, 0, endX, height);
        return (minX, minY, maxX, maxY);
    }

    private static ThemePalette AnalyzePalette(
        ReadOnlySpan<byte> bgra, int stridePixels, int minX, int minY, int maxX, int maxY)
    {
        Span<double> atmWeight = stackalloc double[HueBuckets];
        Span<double> atmSin = stackalloc double[HueBuckets];
        Span<double> atmCos = stackalloc double[HueBuckets];
        Span<double> atmSat = stackalloc double[HueBuckets];
        Span<double> atmLum = stackalloc double[HueBuckets];

        Span<double> accWeight = stackalloc double[HueBuckets];
        Span<double> accSin = stackalloc double[HueBuckets];
        Span<double> accCos = stackalloc double[HueBuckets];
        Span<double> accSat = stackalloc double[HueBuckets];
        Span<int> accCount = stackalloc int[HueBuckets];

        int validPixels = 0;
        int chromaticPixels = 0;

        int pixelCount = (maxX - minX) * (maxY - minY);
        int step = pixelCount > 24000 ? 2 : 1;

        for (int y = minY; y < maxY; y += step)
        {
            int rowBase = y * stridePixels;
            for (int x = minX; x < maxX; x += step)
            {
                int i = (rowBase + x) * 4;
                if (bgra[i + 3] < 128) continue;
                validPixels++;

                var (h, s, l) = RgbToHsl(new RgbColor(bgra[i + 2], bgra[i + 1], bgra[i]));
                if (l is < 0.07 or > 0.94) continue;
                if (s < 0.10) continue;

                if (s >= 0.14 && l is >= 0.10 and <= 0.90)
                    chromaticPixels++;

                int bucket = (int)(h / (360d / HueBuckets)) % HueBuckets;
                if (bucket < 0) bucket += HueBuckets;

                // De-bias typical anime/portrait peach-beige skin tones so clothing, hair,
                // sky, flowers, and atmospheric lighting drive the theme instead of muddy beige.
                bool skinZone = h is >= 12 and <= 38 && s is >= 0.16 and <= 0.62 && l is >= 0.52 and <= 0.88;
                double skinScale = skinZone ? 0.28 : 1.0;

                double rad = h * (Math.PI / 180d);
                double sinH = Math.Sin(rad);
                double cosH = Math.Cos(rad);

                double lightCurve = Math.Sin(Math.Clamp(l, 0.05, 0.95) * Math.PI);
                double wAtm = (0.30 + s * 0.70) * (0.25 + 0.75 * lightCurve) * skinScale;
                atmWeight[bucket] += wAtm;
                atmSin[bucket] += sinH * wAtm;
                atmCos[bucket] += cosH * wAtm;
                atmSat[bucket] += s * wAtm;
                atmLum[bucket] += l * wAtm;

                if (s >= 0.24 && l is >= 0.20 and <= 0.84)
                {
                    double accentSkin = skinZone ? 0.20 : 1.0;
                    double wAcc = s * s * lightCurve * accentSkin;
                    accWeight[bucket] += wAcc;
                    accSin[bucket] += sinH * wAcc;
                    accCos[bucket] += cosH * wAcc;
                    accSat[bucket] += s * wAcc;
                    accCount[bucket]++;
                }
            }
        }

        if (validPixels == 0 || (double)chromaticPixels / validPixels < 0.035)
            return new("728DA2", null, IsNeutral: true);

        int bestAtm = FindSmoothedPeak(atmWeight);
        if (bestAtm < 0 || atmWeight[bestAtm] <= 0)
            return new("728DA2", null, IsNeutral: true);

        var (baseH, baseS, baseL) = ExtractBucketColor(bestAtm, atmWeight, atmSin, atmCos, atmSat, atmLum);
        string tintHex = HslToRgb(baseH, Math.Clamp(baseS, 0.22, 0.75), Math.Clamp(baseL, 0.35, 0.60)).ToHex();

        // Find a crisp, expressive accent candidate; allow a distinct jewel accent (e.g. blue ribbon
        // on a white/silver scene) if it has real pixel presence (>= 0.8% of image).
        string? accentHex = null;
        int minAccentPixels = Math.Max(12, (int)(validPixels * 0.008));
        int bestAcc = FindBestAccentBucket(accWeight, accCount, minAccentPixels, baseH);
        if (bestAcc >= 0)
        {
            var (accH, accS, _) = ExtractBucketColor(bestAcc, accWeight, accSin, accCos, accSat, default);
            accentHex = HslToRgb(accH, Math.Clamp(accS, 0.55, 0.90), 0.56).ToHex();
        }

        return new(tintHex, accentHex, IsNeutral: false);
    }

    private static int FindSmoothedPeak(ReadOnlySpan<double> weights)
    {
        int best = -1;
        double bestScore = 0;
        for (int i = 0; i < HueBuckets; i++)
        {
            int prev = (i + HueBuckets - 1) % HueBuckets;
            int next = (i + 1) % HueBuckets;
            double score = weights[prev] * 0.22 + weights[i] * 0.56 + weights[next] * 0.22;
            if (score > bestScore)
            {
                bestScore = score;
                best = i;
            }
        }
        return best;
    }

    private static int FindBestAccentBucket(
        ReadOnlySpan<double> accWeight, ReadOnlySpan<int> accCount, int minPixels, double baseHue)
    {
        int best = -1;
        double bestScore = 0;
        for (int i = 0; i < HueBuckets; i++)
        {
            int prev = (i + HueBuckets - 1) % HueBuckets;
            int next = (i + 1) % HueBuckets;
            int support = accCount[prev] + accCount[i] + accCount[next];
            if (support < minPixels) continue;

            double score = accWeight[prev] * 0.22 + accWeight[i] * 0.56 + accWeight[next] * 0.22;
            double bucketHue = (i + 0.5) * (360d / HueBuckets);
            double dist = HueDistance(bucketHue, baseHue);
            // Gently reward harmonious or jewel-contrast accents without letting tiny artifacts steal focus.
            if (dist is >= 18 and <= 155) score *= 1.12;
            if (score > bestScore)
            {
                bestScore = score;
                best = i;
            }
        }
        return best;
    }

    private static (double H, double S, double L) ExtractBucketColor(
        int peak,
        ReadOnlySpan<double> weights,
        ReadOnlySpan<double> sinSum,
        ReadOnlySpan<double> cosSum,
        ReadOnlySpan<double> satSum,
        ReadOnlySpan<double> lumSum)
    {
        int prev = (peak + HueBuckets - 1) % HueBuckets;
        int next = (peak + 1) % HueBuckets;
        double wTotal = weights[prev] * 0.5 + weights[peak] + weights[next] * 0.5;
        if (wTotal <= 0) return (210, 0.35, 0.5);

        double sSin = sinSum[prev] * 0.5 + sinSum[peak] + sinSum[next] * 0.5;
        double sCos = cosSum[prev] * 0.5 + cosSum[peak] + cosSum[next] * 0.5;
        double h = Math.Atan2(sSin, sCos) * (180d / Math.PI);
        if (h < 0) h += 360d;

        double s = (satSum[prev] * 0.5 + satSum[peak] + satSum[next] * 0.5) / wTotal;
        double l = lumSum.IsEmpty ? 0.55 : (lumSum[prev] * 0.5 + lumSum[peak] + lumSum[next] * 0.5) / wTotal;
        return (h, s, l);
    }

    private static ThemeFraming AnalyzeFraming(
        ReadOnlySpan<byte> bgra,
        int width,
        int height,
        int minX,
        int minY,
        int maxX,
        int maxY,
        double fullAspect)
    {
        int activeW = maxX - minX;
        int activeH = maxY - minY;
        if (activeW < 8 || activeH < 8) return ThemeFraming.Default;

        // Estimate average border color to compute figure-ground contrast.
        long borderR = 0, borderG = 0, borderB = 0, borderN = 0;
        for (int x = minX; x < maxX; x += 2)
        {
            int top = (minY * width + x) * 4;
            int bot = ((maxY - 1) * width + x) * 4;
            borderB += bgra[top] + bgra[bot];
            borderG += bgra[top + 1] + bgra[bot + 1];
            borderR += bgra[top + 2] + bgra[bot + 2];
            borderN += 2;
        }
        for (int y = minY; y < maxY; y += 2)
        {
            int left = (y * width + minX) * 4;
            int right = (y * width + (maxX - 1)) * 4;
            borderB += bgra[left] + bgra[right];
            borderG += bgra[left + 1] + bgra[right + 1];
            borderR += bgra[left + 2] + bgra[right + 2];
            borderN += 2;
        }
        double bgR = borderN > 0 ? (double)borderR / borderN : 128;
        double bgG = borderN > 0 ? (double)borderG / borderN : 128;
        double bgB = borderN > 0 ? (double)borderB / borderN : 128;

        Span<double> grid = stackalloc double[GridW * GridH];
        Span<int> counts = stackalloc int[GridW * GridH];

        for (int y = minY + 1; y < maxY - 1; y++)
        {
            int gy = Math.Clamp((y - minY) * GridH / activeH, 0, GridH - 1);
            int rowBase = y * width;
            for (int x = minX + 1; x < maxX - 1; x++)
            {
                int gx = Math.Clamp((x - minX) * GridW / activeW, 0, GridW - 1);
                int idx = (rowBase + x) * 4;

                int b = bgra[idx], g = bgra[idx + 1], r = bgra[idx + 2];
                int lum = (r * 54 + g * 183 + b * 19) >> 8;

                int lumL = (bgra[idx - 4 + 2] * 54 + bgra[idx - 4 + 1] * 183 + bgra[idx - 4] * 19) >> 8;
                int lumR = (bgra[idx + 4 + 2] * 54 + bgra[idx + 4 + 1] * 183 + bgra[idx + 4] * 19) >> 8;
                int upIdx = idx - width * 4;
                int dnIdx = idx + width * 4;
                int lumU = (bgra[upIdx + 2] * 54 + bgra[upIdx + 1] * 183 + bgra[upIdx] * 19) >> 8;
                int lumD = (bgra[dnIdx + 2] * 54 + bgra[dnIdx + 1] * 183 + bgra[dnIdx] * 19) >> 8;

                double edge = (Math.Abs(lumR - lumL) + Math.Abs(lumD - lumU)) / 510d;

                double dr = (r - bgR) / 255d;
                double dg = (g - bgG) / 255d;
                double db = (b - bgB) / 255d;
                double contrast = Math.Sqrt(dr * dr + dg * dg + db * db) * 0.58;

                int hi = Math.Max(r, Math.Max(g, b));
                int lo = Math.Min(r, Math.Min(g, b));
                double chroma = (hi - lo) / 255d;

                // Penalize blown-out pure white glare and dead pitch black so framing locks onto
                // clean readable subjects rather than lens flares or empty dark margins.
                double toneFactor = lum > 240 ? 0.30 : lum < 14 ? 0.25 : 1.0;

                double energy = (edge * 1.35 + contrast * 0.65 + chroma * 0.35) * toneFactor;
                int cell = gy * GridW + gx;
                grid[cell] += energy;
                counts[cell]++;
            }
        }

        for (int i = 0; i < grid.Length; i++)
            if (counts[i] > 0) grid[i] /= counts[i];

        // Trim minor letterbox bars with a subtle zoom only when meaningful margins were stripped.
        bool significantLetterbox = (minY > height / 14) || (maxY < height - height / 14);
        int zoom = significantLetterbox ? 112 : 100;
        int railZoom = significantLetterbox ? 110 : 100;
        double bannerZoomScale = zoom / 100.0;
        double railZoomScale = railZoom / 100.0;
        double aspect = double.IsFinite(fullAspect) && fullAspect > 0.1 ? fullAspect : 16d / 9;

        // 1. Top banner framing: horizontal wide strip (~4.8:1). Pick the strongest upper-middle band,
        //    then convert desired crop center -> UniformToFill alignment (center - 0.5 * visible) / (1 - visible).
        int bandRows = 5; // ~28% of height
        double bestBandScore = -1;
        int bestBandStart = 4;
        for (int startRow = 1; startRow <= GridH - bandRows - 1; startRow++)
        {
            double bandSum = 0;
            for (int r = startRow; r < startRow + bandRows; r++)
            {
                for (int c = 1; c < GridW - 1; c++)
                {
                    double xNorm = (c + 0.5) / GridW;
                    double xWeight = 1.0 - 0.35 * Math.Abs(xNorm - 0.5) * 2;
                    bandSum += grid[r * GridW + c] * xWeight;
                }
            }
            double centerYNorm = (startRow + bandRows * 0.5) / GridH;
            // Gentle upper-third preference (portraits, faces, skylines usually sit around y=0.25..0.45).
            double upperPrior = Math.Exp(-Math.Pow((centerYNorm - 0.34) / 0.28, 2));
            double score = bandSum * (0.55 + 0.45 * upperPrior);
            if (score > bestBandScore)
            {
                bestBandScore = score;
                bestBandStart = startRow;
            }
        }

        double bxSum = 0, bySum = 0, bwSum = 0;
        for (int r = bestBandStart; r < bestBandStart + bandRows; r++)
        {
            double rowY = (r + 0.5) / GridH;
            for (int c = 1; c < GridW - 1; c++)
            {
                double w = grid[r * GridW + c];
                bxSum += ((c + 0.5) / GridW) * w;
                bySum += rowY * w;
                bwSum += w;
            }
        }
        double bannerCenterYActive = bwSum > 0.001
            ? bySum / bwSum
            : (bestBandStart + bandRows * 0.5) / GridH;
        double bannerFullY = (minY + bannerCenterYActive * activeH) / height;
        double visibleBannerH = Math.Clamp(aspect / (TypicalBannerAspect * bannerZoomScale), 0.14, 1.0);
        double bannerFocusYNorm = CenterToAlignment(bannerFullY, visibleBannerH);
        int focusY = Math.Clamp((int)Math.Round(bannerFocusYNorm * 100d), 4, 84);

        double bannerCenterXActive = bwSum > 0.001 ? bxSum / bwSum : 0.5;
        double bannerFullX = (minX + bannerCenterXActive * activeW) / width;
        double visibleBannerW = aspect >= TypicalBannerAspect
            ? Math.Clamp(TypicalBannerAspect / (aspect * bannerZoomScale), 0.12, 1.0)
            : Math.Clamp(1.0 / bannerZoomScale, 0.20, 1.0);
        double bannerFocusXNorm = CenterToAlignment(bannerFullX, visibleBannerW);
        int minFocusX = Math.Clamp((int)Math.Round(((minX + activeW * 0.10) / width) * 100d), 4, 88);
        int maxFocusX = Math.Clamp((int)Math.Round(((minX + activeW * 0.90) / width) * 100d), minFocusX, 96);
        int focusX = Math.Clamp((int)Math.Round(bannerFocusXNorm * 100d), minFocusX, maxFocusX);

        // 2. Left rail framing (tall vertical full-height sidebar, aspect ~0.24).
        //    Scan with a real vertical rail window and convert desired center -> UniformToFill alignment.
        double activeAspect = aspect * ((double)activeW / width) / ((double)activeH / height);
        int railCols = Math.Clamp(
            (int)Math.Round(GridW * Math.Clamp(TypicalRailAspect / Math.Max(0.25, activeAspect), 0.12, 1.0)),
            4, GridW);
        int railRows = activeAspect >= TypicalRailAspect
            ? Math.Clamp((int)Math.Round(GridH * 0.78), 8, GridH)
            : Math.Clamp((int)Math.Round(GridH * Math.Clamp(activeAspect / TypicalRailAspect, 0.25, 0.85)), 6, GridH);

        double bestRailScore = -1;
        int bestRailCol = (GridW - railCols) / 2;
        int bestRailRow = 1;

        for (int r0 = 0; r0 <= GridH - railRows; r0++)
        {
            double cyNorm = (r0 + railRows * 0.45) / GridH;
            double yPrior = Math.Exp(-Math.Pow((cyNorm - 0.35) / 0.30, 2));
            for (int c0 = 0; c0 <= GridW - railCols; c0++)
            {
                double windowSum = 0;
                for (int r = r0; r < r0 + railRows; r++)
                {
                    // Prefer the subject sitting in the upper 60% of the rail box so the bottom
                    // navigation text ("Wallpaper Engine" / "Settings") stays calm and legible.
                    double localY = (double)(r - r0) / railRows;
                    double rowBias = localY < 0.65 ? 1.15 : 0.72;
                    for (int c = c0; c < c0 + railCols; c++)
                        windowSum += grid[r * GridW + c] * rowBias;
                }
                double cxNorm = (c0 + railCols * 0.5) / GridW;
                double xPrior = 0.82 + 0.18 * (1.0 - Math.Abs(cxNorm - 0.5) * 2);
                double score = windowSum * (0.60 + 0.40 * yPrior) * xPrior;
                if (score > bestRailScore)
                {
                    bestRailScore = score;
                    bestRailCol = c0;
                    bestRailRow = r0;
                }
            }
        }

        double railCenterXActive = (bestRailCol + railCols * 0.5) / GridW;
        double railCenterYActive = (bestRailRow + railRows * 0.44) / GridH;
        double railFullX = (minX + railCenterXActive * activeW) / width;
        double railFullY = (minY + railCenterYActive * activeH) / height;

        double visibleRailW = Math.Clamp(TypicalRailAspect / (aspect * railZoomScale), 0.12, 0.96);
        double railXNorm = CenterToAlignment(railFullX, visibleRailW);
        double visibleRailH = aspect >= TypicalRailAspect
            ? Math.Clamp(1.0 / railZoomScale, 0.40, 1.0)
            : Math.Clamp(aspect / (TypicalRailAspect * railZoomScale), 0.20, 1.0);
        double railYNorm = CenterToAlignment(railFullY, visibleRailH);

        int railX = Math.Clamp((int)Math.Round(railXNorm * 100d), minFocusX, maxFocusX);
        int railY = Math.Clamp((int)Math.Round(railYNorm * 100d), 8, 72);

        return new ThemeFraming(focusX, focusY, zoom, railX, railY, railZoom);
    }

    private static double HueDistance(double a, double b)
    {
        double d = Math.Abs(a - b) % 360d;
        return d > 180d ? 360d - d : d;
    }

    internal static (double H, double S, double L) RgbToHsl(RgbColor rgb)
    {
        double r = rgb.R / 255d;
        double g = rgb.G / 255d;
        double b = rgb.B / 255d;
        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double l = (max + min) * 0.5;
        double d = max - min;
        if (d < 1e-6) return (0, 0, l);

        double s = l > 0.5 ? d / (2d - max - min) : d / (max + min);
        double h;
        if (max == r) h = (g - b) / d + (g < b ? 6d : 0d);
        else if (max == g) h = (b - r) / d + 2d;
        else h = (r - g) / d + 4d;
        return (h * 60d, s, l);
    }

    internal static RgbColor HslToRgb(double h, double s, double l)
    {
        h = ((h % 360d) + 360d) % 360d;
        s = Math.Clamp(s, 0d, 1d);
        l = Math.Clamp(l, 0d, 1d);
        if (s < 1e-6)
        {
            byte gray = (byte)Math.Round(l * 255d);
            return new(gray, gray, gray);
        }

        double q = l < 0.5 ? l * (1d + s) : l + s - l * s;
        double p = 2d * l - q;
        double hk = h / 360d;

        static double Channel(double p, double q, double t)
        {
            if (t < 0) t += 1d;
            if (t > 1) t -= 1d;
            if (t < 1d / 6d) return p + (q - p) * 6d * t;
            if (t < 0.5) return q;
            if (t < 2d / 3d) return p + (q - p) * (2d / 3d - t) * 6d;
            return p;
        }

        byte r = (byte)Math.Clamp((int)Math.Round(Channel(p, q, hk + 1d / 3d) * 255d), 0, 255);
        byte g = (byte)Math.Clamp((int)Math.Round(Channel(p, q, hk) * 255d), 0, 255);
        byte b = (byte)Math.Clamp((int)Math.Round(Channel(p, q, hk - 1d / 3d) * 255d), 0, 255);
        return new(r, g, b);
    }

    internal readonly record struct NormalizedCropRect(double X0, double Y0, double X1, double Y1)
    {
        internal static readonly NormalizedCropRect Full = new(0d, 0d, 1d, 1d);
        internal double Width => Math.Max(0d, X1 - X0);
        internal double Height => Math.Max(0d, Y1 - Y0);

        internal NormalizedCropRect SubRect(double relX0, double relY0, double relX1, double relY1) =>
            new(
                Math.Clamp(X0 + Width * Math.Clamp(relX0, 0d, 1d), 0d, 1d),
                Math.Clamp(Y0 + Height * Math.Clamp(relY0, 0d, 1d), 0d, 1d),
                Math.Clamp(X0 + Width * Math.Clamp(relX1, 0d, 1d), 0d, 1d),
                Math.Clamp(Y0 + Height * Math.Clamp(relY1, 0d, 1d), 0d, 1d));
    }

    /// <summary>
    /// Computes the exact normalized crop rectangle visible in <c>SceneBackdrop</c> for custom/followed artwork.
    /// </summary>
    internal static NormalizedCropRect ComputeBannerCropRect(
        double artworkAspect, int focusX, int focusY, int zoom, double targetAspect = 4.8)
    {
        double artAspect = double.IsFinite(artworkAspect) && artworkAspect > 0.05 ? artworkAspect : 16d / 9;
        double viewAspect = double.IsFinite(targetAspect) && targetAspect > 0.1 ? targetAspect : 4.8;
        double zoomScale = Math.Clamp(zoom / 100d, 1d, 2.5);
        double fx = Math.Clamp(focusX / 100d, 0d, 1d);
        double fy = Math.Clamp(focusY / 100d, 0d, 1d);

        double w = viewAspect;
        double h = 1d;
        double artW = Math.Max(w, h * artAspect) * zoomScale;
        double artH = artW / artAspect;
        double left = (w - artW) * fx;
        double top = (h - artH) * fy;

        double x0 = Math.Clamp(-left / artW, 0d, 1d);
        double x1 = Math.Clamp((w - left) / artW, x0, 1d);
        double y0 = Math.Clamp(-top / artH, 0d, 1d);
        double y1 = Math.Clamp((h - top) / artH, y0, 1d);
        return new(x0, y0, x1, y1);
    }

    /// <summary>
    /// Computes the exact normalized crop rectangle visible in <c>RailBackdrop</c> (UniformToFill).
    /// </summary>
    internal static NormalizedCropRect ComputeRailCropRect(
        double artworkAspect, int railX, int railY, int railZoom, double targetAspect = 0.24)
    {
        double artAspect = double.IsFinite(artworkAspect) && artworkAspect > 0.05 ? artworkAspect : 16d / 9;
        double viewAspect = double.IsFinite(targetAspect) && targetAspect > 0.05 ? targetAspect : 0.24;
        double zoomScale = Math.Clamp(railZoom / 100d, 1d, 2.5);
        double rx = Math.Clamp(railX / 100d, 0d, 1d);
        double ry = Math.Clamp(railY / 100d, 0d, 1d);

        double visW = artAspect >= viewAspect
            ? Math.Clamp(viewAspect / (artAspect * zoomScale), 0.04, 1d)
            : Math.Clamp(1d / zoomScale, 0.04, 1d);
        double visH = artAspect >= viewAspect
            ? Math.Clamp(1d / zoomScale, 0.04, 1d)
            : Math.Clamp(artAspect / (viewAspect * zoomScale), 0.04, 1d);

        double x0 = Math.Clamp((1d - visW) * rx, 0d, 1d);
        double y0 = Math.Clamp((1d - visH) * ry, 0d, 1d);
        return new(x0, y0, Math.Clamp(x0 + visW, x0, 1d), Math.Clamp(y0 + visH, y0, 1d));
    }

    /// <summary>
    /// Zero-allocation perceptual sRGB luminance mean &amp; standard deviation over a normalized crop region.
    /// When <paramref name="weightTextZones"/> is true, gives slightly higher weight to the top-left
    /// title zone and top-right caption button zone.
    /// </summary>
    internal static RegionVisualStats ComputeRegionStats(
        ReadOnlySpan<byte> bgra,
        int width,
        int height,
        NormalizedCropRect crop,
        bool weightTextZones = false,
        bool includeOklabL = false)
    {
        if (width <= 0 || height <= 0 || bgra.Length < width * height * 4)
            return RegionVisualStats.DarkCalm;

        int x0 = Math.Clamp((int)Math.Floor(crop.X0 * width), 0, width - 1);
        int x1 = Math.Clamp((int)Math.Ceiling(crop.X1 * width), x0 + 1, width);
        int y0 = Math.Clamp((int)Math.Floor(crop.Y0 * height), 0, height - 1);
        int y1 = Math.Clamp((int)Math.Ceiling(crop.Y1 * height), y0 + 1, height);

        double spanW = Math.Max(1, x1 - x0);
        double spanH = Math.Max(1, y1 - y0);
        double sumW = 0d;
        double sumWL = 0d;
        double sumWL2 = 0d;
        double sumWOklabL = 0d;

        for (int y = y0; y < y1; y++)
        {
            double relY = (y - y0 + 0.5) / spanH;
            int rowBase = y * width;
            for (int x = x0; x < x1; x++)
            {
                int idx = (rowBase + x) * 4;
                if (bgra[idx + 3] < 16) continue;

                double w = 1d;
                if (weightTextZones)
                {
                    double relX = (x - x0 + 0.5) / spanW;
                    if (relX < 0.52 && relY >= 0.10 && relY <= 0.88) w = 1.6;
                    else if (relX > 0.72 && relY < 0.45) w = 1.4;
                }

                byte r = bgra[idx + 2], g = bgra[idx + 1], b = bgra[idx];
                double luma = TextReadabilityMath.PerceptualLuma(r, g, b);
                sumW += w;
                sumWL += w * luma;
                sumWL2 += w * luma * luma;
                if (includeOklabL)
                    sumWOklabL += w * OklchColorMath.RgbToOklch(r, g, b).L;
            }
        }

        if (sumW <= 0d) return RegionVisualStats.DarkCalm;
        double mean = Math.Clamp(sumWL / sumW, 0d, 1d);
        double variance = Math.Max(0d, sumWL2 / sumW - mean * mean);
        double meanOklabL = includeOklabL ? Math.Clamp(sumWOklabL / sumW, 0d, 1d) : -1d;
        return new RegionVisualStats(mean, Math.Clamp(Math.Sqrt(variance), 0d, 1d), meanOklabL);
    }

    internal static NormalizedCropRect ComputeFolderChromeCropRect(NormalizedCropRect bannerCrop)
    {
        if (bannerCrop.Y1 < 0.96)
        {
            double bandH = Math.Max(0.06, bannerCrop.Height * 0.25);
            return new NormalizedCropRect(
                bannerCrop.X0,
                bannerCrop.Y1,
                bannerCrop.X1,
                Math.Clamp(bannerCrop.Y1 + bandH, bannerCrop.Y1, 1d));
        }

        return bannerCrop.SubRect(0.0, 0.72, 1.0, 1.0);
    }

    internal static ArtworkReadabilityStats AnalyzeReadability(
        ReadOnlySpan<byte> bgra,
        int width,
        int height,
        double artworkAspect,
        int focusX,
        int focusY,
        int zoom,
        int railX,
        int railY,
        int railZoom)
    {
        if (width <= 0 || height <= 0 || bgra.Length < width * height * 4)
            return ArtworkReadabilityStats.DarkCalm;

        var bannerCrop = ComputeBannerCropRect(artworkAspect, focusX, focusY, zoom);
        var titleCrop = bannerCrop.SubRect(0.0, 0.12, 0.56, 0.88);
        var captionCrop = bannerCrop.SubRect(0.70, 0.0, 1.0, 0.42);
        var railCrop = ComputeRailCropRect(artworkAspect, railX, railY, railZoom);
        var folderChromeCrop = ComputeFolderChromeCropRect(bannerCrop);

        return new ArtworkReadabilityStats(
            BannerTitle: ComputeRegionStats(bgra, width, height, titleCrop),
            BannerCaption: ComputeRegionStats(bgra, width, height, captionCrop),
            BannerOverall: ComputeRegionStats(bgra, width, height, bannerCrop, weightTextZones: true),
            Rail: ComputeRegionStats(bgra, width, height, railCrop),
            FolderChrome: ComputeRegionStats(bgra, width, height, folderChromeCrop, includeOklabL: true));
    }

    /// <summary>
    /// Computes readability statistics for a built-in scene atlas row or single-row theme image.
    /// </summary>
    internal static ArtworkReadabilityStats AnalyzeAtlasRow(
        ReadOnlySpan<byte> bgra,
        int width,
        int height,
        int row = 0,
        int rows = 1,
        double alignX = 0.69,
        double alignY = 0.52)
    {
        if (width <= 0 || height <= 0 || bgra.Length < width * height * 4)
            return ArtworkReadabilityStats.DarkCalm;

        int safeRows = Math.Max(1, rows);
        int safeRow = Math.Clamp(row, 0, safeRows - 1);
        double rowH = 1d / safeRows;
        double v0 = safeRow * rowH;
        double rowAspect = (double)width / (height * rowH);
        const double viewAspect = 4.8;
        double visW = Math.Clamp(viewAspect / Math.Max(0.1, rowAspect), 0.1, 1d);
        double visH = Math.Clamp(rowAspect / viewAspect, 0.1, 1d);
        double x0 = Math.Clamp((1d - visW) * alignX, 0d, 1d);
        double y0 = Math.Clamp(v0 + (rowH - rowH * visH) * alignY, v0, v0 + rowH);
        var bannerCrop = new NormalizedCropRect(x0, y0, Math.Clamp(x0 + visW, x0, 1d), Math.Clamp(y0 + rowH * visH, y0, 1d));

        var titleCrop = bannerCrop.SubRect(0.0, 0.12, 0.56, 0.88);
        var captionCrop = bannerCrop.SubRect(0.70, 0.0, 1.0, 0.42);
        var folderChromeCrop = bannerCrop.SubRect(0.0, 0.72, 1.0, 1.0);
        return new ArtworkReadabilityStats(
            BannerTitle: ComputeRegionStats(bgra, width, height, titleCrop),
            BannerCaption: ComputeRegionStats(bgra, width, height, captionCrop),
            BannerOverall: ComputeRegionStats(bgra, width, height, bannerCrop, weightTextZones: true),
            Rail: RegionVisualStats.DarkCalm,
            FolderChrome: ComputeRegionStats(bgra, width, height, folderChromeCrop, includeOklabL: true));
    }
}
