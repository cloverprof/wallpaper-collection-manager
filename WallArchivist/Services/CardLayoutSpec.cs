using System.Text.Json.Serialization;

namespace WallArchivist.Services;

[JsonConverter(typeof(JsonStringEnumConverter<CardAspectRatio>))]
public enum CardAspectRatio
{
    Square,
    FourThree,
    Widescreen
}

[JsonConverter(typeof(JsonStringEnumConverter<CardInfoLayout>))]
public enum CardInfoLayout
{
    Overlay,
    Footer,
    Minimal,
    CleanOverlay = 3
}

[JsonConverter(typeof(JsonStringEnumConverter<CardDensity>))]
public enum CardDensity
{
    Compact,
    Standard,
    Large
}

internal readonly record struct CardStyleSignature(
    CardAspectRatio AspectRatio,
    CardInfoLayout InfoLayout,
    CardDensity Density,
    int TitleLines,
    bool FillPreviews,
    bool ShowTypeBadge,
    bool ShowSizeBadge,
    bool ShowRatingBadge)
{
    internal static CardStyleSignature From(AppearanceSettings prefs) => new(
        prefs.CardAspectRatio,
        prefs.CardInfoLayout,
        prefs.CardDensity,
        CardLayoutSpec.ResolveTitleMaxLines(prefs.CardTitleLines),
        prefs.FillPreviews,
        prefs.CardShowTypeBadge,
        prefs.CardShowSizeBadge,
        prefs.CardShowRatingBadge);
}

internal readonly record struct CardGridMetrics(
    int Columns,
    double ItemWidth,
    double ArtWidth,
    double ArtHeight,
    double FooterHeight,
    double ItemHeight,
    int DecodeHeight,
    bool CompactViewport);

/// <summary>
/// Pure .NET layout, decode-budget, and badge rules shared by the gallery grid,
/// WallpaperItem rendering, ImageCacheService accounting, and headless unit tests.
/// </summary>
internal static class CardLayoutSpec
{
    internal const double ItemHorizontalMargin = 7.0; // GridViewItem Margin="7,5,7,5" -> 14 DIP horizontal gap
    internal const double ItemVerticalMargin = 5.0;   // GridViewItem Margin="7,5,7,5" -> 10 DIP vertical margin + 4 DIP peek = 14 DIP
    internal const double ItemGutter = ItemHorizontalMargin * 2.0;
    internal const double VerticalMarginGutter = ItemVerticalMargin * 2.0;
    internal const double TopPeekReserve = 4.0; // Uniform top datum reserve; VerticalMarginGutter + TopPeekReserve == ItemGutter (14 DIP)
    internal const double MinArtWidth = 64.0;
    internal const int MinDecodeNormal = 192;
    internal const int MaxDecodeNormal = 384;
    internal const int LowMemoryDecodeCompact = 128;
    internal const int LowMemoryDecodeCap = 160;
    internal const int FrostedDecodeWidth = 48;
    internal const int BottomLumaCacheCapacity = 4096;
    internal const double FrostedLightThreshold = 0.55;

    // Shared theme-uniform frosted-overlay tokens (follows app Light/Dark mode globally, never per-card flipping).
    // Sheer tint alphas + light ~7-8px frost let underlying wallpaper detail stay visible while text stays crisp.
    internal static readonly ArgbColor FrostedLightTint = new(0x52, 0xFF, 0xFF, 0xFF);
    internal static readonly ArgbColor FrostedLightTitle = new(0xFF, 0x14, 0x18, 0x1F);
    internal static readonly ArgbColor FrostedLightMeta = new(0xE0, 0x14, 0x18, 0x1F);
    internal static readonly ArgbColor FrostedLightSolidFallback = new(0xA6, 0xF4, 0xF6, 0xFA);

    internal static readonly ArgbColor FrostedDarkTint = new(0x33, 0x08, 0x0C, 0x14);
    internal static readonly ArgbColor FrostedDarkTitle = new(0xFF, 0xFF, 0xFF, 0xFF);
    internal static readonly ArgbColor FrostedDarkMeta = new(0xE6, 0xFF, 0xFF, 0xFF);
    internal static readonly ArgbColor FrostedDarkSolidFallback = new(0x9E, 0x14, 0x19, 0x22);

