using System.Text.Json.Serialization;

namespace WallArchivist.Services;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CardAspectRatio
{
    Square,
    FourThree,
    Widescreen
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CardInfoLayout
{
    Overlay,
    Footer,
    Minimal,
    CleanOverlay = 3
}

[JsonConverter(typeof(JsonStringEnumConverter))]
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
    internal const int FrostedDecodeWidth = 20;
    internal const int BottomLumaCacheCapacity = 4096;
    internal const double FrostedLightThreshold = 0.55;

    // Shared static frosted-overlay & hover tokens (zero #070B12 black scrim, zero per-card brushes).
    internal static readonly ArgbColor FrostedLightTint = new(0x59, 0xFF, 0xFF, 0xFF);
    internal static readonly ArgbColor FrostedLightTitle = new(0xFF, 0x14, 0x18, 0x1F);
    internal static readonly ArgbColor FrostedLightMeta = new(0xDE, 0x14, 0x18, 0x1F);
    internal static readonly ArgbColor FrostedLightSolidFallback = new(0xC7, 0xF2, 0xF4, 0xF8);

    internal static readonly ArgbColor FrostedDarkTint = new(0x47, 0x00, 0x00, 0x00);
    internal static readonly ArgbColor FrostedDarkTitle = new(0xFF, 0xF8, 0xFA, 0xFE);
    internal static readonly ArgbColor FrostedDarkMeta = new(0xE6, 0xE6, 0xEE, 0xF8);
    internal static readonly ArgbColor FrostedDarkSolidFallback = new(0xC7, 0x1A, 0x1F, 0x28);

