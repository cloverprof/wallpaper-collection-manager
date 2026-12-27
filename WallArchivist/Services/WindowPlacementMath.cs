namespace WallArchivist.Services;

// Pure display-area coordinate math shared with tests.
// AppWindow.MoveAndResize(rect, displayArea) takes coordinates relative to displayArea.OuterBounds,
// whereas DisplayArea.WorkArea and AppWindow.Position are in global virtual desktop coordinates.
internal static class WindowPlacementMath
{
    internal const uint StandardDpi = 96u;

    internal readonly record struct Bounds(int X, int Y, int Width, int Height);

    internal static double PixelsToDips(int physicalPixels, uint dpi)
    {
        uint safeDpi = dpi > 0 ? dpi : StandardDpi;
        return physicalPixels * (StandardDpi / (double)safeDpi);
    }

    internal static int ScaleDockWidth(double dockWidthDips, uint dpi, int workAreaWidth)
    {
        uint safeDpi = dpi > 0 ? dpi : StandardDpi;
        int safeWorkWidth = Math.Max(1, workAreaWidth);
        double safeDips = dockWidthDips > 0 ? dockWidthDips : 360.0;
        int scaled = Math.Max(1, (int)Math.Round(safeDips * safeDpi / StandardDpi));
        return Math.Min(scaled, safeWorkWidth);
    }

    internal static int ScaleEdgeWidth(int edgeWidthDips, uint dpi)
    {
        uint safeDpi = dpi > 0 ? dpi : StandardDpi;
        int safeDips = Math.Max(1, edgeWidthDips);
        return Math.Max(safeDips, (int)Math.Round(safeDips * safeDpi / (double)StandardDpi));
    }

    internal static Bounds CenteredRelative(Bounds workArea, Bounds outerBounds, int width, int height)
    {
        int safeWorkWidth = Math.Max(1, workArea.Width);
        int safeWorkHeight = Math.Max(1, workArea.Height);
        int clampedWidth = Math.Clamp(width, 1, safeWorkWidth);
        int clampedHeight = Math.Clamp(height, 1, safeWorkHeight);
        int relX = (workArea.X - outerBounds.X) + (safeWorkWidth - clampedWidth) / 2;
        int relY = (workArea.Y - outerBounds.Y) + (safeWorkHeight - clampedHeight) / 2;
        return new Bounds(relX, relY, clampedWidth, clampedHeight);
    }

    internal static Bounds DockRelative(Bounds workArea, Bounds outerBounds, int width)
    {
        int safeWorkWidth = Math.Max(1, workArea.Width);
        int safeWorkHeight = Math.Max(1, workArea.Height);
        int clampedWidth = Math.Clamp(width, 1, safeWorkWidth);
        int relX = workArea.X - outerBounds.X + safeWorkWidth - clampedWidth;
        int relY = workArea.Y - outerBounds.Y;
        return new Bounds(relX, relY, clampedWidth, safeWorkHeight);
    }

    internal static (Bounds Relative, Bounds Virtual) Windowed(
        Bounds workArea, Bounds outerBounds, Bounds? savedVirtual, int defaultWidth, int defaultHeight)
    {
        int safeWorkWidth = Math.Max(1, workArea.Width);
        int safeWorkHeight = Math.Max(1, workArea.Height);
        int desiredWidth = savedVirtual is { Width: > 0 } validW ? validW.Width : Math.Max(1, defaultWidth);
        int desiredHeight = savedVirtual is { Height: > 0 } validH ? validH.Height : Math.Max(1, defaultHeight);
        int width = Math.Clamp(desiredWidth, 1, safeWorkWidth);
        int height = Math.Clamp(desiredHeight, 1, safeWorkHeight);
        int minX = workArea.X - outerBounds.X;
        int minY = workArea.Y - outerBounds.Y;
        int maxX = Math.Max(minX, minX + safeWorkWidth - width);
        int maxY = Math.Max(minY, minY + safeWorkHeight - height);
        int relX = savedVirtual is { } saved ? saved.X - outerBounds.X : minX + (safeWorkWidth - width) / 2;
        int relY = savedVirtual is { } placement ? placement.Y - outerBounds.Y : minY + (safeWorkHeight - height) / 2;
        relX = Math.Clamp(relX, minX, maxX);
        relY = Math.Clamp(relY, minY, maxY);
        var relative = new Bounds(relX, relY, width, height);
        var global = new Bounds(relX + outerBounds.X, relY + outerBounds.Y, width, height);
        return (relative, global);
    }