    // CleanOverlay ("极净叠加"): eased 8-stop cool-neutral #0B0E14 bottom-45% scrim + #F6F8FB title / solid #E3E7EE meta + tight per-glyph shadows.
    internal const double CleanOverlayBusyMinStdDev = 0.18;
    internal static readonly ArgbColor CleanOverlayTitle = new(0xFF, 0xF6, 0xF8, 0xFB);
    internal static readonly ArgbColor CleanOverlayMeta = new(0xFF, 0xE3, 0xE7, 0xEE);
    internal static readonly ArgbColor CleanOverlayScrimTint = new(0xFF, 0x0B, 0x0E, 0x14);
    internal const double CleanOverlayScrimHeightRatio = 0.45;
    internal const double CleanOverlayBrightLumaThreshold = 0.62;
    internal const double CleanOverlayStandardPeakAlpha = 0.64;
    internal const double CleanOverlayBrightPeakAlpha = 0.74;
    internal static readonly double[] CleanOverlayScrimAlphas =
    [
        0.00, 0.02, 0.06, 0.13, 0.23, 0.36, 0.50, 0.64
    ];
    internal static readonly double[] CleanOverlayBrightScrimAlphas =
    [
        0.00, 0.023, 0.069, 0.150, 0.266, 0.416, 0.578, 0.740
    ];

    internal static bool UsesBrightCoverScrim(byte? packedBottomLuma) =>
        packedBottomLuma is { } packed && UnpackRegionLuma(packed).MeanLuma > CleanOverlayBrightLumaThreshold;

    // TaskbarTextOutline-aligned GPU glyph shadow parameters (settings.ini: shadowStrength=78, blurPasses=1;
    // taskbar_shadow_worker.cpp: black rgb(0,0,0), 1px soft-octagon dilation + [1,2,1] blur + (bUp * 220 >> 8) at +1px).
    // A single BlurRadius=2.6 DropShadow at Offset=0 hides 90%+ behind opaque white strokes; 4 cardinal micro-offsets
    // reuse ONE GetAlphaMask() to approximate 1px morphological dilation + 1 soft drop shadow with zero CPU bitmaps.
    internal const float GlyphShadowMaxOpacity = 0.78f;
    internal const float GlyphShadowMinOpacity = 0.24f;
    internal const float GlyphShadowDefaultOpacity = 0.68f;
    internal const float GlyphShadowBusyFloor = 0.72f;
    internal const float GlyphShadowDropRatio = 220f / 256f;
    internal const float GlyphShadowTightBlurRadius = 1.9f;
    internal const float GlyphShadowTightLayerScale = 0.38f;
    internal const float GlyphShadowDropBlurRadius = 4.6f;
    internal const float GlyphShadowDropOffsetY = 1.4f;
    internal const float GlyphShadowDropLayerScale = 0.38f;
    internal const float GlyphShadowLowMemBlurRadius = 1.9f;
    internal const float GlyphShadowLowMemLayerScale = 0.56f;
    internal const float GlyphShadowOverlayBlurRadius = 2.6f;
    internal const float GlyphShadowOverlayOffsetY = 0.9f;

    internal static readonly (float X, float Y)[] GlyphShadowTightOffsets =
    [
        (-0.85f, 0.0f),
        (0.85f, 0.0f),
        (0.0f, -0.75f),
        (0.0f, 1.0f)
    ];

    internal static readonly (float X, float Y)[] GlyphShadowLowMemOffsets =
    [
        (-0.7f, -0.4f),
        (0.7f, 0.9f)
    ];

    // Subtle single-layer glyph shadow behind Overlay frosted text so tint stays ultra-sheer across all covers.
    internal const float OverlayDarkShadowMinOpacity = 0.22f;
    internal const float OverlayDarkShadowMaxOpacity = 0.64f;
    internal const float OverlayDarkShadowBusyFloor = 0.58f;
    internal const float OverlayLightShadowMinOpacity = 0.14f;
    internal const float OverlayLightShadowMaxOpacity = 0.48f;
    internal const float OverlayLightShadowBusyFloor = 0.44f;

