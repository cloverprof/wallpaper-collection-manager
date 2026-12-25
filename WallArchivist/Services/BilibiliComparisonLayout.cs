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
    public const double CellPaddingX = 4.0; // CandidateCell frame.Padding = (2, 4, 2, 4)
    public const double CellFixedWidthOverhead = CellPaddingX + CoverMetricGap + MetricColumnWidth; // 108.0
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

    public static double ComputeTotalRowWidth(ComparisonRowLayout layout)
    {
        int slots = Math.Max(1, layout.VisibleSlots);
        double cellWidth = layout.SquareSide + CellPaddingX + CoverMetricGap + layout.MetricWidth;
        double gaps = Math.Max(0, slots - 1) * CandidateGap;
        double sourceGap = layout.SourceWidth > 0 ? SourceToCandidatesGap : 0.0;
        return layout.SourceWidth + sourceGap + slots * cellWidth + gaps;
    }

    public static ComparisonRowLayout ComputeRowLayout(
        double rootWidthDip,
        double innerWidthDip,
        int candidateCount)
    {
        double effectiveRoot = rootWidthDip > 0 ? rootWidthDip : Math.Max(920.0, innerWidthDip + 64.0);
        double rowMaxWidth = ResolveRowMaxWidth(effectiveRoot);
        double sourceWidth = ResolveSourceWidth(effectiveRoot);

        double inner = innerWidthDip > 0
            ? innerWidthDip
            : Math.Max(0.0, Math.Min(rowMaxWidth, Math.Max(0.0, effectiveRoot - 44.0)) - 20.0);

        double minSingleRowWidth = MinSourceWidth + SourceToCandidatesGap + MinSquareSide + CellFixedWidthOverhead;
        double metricWidth = MetricColumnWidth;
        double candidateArea;
        int slots = 1;
        double finalColWidth;
        double finalSquare;

        if (inner >= minSingleRowWidth)
        {
            double maxSourceForSingle = Math.Max(MinSourceWidth, inner - SourceToCandidatesGap - MinSquareSide - CellFixedWidthOverhead);
            sourceWidth = Math.Min(sourceWidth, Math.Floor(maxSourceForSingle));
            candidateArea = Math.Max(0.0, inner - sourceWidth - SourceToCandidatesGap);

            int maxColsToCheck = candidateCount <= 0 ? 1 : Math.Min(candidateCount, 4);
            for (int cols = maxColsToCheck; cols >= 2; cols--)
            {
                double colWidth = Math.Floor((candidateArea - (cols - 1) * CandidateGap) / cols);
                double square = colWidth - CellFixedWidthOverhead;
                double minRequired = cols == 4 ? MinFourthColumnSquareSide : MinSquareSide;
                if (square >= minRequired)
                {
                    slots = cols;
                    break;
                }
            }

            finalColWidth = Math.Floor((candidateArea - (slots - 1) * CandidateGap) / slots);
            double maxAllowedSquare = Math.Max(0.0, Math.Floor(finalColWidth - CellFixedWidthOverhead));
            finalSquare = Math.Min(maxAllowedSquare, Math.Clamp(maxAllowedSquare, MinSquareSide, MaxSquareSide));
        }
        else
        {
            // Ultra-narrow viewport fallback (< 580 DIP): shrink source/square/metric proportionally
            // so total row width strictly stays <= inner and never pumps parent layout.
            const double minCompactSquare = 64.0;
            const double minCompactSource = 96.0;
            double minCompactRow = minCompactSource + SourceToCandidatesGap + minCompactSquare + CellFixedWidthOverhead;
            if (inner >= minCompactRow)
            {
                double maxSource = inner - SourceToCandidatesGap - minCompactSquare - CellFixedWidthOverhead;
                sourceWidth = Math.Floor(Math.Clamp(inner * 0.42, minCompactSource, Math.Min(sourceWidth, maxSource)));
                candidateArea = Math.Max(0.0, inner - sourceWidth - SourceToCandidatesGap);
                finalColWidth = Math.Floor(candidateArea);
                finalSquare = Math.Clamp(Math.Floor(finalColWidth - CellFixedWidthOverhead), 0.0, MaxSquareSide);
            }
            else if (inner >= SourceToCandidatesGap + CellPaddingX + CoverMetricGap)
            {
                sourceWidth = 0.0;
                candidateArea = Math.Floor(inner);
                finalColWidth = candidateArea;
                double budget = Math.Max(0.0, candidateArea - CellPaddingX - CoverMetricGap);
                metricWidth = Math.Floor(Math.Min(MetricColumnWidth, budget));
                finalSquare = Math.Max(0.0, Math.Floor(budget - metricWidth));
            }
            else
            {
                sourceWidth = 0.0;
                candidateArea = Math.Max(0.0, Math.Floor(inner));
                finalColWidth = candidateArea;
                metricWidth = 0.0;
                finalSquare = 0.0;
            }
        }

        double sourceHeight = Math.Round(sourceWidth * 9.0 / 16.0);
        return new ComparisonRowLayout(
            RowMaxWidth: rowMaxWidth,
            SourceWidth: sourceWidth,
            SourceHeight: sourceHeight,
            CandidateAreaWidth: candidateArea,
            VisibleSlots: slots,
            ColumnWidth: finalColWidth,
            SquareSide: finalSquare,
            MetricWidth: metricWidth);
    }

    public static int ResolveWorkshopListDecodeSide(double squareDip, double rasterizationScale)
    {
        double px = Math.Max(1.0, squareDip * Math.Clamp(rasterizationScale, 1.0, 3.0));
        if (px <= 256.0) return 256;
        if (px <= 384.0) return 384;
        if (px <= 512.0) return 512;
        if (px <= 768.0) return 768;
        return 1024;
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

    // ─── V3 Full-Width Workbench Layout, 1:1 Vertical Cards & Bounded Wheel Pure Math (Astra Redesign) ───

    public const double V3WindowSidePadding = 16.0;
    public const double V3RailWorkspaceGap = 16.0;
    public const double V3TotalHorizontalChrome = V3WindowSidePadding * 2 + V3RailWorkspaceGap; // 48 DIP
    public const double V3CandidateHorizontalOverhead = 96.0; // Outer margins + gap + workspace padding/border + scrollbar
    public const double V3MinRailWidth = 320.0;
    public const double V3MaxRailWidth = 480.0;
    public const double V3RailWidthRatio = 0.23;
    public const double V3TitleBarHeight = 48.0;
    public const double V3ToolbarHeight = 44.0;
    public const double V3FooterHeight = 68.0;
    public const double V3LargeGap = 16.0;
    public const double V3CompactGap = 12.0;
    public const double V3LargeCardChromeOverhead = 20.0;   // 8 padding + 2 border per side
    public const double V3CompactCardChromeOverhead = 16.0; // 6 padding + 2 border per side
    public const double V3CompactTargetColumnWidth = 200.0;
    public const int V3CompactMaxColumns = 7;
    public const double V3WheelMaxHorizontalInset = 18.0;
    public const double V3WheelMinPitch = 64.0;
    public const double V3WheelMaxPitch = 84.0;
    public const double V3WheelMinScale = 0.92;
    public const double V3WheelMinOpacity = 0.72;
    public const int V3WheelPoolSlotCount = 9;
    public const int V3WheelVisibleSlotCount = 7;

    /// <summary>
    /// Unbounded V3 rail width: Clamp(Round(availableWidth * 0.23), 320, 480).
    /// </summary>
    public static double ResolveV3RailWidth(double availableWidthDip) =>
        Math.Clamp(Math.Round(availableWidthDip * V3RailWidthRatio), V3MinRailWidth, V3MaxRailWidth);

    /// <summary>
    /// Unbounded V3 right workspace width (zero global MaxWidth cap).
    /// </summary>
    public static double ResolveV3WorkspaceWidth(double availableWidthDip) =>
        Math.Max(0.0, availableWidthDip - ResolveV3RailWidth(availableWidthDip) - V3TotalHorizontalChrome);

    /// <summary>
    /// Net candidate grid width for a given window width: WindowWidth - RailWidth - 96 DIP.
    /// </summary>
    public static double ResolveV3CandidateNetWidth(double availableWidthDip) =>
        Math.Max(0.0, availableWidthDip - ResolveV3RailWidth(availableWidthDip) - V3CandidateHorizontalOverhead);

    /// <summary>
    /// Responsive 16:9 top Bilibili cover dimensions matching Astra Section 4.2 table:
    /// 1280 → 192×108, 1600 → 224×126, 1920–2000 → 256×144, 2560+ → 288×162.
    /// </summary>
    public static BilibiliCoverSize ResolveV3TopBiliCoverSize(double availableWidthDip)
    {
        if (availableWidthDip < 1440.0) return new BilibiliCoverSize(192.0, 108.0);
        if (availableWidthDip < 1800.0) return new BilibiliCoverSize(224.0, 126.0);
        if (availableWidthDip < 2300.0) return new BilibiliCoverSize(256.0, 144.0);
        return new BilibiliCoverSize(288.0, 162.0);
    }

    public static BilibiliV3WindowMetrics ComputeV3WindowMetrics(double availableWidthDip, double availableHeightDip)
    {
        double safeW = Math.Max(0.0, availableWidthDip);
        double safeH = Math.Max(0.0, availableHeightDip);
        double railWidth = ResolveV3RailWidth(safeW);
        double workspaceWidth = Math.Max(0.0, safeW - railWidth - V3TotalHorizontalChrome);
        double candidateNetWidth = Math.Max(0.0, safeW - railWidth - V3CandidateHorizontalOverhead);
        var topCover = ResolveV3TopBiliCoverSize(safeW);
        double sourceInfoHeight = Math.Max(116.0, topCover.Height + 16.0);
        double wheelCoverWidth = safeW < 1440.0 ? 96.0 : (safeW < 1880.0 ? 112.0 : 128.0);
        double wheelCoverHeight = Math.Round(wheelCoverWidth * 9.0 / 16.0); // 54, 63, 72
        double bodyHeight = Math.Max(0.0, safeH - V3TitleBarHeight - V3FooterHeight);

        return new BilibiliV3WindowMetrics(
            AvailableWidth: safeW,
            AvailableHeight: safeH,
            SidePadding: V3WindowSidePadding,
            RailWidth: railWidth,
            RailWorkspaceGap: V3RailWorkspaceGap,
            WorkspaceWidth: workspaceWidth,
            TitleBarHeight: V3TitleBarHeight,
            SourceInfoHeight: sourceInfoHeight,
            ToolbarHeight: V3ToolbarHeight,
            FooterHeight: V3FooterHeight,
            BodyHeight: bodyHeight,
            WheelCoverWidth: wheelCoverWidth,
            WheelCoverHeight: wheelCoverHeight,
            LargeColumns: ComputeV3LargeColumns(candidateNetWidth),
            CompactColumns: ComputeV3CompactColumns(candidateNetWidth));
    }

    /// <summary>
    /// Astra Section 4.2 large 1:1 vertical card breakpoints:
    /// netW >= 1400 → 4 cols (2000–2560), >= 860 → 3 cols (1280–1920), >= 528 → 2 cols, else 1 col.
    /// </summary>
    public static int ComputeV3LargeColumns(double netWidthDip)
    {
        if (netWidthDip >= 1400.0) return 4;
        if (netWidthDip >= 860.0) return 3;
        if (netWidthDip >= 528.0) return 2;
        return 1;
    }

    /// <summary>
    /// Astra Section 4.2 compact 1:1 card column count (~200 DIP/col, capped at 7).
    /// </summary>
    public static int ComputeV3CompactColumns(double netWidthDip)
    {
        if (netWidthDip <= 0) return 1;
        return Math.Clamp(
            (int)Math.Floor((netWidthDip + V3CompactGap) / (V3CompactTargetColumnWidth + V3CompactGap)),
            1,
            V3CompactMaxColumns);
    }

    public static int ComputeV3ColumnCount(double workspaceWidthDip, double minCardWidthDip, double gapDip)
    {
        if (workspaceWidthDip <= 0 || minCardWidthDip <= 0) return 1;
        return Math.Max(1, (int)Math.Floor((workspaceWidthDip + gapDip) / (minCardWidthDip + gapDip)));
    }

    /// <summary>
    /// Computes V3 responsive 1:1 vertical card grid.
    /// Defaults ALWAYS to Large vertical 1:1 cards (never auto-switches to Compact regardless of candidate count);
    /// honors explicit user choice when <paramref name="userPrefersCompact"/> is true.
    /// </summary>
    public static BilibiliV3GridPlan ComputeV3GridPlan(
        double netWidthDip,
        int candidateCount,
        bool? userPrefersCompact = null)
    {
        bool useCompact = userPrefersCompact == true;
        int cols = useCompact ? ComputeV3CompactColumns(netWidthDip) : ComputeV3LargeColumns(netWidthDip);
        int count = Math.Max(0, candidateCount);
        int rows = count == 0 ? 0 : (int)Math.Ceiling(count / (double)cols);
        double gap = useCompact ? V3CompactGap : V3LargeGap;
        double cardChrome = useCompact ? V3CompactCardChromeOverhead : V3LargeCardChromeOverhead;
        double cardWidth = cols > 0
            ? Math.Max(0.0, Math.Floor((Math.Max(0.0, netWidthDip) - Math.Max(0, cols - 1) * gap) / cols))
            : 0.0;
        double squareSide = Math.Max(0.0, cardWidth - cardChrome);

        return new BilibiliV3GridPlan(
            IsCompact: useCompact,
            Columns: cols,
            Rows: rows,
            CardWidth: cardWidth,
            Gap: gap,
            RequiresVerticalScroll: rows > 2,
            SquareSide: squareSide);
    }

    /// <summary>
    /// Computes bounded scrolling window parameters for the left gentle-arc wheel (Astra Section 5):
    /// flush to top for item #1 and short lists (zero empty top void), centered in the middle, flush to bottom at the end.
    /// </summary>
    public static BilibiliV3BoundedWheelWindow ComputeV3BoundedWheelWindow(
        double visualIndex,
        int totalCount,
        double viewportHeightDip,
        double slotPitchDip)
    {
        double pitch = Math.Clamp(slotPitchDip, V3WheelMinPitch, V3WheelMaxPitch);
        int visibleRows = Math.Max(1, (int)Math.Floor(Math.Max(pitch, viewportHeightDip) / pitch));
        if (totalCount <= 0)
            return new BilibiliV3BoundedWheelWindow(0.0, visibleRows, pitch, 0.0);

        double clampedVisual = Math.Clamp(visualIndex, 0.0, totalCount - 1);
        double startIndex = totalCount <= visibleRows
            ? 0.0
            : Math.Clamp(clampedVisual - (visibleRows - 1) / 2.0, 0.0, totalCount - visibleRows);
        double selectionTopY = (clampedVisual - startIndex) * pitch;
        return new BilibiliV3BoundedWheelWindow(startIndex, visibleRows, pitch, selectionTopY);
    }

    /// <summary>
    /// Computes bounded gentle-arc transform for a specific item inside the left wheel (Astra Section 5).
    /// TranslateY is the item's top offset from the top of WheelRoot.
    /// </summary>
    public static BilibiliV3WheelTransform ComputeV3BoundedWheelTransform(
        BilibiliV3BoundedWheelWindow window,
        double visualIndex,
        int slotItemIndex,
        double viewportHeightDip)
    {
        double d = slotItemIndex - visualIndex;
        double absD = Math.Abs(d);
        double radius = Math.Max(3.0, (window.VisibleRows - 1) / 2.0);
        double u = Math.Clamp(absD / radius, 0.0, 1.0);
        double dx = -V3WheelMaxHorizontalInset * u * u;
        double topY = (slotItemIndex - window.StartIndex) * window.SlotPitch;
        double scale = 1.0 - (1.0 - V3WheelMinScale) * Math.Pow(u, 1.4);
        double opacity = 1.0 - (1.0 - V3WheelMinOpacity) * Math.Pow(u, 1.6);

        // Smooth edge fade only when a row actually scrolls outside the bounded viewport.
        if (topY < 0.0)
            opacity *= Math.Clamp(1.0 + topY / window.SlotPitch, 0.0, 1.0);
        else if (topY + window.SlotPitch > viewportHeightDip + 1.0)
            opacity *= Math.Clamp((viewportHeightDip - topY) / window.SlotPitch, 0.0, 1.0);

        return new BilibiliV3WheelTransform(dx, topY, scale, Math.Clamp(opacity, 0.0, 1.0));
    }

    /// <summary>
    /// Pure gentle-arc wheel transform relative to visual index (kept for symmetric curve invariants).
    /// </summary>
    public static BilibiliV3WheelTransform ComputeV3WheelTransform(double visualIndex, int slotItemIndex, double slotPitchDip)
    {
        double d = slotItemIndex - visualIndex;
        double absD = Math.Abs(d);
        double u = Math.Clamp(absD / 3.0, 0.0, 1.0);
        double dx = -V3WheelMaxHorizontalInset * u * u;
        double dy = d * Math.Max(0.0, slotPitchDip);
        double scale = 1.0 - (1.0 - V3WheelMinScale) * Math.Pow(u, 1.4);
        double opacity = 1.0 - (1.0 - V3WheelMinOpacity) * Math.Pow(u, 1.6);
        if (absD > 3.0)
            opacity *= Math.Max(0.0, 4.0 - absD);
        return new BilibiliV3WheelTransform(dx, dy, scale, Math.Clamp(opacity, 0.0, 1.0));
    }
}

internal readonly record struct BilibiliV3WindowMetrics(
    double AvailableWidth,
    double AvailableHeight,
    double SidePadding,
    double RailWidth,
    double RailWorkspaceGap,
    double WorkspaceWidth,
    double TitleBarHeight,
    double SourceInfoHeight,
    double ToolbarHeight,
    double FooterHeight,
    double BodyHeight,
    double WheelCoverWidth,
    double WheelCoverHeight,
    int LargeColumns,
    int CompactColumns);

internal readonly record struct BilibiliV3GridPlan(
    bool IsCompact,
    int Columns,
    int Rows,
    double CardWidth,
    double Gap,
    bool RequiresVerticalScroll,
    double SquareSide = 0.0);

internal readonly record struct BilibiliV3BoundedWheelWindow(
    double StartIndex,
    int VisibleRows,
    double SlotPitch,
    double SelectionTopY);

internal readonly record struct BilibiliV3WheelTransform(
    double TranslateX,
    double TranslateY,
    double Scale,
    double Opacity);
