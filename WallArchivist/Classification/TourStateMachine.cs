using System.IO;
using System.Text.Json;

namespace WallArchivist.Classification;

internal enum TourLifecycleState
{
    Idle,
    Active,
    Finished,
    Skipped
}

internal enum TourEndReason
{
    Completed,
    Skipped,
    NoVisibleSteps
}

internal enum TourPlacementSide
{
    Auto,
    Top,
    Bottom,
    Left,
    Right
}

internal enum TourMascotPlacement
{
    PeekingTopLeft,
    InlineHeader,
    Hidden
}

internal readonly record struct TourRect(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
    public double CenterX => X + Width * 0.5;
    public double CenterY => Y + Height * 0.5;
    public bool IsValid => Width > 0 && Height > 0
        && !double.IsNaN(X) && !double.IsNaN(Y) && !double.IsNaN(Width) && !double.IsNaN(Height)
        && !double.IsInfinity(X) && !double.IsInfinity(Y) && !double.IsInfinity(Width) && !double.IsInfinity(Height);

    public bool Contains(double px, double py) =>
        IsValid && px >= X && px <= Right && py >= Y && py <= Bottom;
}

internal readonly record struct TourSpotlightCutout(TourRect Rect, double CornerRadius)
{
    public bool IsValid => Rect.IsValid;
}

internal readonly record struct TourCalloutMetrics(
    bool IsCompact,
    bool PreferVertical,
    double CardWidth,
    double MaxWidth,
    double CornerRadius,
    double Padding,
    double MascotWidth,
    double MascotHeight,
    double MascotLeftOffset,
    double MascotTopOverhang,
    double MascotRestAngleDegrees,
    double TitleFontSize,
    double TitleLineHeight,
    double BodyFontSize,
    double BodyLineHeight,
    double ButtonHeight);

internal readonly record struct TourCalloutPlacement(
    TourPlacementSide Side,
    TourRect CardRect,
    bool HasArrow,
    double ArrowOffset,
    TourMascotPlacement MascotMode,
    bool IsEdgeDocked);

internal static class TourSpotlightMath
{
    public const double DefaultSpotlightPadding = 7.0;
    public const double DenseToolbarSpotlightPadding = 4.0;
    public const double MaxSpotlightCornerRadius = 18.0;
    public const double ArrowBaseWidth = 18.0;
    public const double ArrowHeight = 9.0;
    public const double ArrowTipRadius = 2.0;
    public const double ArrowTipToRingGap = 5.0;
    public const double CardToRingGap = ArrowHeight + ArrowTipToRingGap; // 14 DIP
    public const double EdgeMargin = 12.0;
    public const double ArrowCornerClearance = 24.0;
    public const double CaptionButtonsWidth = 148.0;
    public const double MorphMaxCenterDistance = 240.0;
    public const double MorphMaxSizeRatio = 2.0;

    public static TourSpotlightCutout ComputeCutout(
        TourRect targetBounds,
        double hostWidth,
        double hostHeight,
        double padding = DefaultSpotlightPadding,
        double baseCornerRadius = 8.0)
    {
        if (!targetBounds.IsValid || !double.IsFinite(hostWidth) || !double.IsFinite(hostHeight)
            || hostWidth <= 0 || hostHeight <= 0)
            return default;

        double pad = double.IsFinite(padding) ? Math.Max(0, padding) : 0;
        double left = SafeClamp(targetBounds.X - pad, 0, hostWidth);
        double top = SafeClamp(targetBounds.Y - pad, 0, hostHeight);
        double right = SafeClamp(targetBounds.Right + pad, left, hostWidth);
        double bottom = SafeClamp(targetBounds.Bottom + pad, top, hostHeight);
        double width = right - left;
        double height = bottom - top;
        if (width < 1 || height < 1)
            return default;

        double safeBaseRadius = double.IsFinite(baseCornerRadius) ? Math.Max(0, baseCornerRadius) : 0;
        double desiredRadius = Math.Min(safeBaseRadius + pad, MaxSpotlightCornerRadius);
        double clampedRadius = SafeClamp(desiredRadius, 0, Math.Min(width, height) * 0.5);
        return new TourSpotlightCutout(new TourRect(left, top, width, height), clampedRadius);
    }

