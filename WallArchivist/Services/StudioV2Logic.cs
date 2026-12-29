using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace WallArchivist.Services;

/// <summary>
/// Workspace tabs inside the Wallpaper Config Studio panel.
/// </summary>
internal enum StudioWorkspaceTab
{
    Frame = 0,
    Color = 1,
    Fx = 2,
    Props = 3
}

/// <summary>
/// Pure-C# text weighting and control-selection heuristics for Studio V2 controls.
/// </summary>
internal static partial class StudioV2TextMetrics
{
    public const double TileFullRowWeightThreshold = 9.0;
    public const double SegmentMaxWeight = 6.0;
    public const int SegmentMaxOptions = 4;

    [GeneratedRegex(@"总开关|主开关|全部|master|enable\s+all", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MasterToggleRegex();

    /// <summary>
    /// Computes CJK-weighted visual length: CJK/fullwidth = 1.0, whitespace = 0.3, Latin/digit/ASCII = 0.55.
    /// </summary>
    public static double ComputeWeightedLength(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0.0;
        double weight = 0.0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c))
                weight += 0.3;
            else if (IsCjkOrFullWidth(c))
                weight += 1.0;
            else
                weight += 0.55;
        }
        return weight;
    }

    public static bool IsCjkOrFullWidth(char c) =>
        (c >= '\u2E80' && c <= '\u9FFF')
        || (c >= '\uAC00' && c <= '\uD7AF')
        || (c >= '\uF900' && c <= '\uFAFF')
        || (c >= '\uFE30' && c <= '\uFE4F')
        || (c >= '\uFF00' && c <= '\uFFEF');

    public static bool IsMasterToggleLabel(string? label) =>
        !string.IsNullOrWhiteSpace(label) && MasterToggleRegex().IsMatch(label);

    public static bool ShouldSpanFullRow(string? label) =>
        IsMasterToggleLabel(label) || ComputeWeightedLength(label) > TileFullRowWeightThreshold;

    public static bool ShouldUseSegmentedStrip(IReadOnlyList<string> optionLabels)
    {
        if (optionLabels is null || optionLabels.Count < 2 || optionLabels.Count > SegmentMaxOptions)
            return false;
        for (int i = 0; i < optionLabels.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(optionLabels[i])) return false;
            if (ComputeWeightedLength(optionLabels[i]) > SegmentMaxWeight) return false;
        }
        return true;
    }
}

/// <summary>
/// Pure layout engine for the 2-column bento ToggleTileGrid (min 320 DIP for 2 columns, 6 DIP gap,
/// Collapsed items skipped for live reflow, odd orphans left half-width without auto-span).
/// </summary>
internal static class ToggleTileGridLayout
{
    public const double TwoColumnMinWidth = 320.0;
    public const double DefaultGap = 6.0;

    internal readonly record struct ItemSpec(bool IsVisible, bool SpanTwoColumns, double DesiredHeight);
    internal readonly record struct Placement(bool IsPlaced, double X, double Y, double Width, double Height);

    public static int ResolveColumnCount(double availableWidth) =>
        double.IsFinite(availableWidth) && availableWidth >= TwoColumnMinWidth ? 2 : 1;

    public static double ComputeColumnWidth(double availableWidth, int columns, double gap = DefaultGap)
    {
        if (!double.IsFinite(availableWidth) || availableWidth <= 0) return 0.0;
        if (columns <= 1) return availableWidth;
        return Math.Max(0.0, (availableWidth - gap * (columns - 1)) / columns);
    }

