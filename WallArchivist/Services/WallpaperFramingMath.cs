using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace WallArchivist.Services;

internal enum TaskbarEdge
{
    None = 0,
    Bottom = 1,
    Top = 2,
    Left = 3,
    Right = 4
}

internal enum WallpaperAlignmentMode
{
    Cover = 0,
    Fit = 1,
    Stretch = 2,
    Center = 3,
    Free = 4
}

internal enum SmartFitMode
{
    FillCenter = 0,
    FillTop = 1,
    FillBottom = 2,
    AvoidTaskbar = 3,
    FaceCenter = 4
}

[Flags]
internal enum FramingSnapGuides
{
    None = 0,
    LeftEdge = 1 << 0,
    RightEdge = 1 << 1,
    TopEdge = 1 << 2,
    BottomEdge = 1 << 3,
    VerticalCenter = 1 << 4,
    HorizontalCenter = 1 << 5,
    TaskbarTopEdge = 1 << 6,
    TaskbarBottomEdge = 1 << 7,
    TaskbarLeftEdge = 1 << 8,
    TaskbarRightEdge = 1 << 9,
    WorkVerticalCenter = 1 << 10,
    WorkHorizontalCenter = 1 << 11
}

internal readonly record struct NormalizedRect(double Left, double Top, double Width, double Height)
{
    public double Right => Left + Width;
    public double Bottom => Top + Height;
    public double CenterX => Left + Width * 0.5;
    public double CenterY => Top + Height * 0.5;
}

/// <summary>
/// Full physical/logical monitor bounds and work area (excluding taskbar / docked bars).
/// </summary>
internal sealed record MonitorGeometry(
    int Index,
    string DeviceName,
    string DisplayName,
    int MonitorLeft,
    int MonitorTop,
    int MonitorWidth,
    int MonitorHeight,
    int WorkLeft,
    int WorkTop,
    int WorkWidth,
    int WorkHeight,
    uint DpiX,
    uint DpiY,
    bool IsPrimary)
{
    public static readonly MonitorGeometry Default16x10 = Create(
        width: 2560, height: 1600, taskbarBottomPx: 48, dpi: 144, index: 0,
        deviceName: @"\\.\DISPLAY1", displayName: "Display 1 (2560×1600)", isPrimary: true);

    public static readonly MonitorGeometry Default16x9 = Create(
        width: 1920, height: 1080, taskbarBottomPx: 40, dpi: 96, index: 0,
        deviceName: @"\\.\DISPLAY1", displayName: "Display 1 (1920×1080)", isPrimary: true);

    public int SafeWidth => Math.Max(1, MonitorWidth);
    public int SafeHeight => Math.Max(1, MonitorHeight);
    public double AspectRatio => (double)SafeWidth / SafeHeight;
    public double DpiScale => DpiX > 0 ? DpiX / 96.0 : 1.0;

    public int TaskbarLeftPx => Math.Clamp(WorkLeft - MonitorLeft, 0, SafeWidth);
    public int TaskbarTopPx => Math.Clamp(WorkTop - MonitorTop, 0, SafeHeight);
    public int TaskbarRightPx => Math.Clamp((MonitorLeft + SafeWidth) - (WorkLeft + Math.Clamp(WorkWidth, 0, SafeWidth)), 0, SafeWidth);
    public int TaskbarBottomPx => Math.Clamp((MonitorTop + SafeHeight) - (WorkTop + Math.Clamp(WorkHeight, 0, SafeHeight)), 0, SafeHeight);

    public double TaskbarLeftFraction => (double)TaskbarLeftPx / SafeWidth;
    public double TaskbarTopFraction => (double)TaskbarTopPx / SafeHeight;
    public double TaskbarRightFraction => (double)TaskbarRightPx / SafeWidth;
    public double TaskbarBottomFraction => (double)TaskbarBottomPx / SafeHeight;

    public double WorkLeftFraction => TaskbarLeftFraction;
    public double WorkTopFraction => TaskbarTopFraction;
    public double WorkRightFraction => Math.Clamp(1.0 - TaskbarRightFraction, WorkLeftFraction, 1.0);
    public double WorkBottomFraction => Math.Clamp(1.0 - TaskbarBottomFraction, WorkTopFraction, 1.0);
    public double WorkWidthFraction => Math.Max(1e-4, WorkRightFraction - WorkLeftFraction);
    public double WorkHeightFraction => Math.Max(1e-4, WorkBottomFraction - WorkTopFraction);
    public double WorkCenterXFraction => (WorkLeftFraction + WorkRightFraction) * 0.5;
    public double WorkCenterYFraction => (WorkTopFraction + WorkBottomFraction) * 0.5;

    public TaskbarEdge TaskbarEdge
    {
        get
        {
            int b = TaskbarBottomPx;
            int t = TaskbarTopPx;
            int l = TaskbarLeftPx;
            int r = TaskbarRightPx;
            int max = Math.Max(Math.Max(b, t), Math.Max(l, r));
            if (max <= 0) return TaskbarEdge.None;
            if (b == max) return TaskbarEdge.Bottom;
            if (t == max) return TaskbarEdge.Top;
            if (l == max) return TaskbarEdge.Left;
            return TaskbarEdge.Right;
        }
    }

    public static MonitorGeometry Create(
        int width,
        int height,
        int taskbarBottomPx = 0,
        int taskbarTopPx = 0,
        int taskbarLeftPx = 0,
        int taskbarRightPx = 0,
        uint dpi = 96,
        int index = 0,
        string deviceName = @"\\.\DISPLAY1",
        string displayName = "Display 1",
        bool isPrimary = true)
    {
        int w = Math.Max(1, width);
        int h = Math.Max(1, height);
        int left = Math.Clamp(taskbarLeftPx, 0, w - 1);
        int top = Math.Clamp(taskbarTopPx, 0, h - 1);
        int right = Math.Clamp(taskbarRightPx, 0, w - left - 1);
        int bottom = Math.Clamp(taskbarBottomPx, 0, h - top - 1);
        uint safeDpi = dpi == 0 ? 96u : dpi;

        return new MonitorGeometry(
            Index: Math.Max(0, index),
            DeviceName: deviceName,
            DisplayName: displayName,
            MonitorLeft: 0,
            MonitorTop: 0,
            MonitorWidth: w,
            MonitorHeight: h,
            WorkLeft: left,
            WorkTop: top,
            WorkWidth: w - left - right,
            WorkHeight: h - top - bottom,
            DpiX: safeDpi,
            DpiY: safeDpi,
            IsPrimary: isPrimary);
    }

    public static MonitorGeometry FromRects(
        int monLeft,
        int monTop,
        int monRight,
        int monBottom,
        int workLeft,
        int workTop,
        int workRight,
        int workBottom,
        uint dpiX = 96,
        uint dpiY = 96,
        int index = 0,
        string deviceName = "",
        string displayName = "",
        bool isPrimary = false)
    {
        int mw = Math.Max(1, monRight - monLeft);
        int mh = Math.Max(1, monBottom - monTop);
        int wl = Math.Clamp(workLeft, monLeft, monLeft + mw - 1);
        int wt = Math.Clamp(workTop, monTop, monTop + mh - 1);
        int wr = Math.Clamp(workRight, wl + 1, monLeft + mw);
        int wb = Math.Clamp(workBottom, wt + 1, monTop + mh);

        string resolvedDevice = string.IsNullOrWhiteSpace(deviceName) ? $@"\\.\DISPLAY{index + 1}" : deviceName;
        string resolvedName = string.IsNullOrWhiteSpace(displayName)
            ? $"Display {index + 1} ({mw}×{mh})"
            : displayName;

        return new MonitorGeometry(
            Index: Math.Max(0, index),
            DeviceName: resolvedDevice,
            DisplayName: resolvedName,
            MonitorLeft: monLeft,
            MonitorTop: monTop,
            MonitorWidth: mw,
            MonitorHeight: mh,
            WorkLeft: wl,
            WorkTop: wt,
            WorkWidth: wr - wl,
            WorkHeight: wb - wt,
            DpiX: dpiX == 0 ? 96u : dpiX,
            DpiY: dpiY == 0 ? 96u : dpiY,
            IsPrimary: isPrimary);
    }
}