    public static TourCalloutMetrics ComputeCalloutMetrics(double hostWidth, bool isDockMode = false)
    {
        double safeWidth = double.IsFinite(hostWidth) && hostWidth > 0 ? hostWidth : 900;

        if (!isDockMode && safeWidth >= 900)
        {
            return new TourCalloutMetrics(
                IsCompact: false,
                PreferVertical: false,
                CardWidth: 336,
                MaxWidth: 364,
                CornerRadius: 16,
                Padding: 18,
                MascotWidth: 46,
                MascotHeight: 52,
                MascotLeftOffset: 12,
                MascotTopOverhang: 22,
                MascotRestAngleDegrees: -9.0,
                TitleFontSize: 17,
                TitleLineHeight: 23,
                BodyFontSize: 14,
                BodyLineHeight: 21,
                ButtonHeight: 34);
        }

        if (!isDockMode && safeWidth >= 700)
        {
            return new TourCalloutMetrics(
                IsCompact: false,
                PreferVertical: true,
                CardWidth: 316,
                MaxWidth: 340,
                CornerRadius: 16,
                Padding: 18,
                MascotWidth: 46,
                MascotHeight: 52,
                MascotLeftOffset: 12,
                MascotTopOverhang: 22,
                MascotRestAngleDegrees: -9.0,
                TitleFontSize: 17,
                TitleLineHeight: 23,
                BodyFontSize: 14,
                BodyLineHeight: 21,
                ButtonHeight: 34);
        }

        if (!isDockMode && safeWidth >= 530)
        {
            return new TourCalloutMetrics(
                IsCompact: true,
                PreferVertical: true,
                CardWidth: 300,
                MaxWidth: Math.Max(260, safeWidth - 24),
                CornerRadius: 13,
                Padding: 14,
                MascotWidth: 32,
                MascotHeight: 36,
                MascotLeftOffset: 12,
                MascotTopOverhang: 10,
                MascotRestAngleDegrees: -6.0,
                TitleFontSize: 16,
                TitleLineHeight: 22,
                BodyFontSize: 13,
                BodyLineHeight: 20,
                ButtonHeight: 32);
        }

        // Narrow secondary windows (down to 310 DIP, e.g. WallpaperConfigWindow) or Dock mode
        double maxWidth = Math.Max(220, safeWidth - 24);
        double narrowWidth = Math.Min(284, maxWidth);
        return new TourCalloutMetrics(
            IsCompact: true,
            PreferVertical: true,
            CardWidth: narrowWidth,
            MaxWidth: maxWidth,
            CornerRadius: 13,
            Padding: 14,
            MascotWidth: 32,
            MascotHeight: 36,
            MascotLeftOffset: 12,
            MascotTopOverhang: 10,
            MascotRestAngleDegrees: -6.0,
            TitleFontSize: 16,
            TitleLineHeight: 22,
            BodyFontSize: 13,
            BodyLineHeight: 20,
            ButtonHeight: 32);
    }

