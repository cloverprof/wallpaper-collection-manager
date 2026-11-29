namespace WallpaperDockWinUI.Classification;

internal sealed record SceneryShortcut(int Key, bool Control = false, bool Alt = false, bool Shift = false)
{
    public static SceneryShortcut? Normalize(SceneryShortcut? shortcut) =>
        shortcut is { Key: >= 8 and <= 254 } && !IsReserved(shortcut) ? shortcut : null;

    // Windows virtual-key values for system keys, dialog navigation and gamepad controls.
    private static bool IsReserved(SceneryShortcut shortcut) =>
        shortcut.Key is 9 or 16 or 17 or 18 or 20 or 27 or 91 or 92 or 93 or 144 or 145
            or >= 160 and <= 165 or >= 195 and <= 218
        || (shortcut.Key is 13 or 32 && !(shortcut.Control || shortcut.Alt || shortcut.Shift))
        || (shortcut.Alt && shortcut.Key is 32 or 115);
}
