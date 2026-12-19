namespace WallArchivist.Services;

/// <summary>Normalized crop rectangle in source-image space: (0,0) is the top-left, (1,1) the bottom-right.</summary>
internal readonly record struct CropRect(double X, double Y, double Width, double Height)
{
    internal double Right => X + Width;
    internal double Bottom => Y + Height;
    internal double CenterX => X + Width / 2;
    internal double CenterY => Y + Height / 2;
}

internal readonly record struct CropFraming(int FocusX, int FocusY, int Zoom);

/// <summary>
/// Pure geometry shared by the visual cropper, the sidebar backdrop and the top banner.
/// Every theme surface renders the artwork UniformToFill, aligns the excess by Focus (0..100 %)
/// and scales by Zoom (100..250 %) around that same focus point. In image space that is exactly
/// a rectangle of size Cover/Zoom whose offset is Focus × (1 − size), so framing ⇄ rect is lossless.
/// </summary>
internal static class ThemeCropMath
{
    internal const int MinZoom = 100, MaxZoom = 250;

    private static double Safe(double aspect, double fallback) =>
        double.IsFinite(aspect) && aspect > 0 ? Math.Clamp(aspect, .01, 100) : fallback;

    /// <summary>Normalized crop size at Zoom 100: the largest box of the target's aspect inside the image.</summary>
    internal static (double Width, double Height) CoverSize(double imageAspect, double targetAspect)
    {
        double image = Safe(imageAspect, 16d / 9), target = Safe(targetAspect, 1);
        return image >= target ? (target / image, 1) : (1, image / target);
    }

    internal static CropRect FromFraming(int focusX, int focusY, int zoom, double imageAspect, double targetAspect)
    {
        var (coverW, coverH) = CoverSize(imageAspect, targetAspect);
        double scale = Math.Clamp(zoom, MinZoom, MaxZoom) / 100d;
        double w = coverW / scale, h = coverH / scale;
        double fx = Math.Clamp(focusX, 0, 100) / 100d, fy = Math.Clamp(focusY, 0, 100) / 100d;
        return new(fx * (1 - w), fy * (1 - h), w, h);
    }

    internal static CropRect FromFraming(CropFraming framing, double imageAspect, double targetAspect) =>
        FromFraming(framing.FocusX, framing.FocusY, framing.Zoom, imageAspect, targetAspect);

    /// <summary>
    /// Converts a crop box back to integer framing. Zoom is rounded first and the focus is solved for
    /// the rounded size so the box center stays put. An axis without excess keeps its fallback focus.
    /// </summary>
    internal static CropFraming ToFraming(CropRect rect, double imageAspect, double targetAspect,
        int fallbackX = 50, int fallbackY = 50)
    {
        var r = Constrain(rect, imageAspect, targetAspect);
        var (coverW, coverH) = CoverSize(imageAspect, targetAspect);
        int zoom = Math.Clamp((int)Math.Round(100 * coverW / r.Width), MinZoom, MaxZoom);
        double w = coverW * 100 / zoom, h = coverH * 100 / zoom;
        static int Focus(double center, double size, int fallback)
        {
            double excess = 1 - size;
            return excess <= 1e-6 ? Math.Clamp(fallback, 0, 100)
                : Math.Clamp((int)Math.Round(100 * (center - size / 2) / excess), 0, 100);
        }
        return new(Focus(r.CenterX, w, fallbackX), Focus(r.CenterY, h, fallbackY), zoom);
    }

    /// <summary>Smallest and largest allowed normalized width (Zoom 250 → Zoom 100).</summary>
    internal static (double Min, double Max) WidthRange(double imageAspect, double targetAspect)
    {
        var (coverW, _) = CoverSize(imageAspect, targetAspect);
        return (coverW * MinZoom / MaxZoom, coverW);
    }