    public static TourCalloutPlacement ComputeCalloutPlacement(
        TourRect cutoutRect,
        double cardWidth,
        double cardHeight,
        double hostWidth,
        double hostHeight,
        TourCalloutMetrics metrics,
        TourPlacementSide preferredSide = TourPlacementSide.Auto,
        TourPlacementSide? previousSide = null,
        double captionTopClearance = 40.0,
        bool allowMascot = true)
    {
        double safeHostW = double.IsFinite(hostWidth) && hostWidth > 0 ? hostWidth : 900;
        double safeHostH = double.IsFinite(hostHeight) && hostHeight > 0 ? hostHeight : 600;
        double safeCardW = double.IsFinite(cardWidth) && cardWidth > 0 ? cardWidth : 284;
        double safeCardH = double.IsFinite(cardHeight) && cardHeight > 0 ? cardHeight : 160;
        double safeCaption = double.IsFinite(captionTopClearance) ? Math.Max(0, captionTopClearance) : 40.0;

        double maxCardW = Math.Max(160, safeHostW - EdgeMargin * 2);
        double w = SafeClamp(safeCardW, 160, maxCardW);
        double h = Math.Max(80, safeCardH);
        double topOverhang = allowMascot && double.IsFinite(metrics.MascotTopOverhang) ? Math.Max(0, metrics.MascotTopOverhang) : 0;

        TourPlacementSide[] order = BuildCandidateOrder(preferredSide, previousSide, metrics.PreferVertical);

        TourCalloutPlacement? best = null;
        double bestScore = double.NegativeInfinity;

        for (int i = 0; i < order.Length; i++)
        {
            var side = order[i];
            if (!TryEvaluateSide(side, cutoutRect, w, h, safeHostW, safeHostH, metrics, safeCaption, allowMascot, topOverhang,
                    out var candidate, out double freeSpace))
            {
                continue;
            }

            // Priority: preferred side > previous side > largest free space
            double score = freeSpace;
            if (preferredSide != TourPlacementSide.Auto && side == preferredSide)
                score += 10000;
            else if (previousSide.HasValue && side == previousSide.Value)
                score += 4000;
            else if (metrics.PreferVertical && side is TourPlacementSide.Bottom or TourPlacementSide.Top)
                score += 600;

            if (score > bestScore)
            {
                bestScore = score;
                best = candidate;
            }
        }

        if (best.HasValue)
            return best.Value;

        // Edge-dock fallback for tiny/short windows (down to 310 DIP): pick opposite vertical edge so card NEVER covers target.
        double spaceAbove = cutoutRect.Y - EdgeMargin;
        double spaceBelow = safeHostH - cutoutRect.Bottom - EdgeMargin;
        bool placeAtBottom = spaceBelow >= spaceAbove;
        double dockX = SafeClamp(cutoutRect.CenterX - w * 0.5, EdgeMargin, safeHostW - EdgeMargin - w);
        double dockY = placeAtBottom
            ? Math.Max(EdgeMargin, safeHostH - EdgeMargin - h)
            : EdgeMargin;

        // Avoid caption buttons on top-right when edge-docked at top
        if (!placeAtBottom && dockX + w > safeHostW - CaptionButtonsWidth && dockY < safeCaption)
            dockY = Math.Min(Math.Max(EdgeMargin, safeCaption), Math.Max(EdgeMargin, safeHostH - EdgeMargin - h));

        var fallbackMascot = allowMascot ? TourMascotPlacement.InlineHeader : TourMascotPlacement.Hidden;
        return new TourCalloutPlacement(
            Side: placeAtBottom ? TourPlacementSide.Bottom : TourPlacementSide.Top,
            CardRect: new TourRect(dockX, dockY, w, h),
            HasArrow: false,
            ArrowOffset: w * 0.5,
            MascotMode: fallbackMascot,
            IsEdgeDocked: true);
    }

    public static bool ShouldMorphSpotlight(TourRect previous, TourRect next)
    {
        if (!previous.IsValid || !next.IsValid) return false;
        double dx = next.CenterX - previous.CenterX;
        double dy = next.CenterY - previous.CenterY;
        double dist = Math.Sqrt(dx * dx + dy * dy);
        if (dist >= MorphMaxCenterDistance) return false;

        double widthRatio = Math.Max(previous.Width, next.Width) / Math.Max(1.0, Math.Min(previous.Width, next.Width));
        double heightRatio = Math.Max(previous.Height, next.Height) / Math.Max(1.0, Math.Min(previous.Height, next.Height));
        return widthRatio < MorphMaxSizeRatio && heightRatio < MorphMaxSizeRatio;
    }

    public static TourRect Union(IReadOnlyList<TourRect> rects)
    {
        double minX = double.PositiveInfinity;
        double minY = double.PositiveInfinity;
        double maxR = double.NegativeInfinity;
        double maxB = double.NegativeInfinity;
        bool any = false;

        for (int i = 0; i < rects.Count; i++)
        {
            var rect = rects[i];
            if (!rect.IsValid) continue;
            if (rect.X < minX) minX = rect.X;
            if (rect.Y < minY) minY = rect.Y;
            if (rect.Right > maxR) maxR = rect.Right;
            if (rect.Bottom > maxB) maxB = rect.Bottom;
            any = true;
        }

        return any ? new TourRect(minX, minY, maxR - minX, maxB - minY) : default;
    }

    public static bool IntersectsHost(TourRect rect, double hostWidth, double hostHeight, double minOverlap = 1.0)
    {
        if (!rect.IsValid || hostWidth <= 0 || hostHeight <= 0) return false;
        double overlapX = Math.Min(rect.Right, hostWidth) - Math.Max(rect.X, 0);
        double overlapY = Math.Min(rect.Bottom, hostHeight) - Math.Max(rect.Y, 0);
        return overlapX >= minOverlap && overlapY >= minOverlap;
    }

