using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;
using Windows.UI;

namespace WallArchivist.Views;

/// <summary>
/// Applies the user's active window material (Glass/Acrylic/Blur/Mica/Solid + opacity + Low-Memory fallback)
/// to standalone secondary windows so they match MainPage instead of rendering as opaque flat rectangles.
/// </summary>
internal static class WindowMaterialHelper
{
    internal static void Sync(Window window, Panel root, ref SystemBackdrop? backdrop)
    {
        var theme = ThemeService.Active;
        bool light = theme.Mode == ElementTheme.Light;
        root.RequestedTheme = theme.Mode;

        // Secondary windows use FrostedBackdrop for Acrylic/Blur/Glass because wall_glass.dll DComp
        // capture targets the single main window. Solid / Low-Memory / High-Contrast stays opaque.
        var finish = theme.Finish;
        SystemBackdrop? next = null;
        try
        {
            if (finish == WindowFinish.Mica && MicaController.IsSupported())
            {
                next = backdrop as MicaBackdrop ?? new MicaBackdrop();
            }
            else if (finish is WindowFinish.Acrylic or WindowFinish.Glass or WindowFinish.Blur)
            {
                if (DesktopAcrylicController.IsSupported())
                {
                    var frosted = backdrop as FrostedBackdrop ?? new FrostedBackdrop();
                    frosted.Configure(theme.Current, theme.CanvasColor, light);
                    next = frosted;
                }
                else
                {
                    finish = WindowFinish.Solid;
                }
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            try
            {
                next = backdrop as GlassUnderlay ?? new GlassUnderlay();
            }
            catch (Exception fallbackEx) when (fallbackEx is COMException or InvalidOperationException)
            {
                next = null;
                finish = WindowFinish.Solid;
            }
        }

        if (!ReferenceEquals(backdrop, next))
        {
            try { window.SystemBackdrop = next; }
            catch (Exception ex) when (ex is COMException or InvalidOperationException)
            {
                next = null;
                finish = WindowFinish.Solid;
            }
            backdrop = next;
        }

        bool translucent = finish != WindowFinish.Solid && theme.Translucent;
        var bg = theme.CanvasColor;
        if (!translucent)
        {
            root.Background = new SolidColorBrush(bg);
            return;
        }

        int body = finish switch
        {
            WindowFinish.Blur => 75,
            WindowFinish.Glass => 58,
            _ => 92
        };
        int opacity = body + (int)((248 - body) * theme.Current.Surface / 100d);
        if (light) opacity = Math.Max(134, opacity);
        root.Background = new SolidColorBrush(Color.FromArgb((byte)opacity, bg.R, bg.G, bg.B));
    }

    internal static SolidColorBrush CreateCardBrush(ThemeService theme, bool subtle = false)
    {
        if (!theme.Translucent)
            return ThemeService.Brush(subtle ? "SideBrush" : "SurfaceBrush");

        bool light = theme.Mode == ElementTheme.Light;
        if (light)
        {
            return new SolidColorBrush(subtle
                ? Color.FromArgb(132, 255, 255, 255)
                : Color.FromArgb(182, 255, 255, 255));
        }

        // Subtle translucent white tint so active glass/acrylic backdrop breathes cleanly in dark mode.
        return new SolidColorBrush(subtle
            ? Color.FromArgb(18, 255, 255, 255)
            : Color.FromArgb(30, 255, 255, 255));
    }

    internal static void ApplyTitleBarColors(Window window, Color foreground)
    {
        try
        {
            if (!AppWindowTitleBar.IsCustomizationSupported()) return;
            var bar = window.AppWindow.TitleBar;
            bar.ButtonBackgroundColor = bar.ButtonInactiveBackgroundColor = Colors.Transparent;
            bar.ButtonForegroundColor = foreground;
            bar.ButtonHoverForegroundColor = foreground;
            bar.ButtonPressedForegroundColor = foreground;
            bar.ButtonHoverBackgroundColor = Color.FromArgb(34, foreground.R, foreground.G, foreground.B);
            bar.ButtonPressedBackgroundColor = Color.FromArgb(56, foreground.R, foreground.G, foreground.B);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
    }
}