    /// <summary>Locks the aspect ratio and zoom range around the box center, then slides it inside the image.</summary>
    internal static CropRect Constrain(CropRect rect, double imageAspect, double targetAspect)
    {
        var (coverW, coverH) = CoverSize(imageAspect, targetAspect);
        var (min, max) = WidthRange(imageAspect, targetAspect);
        double w = double.IsFinite(rect.Width) && rect.Width > 0 ? Math.Clamp(rect.Width, min, max) : max;
        double h = w * coverH / coverW;
        double cx = double.IsFinite(rect.X) && double.IsFinite(rect.Width) ? rect.CenterX : .5;
        double cy = double.IsFinite(rect.Y) && double.IsFinite(rect.Height) ? rect.CenterY : .5;
        return new(Math.Clamp(cx - w / 2, 0, Math.Max(0, 1 - w)), Math.Clamp(cy - h / 2, 0, Math.Max(0, 1 - h)), w, h);
    }

    /// <summary>Translates the box, stopping flush at the image edges.</summary>
    internal static CropRect Move(CropRect start, double dx, double dy) => start with
    {
        X = Math.Clamp(start.X + (double.IsFinite(dx) ? dx : 0), 0, Math.Max(0, 1 - start.Width)),
        Y = Math.Clamp(start.Y + (double.IsFinite(dy) ? dy : 0), 0, Math.Max(0, 1 - start.Height))
    };

    /// <summary>
    /// Builds an aspect-locked box from a fixed anchor corner toward the pointer. Used both for corner
    /// resizing (anchor = opposite corner) and for drawing a brand-new box (anchor = press point).
    /// The box flips naturally when the pointer crosses the anchor and never leaves the image.
    /// </summary>
    internal static CropRect Span(double anchorX, double anchorY, double pointerX, double pointerY,
        double imageAspect, double targetAspect)
    {
        var (coverW, coverH) = CoverSize(imageAspect, targetAspect);
        var (min, max) = WidthRange(imageAspect, targetAspect);
        double ratio = coverH / coverW;
        double ax = Math.Clamp(double.IsFinite(anchorX) ? anchorX : .5, 0, 1);
        double ay = Math.Clamp(double.IsFinite(anchorY) ? anchorY : .5, 0, 1);
        double dx = double.IsFinite(pointerX) ? pointerX - ax : 0, dy = double.IsFinite(pointerY) ? pointerY - ay : 0;
        int sx = dx < 0 ? -1 : 1, sy = dy < 0 ? -1 : 1;
        double room = Math.Min(sx > 0 ? 1 - ax : ax, (sy > 0 ? 1 - ay : ay) / ratio);
        double w = Math.Max(Math.Abs(dx), Math.Abs(dy) / ratio);
        w = Math.Max(min, Math.Min(w, Math.Min(max, room)));
        double h = w * ratio;
        return Constrain(new(sx > 0 ? ax : ax - w, sy > 0 ? ay : ay - h, w, h), imageAspect, targetAspect);
    }

    /// <summary>Scales the box about a pivot (normalized image point); factor &lt; 1 zooms in.</summary>
    internal static CropRect ScaleAround(CropRect rect, double factor, double pivotX, double pivotY,
        double imageAspect, double targetAspect)
    {
        if (!double.IsFinite(factor) || factor <= 0) return Constrain(rect, imageAspect, targetAspect);
        var (min, max) = WidthRange(imageAspect, targetAspect);
        double w = Math.Clamp(rect.Width * factor, min, max);
        double applied = rect.Width > 0 ? w / rect.Width : 1;
        double px = Math.Clamp(double.IsFinite(pivotX) ? pivotX : rect.CenterX, 0, 1);
        double py = Math.Clamp(double.IsFinite(pivotY) ? pivotY : rect.CenterY, 0, 1);
        // The pivot keeps its relative place in the box; Constrain then slides it flush inside the image.
        return Constrain(new CropRect(px - (px - rect.X) * applied, py - (py - rect.Y) * applied, w, rect.Height * applied),
            imageAspect, targetAspect);
    }

    /// <summary>Pixel aspect of a normalized rect on an image of the given aspect (for verification).</summary>
    internal static double PixelAspect(CropRect rect, double imageAspect) =>
        rect.Height <= 0 ? 0 : rect.Width * Safe(imageAspect, 16d / 9) / rect.Height;
}