    public static bool AreClose(TourSpotlightCutout a, TourSpotlightCutout b, double epsilon = 0.5) =>
        a.IsValid == b.IsValid
        && Math.Abs(a.Rect.X - b.Rect.X) < epsilon
        && Math.Abs(a.Rect.Y - b.Rect.Y) < epsilon
        && Math.Abs(a.Rect.Width - b.Rect.Width) < epsilon
        && Math.Abs(a.Rect.Height - b.Rect.Height) < epsilon
        && Math.Abs(a.CornerRadius - b.CornerRadius) < epsilon;

    private static TourPlacementSide[] BuildCandidateOrder(
        TourPlacementSide preferred,
        TourPlacementSide? previous,
        bool preferVertical)
    {
        var list = new List<TourPlacementSide>(4);
        void AddIfValid(TourPlacementSide s)
        {
            if (s != TourPlacementSide.Auto && !list.Contains(s))
                list.Add(s);
        }

        AddIfValid(preferred);
        if (previous.HasValue) AddIfValid(previous.Value);

        if (preferVertical)
        {
            AddIfValid(TourPlacementSide.Bottom);
            AddIfValid(TourPlacementSide.Top);
            AddIfValid(TourPlacementSide.Right);
            AddIfValid(TourPlacementSide.Left);
        }
        else
        {
            AddIfValid(TourPlacementSide.Bottom);
            AddIfValid(TourPlacementSide.Right);
            AddIfValid(TourPlacementSide.Top);
            AddIfValid(TourPlacementSide.Left);
        }

        return list.ToArray();
    }