    /// <summary>
    /// Computes item placements into <paramref name="placements"/> (same length as <paramref name="items"/>)
    /// and returns total layout height. Zero heap allocations when caller reuses <paramref name="placements"/>.
    /// </summary>
    public static double Arrange(
        ReadOnlySpan<ItemSpec> items,
        double availableWidth,
        Span<Placement> placements,
        out int visibleCount,
        double gap = DefaultGap)
    {
        int columns = ResolveColumnCount(availableWidth);
        double colWidth = ComputeColumnWidth(availableWidth, columns, gap);
        double fullWidth = double.IsFinite(availableWidth) ? Math.Max(0.0, availableWidth) : 0.0;

        visibleCount = 0;
        double y = 0.0;
        int col = 0;
        int pendingLeftIndex = -1;
        double rowHeight = 0.0;

        for (int i = 0; i < items.Length; i++)
        {
            var item = items[i];
            if (!item.IsVisible)
            {
                placements[i] = default;
                continue;
            }

            visibleCount++;
            double h = Math.Max(0.0, double.IsFinite(item.DesiredHeight) ? item.DesiredHeight : 0.0);
            bool spanFull = columns == 1 || item.SpanTwoColumns;

            if (spanFull)
            {
                if (pendingLeftIndex >= 0)
                {
                    placements[pendingLeftIndex] = new Placement(true, 0.0, y, colWidth, rowHeight);
                    y += rowHeight + gap;
                    pendingLeftIndex = -1;
                    col = 0;
                    rowHeight = 0.0;
                }

                placements[i] = new Placement(true, 0.0, y, fullWidth, h);
                y += h + gap;
                continue;
            }

            if (col == 0)
            {
                pendingLeftIndex = i;
                rowHeight = h;
                col = 1;
            }
            else
            {
                double unifiedH = Math.Max(rowHeight, h);
                placements[pendingLeftIndex] = new Placement(true, 0.0, y, colWidth, unifiedH);
                placements[i] = new Placement(true, colWidth + gap, y, colWidth, unifiedH);
                y += unifiedH + gap;
                pendingLeftIndex = -1;
                col = 0;
                rowHeight = 0.0;
            }
        }

        // Trailing odd orphan spans full row so lone tiles never leave ragged empty right halves.
        if (pendingLeftIndex >= 0)
        {
            placements[pendingLeftIndex] = new Placement(true, 0.0, y, fullWidth, rowHeight);
            y += rowHeight + gap;
        }

        return visibleCount > 0 ? Math.Max(0.0, y - gap) : 0.0;
    }
}

/// <summary>
/// Deterministic smart default workspace selector with LRU-32 session memory for manual picks.
/// </summary>
internal sealed class StudioWorkspaceSelector
{
    public const int DefaultCapacity = 32;

    private readonly int _capacity;
    private readonly Dictionary<string, LinkedListNode<(string Key, StudioWorkspaceTab Tab)>> _map;
    private readonly LinkedList<(string Key, StudioWorkspaceTab Tab)> _lru = new();

    public StudioWorkspaceSelector(int capacity = DefaultCapacity)
    {
        _capacity = Math.Max(1, capacity);
        _map = new Dictionary<string, LinkedListNode<(string Key, StudioWorkspaceTab Tab)>>(_capacity, StringComparer.OrdinalIgnoreCase);
    }

    public int Count => _map.Count;

    public void Clear()
    {
        _map.Clear();
        _lru.Clear();
    }

    public void RecordManualSelection(string? wallpaperId, StudioWorkspaceTab tab)
    {
        if (string.IsNullOrWhiteSpace(wallpaperId)) return;
        if (_map.TryGetValue(wallpaperId, out var existing))
        {
            existing.Value = (existing.Value.Key, tab);
            _lru.Remove(existing);
            _lru.AddFirst(existing);
            return;
        }

        var node = new LinkedListNode<(string Key, StudioWorkspaceTab Tab)>((wallpaperId, tab));
        _lru.AddFirst(node);
        _map[wallpaperId] = node;

        while (_map.Count > _capacity && _lru.Last is { } tail)
        {
            _lru.RemoveLast();
            _map.Remove(tail.Value.Key);
        }
    }

    public bool TryGetManualSelection(string? wallpaperId, out StudioWorkspaceTab tab)
    {
        if (!string.IsNullOrWhiteSpace(wallpaperId) && _map.TryGetValue(wallpaperId, out var node))
        {
            _lru.Remove(node);
            _lru.AddFirst(node);
            tab = node.Value.Tab;
            return true;
        }
        tab = StudioWorkspaceTab.Frame;
        return false;
    }