    internal static readonly ArgbColor GlyphShadowColor = new(0xFF, 0x00, 0x00, 0x00);
    internal static readonly ArgbColor GlyphShadowLightHaloColor = new(0xFF, 0xFF, 0xFF, 0xFF);

    // Footer ("题注") adaptive ink x 0.72 so glass text never washes out via TextSecondaryBrush.
    internal static readonly ArgbColor FooterDarkInkMeta = new(0xB8, 0x14, 0x18, 0x1F);
    internal static readonly ArgbColor FooterLightInkMeta = new(0xB8, 0xFF, 0xFF, 0xFF);

    internal static readonly ArgbColor FrostedTopHighlight = new(0x33, 0xFF, 0xFF, 0xFF);
    internal static readonly ArgbColor HoverBorderDark = new(96, 255, 255, 255);
    internal static readonly ArgbColor HoverBorderLight = new(64, 0, 0, 0);

    private static readonly int[] NormalDecodeBuckets = [192, 256, 320, 384];

    internal static double PreferredSlotWidth(CardDensity density) => density switch
    {
        CardDensity.Compact => 176.0,
        CardDensity.Large => 272.0,
        _ => 216.0
    };

    internal static double ArtHeightRatio(CardAspectRatio aspect) => aspect switch
    {
        CardAspectRatio.FourThree => 0.75,
        CardAspectRatio.Widescreen => 9.0 / 16.0,
        _ => 1.0
    };

    internal static bool NeedsDimensionUpdate(double current, double target) =>
        !double.IsFinite(current) || Math.Abs(current - target) > 0.5;

    internal static int ResolveTitleMaxLines(int configuredLines) => Math.Clamp(configuredLines, 1, 2);

    internal static int ComputeTileRadius(int themeRadius) => Math.Clamp(themeRadius, 6, 12);

    internal static double MetadataBarHeight(CardInfoLayout layout, int titleLines, CardDensity density, bool hasFolders = false)
    {
        if (layout != CardInfoLayout.Footer) return 0.0;
        int lines = ResolveTitleMaxLines(titleLines);
        if (!hasFolders)
        {
            var (sTop, sBottom) = SingleFooterPadding(density);
            double singleRequired = sTop
                                    + sBottom
                                    + (lines * TitleLineHeight(density))
                                    + SingleMetaSpacing(density)
                                    + SingleMetaRowMinHeight(density);
            return Math.Ceiling(singleRequired);
        }

        var (top, bottom) = FolderFooterPadding(density);
        double required = top
                          + bottom
                          + (lines * FolderTitleLineHeight(density))
                          + FolderMetaSpacing(density)
                          + FolderMetaRowMinHeight(density);
        return Math.Ceiling(required);
    }

    internal static double TitleFontSize(CardDensity density) => density switch
    {
        CardDensity.Compact => 13.0,
        CardDensity.Large => 15.0,
        _ => 14.0
    };

    internal static double TitleLineHeight(CardDensity density) => density switch
    {
        CardDensity.Compact => 18.0,
        CardDensity.Large => 21.0,
        _ => 19.0
    };

    internal static double MetaFontSize(CardDensity density) => density switch
    {
        CardDensity.Compact => 11.0,
        CardDensity.Large => 13.0,
        _ => 12.0
    };

    internal static double SingleMetaRowMinHeight(CardDensity density) => density switch
    {
        CardDensity.Compact => 16.0,
        CardDensity.Large => 18.0,
        _ => 17.0
    };

    internal static double SingleMetaSpacing(CardDensity density) => 3.0;

    internal static (double Top, double Bottom) SingleFooterPadding(CardDensity density) => density switch
    {
        CardDensity.Compact => (6.0, 4.0),
        CardDensity.Large => (8.0, 5.0),
        _ => (7.0, 4.0)
    };

    // Folder/category cards prioritize scannable titles over pure artwork browsing.
    internal static double FolderTitleFontSize(CardDensity density) => density switch
    {
        CardDensity.Compact => 18.0,
        CardDensity.Large => 23.0,
        _ => 20.0
    };

