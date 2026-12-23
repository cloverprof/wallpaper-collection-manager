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
    internal const double ItemGutter = 12.0; // GridViewItem Margin="6" on each side
    internal const double TopPeekReserve = 4.0; // Uniform top datum reserve for subtle folder stack lip
    internal const double MinArtWidth = 64.0;
    internal const int MinDecodeNormal = 192;
    internal const int MaxDecodeNormal = 384;
    internal const int LowMemoryDecodeCompact = 128;
    internal const int LowMemoryDecodeCap = 160;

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
        bool compact = density == CardDensity.Compact;
        if (!hasFolders)
        {
            // Include 1 DIP top divider border + padding + title line(s) + spacing + 16 DIP meta row without clipping.
            return lines <= 1
                ? (compact ? 48.0 : 52.0)
                : (compact ? 64.0 : 70.0);
        }

        var (top, bottom) = FolderFooterPadding(density);
        double required = 1.0
                          + top + bottom
                          + (lines * FolderTitleLineHeight(density))
                          + FolderMetaSpacing(density)
                          + FolderMetaRowMinHeight(density);
        return Math.Ceiling(required);
    }

    internal static double TitleFontSize(CardDensity density) =>
        density == CardDensity.Compact ? 12.0 : 13.0;

    internal static double TitleLineHeight(CardDensity density) =>
        density == CardDensity.Compact ? 16.0 : 17.5;

    internal static double MetaFontSize(CardDensity density) =>
        density == CardDensity.Compact ? 10.5 : 11.0;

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
        CardDensity.Compact => 12.0,
        CardDensity.Large => 13.0,
        _ => 12.5
    };

    internal static double FolderMetaRowMinHeight(CardDensity density) =>
        density == CardDensity.Compact ? 17.0 : 18.0;

    internal static double FolderMetaSpacing(CardDensity density) =>
        density == CardDensity.Large ? 4.0 : 3.0;

    internal static (double Top, double Bottom) FolderOverlayPadding(
        CardDensity density,
        CardAspectRatio aspect = CardAspectRatio.Square) => (density, aspect) switch
    {
        (CardDensity.Compact, CardAspectRatio.Widescreen) => (11.0, 6.0),
        (CardDensity.Standard, CardAspectRatio.Widescreen) => (16.0, 7.0),
        (CardDensity.Large, CardAspectRatio.Widescreen) => (24.0, 9.0),
        (CardDensity.Compact, _) => (19.0, 7.0),
        (CardDensity.Large, _) => (28.0, 10.0),
        _ => (25.0, 9.0)
    };

    internal static (double Top, double Bottom) FolderFooterPadding(CardDensity density) => density switch
    {
        CardDensity.Compact => (6.0, 6.0),
        CardDensity.Large => (8.0, 8.0),
        _ => (7.0, 7.0)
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
            double top = density == CardDensity.Compact ? 24.0 : 28.0;
            double bottom = density == CardDensity.Compact ? 7.0 : 8.0;
            return top + bottom + (lines * TitleLineHeight(density)) + 3.0 + 16.0;
        }

        var (folderTop, folderBottom) = FolderOverlayPadding(density, aspect);
        return folderTop
               + folderBottom
               + (lines * FolderTitleLineHeight(density))
               + FolderMetaSpacing(density)
               + FolderMetaRowMinHeight(density);
    }

    internal static bool UsesOverlayInfo(CardInfoLayout layout) => layout != CardInfoLayout.Footer;

    internal static bool RevealsInfoOnlyOnHover(CardInfoLayout layout) => layout == CardInfoLayout.Minimal;

    internal static bool ShowsFolderTopPeek(bool isFolder, CardInfoLayout layout) =>
        isFolder && layout != CardInfoLayout.Footer;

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
        double itemHeight = artHeight + footerHeight + TopPeekReserve + ItemGutter;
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

    internal static bool IsBadgeVisible(bool settingEnabled, string? value) =>
        settingEnabled && !string.IsNullOrWhiteSpace(value);
}
