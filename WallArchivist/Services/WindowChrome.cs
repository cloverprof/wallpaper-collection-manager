using System.Runtime.InteropServices;
using WinRT.Interop;

namespace WallArchivist.Services;

// On a non-resizable OverlappedPresenter WinUI can reapply WS_DLGFRAME even after
// SetBorderAndTitleBar(false, false). Reclaim the inset without extending onto another monitor.
internal static class WindowChrome
{
    private const uint NcCalcSize = 0x0083, NcDestroy = 0x0082;
    private const nuint Id = 0x5741;
    private const int CornerPreference = 33, BorderColor = 34;
    private const int DwmColorNone = unchecked((int)0xFFFFFFFE);
    private const int DwmColorDefault = unchecked((int)0xFFFFFFFF);
    private const uint RecalculateFrame = 0x0020 | 0x0010 | 0x0004 | 0x0002 | 0x0001;
    private delegate nint SubclassProc(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data);
    private static readonly SubclassProc Handler = OnMessage;

    /// <summary>
    /// Suppresses the Windows 11 DWM 1px outer window border so rounded liquid-glass windows
    /// have clean corners without a visible edge stroke. Safely ignored on Windows 10.
    /// </summary>
    internal static void DisableBorder(Window window)
    {
        try
        {
            nint hwnd = WindowNative.GetWindowHandle(window);
            if (hwnd == 0) return;
            int color = DwmColorNone;
            _ = DwmSetWindowAttribute(hwnd, BorderColor, ref color, sizeof(int));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or COMException or InvalidOperationException) { }
    }

    internal static void SetFrameless(Window window, bool enabled, bool rounded = false)
    {
        nint hwnd = WindowNative.GetWindowHandle(window);
        if (enabled) SetWindowSubclass(hwnd, Handler, Id, 0);
        else if (!RemoveWindowSubclass(hwnd, Handler, Id)) return;
        int corner = enabled ? (rounded ? 2 : 1) : 0;
        int color = enabled ? DwmColorNone : DwmColorDefault;
        _ = DwmSetWindowAttribute(hwnd, CornerPreference, ref corner, sizeof(int));
        _ = DwmSetWindowAttribute(hwnd, BorderColor, ref color, sizeof(int));
        SetWindowPos(hwnd, 0, 0, 0, 0, 0, RecalculateFrame);
    }

    private static nint OnMessage(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        if (message == NcCalcSize) return 0;
        if (message == NcDestroy) RemoveWindowSubclass(hwnd, Handler, id);
        return DefSubclassProc(hwnd, message, wParam, lParam);
    }

    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(nint hwnd, SubclassProc proc, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(nint hwnd, SubclassProc proc, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint hwnd, uint message, nuint wp, nint lp);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
}