    // >= 1.30x em-box prevents BlockLineHeight from clipping YaHei UI Bold CJK strokes or Latin descenders.
    internal static double FolderTitleLineHeight(CardDensity density) => density switch
    {
        CardDensity.Compact => 24.0,
        CardDensity.Large => 30.0,
        _ => 26.0
    };

    internal static double FolderMetaFontSize(CardDensity density) => density switch
    {
        CardDensity.Compact => 13.0,
        CardDensity.Large => 15.0,
        _ => 14.0
    };

    internal static double FolderMetaRowMinHeight(CardDensity density) => density switch
    {
        CardDensity.Compact => 18.0,
        CardDensity.Large => 21.0,
        _ => 19.0
    };

    internal static double FolderMetaSpacing(CardDensity density) =>
        density == CardDensity.Large ? 4.0 : 3.0;

    internal static (double Top, double Bottom) SingleOverlayPadding(CardDensity density) => density switch
    {
        CardDensity.Compact => (7.0, 6.0),
        CardDensity.Large => (9.0, 8.0),
        _ => (8.0, 7.0)
    };

    internal static (double Top, double Bottom) FolderOverlayPadding(CardDensity density) => density switch
    {
        CardDensity.Compact => (6.0, 6.0),
        CardDensity.Large => (8.0, 7.0),
        _ => (7.0, 6.0)
    };

    internal static (double Top, double Bottom) FolderFooterPadding(CardDensity density) => density switch
    {
        CardDensity.Compact => (6.0, 4.0),
        CardDensity.Large => (8.0, 5.0),
        _ => (7.0, 4.0)
    };

    internal static double OverlayMetaMinHeight(
        int titleLines,
        CardDensity density,
        bool isFolder,
        CardAspectRatio aspect = CardAspectRatio.Square)
    {
        int lines = ResolveTitleMaxLines(titleLines);
        if (!isFolder)
        {
            var (top, bottom) = SingleOverlayPadding(density);
            double gap = density == CardDensity.Large ? 3.0 : 2.0;
            double metaH = density switch
            {
                CardDensity.Compact => 16.0,
                CardDensity.Large => 17.5,
                _ => 16.5
            };
            return Math.Ceiling(top + bottom + (lines * TitleLineHeight(density)) + gap + metaH);
        }

        var (folderTop, folderBottom) = FolderOverlayPadding(density);
        return Math.Ceiling(folderTop
                            + folderBottom
                            + (lines * FolderTitleLineHeight(density))
                            + FolderMetaSpacing(density)
                            + FolderMetaRowMinHeight(density));
    }

    internal static bool UsesOverlayInfo(CardInfoLayout layout) => layout != CardInfoLayout.Footer;

    internal static bool UsesFrostedBand(CardInfoLayout layout) =>
        layout is CardInfoLayout.Overlay or CardInfoLayout.Minimal;

    internal static bool IsCleanOverlay(CardInfoLayout layout) => layout == CardInfoLayout.CleanOverlay;

    internal static bool RevealsInfoOnlyOnHover(CardInfoLayout layout) => layout == CardInfoLayout.Minimal;

    internal static bool ShowsFolderTopPeek(bool isFolder, CardInfoLayout layout) => isFolder;

    internal static bool IsLightCoverBottom(byte lumaByte) => (lumaByte / 255.0) >= FrostedLightThreshold;

    internal static byte PackRegionLuma(double meanLuma, double stdDev)
    {
        double safeMean = double.IsFinite(meanLuma) ? Math.Clamp(meanLuma, 0.0, 1.0) : 0.0;
        double safeStd = double.IsFinite(stdDev) ? Math.Clamp(stdDev, 0.0, 1.0) : 0.0;
        int luma7 = Math.Clamp((int)Math.Round(safeMean * 127.0), 0, 127);
        int busyBit = safeStd >= CleanOverlayBusyMinStdDev ? 1 : 0;
        return (byte)((luma7 << 1) | busyBit);
    }

