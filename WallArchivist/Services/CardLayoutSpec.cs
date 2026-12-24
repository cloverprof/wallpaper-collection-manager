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
    Minimal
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
    internal static readonly ArgbColor FrostedLightMeta = new(0xB3, 0x14, 0x18, 0x1F);
    internal static readonly ArgbColor FrostedLightSolidFallback = new(0xC7, 0xF2, 0xF4, 0xF8);

    internal static readonly ArgbColor FrostedDarkTint = new(0x47, 0x00, 0x00, 0x00);
    internal static readonly ArgbColor FrostedDarkTitle = new(0xFF, 0xF8, 0xFA, 0xFE);
    internal static readonly ArgbColor FrostedDarkMeta = new(0xE6, 0xE6, 0xEE, 0xF8);
    internal static readonly ArgbColor FrostedDarkSolidFallback = new(0xC7, 0x1A, 0x1F, 0x28);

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
        CardDensity.Compact => 12.0,
        CardDensity.Large => 14.0,
        _ => 13.0
    };

    internal static double TitleLineHeight(CardDensity density) => density switch
    {
        CardDensity.Compact => 16.0,
        CardDensity.Large => 19.0,
        _ => 17.5
    };

    internal static double MetaFontSize(CardDensity density) => density switch
    {
        CardDensity.Compact => 11.5,
        CardDensity.Large => 12.5,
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

    internal static bool UsesOverlayInfo(CardInfoLayout layout) => layout != CardInfoLayout.Footer;

    internal static bool RevealsInfoOnlyOnHover(CardInfoLayout layout) => layout == CardInfoLayout.Minimal;

    internal static bool ShowsFolderTopPeek(bool isFolder, CardInfoLayout layout) => isFolder;

    internal static bool IsLightCoverBottom(byte lumaByte) => (lumaByte / 255.0) >= FrostedLightThreshold;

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

    internal static string FormatFolderMetaRight(bool showSize, string? diskSizeLabel, string? sortBadge)
    {
        if (!showSize) return "";
        string? size = !string.IsNullOrWhiteSpace(diskSizeLabel) ? diskSizeLabel.Trim() : null;
        string? sort = !string.IsNullOrWhiteSpace(sortBadge) ? sortBadge.Trim() : null;
        if (size is not null && sort is not null) return $"{size} · {sort}";
        return size ?? sort ?? "";
    }

    internal static bool IsBadgeVisible(bool settingEnabled, string? value) =>
        settingEnabled && !string.IsNullOrWhiteSpace(value);
}