/// <summary>
/// Exact Wallpaper Engine alignment property bundle (mirrors WallpaperConfigSchema.cs keys & ranges).
/// </summary>
internal readonly record struct WallpaperFramingState(
    WallpaperAlignmentMode Alignment,
    double AlignmentPosition,
    double AlignmentX,
    double AlignmentY,
    double AlignmentZoom,
    bool FlipHorizontal = false)
{
    public static readonly WallpaperFramingState Default = new(
        WallpaperAlignmentMode.Cover,
        AlignmentPosition: 50.0,
        AlignmentX: 50.0,
        AlignmentY: 50.0,
        AlignmentZoom: 100.0,
        FlipHorizontal: false);

    public WallpaperFramingState Clamped() => new(
        Enum.IsDefined(Alignment) ? Alignment : WallpaperAlignmentMode.Cover,
        Math.Round(Math.Clamp(WallpaperFramingMath.FiniteOr(AlignmentPosition, 50.0), WallpaperFramingMath.MinPosition, WallpaperFramingMath.MaxPosition), 1),
        Math.Round(Math.Clamp(WallpaperFramingMath.FiniteOr(AlignmentX, 50.0), WallpaperFramingMath.MinPosition, WallpaperFramingMath.MaxPosition), 1),
        Math.Round(Math.Clamp(WallpaperFramingMath.FiniteOr(AlignmentY, 50.0), WallpaperFramingMath.MinPosition, WallpaperFramingMath.MaxPosition), 1),
        Math.Round(Math.Clamp(WallpaperFramingMath.FiniteOr(AlignmentZoom, 100.0), WallpaperFramingMath.MinZoom, WallpaperFramingMath.MaxZoom), 1),
        FlipHorizontal);

    public Dictionary<string, JsonNode?> ToPropertyMap()
    {
        var c = Clamped();
        return new Dictionary<string, JsonNode?>(6, StringComparer.OrdinalIgnoreCase)
        {
            ["alignment"] = JsonValue.Create((int)c.Alignment),
            ["alignmentposition"] = JsonValue.Create(Math.Round(c.AlignmentPosition, 1)),
            ["alignmentx"] = JsonValue.Create(c.AlignmentX),
            ["alignmenty"] = JsonValue.Create(c.AlignmentY),
            ["alignmentz"] = JsonValue.Create(c.AlignmentZoom),
            ["alignmentfliph"] = JsonValue.Create(c.FlipHorizontal)
        };
    }

    public Dictionary<string, JsonNode?> ApplyTo(IDictionary<string, JsonNode?> target)
    {
        var map = ToPropertyMap();
        foreach (var (k, v) in map)
            target[k] = v?.DeepClone();
        return map;
    }

    public static WallpaperFramingState FromPropertyMap(IReadOnlyDictionary<string, JsonNode?>? values)
    {
        if (values is null) return Default;
        int rawAlign = (int)Math.Round(ReadDouble(values, "alignment", 0));
        var mode = rawAlign is >= 0 and <= 4 ? (WallpaperAlignmentMode)rawAlign : WallpaperAlignmentMode.Cover;
        double pos = ReadDouble(values, "alignmentposition", 50.0);
        double x = ReadDouble(values, "alignmentx", 50.0);
        double y = ReadDouble(values, "alignmenty", 50.0);
        double z = ReadDouble(values, "alignmentz", 100.0);
        bool flip = ReadBool(values, "alignmentfliph", false);
        return new WallpaperFramingState(mode, pos, x, y, z, flip).Clamped();
    }

    private static double ReadDouble(IReadOnlyDictionary<string, JsonNode?> values, string key, double fallback)
    {
        if (!values.TryGetValue(key, out var node) || node is not JsonValue v) return fallback;
        if (v.TryGetValue<double>(out double d) && double.IsFinite(d)) return d;
        if (v.TryGetValue<int>(out int i)) return i;
        if (v.TryGetValue<long>(out long l)) return l;
        if (v.TryGetValue<float>(out float f) && float.IsFinite(f)) return f;
        if (v.TryGetValue<string>(out var s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double p) && double.IsFinite(p))
            return p;
        return fallback;
    }

    private static bool ReadBool(IReadOnlyDictionary<string, JsonNode?> values, string key, bool fallback)
    {
        if (!values.TryGetValue(key, out var node) || node is not JsonValue v) return fallback;
        if (v.TryGetValue<bool>(out bool b)) return b;
        if (v.TryGetValue<int>(out int i)) return i != 0;
        if (v.TryGetValue<string>(out var s)) return s.Equals("true", StringComparison.OrdinalIgnoreCase) || s == "1";
        return fallback;
    }
}

internal readonly record struct WallpaperFramingLayout(
    NormalizedRect ImageRect,
    double GapLeft,
    double GapTop,
    double GapRight,
    double GapBottom,
    double WorkGapLeft,
    double WorkGapTop,
    double WorkGapRight,
    double WorkGapBottom,
    double MinimumCoverZoomPercent,
    double MinimumWorkCoverZoomPercent)
{
    public bool HasMonitorBlackGaps => GapLeft > 1e-4 || GapTop > 1e-4 || GapRight > 1e-4 || GapBottom > 1e-4;
    public bool HasWorkAreaBlackGaps => WorkGapLeft > 1e-4 || WorkGapTop > 1e-4 || WorkGapRight > 1e-4 || WorkGapBottom > 1e-4;
}

internal readonly record struct SmartFitResult(
    WallpaperFramingState State,
    WallpaperFramingLayout Layout,
    SmartFitMode Mode,
    bool UsedFace = false,
    DetectedFace? SelectedFace = null,
    bool ClampedByMaxZoom = false);

internal readonly record struct MagneticSnapResult(
    WallpaperFramingState State,
    FramingSnapGuides Guides,
    double? SnapLineX,
    double? SnapLineY)
{
    public bool HasSnap => Guides != FramingSnapGuides.None;
}

/// <summary>
/// Exact monitor/taskbar geometry and Wallpaper Engine alignment/zoom framing math.
/// Pure math helpers are headless-safe and deterministic to 0.1% precision.
/// </summary>
internal static class WallpaperFramingMath
{
    public const double MinPosition = 0.0;
    public const double MaxPosition = 100.0;
    public const double MinZoom = 10.0;
    public const double MaxZoom = 200.0;
    public const double DefaultSnapThreshold = 0.015; // 1.5% of monitor viewport

    private const double AspectEpsilon = 1e-6;
    private const double CeilEpsilon = 1e-7;