    /// <summary>
    /// 3-rule deterministic ladder:
    /// 1) Session manual pick for this wallpaper ID.
    /// 2) Props if wallpaper has >= 1 custom value property (Section=="custom" && IsValueProperty).
    /// 3) Frame otherwise.
    /// </summary>
    public StudioWorkspaceTab ResolveDefault(string? wallpaperId, IReadOnlyList<WallpaperPropertyDefinition>? properties)
    {
        if (TryGetManualSelection(wallpaperId, out var remembered))
            return remembered;

        if (properties is not null)
        {
            for (int i = 0; i < properties.Count; i++)
            {
                var p = properties[i];
                if (string.Equals(p.Section, "custom", StringComparison.OrdinalIgnoreCase) && p.IsValueProperty)
                    return StudioWorkspaceTab.Props;
            }
        }

        return StudioWorkspaceTab.Frame;
    }

    /// <summary>
    /// Accumulates mouse wheel delta over the tab strip and switches one tab per +/-120.
    /// Down (negative delta) moves to next tab; no wrap.
    /// </summary>
    public static int StepTabByWheel(ref int accumulator, int wheelDelta, int currentIndex, int tabCount)
    {
        if (tabCount <= 1 || wheelDelta == 0) return Math.Clamp(currentIndex, 0, Math.Max(0, tabCount - 1));
        accumulator += wheelDelta;
        int next = currentIndex;
        while (accumulator <= -120)
        {
            accumulator += 120;
            if (next < tabCount - 1) next++;
            else { accumulator = 0; break; }
        }
        while (accumulator >= 120)
        {
            accumulator -= 120;
            if (next > 0) next--;
            else { accumulator = 0; break; }
        }
        return next;
    }
}

/// <summary>
/// Pure math for continuous scrubbing, bipolar fills, angle soft-snaps, and inline numeric parsing.
/// </summary>
internal static class ScrubMath
{
    public const double DragThresholdDip = 3.0;
    public const double FineDragScale = 0.1;
    public const double AngleSoftSnapThresholdDeg = 4.0;
    private static readonly double[] AngleSnapTargets = [-180.0, -90.0, -45.0, 0.0, 45.0, 90.0, 180.0];

    public static double SnapToStep(double value, double min, double max, double step)
    {
        if (!double.IsFinite(value)) return min;
        if (max <= min) return min;
        double clamped = Math.Clamp(value, min, max);
        if (!double.IsFinite(step) || step <= 0) return clamped;
        if (clamped >= max) return max;
        double snapped = min + Math.Round((clamped - min) / step) * step;
        snapped = Math.Clamp(snapped, min, max);
        // Clean floating noise around zero
        if (Math.Abs(snapped) < 1e-12) snapped = 0.0;
        return snapped;
    }

    public static double ApplyRelativeDrag(double currentRaw, double deltaX, double trackWidth, double min, double max, bool fine)
    {
        if (trackWidth <= 0 || max <= min || !double.IsFinite(deltaX)) return currentRaw;
        double scale = fine ? FineDragScale : 1.0;
        double next = currentRaw + deltaX * ((max - min) / trackWidth) * scale;
        return Math.Clamp(next, min, max);
    }

    public static double ApplyAngleSoftSnap(double angleDeg, bool altDisablesSnap)
    {
        if (altDisablesSnap || !double.IsFinite(angleDeg)) return angleDeg;
        for (int i = 0; i < AngleSnapTargets.Length; i++)
        {
            if (Math.Abs(angleDeg - AngleSnapTargets[i]) <= AngleSoftSnapThresholdDeg)
                return AngleSnapTargets[i];
        }
        return angleDeg;
    }

    public static (double StartFraction, double EndFraction, bool ShowNeutralTick, double NeutralFraction)
        ComputeFillSpan(double min, double max, double reset, double value)
    {
        double span = max - min;
        if (!(span > 0) || !double.IsFinite(span))
            return (0.0, 0.0, false, 0.0);

        double valFrac = Math.Clamp((value - min) / span, 0.0, 1.0);
        bool hasInternalReset = reset > min + 1e-9 && reset < max - 1e-9;
        double resetFrac = hasInternalReset ? Math.Clamp((reset - min) / span, 0.0, 1.0) : 0.0;

        // Signed ranges (min < 0 < max) use bipolar fill from 0/reset; positive unipolar ranges fill from min -> value.
        bool isSignedBipolar = min < -1e-9 && max > 1e-9 && hasInternalReset;
        if (isSignedBipolar)
            return (Math.Min(resetFrac, valFrac), Math.Max(resetFrac, valFrac), true, resetFrac);

        return (0.0, valFrac, hasInternalReset, resetFrac);
    }