    private static bool TryEvaluateSide(
        TourPlacementSide side,
        TourRect cutout,
        double cardW,
        double cardH,
        double hostW,
        double hostH,
        TourCalloutMetrics metrics,
        double captionTopClearance,
        bool allowMascot,
        double topOverhang,
        out TourCalloutPlacement placement,
        out double freeSpace)
    {
        placement = default;
        freeSpace = 0;

        double maxX = hostW - EdgeMargin - cardW;
        double maxY = hostH - EdgeMargin - cardH;
        // If peeking mascot overhang alone makes minY > maxY on a short/High-DPI window, fall back to inline mascot margin.
        double minYWithMascot = EdgeMargin + topOverhang;
        double clampMinY = maxY < minYWithMascot && maxY >= EdgeMargin ? EdgeMargin : minYWithMascot;

        double x, y;
        switch (side)
        {
            case TourPlacementSide.Bottom:
                if (maxX < EdgeMargin - 0.5) return false;
                y = cutout.Bottom + CardToRingGap;
                x = SafeClamp(cutout.CenterX - cardW * 0.5, EdgeMargin, maxX);
                freeSpace = hostH - (y + cardH) - EdgeMargin;
                break;

            case TourPlacementSide.Top:
                if (maxX < EdgeMargin - 0.5) return false;
                y = cutout.Y - CardToRingGap - cardH;
                x = SafeClamp(cutout.CenterX - cardW * 0.5, EdgeMargin, maxX);
                freeSpace = (y - topOverhang) - EdgeMargin;
                break;

            case TourPlacementSide.Right:
                if (maxY < EdgeMargin - 0.5) return false;
                x = cutout.Right + CardToRingGap;
                y = SafeClamp(cutout.CenterY - cardH * 0.5, clampMinY, maxY);
                freeSpace = hostW - (x + cardW) - EdgeMargin;
                break;

            case TourPlacementSide.Left:
                if (maxY < EdgeMargin - 0.5) return false;
                x = cutout.X - CardToRingGap - cardW;
                y = SafeClamp(cutout.CenterY - cardH * 0.5, clampMinY, maxY);
                freeSpace = x - EdgeMargin;
                break;

            default:
                return false;
        }

        // Check basic horizontal & vertical host fit (including peeking mascot top overhang; fall back to inline mascot if top overhang alone clips)
        TourMascotPlacement mascotMode = allowMascot ? TourMascotPlacement.PeekingTopLeft : TourMascotPlacement.Hidden;
        if (allowMascot && y - topOverhang < EdgeMargin)
        {
            mascotMode = TourMascotPlacement.InlineHeader;
            topOverhang = 0;
        }

        if (x < EdgeMargin - 0.5 || x + cardW > hostW - EdgeMargin + 0.5)
            return false;
        if (y - topOverhang < EdgeMargin - 0.5 || y + cardH > hostH - EdgeMargin + 0.5)
            return false;

        // Avoid top-right system caption buttons (Minimize/Maximize/Close)
        bool hitsCaptionButtons = (x + cardW > hostW - CaptionButtonsWidth) && (y - topOverhang < captionTopClearance);
        if (hitsCaptionButtons)
        {
            if (side is TourPlacementSide.Left or TourPlacementSide.Right)
            {
                double shiftedY = Math.Max(y, captionTopClearance + topOverhang);
                if (shiftedY + cardH <= hostH - EdgeMargin + 0.5)
                    y = shiftedY;
                else
                    return false;
            }
            else if (side == TourPlacementSide.Bottom && y >= captionTopClearance && mascotMode == TourMascotPlacement.PeekingTopLeft)
            {
                mascotMode = TourMascotPlacement.InlineHeader;
                topOverhang = 0;
            }
            else
            {
                return false;
            }
        }

        // Ensure card does not overlap cutout rect
        var cardRect = new TourRect(x, y, cardW, cardH);
        if (RectsOverlap(cardRect, cutout))
            return false;

        // Compute arrow offset along the facing edge, keeping >= 24 DIP clearance from card corners
        double edgeLen = side is TourPlacementSide.Top or TourPlacementSide.Bottom ? cardW : cardH;
        double minArrowCenter = Math.Min(edgeLen * 0.5, Math.Max(ArrowCornerClearance + ArrowBaseWidth * 0.5, metrics.CornerRadius + ArrowBaseWidth * 0.5 + 2));
        double maxArrowCenter = Math.Max(edgeLen * 0.5, edgeLen - minArrowCenter);

        double rawTargetCenter = side is TourPlacementSide.Top or TourPlacementSide.Bottom
            ? cutout.CenterX - x
            : cutout.CenterY - y;

        // If arrow points UP from top edge (Bottom placement) and collides with peeking mascot on top-left:
        // First try shifting card left so arrow shifts right of the mascot; if impossible, switch to inline 28 DIP mascot.
        if (side == TourPlacementSide.Bottom && mascotMode == TourMascotPlacement.PeekingTopLeft)
        {
            double mascotClearRight = metrics.MascotLeftOffset + metrics.MascotWidth + 6.0;
            double minNoConflictCenter = mascotClearRight + ArrowBaseWidth * 0.5;
            if (rawTargetCenter < minNoConflictCenter)
            {
                double neededShiftLeft = minNoConflictCenter - rawTargetCenter;
                double shiftedX = x - neededShiftLeft;
                if (shiftedX >= EdgeMargin)
                {
                    x = shiftedX;
                    cardRect = new TourRect(x, y, cardW, cardH);
                    rawTargetCenter = cutout.CenterX - x;
                }
                else
                {
                    mascotMode = TourMascotPlacement.InlineHeader;
                }
            }
        }

        // Verify arrow can still accurately point at target (target center within card span + small tolerance)
        double arrowOffset = SafeClamp(rawTargetCenter, minArrowCenter, maxArrowCenter);
        double arrowWorldPos = (side is TourPlacementSide.Top or TourPlacementSide.Bottom ? x : y) + arrowOffset;
        double targetStart = side is TourPlacementSide.Top or TourPlacementSide.Bottom ? cutout.X : cutout.Y;
        double targetEnd = side is TourPlacementSide.Top or TourPlacementSide.Bottom ? cutout.Right : cutout.Bottom;
        if (arrowWorldPos < targetStart - 28 || arrowWorldPos > targetEnd + 28)
            return false;

        placement = new TourCalloutPlacement(
            Side: side,
            CardRect: cardRect,
            HasArrow: true,
            ArrowOffset: arrowOffset,
            MascotMode: mascotMode,
            IsEdgeDocked: false);
        return true;
    }

    private static double SafeClamp(double value, double min, double max)
    {
        if (!double.IsFinite(min)) min = 0;
        if (!double.IsFinite(max) || max < min) return min;
        if (!double.IsFinite(value)) return min;
        return Math.Clamp(value, min, max);
    }

    private static bool RectsOverlap(TourRect a, TourRect b) =>
        a.X < b.Right && a.Right > b.X && a.Y < b.Bottom && a.Bottom > b.Y;
}

internal sealed record TourStepEntry(
    string Id,
    Func<bool> IsTargetReady,
    Action? OnBeforeEnter = null,
    Action? OnAfterLeave = null);

/// <summary>
/// Pure, deterministic guided-tour step engine with automatic skipping of hidden or zero-sized targets.
/// </summary>
internal sealed class TourStateMachine
{
    private readonly IReadOnlyList<TourStepEntry> _steps;
    private readonly List<int> _visitedHistory = [];