    /// <summary>
    /// Enumerates all active Win32 monitors with exact rcMonitor, rcWork (taskbar-aware), and per-monitor DPI.
    /// Falls back safely to a synthetic 16:10 monitor when headless or Win32 returns empty.
    /// </summary>
    public static IReadOnlyList<MonitorGeometry> GetAllMonitorGeometries(bool fallback16x10 = true)
    {
        var list = new List<MonitorGeometry>();
        try
        {
            int index = 0;
            bool Callback(nint hMonitor, nint hdc, nint lprc, nint dwData)
            {
                var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
                if (!GetMonitorInfoW(hMonitor, ref info))
                    return true;

                uint dpiX = 96, dpiY = 96;
                try
                {
                    if (GetDpiForMonitor(hMonitor, MDT_EFFECTIVE_DPI, out uint dx, out uint dy) == 0 && dx > 0 && dy > 0)
                    {
                        dpiX = dx;
                        dpiY = dy;
                    }
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
                {
                    // Older OS or sandboxed environment; keep 96 DPI fallback.
                }

                bool isPrimary = (info.dwFlags & MONITORINFOF_PRIMARY) != 0;
                int w = Math.Max(1, info.rcMonitor.Right - info.rcMonitor.Left);
                int h = Math.Max(1, info.rcMonitor.Bottom - info.rcMonitor.Top);
                string dev = info.szDevice ?? $@"\\.\DISPLAY{index + 1}";
                string label = $"Display {index + 1} ({w}×{h})";

                list.Add(MonitorGeometry.FromRects(
                    info.rcMonitor.Left, info.rcMonitor.Top, info.rcMonitor.Right, info.rcMonitor.Bottom,
                    info.rcWork.Left, info.rcWork.Top, info.rcWork.Right, info.rcWork.Bottom,
                    dpiX, dpiY, index, dev, label, isPrimary));
                index++;
                return true;
            }

            EnumDisplayMonitors(0, 0, Callback, 0);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or SEHException)
        {
            // Headless / non-interactive fallback handled below.
        }

        if (list.Count == 0)
            return [fallback16x10 ? MonitorGeometry.Default16x10 : MonitorGeometry.Default16x9];

        // Keep primary monitor first when ordering matches Windows display indices cleanly,
        // otherwise preserve Win32 enumeration order with sequential indices.
        return list;
    }

    public static MonitorGeometry GetMonitorGeometry(int monitorIndex, bool fallback16x10 = true)
    {
        var all = GetAllMonitorGeometries(fallback16x10);
        if (monitorIndex >= 0 && monitorIndex < all.Count)
            return all[monitorIndex];
        return all.FirstOrDefault(m => m.IsPrimary) ?? all[0];
    }

    public static MonitorGeometry GetMonitorGeometry(string? deviceName, bool fallback16x10 = true)
    {
        var all = GetAllMonitorGeometries(fallback16x10);
        if (!string.IsNullOrWhiteSpace(deviceName))
        {
            var match = all.FirstOrDefault(m =>
                string.Equals(m.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(m.DisplayName, deviceName, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match;
        }
        return all.FirstOrDefault(m => m.IsPrimary) ?? all[0];
    }

    /// <summary>
    /// Normalized fit-to-monitor size (base size at WE Free zoom = 100%).
    /// </summary>
    public static (double BaseWidth, double BaseHeight) ComputeFitBaseSize(double monitorAspect, double wallpaperAspect)
    {
        double mAspect = SanitizeAspect(monitorAspect, 16.0 / 10.0);
        double wAspect = SanitizeAspect(wallpaperAspect, mAspect);
        if (wAspect >= mAspect)
            return (1.0, mAspect / wAspect);
        return (wAspect / mAspect, 1.0);
    }

    /// <summary>
    /// Minimum WE Free zoom (%) required to completely cover the monitor with zero black gaps.
    /// </summary>
    public static double ComputeMinimumCoverZoom(double monitorAspect, double wallpaperAspect, bool ceilToTenth = true)
    {
        var (baseW, baseH) = ComputeFitBaseSize(monitorAspect, wallpaperAspect);
        double raw = 100.0 * Math.Max(1.0 / baseW, 1.0 / baseH);
        return ceilToTenth ? CeilToTenth(raw) : raw;
    }

    /// <summary>
    /// Minimum WE Free zoom (%) required to completely fill the monitor's usable work area (excluding taskbar).
    /// </summary>
    public static double ComputeMinimumWorkCoverZoom(MonitorGeometry monitor, double wallpaperAspect, bool ceilToTenth = true)
    {
        var (baseW, baseH) = ComputeFitBaseSize(monitor.AspectRatio, wallpaperAspect);
        double raw = 100.0 * Math.Max(monitor.WorkWidthFraction / baseW, monitor.WorkHeightFraction / baseH);
        return ceilToTenth ? CeilToTenth(raw) : raw;
    }

    /// <summary>
    /// Computes the exact rendered wallpaper rectangle in normalized monitor coordinates [0..1] x [0..1]
    /// along with any exposed black gaps on both the full monitor and the taskbar-free work area.
    /// </summary>
    public static WallpaperFramingLayout ComputeLayout(
        MonitorGeometry monitor,
        double wallpaperAspect,
        WallpaperFramingState state)
    {
        var c = state.Clamped();
        double mAspect = monitor.AspectRatio;
        double wAspect = SanitizeAspect(wallpaperAspect, mAspect);
        var (baseW, baseH) = ComputeFitBaseSize(mAspect, wAspect);

        NormalizedRect rect;
        switch (c.Alignment)
        {
            case WallpaperAlignmentMode.Cover:
            {
                double wn, hn, left, top;
                if (wAspect >= mAspect)
                {
                    hn = 1.0;
                    wn = wAspect / mAspect;
                    left = -(c.AlignmentPosition / 100.0) * (wn - 1.0);
                    top = 0.0;
                }
                else
                {
                    wn = 1.0;
                    hn = mAspect / wAspect;
                    left = 0.0;
                    top = -(c.AlignmentPosition / 100.0) * (hn - 1.0);
                }
                rect = new NormalizedRect(left, top, wn, hn);
                break;
            }
            case WallpaperAlignmentMode.Fit:
            {
                double wn = baseW;
                double hn = baseH;
                double left = (c.AlignmentPosition / 100.0) * Math.Max(0.0, 1.0 - wn);
                double top = (c.AlignmentPosition / 100.0) * Math.Max(0.0, 1.0 - hn);
                rect = new NormalizedRect(left, top, wn, hn);
                break;
            }
            case WallpaperAlignmentMode.Stretch:
            {
                rect = new NormalizedRect(0.0, 0.0, 1.0, 1.0);
                break;
            }
            case WallpaperAlignmentMode.Center:
            {
                double wn = baseW;
                double hn = baseH;
                double cx = c.AlignmentX / 100.0;
                double cy = c.AlignmentY / 100.0;
                rect = new NormalizedRect(cx - wn * 0.5, cy - hn * 0.5, wn, hn);
                break;
            }
            case WallpaperAlignmentMode.Free:
            default:
            {
                double scale = c.AlignmentZoom / 100.0;
                double wn = baseW * scale;
                double hn = baseH * scale;
                double cx = c.AlignmentX / 100.0;
                double cy = c.AlignmentY / 100.0;
                rect = new NormalizedRect(cx - wn * 0.5, cy - hn * 0.5, wn, hn);
                break;
            }
        }

        double gapL = Math.Max(0.0, rect.Left);
        double gapT = Math.Max(0.0, rect.Top);
        double gapR = Math.Max(0.0, 1.0 - rect.Right);
        double gapB = Math.Max(0.0, 1.0 - rect.Bottom);

        double wGapL = Math.Max(0.0, rect.Left - monitor.WorkLeftFraction);
        double wGapT = Math.Max(0.0, rect.Top - monitor.WorkTopFraction);
        double wGapR = Math.Max(0.0, monitor.WorkRightFraction - rect.Right);
        double wGapB = Math.Max(0.0, monitor.WorkBottomFraction - rect.Bottom);

        double minCover = ComputeMinimumCoverZoom(mAspect, wAspect, ceilToTenth: true);
        double minWorkCover = ComputeMinimumWorkCoverZoom(monitor, wAspect, ceilToTenth: true);

        return new WallpaperFramingLayout(
            rect,
            gapL, gapT, gapR, gapB,
            wGapL, wGapT, wGapR, wGapB,
            minCover, minWorkCover);
    }

    /// <summary>
    /// Converts a desired interactive canvas rectangle back to exact WE Free-mode parameters.
    /// </summary>
    public static WallpaperFramingState FromImageRect(
        MonitorGeometry monitor,
        double wallpaperAspect,
        NormalizedRect imageRect,
        bool flipHorizontal = false)
    {
        var (baseW, baseH) = ComputeFitBaseSize(monitor.AspectRatio, wallpaperAspect);
        double w = FiniteOr(imageRect.Width, baseW);
        double h = FiniteOr(imageRect.Height, baseH);
        double cx = FiniteOr(imageRect.CenterX, 0.5);
        double cy = FiniteOr(imageRect.CenterY, 0.5);
        double zoomFromW = baseW > AspectEpsilon ? (w / baseW) * 100.0 : 100.0;
        double zoomFromH = baseH > AspectEpsilon ? (h / baseH) * 100.0 : 100.0;
        double zoom = (zoomFromW + zoomFromH) * 0.5;
        return new WallpaperFramingState(
            WallpaperAlignmentMode.Free,
            AlignmentPosition: 50.0,
            AlignmentX: cx * 100.0,
            AlignmentY: cy * 100.0,
            AlignmentZoom: zoom,
            FlipHorizontal: flipHorizontal).Clamped();
    }

    /// <summary>
    /// Converts a normalized canvas pointer drag delta into an updated WE framing state.
    /// Automatically promotes Cover/Stretch into Free mode when dragging freely in 2D.
    /// </summary>
    public static WallpaperFramingState FromCanvasDrag(
        MonitorGeometry monitor,
        double wallpaperAspect,
        WallpaperFramingState startState,
        double deltaNormalizedX,
        double deltaNormalizedY)
    {
        var start = startState.Clamped();
        double dx = FiniteOr(deltaNormalizedX, 0.0);
        double dy = FiniteOr(deltaNormalizedY, 0.0);
        if (start.Alignment is WallpaperAlignmentMode.Free or WallpaperAlignmentMode.Center)
        {
            return (start with
            {
                AlignmentX = start.AlignmentX + dx * 100.0,
                AlignmentY = start.AlignmentY + dy * 100.0
            }).Clamped();
        }

        // Convert current visual rect to Free mode so interactive dragging never jumps.
        var layout = ComputeLayout(monitor, wallpaperAspect, start);
        var moved = new NormalizedRect(
            layout.ImageRect.Left + dx,
            layout.ImageRect.Top + dy,
            layout.ImageRect.Width,
            layout.ImageRect.Height);
        return FromImageRect(monitor, wallpaperAspect, moved, start.FlipHorizontal);
    }

    /// <summary>
    /// Computes any of the 5 one-click Smart Fit modes with 0.1% precision.
    /// </summary>
    public static SmartFitResult ComputeSmartFit(
        SmartFitMode mode,
        MonitorGeometry monitor,
        double wallpaperAspect,
        IReadOnlyList<DetectedFace>? faces = null,
        bool flipHorizontal = false,
        double? preferredZoom = null,
        bool coverBehindTaskbar = false) => mode switch
        {
            SmartFitMode.FillCenter => ComputeFillCenter(monitor, wallpaperAspect, flipHorizontal, preferredZoom),
            SmartFitMode.FillTop => ComputeFillTop(monitor, wallpaperAspect, flipHorizontal, preferredZoom),
            SmartFitMode.FillBottom => ComputeFillBottom(monitor, wallpaperAspect, flipHorizontal, preferredZoom),
            SmartFitMode.AvoidTaskbar => ComputeAvoidTaskbar(monitor, wallpaperAspect, flipHorizontal, preferredZoom, coverBehindTaskbar),
            SmartFitMode.FaceCenter => ComputeFaceCenter(monitor, wallpaperAspect, faces, flipHorizontal, preferredZoom),
            _ => ComputeFillCenter(monitor, wallpaperAspect, flipHorizontal, preferredZoom)
        };

    /// <summary>
    /// 1. FillCenter: fills the entire monitor centered with zero black gaps.
    /// Uses WE Free mode whenever cover zoom fits within [10..200%]; falls back to WE Cover mode otherwise.
    /// </summary>
    public static SmartFitResult ComputeFillCenter(
        MonitorGeometry monitor,
        double wallpaperAspect,
        bool flipHorizontal = false,
        double? preferredZoom = null)
    {
        double mAspect = monitor.AspectRatio;
        double wAspect = SanitizeAspect(wallpaperAspect, mAspect);
        double minCover = ComputeMinimumCoverZoom(mAspect, wAspect, ceilToTenth: true);

        if (minCover > MaxZoom)
        {
            var coverState = new WallpaperFramingState(
                WallpaperAlignmentMode.Cover, 50.0, 50.0, 50.0, MaxZoom, flipHorizontal).Clamped();
            return new SmartFitResult(coverState, ComputeLayout(monitor, wAspect, coverState), SmartFitMode.FillCenter, ClampedByMaxZoom: true);
        }

        double pref = FiniteOr(preferredZoom, minCover);
        double zoom = Math.Clamp(Math.Max(minCover, pref), minCover, MaxZoom);
        zoom = Math.Round(zoom, 1);
        var state = new WallpaperFramingState(
            WallpaperAlignmentMode.Free, 50.0, 50.0, 50.0, zoom, flipHorizontal).Clamped();
        return new SmartFitResult(state, ComputeLayout(monitor, wAspect, state), SmartFitMode.FillCenter);
    }

    /// <summary>
    /// 2. FillTop: fills the monitor with the wallpaper top edge locked cleanly to the monitor top edge (anti head-clip).
    /// </summary>
    public static SmartFitResult ComputeFillTop(
        MonitorGeometry monitor,
        double wallpaperAspect,
        bool flipHorizontal = false,
        double? preferredZoom = null)
    {
        double mAspect = monitor.AspectRatio;
        double wAspect = SanitizeAspect(wallpaperAspect, mAspect);
        double minCover = ComputeMinimumCoverZoom(mAspect, wAspect, ceilToTenth: true);

        if (minCover > MaxZoom)
        {
            // Wallpaper taller than monitor: Cover position=0 locks top edge cleanly; wider: Cover centers horizontally.
            double pos = wAspect < mAspect ? 0.0 : 50.0;
            var coverState = new WallpaperFramingState(
                WallpaperAlignmentMode.Cover, pos, 50.0, 50.0, MaxZoom, flipHorizontal).Clamped();
            return new SmartFitResult(coverState, ComputeLayout(monitor, wAspect, coverState), SmartFitMode.FillTop, ClampedByMaxZoom: true);
        }

        var (_, baseH) = ComputeFitBaseSize(mAspect, wAspect);
        double pref = FiniteOr(preferredZoom, minCover);
        double zoom = Math.Round(Math.Clamp(Math.Max(minCover, pref), minCover, MaxZoom), 1);
        double hn = baseH * (zoom / 100.0);
        // Top = CenterY - hn/2 = 0 => CenterY = hn/2. Floor to 0.1% so Top <= 0 (zero top black gap).
        double alignY = ClampPositionForNoGap(hn * 50.0, hn, preferTopLock: true);
        var state = new WallpaperFramingState(
            WallpaperAlignmentMode.Free, 0.0, 50.0, alignY, zoom, flipHorizontal).Clamped();
        return new SmartFitResult(state, ComputeLayout(monitor, wAspect, state), SmartFitMode.FillTop);
    }

    /// <summary>
    /// 3. FillBottom: fills the monitor with the wallpaper bottom edge locked cleanly to the monitor bottom edge.
    /// </summary>
    public static SmartFitResult ComputeFillBottom(
        MonitorGeometry monitor,
        double wallpaperAspect,
        bool flipHorizontal = false,
        double? preferredZoom = null)
    {
        double mAspect = monitor.AspectRatio;
        double wAspect = SanitizeAspect(wallpaperAspect, mAspect);
        double minCover = ComputeMinimumCoverZoom(mAspect, wAspect, ceilToTenth: true);

        if (minCover > MaxZoom)
        {
            double pos = wAspect < mAspect ? 100.0 : 50.0;
            var coverState = new WallpaperFramingState(
                WallpaperAlignmentMode.Cover, pos, 50.0, 50.0, MaxZoom, flipHorizontal).Clamped();
            return new SmartFitResult(coverState, ComputeLayout(monitor, wAspect, coverState), SmartFitMode.FillBottom, ClampedByMaxZoom: true);
        }

        var (_, baseH) = ComputeFitBaseSize(mAspect, wAspect);
        double pref = FiniteOr(preferredZoom, minCover);
        double zoom = Math.Round(Math.Clamp(Math.Max(minCover, pref), minCover, MaxZoom), 1);
        double hn = baseH * (zoom / 100.0);
        // Bottom = CenterY + hn/2 = 1 => CenterY = 1 - hn/2. Ceil to 0.1% so Bottom >= 1 (zero bottom black gap).
        double alignY = ClampPositionForNoGap((1.0 - hn * 0.5) * 100.0, hn, preferBottomLock: true);
        var state = new WallpaperFramingState(
            WallpaperAlignmentMode.Free, 100.0, 50.0, alignY, zoom, flipHorizontal).Clamped();
        return new SmartFitResult(state, ComputeLayout(monitor, wAspect, state), SmartFitMode.FillBottom);
    }

    /// <summary>
    /// 4. AvoidTaskbar: fills the usable desktop work area and offsets the wallpaper by the exact taskbar
    /// fraction so bottom (or top/left/right) wallpaper content sits cleanly right outside the taskbar.
    /// When coverBehindTaskbar is true, zooms slightly further so translucent taskbars show zero black bar behind them.
    /// </summary>
    public static SmartFitResult ComputeAvoidTaskbar(
        MonitorGeometry monitor,
        double wallpaperAspect,
        bool flipHorizontal = false,
        double? preferredZoom = null,
        bool coverBehindTaskbar = false)
    {
        var edge = monitor.TaskbarEdge;
        if (edge == TaskbarEdge.None)
        {
            var fallback = ComputeFillCenter(monitor, wallpaperAspect, flipHorizontal, preferredZoom);
            return fallback with { Mode = SmartFitMode.AvoidTaskbar };
        }

        double mAspect = monitor.AspectRatio;
        double wAspect = SanitizeAspect(wallpaperAspect, mAspect);
        var (baseW, baseH) = ComputeFitBaseSize(mAspect, wAspect);

        double requiredZoom;
        if (coverBehindTaskbar)
        {
            // Keep center at work-area center while still covering full monitor [0..1] behind translucent taskbar.
            double maxHalfW = Math.Max(monitor.WorkCenterXFraction, 1.0 - monitor.WorkCenterXFraction);
            double maxHalfH = Math.Max(monitor.WorkCenterYFraction, 1.0 - monitor.WorkCenterYFraction);
            double raw = 100.0 * Math.Max((2.0 * maxHalfW) / baseW, (2.0 * maxHalfH) / baseH);
            requiredZoom = CeilToTenth(raw);
        }
        else
        {
            requiredZoom = ComputeMinimumWorkCoverZoom(monitor, wAspect, ceilToTenth: true);
        }

        if (requiredZoom > MaxZoom)
        {
            double pos = edge switch
            {
                TaskbarEdge.Bottom when wAspect < mAspect => 0.0,
                TaskbarEdge.Top when wAspect < mAspect => 100.0,
                TaskbarEdge.Right when wAspect > mAspect => 0.0,
                TaskbarEdge.Left when wAspect > mAspect => 100.0,
                _ => 50.0
            };
            var coverState = new WallpaperFramingState(
                WallpaperAlignmentMode.Cover, pos, 50.0, 50.0, MaxZoom, flipHorizontal).Clamped();
            return new SmartFitResult(
                coverState,
                ComputeLayout(monitor, wAspect, coverState),
                SmartFitMode.AvoidTaskbar,
                ClampedByMaxZoom: true);
        }

        double pref = FiniteOr(preferredZoom, requiredZoom);
        double zoom = Math.Round(Math.Clamp(Math.Max(requiredZoom, pref), MinZoom, MaxZoom), 1);

        double targetMinX = coverBehindTaskbar ? 0.0 : monitor.WorkLeftFraction;
        double targetMaxX = coverBehindTaskbar ? 1.0 : monitor.WorkRightFraction;
        double targetMinY = coverBehindTaskbar ? 0.0 : monitor.WorkTopFraction;
        double targetMaxY = coverBehindTaskbar ? 1.0 : monitor.WorkBottomFraction;

        double alignX = 50.0;
        double alignY = 50.0;
        // Bump zoom by at most a few 0.1% steps if 0.1% coordinate rounding leaves no gap-free grid point.
        for (int attempt = 0; attempt < 6; attempt++)
        {
            double wn = baseW * (zoom / 100.0);
            double hn = baseH * (zoom / 100.0);

            double cx = monitor.WorkCenterXFraction;
            double cy = monitor.WorkCenterYFraction;

            if (!coverBehindTaskbar)
            {
                switch (edge)
                {
                    case TaskbarEdge.Bottom:
                        cy = monitor.WorkBottomFraction - hn * 0.5;
                        break;
                    case TaskbarEdge.Top:
                        cy = monitor.WorkTopFraction + hn * 0.5;
                        break;
                    case TaskbarEdge.Left:
                        cx = monitor.WorkLeftFraction + wn * 0.5;
                        break;
                    case TaskbarEdge.Right:
                        cx = monitor.WorkRightFraction - wn * 0.5;
                        break;
                }
            }

            bool okX = TryClampAxisForNoGap(
                cx * 100.0, wn, targetMinX, targetMaxX,
                preferStartLock: !coverBehindTaskbar && edge == TaskbarEdge.Left,
                preferEndLock: !coverBehindTaskbar && edge == TaskbarEdge.Right,
                out alignX);
            bool okY = TryClampAxisForNoGap(
                cy * 100.0, hn, targetMinY, targetMaxY,
                preferStartLock: !coverBehindTaskbar && edge == TaskbarEdge.Top,
                preferEndLock: !coverBehindTaskbar && edge == TaskbarEdge.Bottom,
                out alignY);

            if ((okX && okY) || zoom >= MaxZoom - 1e-6)
                break;

            zoom = Math.Round(Math.Min(MaxZoom, zoom + 0.1), 1);
        }

        var state = new WallpaperFramingState(
            WallpaperAlignmentMode.Free, 50.0, alignX, alignY, zoom, flipHorizontal).Clamped();
        return new SmartFitResult(
            state,
            ComputeLayout(monitor, wAspect, state),
            SmartFitMode.AvoidTaskbar,
            ClampedByMaxZoom: false);
    }

    /// <summary>
    /// 5. FaceCenter: selects the primary hero face (compatible with LocalFaceDetector output)
    /// and computes exact WE position & zoom placing it in the visual upper-center safe zone
    /// without leaving any black edges on the monitor.
    /// </summary>
    public static SmartFitResult ComputeFaceCenter(
        MonitorGeometry monitor,
        double wallpaperAspect,
        IReadOnlyList<DetectedFace>? faces,
        bool flipHorizontal = false,
        double? preferredZoom = null)
    {
        var primary = SelectPrimaryFace(faces);
        if (primary is not { } face)
        {
            var fallback = ComputeFillCenter(monitor, wallpaperAspect, flipHorizontal, preferredZoom);
            return fallback with { Mode = SmartFitMode.FaceCenter, UsedFace = false, SelectedFace = null };
        }

        double mAspect = monitor.AspectRatio;
        double wAspect = SanitizeAspect(wallpaperAspect, mAspect);
        var (baseW, baseH) = ComputeFitBaseSize(mAspect, wAspect);
        double minCover = ComputeMinimumCoverZoom(mAspect, wAspect, ceilToTenth: true);

        double fx = flipHorizontal ? (1.0 - face.CenterX) : face.CenterX;
        double fy = Math.Clamp(0.65 * face.ResolvedEyeY + 0.35 * face.CenterY, 0.0, 1.0);
        double targetX = monitor.WorkCenterXFraction;
        double targetY = monitor.WorkTopFraction + monitor.WorkHeightFraction * 0.38;

        if (minCover > MaxZoom)
        {
            // Fall back to Cover mode and pan along the single overflow axis toward the face.
            double pos;
            if (wAspect >= mAspect)
            {
                double wn = wAspect / mAspect;
                double overflow = Math.Max(AspectEpsilon, wn - 1.0);
                double desiredLeft = targetX - fx * wn;
                pos = Math.Clamp((-desiredLeft / overflow) * 100.0, 0.0, 100.0);
            }
            else
            {
                double hn = mAspect / wAspect;
                double overflow = Math.Max(AspectEpsilon, hn - 1.0);
                double desiredTop = targetY - fy * hn;
                pos = Math.Clamp((-desiredTop / overflow) * 100.0, 0.0, 100.0);
            }

            var coverState = new WallpaperFramingState(
                WallpaperAlignmentMode.Cover, Math.Round(pos, 1), 50.0, 50.0, MaxZoom, flipHorizontal).Clamped();
            return new SmartFitResult(
                coverState, ComputeLayout(monitor, wAspect, coverState), SmartFitMode.FaceCenter,
                UsedFace: true, SelectedFace: face, ClampedByMaxZoom: true);
        }

        double startZoom = Math.Clamp(Math.Max(minCover, FiniteOr(preferredZoom, minCover)), minCover, MaxZoom);

        // Cap auto-zoom gently so faces never become awkwardly giant or pixelated.
        double faceMaxZoom = face.Height > 0.01f
            ? (0.36 / (baseH * face.Height)) * 100.0
            : MaxZoom;
        double maxAutoZoom = Math.Clamp(Math.Min(Math.Max(startZoom * 1.28, 135.0), faceMaxZoom), startZoom, MaxZoom);

        double bestZoom = startZoom;
        double bestCx = 0.5;
        double bestCy = 0.5;
        double bestScore = double.PositiveInfinity;

        int steps = Math.Max(0, (int)Math.Ceiling((maxAutoZoom - startZoom) / 0.5));
        for (int i = 0; i <= steps; i++)
        {
            double z = i == steps ? maxAutoZoom : Math.Min(maxAutoZoom, startZoom + i * 0.5);
            double wn = baseW * (z / 100.0);
            double hn = baseH * (z / 100.0);

            double idealCx = targetX - (fx - 0.5) * wn;
            double idealCy = targetY - (fy - 0.5) * hn;
            double cx = Math.Clamp(idealCx, 1.0 - wn * 0.5, wn * 0.5);
            double cy = Math.Clamp(idealCy, 1.0 - hn * 0.5, hn * 0.5);

            double screenFx = cx + (fx - 0.5) * wn;
            double screenFy = cy + (fy - 0.5) * hn;
            double dx = screenFx - targetX;
            double dy = screenFy - targetY;
            double dist = Math.Sqrt(dx * dx + dy * dy);

            double faceTopScreen = cy + (face.Top - 0.5) * hn;
            double faceBottomScreen = cy + (face.Bottom - 0.5) * hn;
            double clipPenalty = 0.0;
            if (faceTopScreen < monitor.WorkTopFraction + 0.04)
                clipPenalty += (monitor.WorkTopFraction + 0.04 - faceTopScreen) * 2.5;
            if (faceBottomScreen > monitor.WorkBottomFraction - 0.04)
                clipPenalty += (faceBottomScreen - (monitor.WorkBottomFraction - 0.04)) * 2.0;

            double zoomPenalty = ((z - startZoom) / 100.0) * 0.22;
            double score = dist + clipPenalty + zoomPenalty;

            if (score < bestScore - 1e-6)
            {
                bestScore = score;
                bestZoom = z;
                bestCx = cx;
                bestCy = cy;
            }

            // Early stop when already comfortably centered at minimal zoom.
            if (i == 0 && Math.Abs(dx) <= 0.04 && Math.Abs(dy) <= 0.04 && clipPenalty <= 1e-6)
                break;
        }

        double finalZoom = Math.Clamp(CeilToTenth(bestZoom), minCover, MaxZoom);
        double finalW = baseW * (finalZoom / 100.0);
        double finalH = baseH * (finalZoom / 100.0);

        // Recompute clamped center at final quantized zoom and round inside the exact no-black-gap interval.
        double alignX = ClampPositionForNoGap(bestCx * 100.0, finalW);
        double alignY = ClampPositionForNoGap(bestCy * 100.0, finalH);

        var finalState = new WallpaperFramingState(
            WallpaperAlignmentMode.Free, 50.0, alignX, alignY, finalZoom, flipHorizontal).Clamped();
        return new SmartFitResult(
            finalState, ComputeLayout(monitor, wAspect, finalState), SmartFitMode.FaceCenter,
            UsedFace: true, SelectedFace: face, ClampedByMaxZoom: false);
    }

    /// <summary>
    /// Selects the single most prominent hero face from LocalFaceDetector results.
    /// Scores by confidence * sqrt(area) with a gentle upper-center composition preference.
    /// </summary>
    public static DetectedFace? SelectPrimaryFace(IReadOnlyList<DetectedFace>? faces)
    {
        if (faces is null || faces.Count == 0) return null;
        DetectedFace best = faces[0];
        double bestScore = ScoreFace(best);
        for (int i = 1; i < faces.Count; i++)
        {
            double s = ScoreFace(faces[i]);
            if (s > bestScore)
            {
                bestScore = s;
                best = faces[i];
            }
        }
        return best;
    }

    /// <summary>
    /// Magnetically snaps interactive framing offsets within threshold (default 1.5% of viewport)
    /// to monitor edges, taskbar boundaries, and horizontal/vertical centerlines, returning active snap guide flags.
    /// </summary>
    public static MagneticSnapResult ApplyMagneticSnap(
        MonitorGeometry monitor,
        double wallpaperAspect,
        WallpaperFramingState state,
        double thresholdFraction = DefaultSnapThreshold)
    {
        var c = state.Clamped();
        if (c.Alignment is not (WallpaperAlignmentMode.Free or WallpaperAlignmentMode.Center))
            return new MagneticSnapResult(c, FramingSnapGuides.None, null, null);

        double threshold = Math.Clamp(thresholdFraction, 0.001, 0.10);
        var layout = ComputeLayout(monitor, wallpaperAspect, c);
        var rect = layout.ImageRect;

        double bestDx = 0.0;
        double bestDistX = threshold + 1e-9;
        FramingSnapGuides primaryGuideX = FramingSnapGuides.None;
        double? snapLineX = null;

        void TrySnapX(double currentAnchor, double targetLine, FramingSnapGuides guide)
        {
            double delta = targetLine - currentAnchor;
            double dist = Math.Abs(delta);
            if (dist <= threshold && dist < bestDistX - 5e-4)
            {
                bestDistX = dist;
                bestDx = delta;
                primaryGuideX = guide;
                snapLineX = targetLine;
            }
        }

        // Priority order on tie: monitor edges -> taskbar edges -> monitor center -> work center
        TrySnapX(rect.Left, 0.0, FramingSnapGuides.LeftEdge);
        TrySnapX(rect.Right, 1.0, FramingSnapGuides.RightEdge);
        if (monitor.WorkLeftFraction > 1e-4)
            TrySnapX(rect.Left, monitor.WorkLeftFraction, FramingSnapGuides.TaskbarRightEdge);
        if (monitor.WorkRightFraction < 1.0 - 1e-4)
            TrySnapX(rect.Right, monitor.WorkRightFraction, FramingSnapGuides.TaskbarLeftEdge);
        TrySnapX(rect.CenterX, 0.5, FramingSnapGuides.VerticalCenter);
        if (Math.Abs(monitor.WorkCenterXFraction - 0.5) > 1e-4)
            TrySnapX(rect.CenterX, monitor.WorkCenterXFraction, FramingSnapGuides.WorkVerticalCenter);

        double bestDy = 0.0;
        double bestDistY = threshold + 1e-9;
        FramingSnapGuides primaryGuideY = FramingSnapGuides.None;
        double? snapLineY = null;

        void TrySnapY(double currentAnchor, double targetLine, FramingSnapGuides guide)
        {
            double delta = targetLine - currentAnchor;
            double dist = Math.Abs(delta);
            if (dist <= threshold && dist < bestDistY - 5e-4)
            {
                bestDistY = dist;
                bestDy = delta;
                primaryGuideY = guide;
                snapLineY = targetLine;
            }
        }

        // Priority order on tie: taskbar edges -> monitor edges -> monitor center -> work center
        if (monitor.WorkBottomFraction < 1.0 - 1e-4)
            TrySnapY(rect.Bottom, monitor.WorkBottomFraction, FramingSnapGuides.TaskbarTopEdge);
        if (monitor.WorkTopFraction > 1e-4)
            TrySnapY(rect.Top, monitor.WorkTopFraction, FramingSnapGuides.TaskbarBottomEdge);
        TrySnapY(rect.Top, 0.0, FramingSnapGuides.TopEdge);
        TrySnapY(rect.Bottom, 1.0, FramingSnapGuides.BottomEdge);
        TrySnapY(rect.CenterY, 0.5, FramingSnapGuides.HorizontalCenter);
        if (Math.Abs(monitor.WorkCenterYFraction - 0.5) > 1e-4)
            TrySnapY(rect.CenterY, monitor.WorkCenterYFraction, FramingSnapGuides.WorkHorizontalCenter);

        if (primaryGuideX == FramingSnapGuides.None && primaryGuideY == FramingSnapGuides.None)
            return new MagneticSnapResult(c, FramingSnapGuides.None, null, null);

        var snapped = (c with
        {
            AlignmentX = Math.Round(Math.Clamp(c.AlignmentX + bestDx * 100.0, MinPosition, MaxPosition), 1),
            AlignmentY = Math.Round(Math.Clamp(c.AlignmentY + bestDy * 100.0, MinPosition, MaxPosition), 1)
        }).Clamped();

        // Collect all coincident guide flags satisfied at the snapped position (within 0.15% tolerance).
        var snappedRect = ComputeLayout(monitor, wallpaperAspect, snapped).ImageRect;
        var guides = primaryGuideX | primaryGuideY;
        const double CoincidentTol = 0.0015;
        if (primaryGuideX != FramingSnapGuides.None)
        {
            if (Math.Abs(snappedRect.Left) <= CoincidentTol) guides |= FramingSnapGuides.LeftEdge;
            if (Math.Abs(snappedRect.Right - 1.0) <= CoincidentTol) guides |= FramingSnapGuides.RightEdge;
            if (Math.Abs(snappedRect.CenterX - 0.5) <= CoincidentTol) guides |= FramingSnapGuides.VerticalCenter;
            if (monitor.WorkLeftFraction > 1e-4 && Math.Abs(snappedRect.Left - monitor.WorkLeftFraction) <= CoincidentTol)
                guides |= FramingSnapGuides.TaskbarRightEdge;
            if (monitor.WorkRightFraction < 1.0 - 1e-4 && Math.Abs(snappedRect.Right - monitor.WorkRightFraction) <= CoincidentTol)
                guides |= FramingSnapGuides.TaskbarLeftEdge;
        }
        if (primaryGuideY != FramingSnapGuides.None)
        {
            if (Math.Abs(snappedRect.Top) <= CoincidentTol) guides |= FramingSnapGuides.TopEdge;
            if (Math.Abs(snappedRect.Bottom - 1.0) <= CoincidentTol) guides |= FramingSnapGuides.BottomEdge;
            if (Math.Abs(snappedRect.CenterY - 0.5) <= CoincidentTol) guides |= FramingSnapGuides.HorizontalCenter;
            if (monitor.WorkBottomFraction < 1.0 - 1e-4 && Math.Abs(snappedRect.Bottom - monitor.WorkBottomFraction) <= CoincidentTol)
                guides |= FramingSnapGuides.TaskbarTopEdge;
            if (monitor.WorkTopFraction > 1e-4 && Math.Abs(snappedRect.Top - monitor.WorkTopFraction) <= CoincidentTol)
                guides |= FramingSnapGuides.TaskbarBottomEdge;
        }

        return new MagneticSnapResult(snapped, guides, snapLineX, snapLineY);
    }

    /// <summary>
    /// Applies an exact clamped nudge (e.g. +/-0.5% or +/-0.1%) to X/Y alignment offsets.
    /// In Cover/Fit mode, nudges alignmentposition using the non-zero delta axis.
    /// </summary>
    public static WallpaperFramingState NudgePosition(
        WallpaperFramingState state,
        double deltaXPercent,
        double deltaYPercent)
    {
        var c = state.Clamped();
        double dx = FiniteOr(deltaXPercent, 0.0);
        double dy = FiniteOr(deltaYPercent, 0.0);
        if (c.Alignment is WallpaperAlignmentMode.Cover or WallpaperAlignmentMode.Fit)
        {
            double delta = Math.Abs(dx) >= Math.Abs(dy) ? dx : dy;
            return (c with
            {
                AlignmentPosition = Math.Round(Math.Clamp(c.AlignmentPosition + delta, MinPosition, MaxPosition), 1)
            }).Clamped();
        }

        return (c with
        {
            AlignmentX = Math.Round(Math.Clamp(c.AlignmentX + dx, MinPosition, MaxPosition), 1),
            AlignmentY = Math.Round(Math.Clamp(c.AlignmentY + dy, MinPosition, MaxPosition), 1)
        }).Clamped();
    }

    /// <summary>
    /// Direction-based fine nudge helper: microStep=false uses +/-0.5%, microStep=true uses +/-0.1%.
    /// </summary>
    public static WallpaperFramingState NudgeFine(
        WallpaperFramingState state,
        int dirX,
        int dirY,
        bool microStep = false)
    {
        double step = microStep ? 0.1 : 0.5;
        return NudgePosition(state, Math.Sign(dirX) * step, Math.Sign(dirY) * step);
    }

    /// <summary>
    /// Applies an exact clamped zoom nudge (e.g. +/-0.5% or +/-0.1%).
    /// Switches to Free mode when invoked from non-Free modes so the zoom change takes effect immediately in WE.
    /// </summary>
    public static WallpaperFramingState NudgeZoom(WallpaperFramingState state, double deltaZoomPercent)
    {
        var c = state.Clamped();
        double dz = FiniteOr(deltaZoomPercent, 0.0);
        double nextZoom = Math.Round(Math.Clamp(c.AlignmentZoom + dz, MinZoom, MaxZoom), 1);
        return (c with
        {
            Alignment = WallpaperAlignmentMode.Free,
            AlignmentZoom = nextZoom
        }).Clamped();
    }

    /// <summary>
    /// Geometry-aware zoom nudge that converts Cover/Fit/Stretch/Center via FromImageRect first
    /// so zooming with mouse wheel or slider never jumps out to stale 100% / (50,50) coordinates.
    /// </summary>
    public static WallpaperFramingState NudgeZoom(
        MonitorGeometry monitor,
        double wallpaperAspect,
        WallpaperFramingState state,
        double deltaZoomPercent)
    {
        var c = state.Clamped();
        if (c.Alignment != WallpaperAlignmentMode.Free)
        {
            var layout = ComputeLayout(monitor, wallpaperAspect, c);
            c = FromImageRect(monitor, wallpaperAspect, layout.ImageRect, c.FlipHorizontal);
        }
        return NudgeZoom(c, deltaZoomPercent);
    }

    internal static double FiniteOr(double value, double fallback) =>
        double.IsFinite(value) ? value : fallback;

    internal static double FiniteOr(double? value, double fallback) =>
        value is { } v && double.IsFinite(v) ? v : fallback;

    private static bool TryClampAxisForNoGap(
        double desiredPercent,
        double normalizedSpan,
        double rangeMin,
        double rangeMax,
        bool preferStartLock,
        bool preferEndLock,
        out double resultPercent)
    {
        double targetLen = Math.Max(0.0, rangeMax - rangeMin);
        if (normalizedSpan < targetLen - AspectEpsilon)
        {
            resultPercent = Math.Round(Math.Clamp(FiniteOr(desiredPercent, 50.0), MinPosition, MaxPosition), 1);
            return false;
        }

        double minValid = (rangeMax - normalizedSpan * 0.5) * 100.0;
        double maxValid = (rangeMin + normalizedSpan * 0.5) * 100.0;
        double minRounded = Math.Max(MinPosition, Math.Ceiling((minValid - CeilEpsilon) * 10.0) / 10.0);
        double maxRounded = Math.Min(MaxPosition, Math.Floor((maxValid + CeilEpsilon) * 10.0) / 10.0);

        if (minRounded > maxRounded)
        {
            resultPercent = Math.Round(Math.Clamp(FiniteOr(desiredPercent, 50.0), MinPosition, MaxPosition), 1);
            return false;
        }

        double target = preferStartLock
            ? maxRounded
            : preferEndLock
                ? minRounded
                : Math.Round(FiniteOr(desiredPercent, 50.0), 1);
        resultPercent = Math.Clamp(target, minRounded, maxRounded);
        return true;
    }

    private static double ScoreFace(DetectedFace face)
    {
        double area = Math.Max(1e-5, face.Area);
        double distCenter = Math.Abs(face.CenterX - 0.5) * 0.4 + Math.Abs(face.CenterY - 0.38) * 0.3;
        return face.Confidence * Math.Sqrt(area) * (1.15 - Math.Clamp(distCenter, 0.0, 0.5));
    }

    private static double SanitizeAspect(double aspect, double fallback) =>
        double.IsFinite(aspect) && aspect > 0.05 && aspect < 20.0 ? aspect : fallback;

    private static double CeilToTenth(double value) =>
        Math.Ceiling((value - CeilEpsilon) * 10.0) / 10.0;

    /// <summary>
    /// Rounds a desired center percentage [0..100] to 0.1% while strictly staying inside
    /// the no-black-gap interval [100 - span*50, span*50] whenever span >= 1.0.
    /// </summary>
    private static double ClampPositionForNoGap(
        double desiredPercent,
        double normalizedSpan,
        bool preferTopLock = false,
        bool preferBottomLock = false)
    {
        if (normalizedSpan < 1.0 - AspectEpsilon)
            return Math.Round(Math.Clamp(desiredPercent, MinPosition, MaxPosition), 1);

        double minValid = (1.0 - normalizedSpan * 0.5) * 100.0;
        double maxValid = (normalizedSpan * 0.5) * 100.0;

        double minRounded = Math.Ceiling((minValid - CeilEpsilon) * 10.0) / 10.0;
        double maxRounded = Math.Floor((maxValid + CeilEpsilon) * 10.0) / 10.0;

        if (minRounded > maxRounded)
            return 50.0;

        double target = preferTopLock ? maxRounded : preferBottomLock ? minRounded : Math.Round(desiredPercent, 1);
        return Math.Clamp(target, Math.Max(MinPosition, minRounded), Math.Min(MaxPosition, maxRounded));
    }

    // ----------------- Win32 Monitor Geometry P/Invoke -----------------

    private const uint MONITORINFOF_PRIMARY = 0x00000001;
    private const int MDT_EFFECTIVE_DPI = 0;

    private delegate bool MonitorEnumProc(nint hMonitor, nint hdcMonitor, nint lprcMonitor, nint dwData);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(nint hdc, nint lprcClip, MonitorEnumProc lpfnEnum, nint dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(nint hMonitor, ref MONITORINFOEX lpmi);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(nint hMonitor, int dpiType, out uint dpiX, out uint dpiY);
}