    public static bool TryParseNumericInput(string? rawText, out double parsed)
    {
        parsed = 0.0;
        if (string.IsNullOrWhiteSpace(rawText)) return false;
        string cleaned = rawText.Trim()
            .Replace("px", "", StringComparison.OrdinalIgnoreCase)
            .TrimEnd('%', '°', ' ')
            .Replace('−', '-')
            .Replace('－', '-');
        if (!double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed)
            && !double.TryParse(cleaned, NumberStyles.Float, CultureInfo.CurrentCulture, out parsed))
        {
            return false;
        }
        return double.IsFinite(parsed);
    }
}

/// <summary>
/// Pure 2-D math for ColorTintPad2D (X = Temperature -100..+100, Y = Tint +100 top .. -100 bottom).
/// </summary>
internal static class ColorTintPadMath
{
    public const double MinValue = -100.0;
    public const double MaxValue = 100.0;
    public const double CenterSnapRadiusDip = 4.0;

    public static double TempToX(double temp, double width)
    {
        if (width <= 0 || !double.IsFinite(temp)) return 0.0;
        return (Math.Clamp(temp, MinValue, MaxValue) - MinValue) / (MaxValue - MinValue) * width;
    }

    public static double TintToY(double tint, double height)
    {
        if (height <= 0 || !double.IsFinite(tint)) return 0.0;
        // Top = +100 (magenta), bottom = -100 (green)
        return (MaxValue - Math.Clamp(tint, MinValue, MaxValue)) / (MaxValue - MinValue) * height;
    }

    public static (double Temp, double Tint) PositionToTempTint(
        double x, double y, double width, double height, double snapRadiusDip = CenterSnapRadiusDip)
    {
        if (width <= 0 || height <= 0) return (0.0, 0.0);
        double cx = width * 0.5;
        double cy = height * 0.5;
        double dx = x - cx;
        double dy = y - cy;
        if (snapRadiusDip > 0 && (dx * dx + dy * dy) <= snapRadiusDip * snapRadiusDip)
            return (0.0, 0.0);

        double normX = Math.Clamp(x / width, 0.0, 1.0);
        double normY = Math.Clamp(y / height, 0.0, 1.0);
        double temp = Math.Round(MinValue + normX * (MaxValue - MinValue));
        double tint = Math.Round(MaxValue - normY * (MaxValue - MinValue));
        if (temp == 0) temp = 0.0;
        if (tint == 0) tint = 0.0;
        return (Math.Clamp(temp, MinValue, MaxValue), Math.Clamp(tint, MinValue, MaxValue));
    }

    public static (double Temp, double Tint) ApplyRelativeFineDrag(
        double startTemp, double startTint, double deltaX, double deltaY, double width, double height)
    {
        if (width <= 0 || height <= 0) return (startTemp, startTint);
        double nextTemp = startTemp + deltaX * ((MaxValue - MinValue) / width) * ScrubMath.FineDragScale;
        double nextTint = startTint - deltaY * ((MaxValue - MinValue) / height) * ScrubMath.FineDragScale;
        return (Math.Clamp(nextTemp, MinValue, MaxValue), Math.Clamp(nextTint, MinValue, MaxValue));
    }
}

/// <summary>
/// Pure active-state dot computation for the 4 workspace tabs (§3.3).
/// Computed directly from property values and FX profile, never by walking UI.
/// </summary>
internal static class StudioWorkspaceDots
{
    private static readonly string[] AlignmentKeys =
        ["alignment", "alignmentposition", "alignmentx", "alignmenty", "alignmentz", "alignmentfliph"];

    private static readonly string[] ColorSliderKeys =
        ["wec_brs", "wec_con", "wec_sa", "wec_hue"];