    internal static Bounds SecondaryWindow(
        Bounds workArea,
        Bounds? ownerBounds,
        int preferredWidth,
        int preferredHeight,
        int minWidth,
        int minHeight,
        int cascadeX = 44,
        int cascadeY = 36)
    {
        int safeWorkW = Math.Max(1, workArea.Width);
        int safeWorkH = Math.Max(1, workArea.Height);
        int safeMinW = Math.Clamp(minWidth, 1, safeWorkW);
        int safeMinH = Math.Clamp(minHeight, 1, safeWorkH);
        int maxWorkW = Math.Max(safeMinW, safeWorkW - 48);
        int maxWorkH = Math.Max(safeMinH, safeWorkH - 48);

        int width = Math.Clamp(preferredWidth, safeMinW, maxWorkW);
        int height = Math.Clamp(preferredHeight, safeMinH, maxWorkH);

        int x;
        int y;
        if (ownerBounds is { Width: > 0, Height: > 0 } owner)
        {
            // When owner is normal or maximized (not a narrow side-dock strip), cap secondary window size
            // to ~86% of owner while keeping usable minimums so it is immediately distinguishable from MainWindow.
            bool ownerIsDockedNarrow = owner.Width < safeMinW;
            if (!ownerIsDockedNarrow)
            {
                int cappedW = Math.Max(safeMinW, (int)Math.Round(owner.Width * 0.86));
                width = Math.Min(width, cappedW);
            }
            if (owner.Height >= safeMinH)
            {
                int cappedH = Math.Max(safeMinH, (int)Math.Round(owner.Height * 0.86));
                height = Math.Min(height, cappedH);
            }

            if (ownerIsDockedNarrow)
            {
                int ownerMidX = owner.X + owner.Width / 2;
                int workMidX = workArea.X + safeWorkW / 2;
                int freeLeft = owner.X - workArea.X;
                int freeRight = (workArea.X + safeWorkW) - (owner.X + owner.Width);
                if (ownerMidX >= workMidX && freeLeft >= width + 24)
                    x = workArea.X + (freeLeft - width) / 2;
                else if (ownerMidX < workMidX && freeRight >= width + 24)
                    x = owner.X + owner.Width + (freeRight - width) / 2;
                else
                    x = workArea.X + (safeWorkW - width) / 2;
                y = workArea.Y + (safeWorkH - height) / 2;
            }
            else
            {
                int safeCascadeX = Math.Max(24, cascadeX);
                int safeCascadeY = Math.Max(24, cascadeY);
                int centerX = owner.X + (owner.Width - width) / 2;
                int centerY = owner.Y + (owner.Height - height) / 2;

                // Keep centered inside a much larger owner when >= cascade inset already peeks on top & left;
                // otherwise cascade cleanly down-right so the owner's title bar and edges remain visible behind it.
                x = (centerX - owner.X >= safeCascadeX) ? centerX : owner.X + safeCascadeX;
                y = (centerY - owner.Y >= safeCascadeY) ? centerY : owner.Y + safeCascadeY;
            }

            int maxX = workArea.X + Math.Max(0, safeWorkW - width);
            int maxY = workArea.Y + Math.Max(0, safeWorkH - height);
            x = Math.Clamp(x, workArea.X, maxX);
            y = Math.Clamp(y, workArea.Y, maxY);

            // If workArea clamping pushed secondary back onto owner's exact origin, offset up-left instead.
            if (x == owner.X && y == owner.Y)
            {
                int altX = Math.Clamp(owner.X - Math.Max(24, cascadeX), workArea.X, maxX);
                int altY = Math.Clamp(owner.Y - Math.Max(24, cascadeY), workArea.Y, maxY);
                if (altX != owner.X || altY != owner.Y)
                {
                    x = altX;
                    y = altY;
                }
            }
        }
        else
        {
            x = workArea.X + Math.Max(0, (safeWorkW - width) / 2);
            y = workArea.Y + Math.Max(0, (safeWorkH - height) / 2);
        }

        return new Bounds(x, y, width, height);
    }
}
