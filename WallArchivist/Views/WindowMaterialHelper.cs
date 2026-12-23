using System.Runtime.CompilerServices;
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
/// One-stop material manager for standalone secondary windows.
/// Applies the user's active window finish (including per-HWND wall_glass.dll DComp realtime liquid glass
/// with automatic FrostedBackdrop fallback during startup, failure, Low-Memory, or High-Contrast modes)
/// and provides a unified translucent surface palette so secondary windows match MainPage seamlessly.
/// </summary>
internal static class WindowMaterialHelper
{
    private sealed class WindowMaterialCache
    {
        public WindowMaterialSignature? LastSignature;
        public SolidColorBrush? OwnedRootBrush;
        public Color? LastTitleBarForeground;
        public DesktopGlass? LiveGlass;
        public Action? LiveGlassChangedHandler;
        public Action? OnLiveGlassStateChanged;
        public bool BorderDisabled;
        public bool IsDetached;
    }

    private static readonly ConditionalWeakTable<Window, WindowMaterialCache> WindowCaches = new();

    internal static ArgbColor ToArgb(Color color) => new(color.A, color.R, color.G, color.B);

    internal static Color ToWinUiColor(ArgbColor color) => Color.FromArgb(color.A, color.R, color.G, color.B);

    internal static void SetBrushColor(SolidColorBrush brush, Color color)
    {
        if (brush.Color != color)
            brush.Color = color;
    }

    internal static void SetBrushColor(SolidColorBrush brush, ArgbColor color) =>
        SetBrushColor(brush, ToWinUiColor(color));

    internal static bool IsLiveGlassAttached(Window? window) =>
        window is not null
        && WindowCaches.TryGetValue(window, out var cache)
        && cache.LiveGlass is { Attached: true };

    internal static WindowMaterialSignature CaptureMaterialSignature(ThemeService theme, Window? window = null) => new(
        IsLight: theme.Mode == ElementTheme.Light,
        Finish: theme.Finish,
        Translucent: theme.Translucent,
        CanvasColor: ToArgb(theme.CanvasColor),
        Surface: theme.Current.Surface,
        Frost: theme.Current.Frost,
        Tint: theme.Current.Tint,
        LiveGlassAttached: IsLiveGlassAttached(window));

    internal static SecondaryThemeSignature CaptureSecondaryThemeSignature(ThemeService theme, Window? window = null) => new(
        Material: CaptureMaterialSignature(theme, window),
        PrimaryColor: ToArgb(ThemeService.Brush("PrimaryBrush").Color),
        SurfaceColor: ToArgb(ThemeService.Brush("SurfaceBrush").Color),
        SideColor: ToArgb(ThemeService.Brush("SideBrush").Color),
        TextPrimaryColor: ToArgb(ThemeService.Brush("TextPrimaryBrush").Color),
        TextSecondaryColor: ToArgb(ThemeService.Brush("TextSecondaryBrush").Color),
        BorderColor: ToArgb(ThemeService.Brush("BorderBrush").Color),
        SelectionColor: ToArgb(ThemeService.Brush("SelectionBrush").Color));

    internal static SecondaryGlassSurfacePalette ComputeSurfacePalette(SecondaryThemeSignature signature) =>
        SecondaryGlassSurfacePalette.Compute(signature);

    /// <summary>
    /// Updates a cached diagonal specular glass rim border brush in-place (zero allocation after first call).
    /// Returns the solid hairline fallback when translucency is disabled.
    /// </summary>
    internal static Brush UpdateGlassRimBrush(
        ref LinearGradientBrush? cached,
        bool translucent,
        bool light,
        SolidColorBrush opaqueFallback)
    {
        if (!translucent)
            return opaqueFallback;

        byte top = light ? (byte)175 : (byte)76;
        byte mid = light ? (byte)72 : (byte)26;
        byte bottom = light ? (byte)128 : (byte)48;

        if (cached is null || cached.GradientStops.Count != 3)
        {
            cached = new LinearGradientBrush
            {
                StartPoint = new Windows.Foundation.Point(0, 0),
                EndPoint = new Windows.Foundation.Point(1, 1)
            };
            cached.GradientStops.Add(new GradientStop { Offset = 0.0, Color = Color.FromArgb(top, 255, 255, 255) });
            cached.GradientStops.Add(new GradientStop { Offset = 0.45, Color = Color.FromArgb(mid, 255, 255, 255) });
            cached.GradientStops.Add(new GradientStop { Offset = 1.0, Color = Color.FromArgb(bottom, 255, 255, 255) });
            return cached;
        }

        cached.GradientStops[0].Color = Color.FromArgb(top, 255, 255, 255);
        cached.GradientStops[1].Color = Color.FromArgb(mid, 255, 255, 255);
        cached.GradientStops[2].Color = Color.FromArgb(bottom, 255, 255, 255);
        return cached;
    }