    // CleanOverlay ("极净叠加"): 1-byte packed (7-bit μ + 1-bit busy σ >= 0.18), 3 tiers, single shared 64x32 feathered scrim.
    internal const double CleanOverlayDarkMaxLuma = 0.45;
    internal const double CleanOverlayLightMinLuma = 0.62;
    internal const double CleanOverlayBusyMinStdDev = 0.18;
    internal const int CleanOverlayScrimWidth = 64;
    internal const int CleanOverlayScrimHeight = 32;
    internal const int CleanOverlayScrimCoreMinX = 8;
    internal const int CleanOverlayScrimCoreMaxX = 55;
    internal const int CleanOverlayScrimCoreMinY = 8;
    internal const int CleanOverlayScrimCoreMaxY = 23;
    internal const byte CleanOverlayScrimCoreAlpha = 158;
    internal static readonly ArgbColor CleanOverlayScrimColor = new(CleanOverlayScrimCoreAlpha, 0x0A, 0x0F, 0x18);
    internal static readonly ArgbColor CleanOverlayDarkTitle = new(0xFF, 0xFF, 0xFF, 0xFF);
    internal static readonly ArgbColor CleanOverlayDarkMeta = new(0xDB, 0xFF, 0xFF, 0xFF);
    internal static readonly ArgbColor CleanOverlayLightTitle = new(0xFF, 0x14, 0x18, 0x1F);
    internal static readonly ArgbColor CleanOverlayLightMeta = new(0xD9, 0x14, 0x18, 0x1F);
    internal static readonly ArgbColor CleanOverlayScrimTitle = new(0xFF, 0xFF, 0xFF, 0xFF);
    internal static readonly ArgbColor CleanOverlayScrimMeta = new(0xE6, 0xFF, 0xFF, 0xFF);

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
        CardDensity.Compact => 12.5,
        CardDensity.Large => 15.0,
        _ => 13.5
    };

    internal static double TitleLineHeight(CardDensity density) => density switch
    {
        CardDensity.Compact => 17.0,
        CardDensity.Large => 20.25,
        _ => 18.25
    };

    internal static double MetaFontSize(CardDensity density) => density switch
    {
        CardDensity.Compact => 11.5,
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
        CardDensity.Compact => 17.0,
        CardDensity.Large => 23.0,
        _ => 20.0
    };

    // >= 1.30x em-box prevents BlockLineHeight from clipping YaHei UI Bold CJK strokes or Latin descenders.
    internal static double FolderTitleLineHeight(CardDensity density) => density switch
    {
        CardDensity.Compact => 22.5,
        CardDensity.Large => 30.0,
        _ => 26.0
    };

    internal static double FolderMetaFontSize(CardDensity density) => density switch
    {
        CardDensity.Compact => 12.5,
        CardDensity.Large => 14.5,
        _ => 13.5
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

    internal enum CleanOverlayTier
    {
        Scrim,
        DarkCalm,
        LightCalm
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

    internal static CleanOverlayTier ResolveCleanOverlayTier(byte? packedSample)
    {
        if (packedSample is not { } packed) return CleanOverlayTier.Scrim;
        var (mean, isBusy) = UnpackRegionLuma(packed);
        if (isBusy) return CleanOverlayTier.Scrim;
        if (mean <= CleanOverlayDarkMaxLuma) return CleanOverlayTier.DarkCalm;
        if (mean >= CleanOverlayLightMinLuma) return CleanOverlayTier.LightCalm;
        return CleanOverlayTier.Scrim;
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

    /// <summary>
    /// Builds the single shared 64x32 BGRA8 premultiplied feathered scrim sprite for CleanOverlay:
    /// #0A0F18 core (alpha 158) across x 8..55, y 8..23 fading outward with smoothstep to 0 at edges.
    /// </summary>
    internal static byte[] BuildCleanOverlayScrimBgra()
    {
        const int w = CleanOverlayScrimWidth;
        const int h = CleanOverlayScrimHeight;
        var buffer = new byte[w * h * 4];
        double leftSpan = CleanOverlayScrimCoreMinX;
        double rightSpan = (w - 1) - CleanOverlayScrimCoreMaxX;
        double topSpan = CleanOverlayScrimCoreMinY;
        double bottomSpan = (h - 1) - CleanOverlayScrimCoreMaxY;

        for (int y = 0; y < h; y++)
        {
            double dy = y < CleanOverlayScrimCoreMinY
                ? (CleanOverlayScrimCoreMinY - y) / topSpan
                : (y > CleanOverlayScrimCoreMaxY ? (y - CleanOverlayScrimCoreMaxY) / bottomSpan : 0.0);
            int rowOffset = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                double dx = x < CleanOverlayScrimCoreMinX
                    ? (CleanOverlayScrimCoreMinX - x) / leftSpan
                    : (x > CleanOverlayScrimCoreMaxX ? (x - CleanOverlayScrimCoreMaxX) / rightSpan : 0.0);
                double dist = Math.Clamp(Math.Sqrt((dx * dx) + (dy * dy)), 0.0, 1.0);
                double t = 1.0 - dist;
                double smooth = t * t * (3.0 - (2.0 * t));
                byte a = (byte)Math.Clamp((int)Math.Round(CleanOverlayScrimCoreAlpha * smooth), 0, 255);
                int idx = rowOffset + (x * 4);
                // WriteableBitmap expects premultiplied BGRA8.
                buffer[idx] = (byte)Math.Round((CleanOverlayScrimColor.B * a) / 255.0);
                buffer[idx + 1] = (byte)Math.Round((CleanOverlayScrimColor.G * a) / 255.0);
                buffer[idx + 2] = (byte)Math.Round((CleanOverlayScrimColor.R * a) / 255.0);
                buffer[idx + 3] = a;
            }
        }
        return buffer;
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

    internal static string FormatRatingText(WallpaperContentRating rating) => rating switch
    {
        WallpaperContentRating.Mature => "R18",
        WallpaperContentRating.Questionable => "PG-13",
        _ => ""
    };

    internal static string FormatSingleMetaLeft(
        bool showType,
        string? typeLabel,
        bool showSize,
        string? diskSizeLabel,
        bool showRating,
        WallpaperContentRating rating)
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
        WallpaperContentRating rating,
        string? sortBadge)
    {
        string left = FormatSingleMetaLeft(showType, typeLabel, showSize, diskSizeLabel, showRating, rating);
        string right = FormatSingleMetaRight(showSize, sortBadge);
        if (left.Length > 0 && right.Length > 0) return $"{left} · {right}";
        return left.Length > 0 ? left : right;
    }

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

    internal static bool IsBadgeVisible(bool settingEnabled, string? value) =>
        settingEnabled && !string.IsNullOrWhiteSpace(value);
}