    internal static (double MeanLuma, bool IsBusy) UnpackRegionLuma(byte packed) =>
        ((packed >> 1) / 127.0, (packed & 1) != 0);

    internal static bool IsLightCoverBottomPacked(byte packed) =>
        UnpackRegionLuma(packed).MeanLuma >= FrostedLightThreshold;

    /// <summary>
    /// Smoothly and monotonically scales CleanOverlay tight glyph shadow opacity from the 1-byte
    /// bottom-left sample (0.24 on pure black up to TaskbarTextOutline's 0.78 on pure white).
    /// High-variance covers (busy bit set, σ >= 0.18) enforce a 0.72 floor to protect strokes over bright patches.
    /// </summary>
    internal static float ResolveGlyphShadowOpacity(byte? packedSample)
    {
        if (packedSample is not { } packed) return GlyphShadowDefaultOpacity;
        var (mean, isBusy) = UnpackRegionLuma(packed);
        double t = Math.Clamp(mean, 0.0, 1.0);
        float baseOpacity = (float)(GlyphShadowMinOpacity + ((GlyphShadowMaxOpacity - GlyphShadowMinOpacity) * t));
        return isBusy ? Math.Max(baseOpacity, GlyphShadowBusyFloor) : baseOpacity;
    }

    internal const double BrightCoverShadowBoostThreshold = 0.72;
    internal const float BrightCoverTitleShadowOpacity = 0.86f;
    internal const float BrightCoverMetaShadowOpacity = 0.92f;

    /// <summary>
    /// Boosts CleanOverlay tight glyph shadow strength specifically on bright (MeanLuma >= 0.72) or
    /// high-variance busy covers so white titles and size badges stay legible without darkening normal covers.
    /// </summary>
    internal static (float TitleOpacity, float MetaOpacity) ResolveCleanOverlayShadowOpacities(byte? packedSample)
    {
        float baseOpacity = ResolveGlyphShadowOpacity(packedSample);
        if (packedSample is not { } packed)
            return (baseOpacity, baseOpacity);
        var (mean, isBusy) = UnpackRegionLuma(packed);
        if (mean >= BrightCoverShadowBoostThreshold || isBusy)
            return (Math.Max(baseOpacity, BrightCoverTitleShadowOpacity), Math.Max(baseOpacity, BrightCoverMetaShadowOpacity));
        return (baseOpacity, baseOpacity);
    }

    internal static float ResolveGlyphShadowDropOpacity(float tightOpacity) =>
        Math.Clamp(tightOpacity, 0f, 1f) * GlyphShadowDropRatio;

    /// <summary>
    /// Subtle single-layer glyph shadow opacity behind theme-uniform Overlay frosted text.
    /// Dark mode scales up with cover luma (black shadow under white ink);
    /// Light mode scales down with cover luma (soft white halo under dark ink on dark covers).
    /// </summary>
    internal static float ResolveOverlayGlyphShadowOpacity(byte? packedSample, bool isLightTheme)
    {
        if (packedSample is not { } packed)
            return isLightTheme ? 0.30f : 0.36f;

        var (mean, isBusy) = UnpackRegionLuma(packed);
        double t = Math.Clamp(mean, 0.0, 1.0);
        if (isLightTheme)
        {
            double inv = 1.0 - t;
            float baseLight = (float)(OverlayLightShadowMinOpacity + ((OverlayLightShadowMaxOpacity - OverlayLightShadowMinOpacity) * inv));
            return isBusy ? Math.Max(baseLight, OverlayLightShadowBusyFloor) : baseLight;
        }

        float baseDark = (float)(OverlayDarkShadowMinOpacity + ((OverlayDarkShadowMaxOpacity - OverlayDarkShadowMinOpacity) * t));
        return isBusy ? Math.Max(baseDark, OverlayDarkShadowBusyFloor) : baseDark;
    }