    /// <summary>
    /// Synchronizes a standalone secondary window's DWM backdrop and optional per-HWND wall_glass.dll
    /// DComp realtime liquid glass layer. Always call <see cref="Detach"/> in the window's Closed
    /// (and Hide, if reusable) handler so native DComp targets and capture exclusions are released immediately.
    /// </summary>
    internal static void Sync(
        Window window,
        Panel root,
        ref SystemBackdrop? backdrop,
        Action? onLiveGlassChanged = null,
        bool enableLiveGlass = true)
    {
        var theme = ThemeService.Active;
        var cache = WindowCaches.GetOrCreateValue(window);
        cache.IsDetached = false;
        if (!cache.BorderDisabled)
        {
            WindowChrome.DisableBorder(window);
            cache.BorderDisabled = true;
        }
        if (onLiveGlassChanged is not null)
            cache.OnLiveGlassStateChanged = onLiveGlassChanged;

        bool light = theme.Mode == ElementTheme.Light;
        var finish = theme.Finish;
        bool wantsLiveGlass = enableLiveGlass
            && finish == WindowFinish.Glass
            && theme.Translucent
            && theme.Current.RealtimeGlass
            && DesktopGlass.Available;

        bool live = false;
        if (wantsLiveGlass)
        {
            var glass = EnsureLiveGlass(window, root, cache);
            // Pass preserveProcessFreeze so a starting secondary window never temporarily clears
            // process-wide freeze_when_behind while MainWindow is already running.
            live = glass.Apply(window, theme.Current, light, preserveProcessFreeze: theme.Current.FreezeBehind)
                && glass.Status > 0;
        }
        else if (cache.LiveGlass is { } existingGlass)
        {
            existingGlass.Stop();
        }

        var signature = CaptureMaterialSignature(theme, window);
        if (cache.LastSignature == signature
            && ReferenceEquals(window.SystemBackdrop, backdrop)
            && root.RequestedTheme == theme.Mode
            && cache.OwnedRootBrush is not null
            && ReferenceEquals(root.Background, cache.OwnedRootBrush))
        {
            return;
        }

        if (root.RequestedTheme != theme.Mode)
            root.RequestedTheme = theme.Mode;

        SystemBackdrop? next = null;
        try
        {
            if (finish == WindowFinish.Glass && live)
            {
                // Live wall_glass.dll draws its own DComp target behind WinUI; use transparent underlay
                // so it never composites an opaque acrylic slab over the refracted desktop.
                next = backdrop as GlassUnderlay ?? new GlassUnderlay();
            }
            else if (finish == WindowFinish.Mica && MicaController.IsSupported())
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
            if (live)
            {
                cache.LiveGlass?.Stop(true);
                live = false;
            }
            try
            {
                if (finish is WindowFinish.Acrylic or WindowFinish.Glass or WindowFinish.Blur
                    && DesktopAcrylicController.IsSupported())
                {
                    var frosted = backdrop as FrostedBackdrop ?? new FrostedBackdrop();
                    frosted.Configure(theme.Current, theme.CanvasColor, light);
                    next = frosted;
                }
                else
                {
                    next = null;
                    finish = WindowFinish.Solid;
                }
            }
            catch (Exception fallbackEx) when (fallbackEx is COMException or InvalidOperationException)
            {
                next = null;
                finish = WindowFinish.Solid;
            }
        }

        if (!ReferenceEquals(backdrop, next) || !ReferenceEquals(window.SystemBackdrop, next))
        {
            try { window.SystemBackdrop = next; }
            catch (Exception ex) when (ex is COMException or InvalidOperationException)
            {
                cache.LiveGlass?.Stop(true);
                next = null;
                finish = WindowFinish.Solid;
                live = false;
            }
            backdrop = next;
        }

        signature = signature with { LiveGlassAttached = live };
        var targetColor = ToWinUiColor(signature.ComputeRootBackgroundColor(finish, liveGlassAttached: live));
        if (cache.OwnedRootBrush is { } owned && ReferenceEquals(root.Background, owned))
        {
            SetBrushColor(owned, targetColor);
        }
        else
        {
            var brush = new SolidColorBrush(targetColor);
            cache.OwnedRootBrush = brush;
            root.Background = brush;
        }

        cache.LastSignature = signature;
    }