    public TourStateMachine(IReadOnlyList<TourStepEntry> steps)
    {
        _steps = steps ?? throw new ArgumentNullException(nameof(steps));
    }

    public TourLifecycleState State { get; private set; } = TourLifecycleState.Idle;
    public int CurrentIndex { get; private set; } = -1;
    public int TotalCount => _steps.Count;
    public bool IsActive => State == TourLifecycleState.Active && CurrentIndex >= 0 && CurrentIndex < _steps.Count;
    public TourStepEntry? CurrentStep => IsActive ? _steps[CurrentIndex] : null;
    public bool CanGoBack => IsActive && _visitedHistory.Count > 1;
    public bool IsLastStep => IsActive && CurrentIndex == _steps.Count - 1;
    public string StepCounterText => IsActive ? FormatStepCounter(CurrentIndex + 1, _steps.Count) : FormatStepCounter(0, _steps.Count);

    public event EventHandler<int>? StepChanged;
    public event EventHandler<TourEndReason>? Ended;

    public static string FormatStepCounter(int currentOneBased, int total) =>
        total <= 0 ? "0 / 0" : $"{Math.Clamp(currentOneBased, 0, total)} / {total}";

    public bool Start(int startIndex = 0)
    {
        if (_steps.Count == 0)
        {
            State = TourLifecycleState.Finished;
            CurrentIndex = -1;
            _visitedHistory.Clear();
            Ended?.Invoke(this, TourEndReason.NoVisibleSteps);
            return false;
        }

        if (IsActive)
            LeaveCurrentStep();

        _visitedHistory.Clear();
        int clampedStart = Math.Clamp(startIndex, 0, _steps.Count - 1);
        int found = FindNextReady(clampedStart);
        if (found < 0 && clampedStart > 0)
            found = FindNextReady(0, stopExclusive: clampedStart);

        if (found < 0)
        {
            State = TourLifecycleState.Finished;
            CurrentIndex = -1;
            Ended?.Invoke(this, TourEndReason.NoVisibleSteps);
            return false;
        }

        State = TourLifecycleState.Active;
        CurrentIndex = found;
        _visitedHistory.Add(found);
        StepChanged?.Invoke(this, found);
        return true;
    }

    public bool Next()
    {
        if (!IsActive) return false;

        LeaveCurrentStep();
        int next = FindNextReady(CurrentIndex + 1);
        if (next < 0)
        {
            State = TourLifecycleState.Finished;
            CurrentIndex = -1;
            _visitedHistory.Clear();
            Ended?.Invoke(this, TourEndReason.Completed);
            return false;
        }

        CurrentIndex = next;
        _visitedHistory.Add(next);
        StepChanged?.Invoke(this, next);
        return true;
    }

    public bool Previous()
    {
        if (!IsActive || _visitedHistory.Count <= 1) return false;

        int previousIndex = CurrentIndex;
        LeaveCurrentStep();

        for (int h = _visitedHistory.Count - 2; h >= 0; h--)
        {
            int candidate = _visitedHistory[h];
            if (TryPrepareStep(candidate))
            {
                _visitedHistory.RemoveRange(h + 1, _visitedHistory.Count - (h + 1));
                CurrentIndex = candidate;
                StepChanged?.Invoke(this, candidate);
                return true;
            }
        }

        TryPrepareStep(previousIndex);
        CurrentIndex = previousIndex;
        return false;
    }

    public bool JumpTo(int targetIndex)
    {
        if (_steps.Count == 0 || targetIndex < 0 || targetIndex >= _steps.Count)
            return false;

        if (!IsActive)
            return Start(targetIndex);

        if (targetIndex == CurrentIndex)
            return true;

        int previousIndex = CurrentIndex;
        LeaveCurrentStep();

        int resolved = FindNextReady(targetIndex);
        if (resolved < 0)
        {
            TryPrepareStep(previousIndex);
            CurrentIndex = previousIndex;
            return false;
        }

        CurrentIndex = resolved;
        if (_visitedHistory.Count == 0 || _visitedHistory[^1] != resolved)
        {
            int existing = _visitedHistory.IndexOf(resolved);
            if (existing >= 0)
                _visitedHistory.RemoveRange(existing + 1, _visitedHistory.Count - (existing + 1));
            else
                _visitedHistory.Add(resolved);
        }

        StepChanged?.Invoke(this, resolved);
        return true;
    }