    /// <summary>
    /// Samples the actual text landing zone (bottom 30% x left 75%; rows 22..31, cols 0..23 on a 32x32 thumbnail)
    /// and packs mean perceptual luma (high 7 bits) + busy flag σ >= 0.18 (low 1 bit) into a single byte.
    /// </summary>
    internal static byte? ComputeBottomLeftRegionStats(ReadOnlySpan<byte> bgra, int width, int height)
    {
        if (width <= 0 || height <= 0) return null;
        int required = checked(width * height * 4);
        if (bgra.Length < required) return null;

        int startY = Math.Clamp((int)Math.Floor(height * 0.70), 0, height - 1);
        int endX = Math.Clamp((int)Math.Ceiling(width * 0.75), 1, width);
        double sum = 0.0;
        double sumSq = 0.0;
        int count = 0;

        for (int y = startY; y < height; y++)
        {
            int rowOffset = y * width * 4;
            for (int x = 0; x < endX; x++)
            {
                int i = rowOffset + (x * 4);
                if (bgra[i + 3] < 16) continue;
                double luma = TextReadabilityMath.PerceptualLuma(bgra[i + 2], bgra[i + 1], bgra[i]);
                sum += luma;
                sumSq += luma * luma;
                count++;
            }
        }

        if (count == 0) return null;
        double mean = sum / count;
        double variance = Math.Max(0.0, (sumSq / count) - (mean * mean));
        return PackRegionLuma(mean, Math.Sqrt(variance));
    }

    internal static byte? ComputeBottomStripLuma(ReadOnlySpan<byte> bgra, int width, int height, int sampleRows = 3)
    {
        if (width <= 0 || height <= 0 || sampleRows <= 0) return null;
        int required = checked(width * height * 4);
        if (bgra.Length < required) return null;

        int rows = Math.Min(sampleRows, height);
        int startY = height - rows;
        double sum = 0.0;
        int count = 0;

        for (int y = startY; y < height; y++)
        {
            int rowOffset = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                int i = rowOffset + (x * 4);
                byte a = bgra[i + 3];
                if (a < 16) continue;
                byte b = bgra[i];
                byte g = bgra[i + 1];
                byte r = bgra[i + 2];
                sum += TextReadabilityMath.PerceptualLuma(r, g, b);
                count++;
            }
        }