    private static DesktopGlass EnsureLiveGlass(Window window, Panel root, WindowMaterialCache cache)
    {
        if (cache.LiveGlass is { } existing)
            return existing;

        var glass = new DesktopGlass();
        var weakWindow = new WeakReference<Window>(window);
        var weakRoot = new WeakReference<Panel>(root);
        var weakCache = new WeakReference<WindowMaterialCache>(cache);

        Action handler = () =>
        {
            if (!weakWindow.TryGetTarget(out var w)
                || !weakRoot.TryGetTarget(out var r)
                || !weakCache.TryGetTarget(out var c)
                || c.IsDetached)
            {
                return;
            }

            var dispatcher = r.DispatcherQueue;
            if (dispatcher is null)
                return;

            dispatcher.TryEnqueue(() =>
            {
                if (c.IsDetached || !weakWindow.TryGetTarget(out var targetWin) || !weakRoot.TryGetTarget(out var targetRoot))
                    return;

                // Clear cached signature so both Sync and the window's theme handler observe the new live-glass state.
                c.LastSignature = null;
                if (c.OnLiveGlassStateChanged is { } callback)
                {
                    callback();
                }
                else
                {
                    SystemBackdrop? current = targetWin.SystemBackdrop;
                    Sync(targetWin, targetRoot, ref current);
                }
            });
        };

        glass.Changed += handler;
        cache.LiveGlass = glass;
        cache.LiveGlassChangedHandler = handler;
        return glass;
    }

    /// <summary>
    /// Safely detaches this secondary window's wall_glass.dll DComp target and clears SystemBackdrop.
    /// Never affects MainWindow or any other attached window.
    /// </summary>
    internal static void Detach(Window window, ref SystemBackdrop? backdrop)
    {
        if (WindowCaches.TryGetValue(window, out var cache))
        {
            cache.IsDetached = true;
            cache.OnLiveGlassStateChanged = null;
            if (cache.LiveGlass is { } glass)
            {
                if (cache.LiveGlassChangedHandler is { } handler)
                    glass.Changed -= handler;
                glass.Stop();
            }
            cache.LiveGlass = null;
            cache.LiveGlassChangedHandler = null;
            cache.LastSignature = null;
            cache.LastTitleBarForeground = null;
            WindowCaches.Remove(window);
        }

        try { window.SystemBackdrop = null; }
        catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
        backdrop = null;
    }

    internal static SolidColorBrush CreateCardBrush(ThemeService theme, bool subtle = false)
    {
        var signature = CaptureSecondaryThemeSignature(theme);
        var palette = ComputeSurfacePalette(signature);
        return new SolidColorBrush(ToWinUiColor(subtle ? palette.PanelSubtle : palette.Card));
    }

    internal static void ApplyTitleBarColors(Window window, Color foreground)
    {
        try
        {
            if (!AppWindowTitleBar.IsCustomizationSupported()) return;
            var cache = WindowCaches.GetOrCreateValue(window);
            if (cache.LastTitleBarForeground == foreground) return;

            var bar = window.AppWindow.TitleBar;
            bar.ButtonBackgroundColor = bar.ButtonInactiveBackgroundColor = Colors.Transparent;
            bar.ButtonForegroundColor = foreground;
            bar.ButtonHoverForegroundColor = foreground;
            bar.ButtonPressedForegroundColor = foreground;
            bar.ButtonHoverBackgroundColor = Color.FromArgb(34, foreground.R, foreground.G, foreground.B);
            bar.ButtonPressedBackgroundColor = Color.FromArgb(56, foreground.R, foreground.G, foreground.B);
            cache.LastTitleBarForeground = foreground;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

    internal static void PositionSecondaryWindow(
        Window secondary,
        Window? owner,
        int preferredWidthDip,
        int preferredHeightDip,
        int minWidthDip,
        int minHeightDip)
    {
        try
        {
            var referenceWindow = owner ?? secondary;
            var display = DisplayArea.GetFromWindowId(referenceWindow.AppWindow.Id, DisplayAreaFallback.Nearest);
            var work = display.WorkArea;
            var workBounds = new WindowPlacementMath.Bounds(work.X, work.Y, work.Width, work.Height);

            nint dpiHwnd = WinRT.Interop.WindowNative.GetWindowHandle(referenceWindow);
            uint dpi = dpiHwnd != 0 ? GetDpiForWindow(dpiHwnd) : 96u;
            double scale = Math.Max(1.0, (dpi > 0 ? dpi : 96u) / 96.0);

            WindowPlacementMath.Bounds? ownerBounds = null;
            if (owner is not null)
            {
                var pos = owner.AppWindow.Position;
                var size = owner.AppWindow.Size;
                if (size.Width > 0 && size.Height > 0)
                    ownerBounds = new WindowPlacementMath.Bounds(pos.X, pos.Y, size.Width, size.Height);
            }

            var placed = WindowPlacementMath.SecondaryWindow(
                workBounds,
                ownerBounds,
                preferredWidth: (int)Math.Round(preferredWidthDip * scale),
                preferredHeight: (int)Math.Round(preferredHeightDip * scale),
                minWidth: (int)Math.Round(minWidthDip * scale),
                minHeight: (int)Math.Round(minHeightDip * scale),
                cascadeX: (int)Math.Round(44 * scale),
                cascadeY: (int)Math.Round(36 * scale));

            secondary.AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(placed.X, placed.Y, placed.Width, placed.Height));
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            secondary.AppWindow.Resize(new Windows.Graphics.SizeInt32(preferredWidthDip, preferredHeightDip));
        }
    }
}
