namespace WallArchivist.Services;

// Pure display-area coordinate math shared with tests.
// AppWindow.MoveAndResize(rect, displayArea) takes coordinates relative to displayArea.OuterBounds,
// whereas DisplayArea.WorkArea and AppWindow.Position are in global virtual desktop coordinates.
internal static class WindowPlacementMath
{
    internal readonly record struct Bounds(int X, int Y, int Width, int Height);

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
}