        if (count == 0) return null;
        return (byte)Math.Clamp((int)Math.Round((sum / count) * 255.0), 0, 255);
    }

    internal static int ComputeDecodeHeight(
        double artHeightLogical,
        double artWidthLogical,
        CardAspectRatio aspect,
        double rasterizationScale,
        bool lowMemory)
    {
        double scale = double.IsFinite(rasterizationScale) ? Math.Clamp(rasterizationScale, 1.0, 1.75) : 1.0;
        double safeHeight = double.IsFinite(artHeightLogical) ? Math.Max(MinArtWidth, artHeightLogical) : MinArtWidth;
        double safeWidth = double.IsFinite(artWidthLogical) ? Math.Max(MinArtWidth, artWidthLogical) : MinArtWidth;
        // For square covers, ensure height matches width; for wide/4:3 covers, height governs DecodePixelHeight.
        double logicalTarget = aspect == CardAspectRatio.Square ? Math.Max(safeHeight, safeWidth) : safeHeight;
        int physicalPx = (int)Math.Ceiling(logicalTarget * scale);

        if (lowMemory)
            return physicalPx <= LowMemoryDecodeCompact ? LowMemoryDecodeCompact : LowMemoryDecodeCap;

        foreach (int bucket in NormalDecodeBuckets)
        {
            if (physicalPx <= bucket) return bucket;
        }
        return MaxDecodeNormal;
    }

    internal static long EstimateStaticBytes(int decodeHeight, CardAspectRatio aspect)
    {
        long h = Math.Max(64, decodeHeight);
        double widthFactor = aspect switch
        {
            CardAspectRatio.FourThree => 4.0 / 3.0,
            CardAspectRatio.Widescreen => 16.0 / 9.0,
            _ => 1.0
        };
        long w = Math.Max(64, (long)Math.Round(h * widthFactor));
        return w * h * 4;
    }

    internal static CardGridMetrics ComputeGridMetrics(
        double viewportWidth,
        double leftPadding,
        double rightPadding,
        double scrollbarWidth,
        AppearanceSettings prefs,
        double rasterizationScale = 1.0,
        bool hasFolders = false)
    {
        double available = Math.Max(MinArtWidth + ItemGutter, viewportWidth - leftPadding - rightPadding - scrollbarWidth);
        bool compactViewport = viewportWidth < 465.0;
        double preferred = PreferredSlotWidth(prefs.CardDensity);
        int columns = compactViewport && available >= 220.0
            ? 2
            : Math.Max(1, (int)Math.Round(available / preferred));
        double itemWidth = Math.Floor(available / columns);
        double artWidth = Math.Max(MinArtWidth, itemWidth - ItemGutter);
        double artHeight = Math.Floor(artWidth * ArtHeightRatio(prefs.CardAspectRatio));
        double footerHeight = MetadataBarHeight(prefs.CardInfoLayout, prefs.CardTitleLines, prefs.CardDensity, hasFolders);
        double itemHeight = artHeight + footerHeight + TopPeekReserve + VerticalMarginGutter;
        int decodeHeight = ComputeDecodeHeight(artHeight, artWidth, prefs.CardAspectRatio, rasterizationScale, prefs.LowMemory);
        return new CardGridMetrics(columns, itemWidth, artWidth, artHeight, footerHeight, itemHeight, decodeHeight, compactViewport);
    }

    internal static string FormatWallpaperTypeLabel(string? wallpaperType)
    {
        if (string.IsNullOrWhiteSpace(wallpaperType)) return "";
        return wallpaperType.Trim().ToLowerInvariant() switch
        {
            "scene" => UiText.Get("场景"),
            "video" => UiText.Get("视频"),
            "web" => UiText.Get("网页"),
            "application" => UiText.Get("应用"),
            "image" => UiText.Get("图片"),
            _ => ""
        };
    }

    internal static string FormatRatingText(ArchiveRating rating) =>
        RatingLabels.Badge(rating);

    internal static string FormatRatingText(WallpaperContentRating rating) =>
        RatingLabels.WorkshopBadge(rating);

    internal static string FormatSingleMetaLeft(
        bool showType,
        string? typeLabel,
        bool showSize,
        string? diskSizeLabel,
        bool showRating,
        ArchiveRating rating)
    {
        string? part1 = showType && !string.IsNullOrWhiteSpace(typeLabel) ? typeLabel.Trim() : null;
        string? part2 = showSize && !string.IsNullOrWhiteSpace(diskSizeLabel) ? diskSizeLabel.Trim() : null;
        string ratingText = showRating ? FormatRatingText(rating) : "";
        string? part3 = ratingText.Length > 0 ? ratingText : null;

        if (part1 is null && part2 is null && part3 is null) return "";
        if (part1 is not null && part2 is null && part3 is null) return part1;
        if (part1 is null && part2 is not null && part3 is null) return part2;
        if (part1 is null && part2 is null && part3 is not null) return part3;

        var parts = new List<string>(3);
        if (part1 is not null) parts.Add(part1);
        if (part2 is not null) parts.Add(part2);
        if (part3 is not null) parts.Add(part3);
        return string.Join(" · ", parts);
    }

    internal static string FormatSingleMetaLeft(
        bool showType,
        string? typeLabel,
        bool showSize,
        string? diskSizeLabel,
        bool showRating,
        WallpaperContentRating rating) =>
        FormatSingleMetaLeft(showType, typeLabel, showSize, diskSizeLabel, showRating, WallpaperContentRatings.ToArchiveRating(rating));

    /// <summary>
    /// Secondary sort metric shares the CardShowSizeBadge toggle ("显示大小或排序指标"):
    /// disk size sits on the left via DiskSizeLabel, while non-size sort metrics (subs/favs/score/date) sit on the right.
    /// </summary>
    internal static string FormatSingleMetaRight(bool showSize, string? sortBadge) =>
        showSize && !string.IsNullOrWhiteSpace(sortBadge) ? sortBadge.Trim() : "";

    internal static string FormatSingleMetaInline(
        bool showType,
        string? typeLabel,
        bool showSize,
        string? diskSizeLabel,
        bool showRating,
        ArchiveRating rating,
        string? sortBadge)
    {
        string left = FormatSingleMetaLeft(showType, typeLabel, showSize, diskSizeLabel, showRating, rating);
        string right = FormatSingleMetaRight(showSize, sortBadge);
        if (left.Length > 0 && right.Length > 0) return $"{left} · {right}";
        return left.Length > 0 ? left : right;
    }

    internal static string FormatSingleMetaInline(
        bool showType,
        string? typeLabel,
        bool showSize,
        string? diskSizeLabel,
        bool showRating,
        WallpaperContentRating rating,
        string? sortBadge) =>
        FormatSingleMetaInline(showType, typeLabel, showSize, diskSizeLabel, showRating, WallpaperContentRatings.ToArchiveRating(rating), sortBadge);

    internal static string FormatFolderMetaRight(bool showSize, string? diskSizeLabel, string? sortBadge)
    {
        if (!showSize) return "";
        string? size = !string.IsNullOrWhiteSpace(diskSizeLabel) ? diskSizeLabel.Trim() : null;
        string? sort = !string.IsNullOrWhiteSpace(sortBadge) ? sortBadge.Trim() : null;
        if (size is not null && sort is not null) return $"{size} · {sort}";
        return size ?? sort ?? "";
    }

    internal static string FormatFolderMetaInline(string? shortCountLabel, bool showSize, string? diskSizeLabel, string? sortBadge)
    {
        string count = !string.IsNullOrWhiteSpace(shortCountLabel) ? shortCountLabel.Trim() : "";
        string right = FormatFolderMetaRight(showSize, diskSizeLabel, sortBadge);
        if (count.Length > 0 && right.Length > 0) return $"{count} · {right}";
        return count.Length > 0 ? count : right;
    }

    internal readonly record struct SingleCardMetaSlots(
        string TypeToken,
        string SizeToken,
        bool BoldSize,
        RatingTokenParts TrailingLeftRating,
        string RightSortBadge,
        RatingTokenParts RightRating)
    {
        internal bool HasLeft =>
            TypeToken.Length > 0 || SizeToken.Length > 0 || TrailingLeftRating.HasValue;

        internal bool HasRight =>
            RightSortBadge.Length > 0 || RightRating.HasValue;
    }

    /// <summary>
    /// Opus §1 MainPage card grammar:
    /// - MetaLeft = "{Type} · {Size}" (size goes SemiBold when sorted by disk size).
    /// - MetaRight = non-G rating ink token (hidden for G/Unknown).
    /// - When sorted by date/subs/favs, that sort value takes MetaRight and any non-G rating moves to a 3rd MetaLeft token.
    /// </summary>
    internal static SingleCardMetaSlots ResolveSingleCardMetaSlots(
        bool showType,
        string? typeLabel,
        bool showSize,
        string? diskSizeLabel,
        bool showRating,
        ArchiveRating rating,
        string? sortBadge,
        bool sortedByDiskSize)
    {
        string type = showType && !string.IsNullOrWhiteSpace(typeLabel) ? typeLabel.Trim() : "";
        string size = showSize && !string.IsNullOrWhiteSpace(diskSizeLabel) ? diskSizeLabel.Trim() : "";
        string rightSort = showSize && !string.IsNullOrWhiteSpace(sortBadge) ? sortBadge.Trim() : "";
        var ratingToken = showRating ? MetricFormat.RatingToken(rating) : RatingTokenParts.Empty;

        if (rightSort.Length > 0)
        {
            return new SingleCardMetaSlots(
                TypeToken: type,
                SizeToken: size,
                BoldSize: false,
                TrailingLeftRating: ratingToken,
                RightSortBadge: rightSort,
                RightRating: RatingTokenParts.Empty);
        }

        return new SingleCardMetaSlots(
            TypeToken: type,
            SizeToken: size,
            BoldSize: sortedByDiskSize && size.Length > 0,
            TrailingLeftRating: RatingTokenParts.Empty,
            RightSortBadge: "",
            RightRating: ratingToken);
    }

    internal static bool IsBadgeVisible(bool settingEnabled, string? value) =>
        settingEnabled && !string.IsNullOrWhiteSpace(value);
}