    internal readonly record struct DotState(bool Frame, bool Color, bool Fx, bool Props)
    {
        public bool ForTab(StudioWorkspaceTab tab) => tab switch
        {
            StudioWorkspaceTab.Frame => Frame,
            StudioWorkspaceTab.Color => Color,
            StudioWorkspaceTab.Fx => Fx,
            StudioWorkspaceTab.Props => Props,
            _ => false
        };
    }

    public static DotState Compute(
        IReadOnlyList<WallpaperPropertyDefinition>? properties,
        IReadOnlyDictionary<string, JsonNode?>? values,
        IReadOnlyDictionary<string, JsonNode?>? defaults,
        WallpaperFxProfile? fxProfile)
    {
        bool frame = false;
        bool color = false;
        bool fx = fxProfile is { Enabled: true, IsActive: true };
        bool props = false;

        if (values is not null)
        {
            // Frame: any alignment* != WE default, or zoom != 100%
            for (int i = 0; i < AlignmentKeys.Length; i++)
            {
                string key = AlignmentKeys[i];
                if (!values.TryGetValue(key, out var val)) continue;
                JsonNode? def = null;
                defaults?.TryGetValue(key, out def);
                if (def is not null && !NodesEqual(val, def))
                {
                    frame = true;
                    break;
                }
            }
            if (!frame && values.TryGetValue("alignmentz", out var zoomNode) && TryReadDouble(zoomNode, out double z))
            {
                if (Math.Abs(z - 100.0) > 0.05) frame = true;
            }

            // Color: wec_e on with any wec_* != 50, or LUT != None, or schemecolor != default
            if (values.TryGetValue("wec_e", out var wecE) && ReadBool(wecE))
            {
                for (int i = 0; i < ColorSliderKeys.Length; i++)
                {
                    if (values.TryGetValue(ColorSliderKeys[i], out var node)
                        && TryReadDouble(node, out double num)
                        && Math.Abs(num - 50.0) > 0.01)
                    {
                        color = true;
                        break;
                    }
                }
            }
            if (!color && values.TryGetValue("wcc_v", out var lutNode))
            {
                string lut = WallpaperConditionEvaluator.NodeToKeyString(lutNode);
                if (!string.IsNullOrWhiteSpace(lut)) color = true;
            }
            if (!color && values.TryGetValue("schemecolor", out var schemeNode))
            {
                JsonNode? defScheme = null;
                defaults?.TryGetValue("schemecolor", out defScheme);
                if (defScheme is not null && !NodesEqual(schemeNode, defScheme))
                    color = true;
            }

            // Props: any custom/playback value property != default
            if (properties is not null)
            {
                for (int i = 0; i < properties.Count; i++)
                {
                    var p = properties[i];
                    if (!p.IsValueProperty) continue;
                    if (!string.Equals(p.Section, "custom", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(p.Section, "playback", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (!values.TryGetValue(p.Key, out var cur)) continue;
                    JsonNode? defVal = p.DefaultValue;
                    if (defaults is not null && defaults.TryGetValue(p.Key, out var d))
                        defVal = d;
                    if (!NodesEqual(cur, defVal))
                    {
                        props = true;
                        break;
                    }
                }
            }
        }

        return new DotState(frame, color, fx, props);
    }

    private static bool NodesEqual(JsonNode? a, JsonNode? b)
    {
        if (a is null && b is null) return true;
        if (a is null || b is null) return false;
        return string.Equals(
            WallpaperConditionEvaluator.NodeToKeyString(a),
            WallpaperConditionEvaluator.NodeToKeyString(b),
            StringComparison.OrdinalIgnoreCase);
    }

    private static bool ReadBool(JsonNode? node)
    {
        if (node is not JsonValue v) return false;
        if (v.TryGetValue<bool>(out bool b)) return b;
        if (v.TryGetValue<int>(out int i)) return i != 0;
        if (v.TryGetValue<string>(out var s)) return s.Equals("true", StringComparison.OrdinalIgnoreCase) || s == "1";
        return false;
    }

    private static bool TryReadDouble(JsonNode? node, out double result)
    {
        result = 0.0;
        if (node is not JsonValue v) return false;
        if (v.TryGetValue<double>(out double d) && double.IsFinite(d)) { result = d; return true; }
        if (v.TryGetValue<int>(out int i)) { result = i; return true; }
        if (v.TryGetValue<long>(out long l)) { result = l; return true; }
        if (v.TryGetValue<string>(out var s)
            && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)
            && double.IsFinite(parsed))
        {
            result = parsed;
            return true;
        }
        return false;
    }
}

/// <summary>
/// Pure-C# color derivation for the anti-glare Primary CTA (Dark translucent Fresnel tint,
/// tactile dim-on-press, solid accessible Light/HighContrast surfaces).
/// </summary>
internal readonly record struct GlassPrimaryCtaTokens(
    ArgbColor Background,
    ArgbColor HoverBackground,
    ArgbColor PressedBackground,
    ArgbColor RimTop,
    ArgbColor RimBottom,
    ArgbColor Foreground);

/// <summary>
/// Pure-C# color derivation for Studio V2 GlassControlBrushes (§2.0), Specular Rim (§1.4),
/// Rating inline ink tokens, MetricBest emphasis ink, and anti-glare Primary CTA.
/// </summary>
internal readonly record struct GlassControlTokens(
    ArgbColor Card,
    ArgbColor CardHover,
    ArgbColor CardPressed,
    ArgbColor CardOn,
    ArgbColor CardOnHover,
    ArgbColor Border,
    ArgbColor BorderHover,
    ArgbColor BorderOn,
    ArgbColor Accent,
    ArgbColor AccentFill,
    ArgbColor AccentFillPressed,
    ArgbColor TextPrimary,
    ArgbColor TextSecondary,
    ArgbColor Track,
    ArgbColor Knob,
    ArgbColor KnobBorder,
    ArgbColor Tick,
    ArgbColor RatingAdultInk,
    ArgbColor RatingMatureInk,
    ArgbColor MetricBestInk)
{
    public static readonly ArgbColor DarkRatingAdultInk = new(255, 0xFF, 0x8A, 0x80);
    public static readonly ArgbColor DarkRatingMatureInk = new(255, 0xFF, 0xC8, 0x70);
    public static readonly ArgbColor LightRatingAdultInk = new(255, 0xB3, 0x1B, 0x1B);
    public static readonly ArgbColor LightRatingMatureInk = new(255, 0x8F, 0x4F, 0x00);

    public static GlassControlTokens Compute(
        SecondaryGlassSurfacePalette p,
        ArgbColor accent,
        bool isHighContrast = false,
        ArgbColor? hcBg = null,
        ArgbColor? hcFg = null,
        ArgbColor? hcAccent = null)
    {
        if (isHighContrast)
        {
            var bg = hcBg ?? p.Panel;
            var fg = hcFg ?? p.TextPrimary;
            var ac = hcAccent ?? accent;
            var sel = new ArgbColor(72, ac.R, ac.G, ac.B);
            return new GlassControlTokens(
                Card: bg,
                CardHover: bg,
                CardPressed: sel,
                CardOn: sel,
                CardOnHover: new ArgbColor(96, ac.R, ac.G, ac.B),
                Border: fg,
                BorderHover: ac,
                BorderOn: ac,
                Accent: ac,
                AccentFill: sel,
                AccentFillPressed: new ArgbColor(110, ac.R, ac.G, ac.B),
                TextPrimary: fg,
                TextSecondary: fg,
                Track: bg,
                Knob: fg,
                KnobBorder: fg,
                Tick: fg,
                RatingAdultInk: ac,
                RatingMatureInk: fg,
                MetricBestInk: ac);
        }

        var card = p.Card;
        var cardHover = p.CardHover;
        var cardPressed = new ArgbColor((byte)Math.Min(255, cardHover.A + 24), cardHover.R, cardHover.G, cardHover.B);
        ArgbColor cardOn;
        ArgbColor cardOnHover;
        if (p.IsLight)
        {
            // Light glass: crisp frosted porcelain tinted gently with accent (never muddy grey-teal).
            static byte BlendWhite(byte c, double weight) =>
                (byte)Math.Clamp((int)Math.Round(255.0 * (1.0 - weight) + c * weight), 0, 255);
            byte onA = Math.Max(p.Card.A, (byte)204);
            cardOn = new ArgbColor(onA, BlendWhite(accent.R, 0.11), BlendWhite(accent.G, 0.11), BlendWhite(accent.B, 0.11));
            cardOnHover = new ArgbColor((byte)Math.Min(244, onA + 18), BlendWhite(accent.R, 0.16), BlendWhite(accent.G, 0.16), BlendWhite(accent.B, 0.16));
        }
        else
        {
            cardOn = new ArgbColor(46, accent.R, accent.G, accent.B);
            cardOnHover = new ArgbColor(58, accent.R, accent.G, accent.B);
        }
        var border = new ArgbColor((byte)Math.Clamp((int)Math.Round(p.PillBorder.A * 0.45), 0, 255), p.PillBorder.R, p.PillBorder.G, p.PillBorder.B);
        var borderHover = new ArgbColor(150, accent.R, accent.G, accent.B);
        var borderOn = new ArgbColor((byte)Math.Round(150 * 0.60), accent.R, accent.G, accent.B);
        var accentSolid = new ArgbColor(255, accent.R, accent.G, accent.B);
        var accentFill = new ArgbColor(96, accent.R, accent.G, accent.B);
        var accentFillPressed = new ArgbColor(126, accent.R, accent.G, accent.B);
        var track = p.IsLight ? new ArgbColor(30, 0, 0, 0) : new ArgbColor(40, 255, 255, 255);
        var knob = new ArgbColor(255, 255, 255, 255);
        var knobBorder = p.IsLight ? border : new ArgbColor(0, 0, 0, 0);
        var tick = new ArgbColor(90, p.TextSecondary.R, p.TextSecondary.G, p.TextSecondary.B);
        var ratingAdult = p.IsLight ? LightRatingAdultInk : DarkRatingAdultInk;
        var ratingMature = p.IsLight ? LightRatingMatureInk : DarkRatingMatureInk;
        var metricBest = ComputeMetricBestInk(p.IsLight, accentSolid);

        return new GlassControlTokens(
            Card: card,
            CardHover: cardHover,
            CardPressed: cardPressed,
            CardOn: cardOn,
            CardOnHover: cardOnHover,
            Border: border,
            BorderHover: borderHover,
            BorderOn: borderOn,
            Accent: accentSolid,
            AccentFill: accentFill,
            AccentFillPressed: accentFillPressed,
            TextPrimary: p.TextPrimary,
            TextSecondary: p.TextSecondary,
            Track: track,
            Knob: knob,
            KnobBorder: knobBorder,
            Tick: tick,
            RatingAdultInk: ratingAdult,
            RatingMatureInk: ratingMature,
            MetricBestInk: metricBest);
    }

    public static GlassPrimaryCtaTokens ComputePrimaryCta(
        bool isLight,
        bool isTranslucent,
        ArgbColor accent,
        bool isHighContrast = false,
        ArgbColor? accentInk = null,
        ArgbColor? hcBg = null,
        ArgbColor? hcFg = null,
        ArgbColor? hcAccent = null)
    {
        if (isHighContrast)
        {
            var bg = hcBg ?? new ArgbColor(255, 0, 0, 0);
            var fg = hcFg ?? new ArgbColor(255, 255, 255, 255);
            var ac = hcAccent ?? accent;
            var onAc = accentInk ?? bg;
            return new GlassPrimaryCtaTokens(
                Background: new ArgbColor(255, ac.R, ac.G, ac.B),
                HoverBackground: BlendArgb(ac, bg, 0.12, 255),
                PressedBackground: BlendArgb(ac, bg, 0.24, 255),
                RimTop: fg,
                RimBottom: fg,
                Foreground: onAc);
        }

        if (isLight)
        {
            var onAc = accentInk ?? (RelativeLuminance(accent) > 0.36
                ? new ArgbColor(255, 0x11, 0x18, 0x20)
                : new ArgbColor(255, 0xFF, 0xFF, 0xFF));
            var shiftTarget = onAc.R < 64
                ? new ArgbColor(255, 255, 255, 255)
                : new ArgbColor(255, 0, 0, 0);
            byte restA = isTranslucent ? (byte)0xEB : (byte)0xFF;
            byte hoverA = isTranslucent ? (byte)0xF5 : (byte)0xFF;
            return new GlassPrimaryCtaTokens(
                Background: new ArgbColor(restA, accent.R, accent.G, accent.B),
                HoverBackground: BlendArgb(accent, shiftTarget, 0.10, hoverA),
                PressedBackground: BlendArgb(accent, shiftTarget, 0.20, 0xFF),
                RimTop: new ArgbColor(0xD9, accent.R, accent.G, accent.B),
                RimBottom: new ArgbColor(0xFF, accent.R, accent.G, accent.B),
                Foreground: onAc);
        }

        // Dark glass: anti-glare translucent accent tint, Fresnel gradient rim (#66 -> #20),
        // and tactile sink on press (#40 rest -> #55 hover -> #30 pressed).
        return new GlassPrimaryCtaTokens(
            Background: new ArgbColor(0x40, accent.R, accent.G, accent.B),
            HoverBackground: new ArgbColor(0x55, accent.R, accent.G, accent.B),
            PressedBackground: new ArgbColor(0x30, accent.R, accent.G, accent.B),
            RimTop: new ArgbColor(0x66, accent.R, accent.G, accent.B),
            RimBottom: new ArgbColor(0x20, accent.R, accent.G, accent.B),
            Foreground: new ArgbColor(0xFF, 0xF4, 0xF8, 0xFF));
    }

    public static ArgbColor ComputeMetricBestInk(bool isLight, ArgbColor accent)
    {
        var opaque = new ArgbColor(255, accent.R, accent.G, accent.B);
        double luma = RelativeLuminance(opaque);
        if (isLight)
        {
            // Ensure WCAG >= 4.5:1 against light frosted porcelain (~#EFF2F8, L≈0.88).
            if (luma <= 0.14)
                return opaque;
            var deepTarget = new ArgbColor(255, 0x0C, 0x24, 0x48);
            for (int step = 1; step <= 20; step++)
            {
                var candidate = BlendArgb(opaque, deepTarget, step / 20.0, 255);
                if (RelativeLuminance(candidate) <= 0.14)
                    return candidate;
            }
            return new ArgbColor(255, 0x15, 0x55, 0xA0);
        }

        // Ensure WCAG >= 4.5:1 against dark glass (~#1B263B, L≈0.02).
        if (luma >= 0.36)
            return opaque;
        var liftTarget = new ArgbColor(255, 0xE6, 0xF1, 0xFF);
        for (int step = 1; step <= 20; step++)
        {
            var candidate = BlendArgb(opaque, liftTarget, step / 20.0, 255);
            if (RelativeLuminance(candidate) >= 0.36)
                return candidate;
        }
        return new ArgbColor(255, 0x9D, 0xC8, 0xFF);
    }

    private static double RelativeLuminance(ArgbColor c)
    {
        static double Linear(byte channel)
        {
            double s = channel / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);
    }

    private static ArgbColor BlendArgb(ArgbColor from, ArgbColor to, double t, byte alpha)
    {
        double clamped = Math.Clamp(t, 0.0, 1.0);
        return new ArgbColor(
            alpha,
            (byte)Math.Clamp((int)Math.Round(from.R + (to.R - from.R) * clamped), 0, 255),
            (byte)Math.Clamp((int)Math.Round(from.G + (to.G - from.G) * clamped), 0, 255),
            (byte)Math.Clamp((int)Math.Round(from.B + (to.B - from.B) * clamped), 0, 255));
    }

    public static (ArgbColor Top, ArgbColor Mid, ArgbColor Bottom) ComputeSpecularRimStops(
        SecondaryGlassSurfacePalette p,
        bool isHighContrast = false)
    {
        var hairline = p.BorderHairline;
        if (isHighContrast || !p.IsTranslucent || p.IsLight)
            return (hairline, hairline, hairline);

        byte topA = (byte)Math.Min(100, (int)Math.Round(hairline.A * 1.6));
        byte botA = (byte)Math.Clamp((int)Math.Round(hairline.A * 0.55), 0, 255);
        return (
            new ArgbColor(topA, hairline.R, hairline.G, hairline.B),
            hairline,
            new ArgbColor(botA, hairline.R, hairline.G, hairline.B));
    }
}