    public void Skip()
    {
        if (!IsActive) return;
        LeaveCurrentStep();
        State = TourLifecycleState.Skipped;
        CurrentIndex = -1;
        _visitedHistory.Clear();
        Ended?.Invoke(this, TourEndReason.Skipped);
    }

    public void Finish()
    {
        if (!IsActive) return;
        LeaveCurrentStep();
        State = TourLifecycleState.Finished;
        CurrentIndex = -1;
        _visitedHistory.Clear();
        Ended?.Invoke(this, TourEndReason.Completed);
    }

    private int FindNextReady(int startInclusive, int? stopExclusive = null)
    {
        int end = stopExclusive.HasValue ? Math.Min(stopExclusive.Value, _steps.Count) : _steps.Count;
        for (int i = startInclusive; i < end; i++)
        {
            if (TryPrepareStep(i))
                return i;
        }
        return -1;
    }

    private bool TryPrepareStep(int index)
    {
        var step = _steps[index];
        step.OnBeforeEnter?.Invoke();
        return step.IsTargetReady();
    }

    private void LeaveCurrentStep()
    {
        if (CurrentIndex >= 0 && CurrentIndex < _steps.Count)
            _steps[CurrentIndex].OnAfterLeave?.Invoke();
    }
}

internal sealed record InteractiveTourStateRecord(int Version, Dictionary<string, DateTimeOffset> SeenTours);

/// <summary>
/// Lightweight per-tour completion tracker so MainWindow and secondary windows can show
/// non-blocking one-time tour hints without ever nagging or duplicating onboarding state.
/// </summary>
internal static class InteractiveTourState
{
    public const int CurrentVersion = 1;
    public const string FileName = "tour.state.json";
    public const string MainWindowTourId = "main-window";

    public static bool HasSeenTour(string profileDirectory, string tourId)
    {
        if (string.IsNullOrWhiteSpace(profileDirectory) || string.IsNullOrWhiteSpace(tourId))
            return false;

        var seen = ReadSeenMap(profileDirectory);
        return seen.ContainsKey(tourId.Trim());
    }

    public static bool MarkTourSeen(string profileDirectory, string tourId)
    {
        if (string.IsNullOrWhiteSpace(profileDirectory) || string.IsNullOrWhiteSpace(tourId))
            return false;

        string normalizedId = tourId.Trim();
        try
        {
            Directory.CreateDirectory(profileDirectory);
            var seen = ReadSeenMap(profileDirectory);
            seen[normalizedId] = DateTimeOffset.UtcNow;
            var record = new InteractiveTourStateRecord(CurrentVersion, seen);
            string json = JsonSerializer.Serialize(record, ClassificationJsonContext.WebIndented.InteractiveTourStateRecord);
            ClassificationStore.WriteAtomic(Path.Combine(profileDirectory, FileName), json);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static bool ResetTourSeen(string profileDirectory, string? tourId = null)
    {
        if (string.IsNullOrWhiteSpace(profileDirectory))
            return false;

        string path = Path.Combine(profileDirectory, FileName);
        if (!File.Exists(path)) return true;

        try
        {
            if (string.IsNullOrWhiteSpace(tourId))
            {
                File.Delete(path);
                return true;
            }

            var seen = ReadSeenMap(profileDirectory);
            if (!seen.Remove(tourId.Trim()))
                return true;

            var record = new InteractiveTourStateRecord(CurrentVersion, seen);
            string json = JsonSerializer.Serialize(record, ClassificationJsonContext.WebIndented.InteractiveTourStateRecord);
            ClassificationStore.WriteAtomic(path, json);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static Dictionary<string, DateTimeOffset> ReadSeenMap(string profileDirectory)
    {
        var result = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        string path = Path.Combine(profileDirectory, FileName);
        if (!File.Exists(path)) return result;

        try
        {
            string raw = File.ReadAllText(path);
            var record = JsonSerializer.Deserialize(raw, ClassificationJsonContext.WebIndented.InteractiveTourStateRecord);
            if (record?.SeenTours is null) return result;
            foreach (var pair in record.SeenTours)
            {
                if (!string.IsNullOrWhiteSpace(pair.Key))
                    result[pair.Key.Trim()] = pair.Value;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Corrupt or locked tour state falls back cleanly without throwing.
        }

        return result;
    }
}
