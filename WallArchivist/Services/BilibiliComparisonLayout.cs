namespace WallArchivist.Services;

internal enum PreviewPurpose
{
    BiliScan,
    BiliList,
    BiliListHd,
    WorkshopList,
    InspectorTwoPane,
    InspectorThreePane
}

internal readonly record struct DecodeTarget(
    int PixelWidth,
    int PixelHeight,
    PreviewPurpose Purpose)
{
    public bool UsesFullResolutionAsset => Purpose is PreviewPurpose.InspectorTwoPane or PreviewPurpose.InspectorThreePane;
    public bool UsesHdBiliAsset => Purpose is PreviewPurpose.BiliListHd or PreviewPurpose.InspectorTwoPane or PreviewPurpose.InspectorThreePane;
}

internal readonly record struct ComparisonRowLayout(
    double RowMaxWidth,
    double SourceWidth,
    double SourceHeight,
    double CandidateAreaWidth,
    int VisibleSlots,
    double ColumnWidth,
    double SquareSide,
    double MetricWidth);

/// <summary>
/// Responsive geometry and explicit decode sizing for the Bilibili Harvest Workbench V2
/// (Astra Section 2.3/2.5 + Opus #437 locked corrections #1 &amp; #2).
/// </summary>
internal static class BilibiliComparisonLayout
{
    public const double MetricColumnWidth = 96.0;
    public const double CoverMetricGap = 8.0;
    public const double CandidateGap = 16.0;
    public const double SourceToCandidatesGap = 16.0;
    public const double MinSquareSide = 168.0;
    public const double MaxSquareSide = 240.0;
    public const double MinFourthColumnSquareSide = 184.0;
    public const double DefaultRowMaxWidth = 1552.0;
    public const double UltraWideRowMaxWidth = 1680.0;
    public const double MinSourceWidth = 288.0;
    public const double MaxSourceWidth = 400.0;

    public static double ResolveRowMaxWidth(double rootWidthDip) =>
        rootWidthDip >= 1920.0 ? UltraWideRowMaxWidth : DefaultRowMaxWidth;

    public static double ResolveSourceWidth(double rootWidthDip)
    {
        double raw = Math.Round((rootWidthDip * 0.26) / 16.0) * 16.0;
        return Math.Clamp(raw, MinSourceWidth, MaxSourceWidth);
    }

    public static ComparisonRowLayout ComputeRowLayout(
        double rootWidthDip,
        double innerWidthDip,
        int candidateCount)
    {
        double effectiveRoot = rootWidthDip > 0 ? rootWidthDip : Math.Max(920.0, innerWidthDip + 64.0);
        double rowMaxWidth = ResolveRowMaxWidth(effectiveRoot);
        double sourceWidth = ResolveSourceWidth(effectiveRoot);
        double sourceHeight = Math.Round(sourceWidth * 9.0 / 16.0);

        double inner = innerWidthDip > 0
            ? innerWidthDip
            : Math.Min(rowMaxWidth, Math.Max(0, effectiveRoot - 44.0)) - 20.0;

        double candidateArea = Math.Max(MinSquareSide + CoverMetricGap + MetricColumnWidth, inner - sourceWidth - SourceToCandidatesGap);
        int maxColsToCheck = candidateCount <= 0 ? 1 : Math.Min(candidateCount, 4);

        int slots = 1;
        for (int cols = maxColsToCheck; cols >= 2; cols--)
        {
            double colWidth = (candidateArea - (cols - 1) * CandidateGap) / cols;
            double square = colWidth - MetricColumnWidth - CoverMetricGap;
            double minRequired = cols == 4 ? MinFourthColumnSquareSide : MinSquareSide;
            if (square >= minRequired)
            {
                slots = cols;
                break;
            }
        }

        double finalColWidth = (candidateArea - (slots - 1) * CandidateGap) / slots;
        double finalSquare = Math.Clamp(Math.Floor(finalColWidth - MetricColumnWidth - CoverMetricGap), MinSquareSide, MaxSquareSide);

        return new ComparisonRowLayout(
            RowMaxWidth: rowMaxWidth,
            SourceWidth: sourceWidth,
            SourceHeight: sourceHeight,
            CandidateAreaWidth: candidateArea,
            VisibleSlots: slots,
            ColumnWidth: finalColWidth,
            SquareSide: finalSquare,
            MetricWidth: MetricColumnWidth);
    }

    public static int ResolveWorkshopListDecodeSide(double squareDip, double rasterizationScale)
    {
        double px = Math.Max(1.0, squareDip * Math.Clamp(rasterizationScale, 1.0, 3.0));
        if (px <= 256.0) return 256;
        if (px <= 384.0) return 384;
        return 512;
    }

    public static DecodeTarget ResolveBiliListDecodeTarget(double sourceWidthDip, double rasterizationScale)
    {
        double pxW = sourceWidthDip * Math.Clamp(rasterizationScale, 1.0, 3.0);
        if (pxW > 680.0)
            return new DecodeTarget(960, 540, PreviewPurpose.BiliListHd);
        return new DecodeTarget(640, 360, PreviewPurpose.BiliList);
    }

    public static DecodeTarget ResolveWorkshopListDecodeTarget(double squareDip, double rasterizationScale)
    {
        int side = ResolveWorkshopListDecodeSide(squareDip, rasterizationScale);
        return new DecodeTarget(side, side, PreviewPurpose.WorkshopList);
    }

    public static DecodeTarget ResolveInspectorDecodeTarget(bool isThreePane) =>
        isThreePane
            ? new DecodeTarget(960, 960, PreviewPurpose.InspectorThreePane)
            : new DecodeTarget(1280, 1280, PreviewPurpose.InspectorTwoPane);

    /// <summary>
    /// Computes aspect-preserving pixel dimensions bounded independently by target width and height.
    /// Fixes the Cards.cs:2262 bug where square 512x512 images were clamped to 512*9/16 = 288px.
    /// </summary>
    public static (uint ScaledWidth, uint ScaledHeight) ComputeScaledSize(
        uint sourceWidth,
        uint sourceHeight,
        DecodeTarget target)
    {
        if (sourceWidth == 0 || sourceHeight == 0)
            return (0, 0);

        double maxW = Math.Max(1, target.PixelWidth);
        double maxH = Math.Max(1, target.PixelHeight);
        double scale = Math.Min(1.0, Math.Min(maxW / sourceWidth, maxH / sourceHeight));
        uint w = (uint)Math.Max(1, Math.Round(sourceWidth * scale));
        uint h = (uint)Math.Max(1, Math.Round(sourceHeight * scale));
        return (w, h);
    }
}
